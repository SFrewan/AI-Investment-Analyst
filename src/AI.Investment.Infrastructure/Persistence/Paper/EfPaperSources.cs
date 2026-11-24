using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>PAPER-PERSISTENCE-1 configuration. Which paper account, if any, the operations dashboard observes.</summary>
/// <remarks>
/// There is deliberately no setting here that enables paper execution, chooses an execution mode, or marks anything
/// eligible. Observing an account is reading it.
/// </remarks>
public sealed class PaperPersistenceOptions
{
    public const string SectionName = "PaperPersistence";

    /// <summary>The account to observe. Unset means the dashboard reports paper state as not configured.</summary>
    public string? ObservedAccountId { get; set; }
}

/// <summary>The migration that creates the paper schema, and whether a database has applied it.</summary>
public static class PaperPersistenceMigration
{
    /// <summary>Migration 16. Created, tested, and not deployed to Production.</summary>
    public const string Id = "20261103075910_PaperPersistence1";

    /// <summary>PAPER-HARDENING-1A: migration 17. Created, tested on disposable copies, and not deployed to the real paper environment or Production.</summary>
    public const string HardeningId = "20261122131100_PaperHardening1A";

    /// <summary>PAPER-HARDENING-1B: migration 18. Created, applied to disposable copies only; not deployed to the real paper environment or Production.</summary>
    public const string Hardening1BId = "20261123152034_PaperHardening1B";

    /// <summary>PAPER-REAL-READINESS-1: migration 19 (instrument registry, strategy identity). Created, applied to disposable copies only.</summary>
    public const string RealReadiness1Id = "20261123203502_PaperRealReadiness1";

    /// <summary>
    /// PAPER-REAL-READINESS-DEPLOY-PLAN-1: migration 20 (the Security Master reference provenance and point-in-time state).
    /// Optional for this build: the store needs 16 to 19; the eligibility breakdown reads the reference state only when 20 is applied.
    /// </summary>
    public const string ReferenceData1Id = "20261124045601_PaperReferenceData1";

    internal static async Task<bool> IsReferenceDeployedAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            return (await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).Contains(ReferenceData1Id, StringComparer.Ordinal);
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the database holds the schema this build's paper store reads: migrations 16, 17, 18 AND 19 (the store reads
    /// paper_reconciliations, the @2 header columns, snapshots and anchors, and writes the strategy columns). A migration-16,
    /// -17 or -18 database reads as not deployed for this build - nothing is queried that it does not have, and nothing is
    /// fabricated.
    /// </summary>
    internal static async Task<bool> IsDeployedAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            var applied = await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);

            return applied.Contains(Id, StringComparer.Ordinal) && applied.Contains(HardeningId, StringComparer.Ordinal) && applied.Contains(Hardening1BId, StringComparer.Ordinal)
                && applied.Contains(RealReadiness1Id, StringComparer.Ordinal);
        }
        catch (NpgsqlException)
        {
            // An unreachable database has deployed nothing this host can see. The status endpoint must still answer.
            return false;
        }
    }
}

/// <summary>
/// The persisted paper account the dashboard observes. Read only: it loads through <see cref="IPaperAccountStore.LoadAsync"/>
/// and never saves. The mode it reports is the runtime's, which is Disabled - a stored account enables nothing.
/// </summary>
public sealed class EfPaperExecutionStateSource : IPaperExecutionStateSource
{
    private readonly AppDbContext _db;
    private readonly IPaperAccountStore _store;
    private readonly IOptions<PaperPersistenceOptions> _options;

    private readonly ExecutionMode _mode;

    public EfPaperExecutionStateSource(AppDbContext db, IPaperAccountStore store, IOptions<PaperPersistenceOptions> options)
        : this(db, store, options, new AI.Investment.Application.Execution.ControlledPaperRuntimeOptions())
    {
    }

    /// <summary>PAPER-ENABLEMENT-1: reports the runtime's mode - Paper only where the writer guard enabled it, Disabled everywhere else.</summary>
    public EfPaperExecutionStateSource(AppDbContext db, IPaperAccountStore store, IOptions<PaperPersistenceOptions> options, AI.Investment.Application.Execution.ControlledPaperRuntimeOptions runtime)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(runtime);
        _mode = runtime.Mode == ExecutionMode.Paper ? ExecutionMode.Paper : ExecutionMode.Disabled;
    }

    public async Task<PaperExecutionRead> ReadAsync(CancellationToken cancellationToken = default)
    {
        var accountId = _options.Value.ObservedAccountId;

        if (string.IsNullOrWhiteSpace(accountId))
        {
            return PaperExecutionRead.NotConfigured;
        }

        if (!await PaperPersistenceMigration.IsDeployedAsync(_db, cancellationToken).ConfigureAwait(false))
        {
            return new(PaperPersistenceState.SchemaNotDeployed, null);
        }

        try
        {
            var account = await _store.LoadAsync(accountId, cancellationToken).ConfigureAwait(false);

            return account is null
                ? new(PaperPersistenceState.NoAccount, null)
                : new(PaperPersistenceState.Persisted, new PaperExecutionState(account, _mode));
        }
        catch (PaperHistoryTooLargeException)
        {
            return new(PaperPersistenceState.TooLargeToProject, null);
        }
        catch (PaperAccountUnavailableException)
        {
            // PAPER-HARDENING-1B: an @2 account no snapshot can resume, or an inconsistent tail - refused, never guessed.
            return new(PaperPersistenceState.HistoryUnavailable, null);
        }
    }
}

/// <summary>
/// PAPER-HARDENING-1A: adds one RK-1 assessment and its limit results to a context, uncommitted. The paper account store
/// stages it beside the account's records so both commit in one transaction; <see cref="EfRiskAssessmentStore"/> commits it
/// alone.
/// </summary>
internal static class RiskAssessmentStaging
{
    internal static void Stage(AppDbContext db, RecordedRiskAssessment recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);

        var a = recorded.Assessment;
        var s = recorded.Sizing;

        db.RiskAssessments.Add(new RiskAssessmentRecord
        {
            AssessmentId = a.AssessmentId,
            ProposalId = a.ProposalId,
            SecurityId = a.SecurityId.Value,
            EvaluatedAtUtc = a.EvaluatedAtUtc,
            Decision = a.Decision.ToString(),
            PolicyVersion = a.PolicyVersion,
            PolicyDigest = a.PolicyDigest,
            PortfolioDigest = a.PortfolioDigest,
            MarketSnapshotDigest = a.MarketSnapshotDigest,
            InputDigest = a.InputDigest,
            AssessmentDigest = a.Digest(),
            StrategyId = a.StrategyId?.Value,
            SizingStatus = s?.Status.ToString(),
            SizingMaximumQuantity = s?.MaximumAllowedQuantity,
            SizingMaximumNotional = s?.MaximumAllowedNotional?.Amount,
            SizingCurrency = s?.MaximumAllowedNotional?.Currency.Code,
            SizingBindingConstraint = s?.BindingConstraint?.ToString(),
            SizingReason = s?.Reason.ToString(),
        });

        for (var ordinal = 0; ordinal < a.LimitResults.Count; ordinal++)
        {
            var r = a.LimitResults[ordinal];

            db.RiskLimitResults.Add(new RiskLimitResultRecord
            {
                AssessmentId = a.AssessmentId,
                Ordinal = ordinal,
                Kind = r.Kind.ToString(),
                Status = r.Status.ToString(),
                ObservedValue = r.ObservedValue,
                LimitValue = r.LimitValue,
                Unit = r.Unit,
                Reason = r.Reason.ToString(),
                Explanation = r.Explanation,
            });
        }

    }
}

/// <summary>Appends RK-1 assessments. See <see cref="IRiskAssessmentStore"/>.</summary>
public sealed class EfRiskAssessmentStore : IRiskAssessmentStore
{
    private const string UniqueViolation = "23505";

    private readonly AppDbContext _db;

    public EfRiskAssessmentStore(AppDbContext db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public async Task<bool> AppendAsync(RecordedRiskAssessment recorded, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recorded);

        RiskAssessmentStaging.Stage(_db, recorded);

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: UniqueViolation })
        {
            return false;
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }
}

/// <summary>
/// Recorded RK-1 assessments, newest first and bounded. Each is rebuilt and must reproduce its stored digest; nothing is
/// fabricated, and a missing store is Unavailable.
/// </summary>
public sealed class EfRiskAssessmentSource : IRiskAssessmentSource
{
    private readonly AppDbContext _db;

    public EfRiskAssessmentSource(AppDbContext db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public async Task<RiskAssessmentRead> RecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (!await PaperPersistenceMigration.IsDeployedAsync(_db, cancellationToken).ConfigureAwait(false))
        {
            return new(RiskRecordState.SchemaNotDeployed, []);
        }

        var take = Math.Clamp(limit, 1, OperationsObservatory.MaxRows);

        var rows = await _db.RiskAssessments.AsNoTracking()
            .OrderByDescending(r => r.EvaluatedAtUtc).ThenBy(r => r.AssessmentId)
            .Take(take)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var ids = rows.Select(r => r.AssessmentId).ToList();

        var limits = (await _db.RiskLimitResults.AsNoTracking()
            .Where(l => ids.Contains(l.AssessmentId))
            .OrderBy(l => l.AssessmentId).ThenBy(l => l.Ordinal)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(l => l.AssessmentId);

        return new(RiskRecordState.Available, [.. rows.Select(r => Rebuild(r, limits[r.AssessmentId]))]);
    }

    /// <summary>
    /// PAPER-HARDENING-1A: the bounded consistency check the dashboard shows - counts computed in the database over every
    /// paper account, without rebuilding each assessment (the operator checker does that). Read only.
    /// </summary>
    public Task<RiskProjectionConsistency> ConsistencyAsync(CancellationToken cancellationToken = default) =>
        new RiskProjectionConsistencyChecker(_db).CheckAsync(null, verifyLimitDigests: false, cancellationToken);

    internal static RecordedRiskAssessment Rebuild(RiskAssessmentRecord r, IEnumerable<RiskLimitResultRecord> limits)
    {
        var assessment = new RiskAssessment(
            r.AssessmentId, r.ProposalId, new SecurityId(r.SecurityId), r.EvaluatedAtUtc, Enum.Parse<RiskDecision>(r.Decision),
            [.. limits.OrderBy(l => l.Ordinal).Select(l => new LimitCheckResult(
                Enum.Parse<LimitKind>(l.Kind), Enum.Parse<LimitCheckStatus>(l.Status), l.ObservedValue, l.LimitValue, l.Unit,
                Enum.Parse<RiskReasonCode>(l.Reason), l.Explanation))],
            r.PolicyVersion, r.PolicyDigest, r.PortfolioDigest, r.MarketSnapshotDigest, r.InputDigest,
            r.StrategyId is { } strategy ? new StrategyId(strategy) : null);

        if (assessment.Digest() != r.AssessmentDigest)
        {
            throw new InvalidOperationException($"Risk assessment {r.AssessmentId:D} does not reproduce its stored digest; it is not presented.");
        }

        var sizing = r.SizingStatus is null
            ? null
            : new RiskSizingResult(
                Enum.Parse<RiskSizingStatus>(r.SizingStatus), r.SizingMaximumQuantity,
                r.SizingMaximumNotional is { } notional && r.SizingCurrency is { } currency ? Money.Create(notional, Currency.Create(currency)) : null,
                r.SizingBindingConstraint is null ? null : Enum.Parse<LimitKind>(r.SizingBindingConstraint),
                Enum.Parse<RiskReasonCode>(r.SizingReason!));

        return new RecordedRiskAssessment(assessment, sizing);
    }
}
