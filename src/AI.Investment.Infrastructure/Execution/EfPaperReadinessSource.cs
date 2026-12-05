using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AI.Investment.Infrastructure.Execution;

/// <summary>
/// PAPER-REAL-READINESS-1: the read source behind the strategy panel and the real-security eligibility breakdown. Read only.
/// Every fact it cannot establish is left null (its gate is then NotEvaluable); it never fetches market data, never calls a
/// provider, and never reports a Shari'ah answer other than the composed eligibility source's own.
/// </summary>
public sealed class EfPaperReadinessSource(
    AppDbContext db,
    IOptions<PaperPersistenceOptions> persistence,
    ControlledPaperRuntimeOptions runtime,
    IPaperExecutionEligibility eligibility,
    IConfiguration configuration) : IPaperReadinessSource
{
    private static readonly string[] Settled = ["Filled", "Cancelled", "Rejected", "Expired", "Resolved"];

    public async Task<StrategyPanelView> ReadStrategiesAsync(DateTime projectedAtUtc, CancellationToken cancellationToken = default)
    {
        if (runtime.Strategies is not { } registry)
        {
            return new StrategyPanelView("NotConfigured", null, false, []);
        }

        var accountId = persistence.Value.ObservedAccountId;
        var deployed = await PaperPersistenceMigration.IsDeployedAsync(db, cancellationToken).ConfigureAwait(false);
        var views = new List<StrategyView>();

        foreach (var s in registry.Strategies)
        {
            if (!deployed || string.IsNullOrWhiteSpace(accountId))
            {
                views.Add(View(s, deployed ? "NoObservedAccount" : "SchemaNotDeployed", null, null, null, null));
                continue;
            }

            var exposure = await new EfPaperStrategyExposureSource(db).ReadAsync(accountId, s.StrategyId, s.Currency, projectedAtUtc.Date, cancellationToken).ConfigureAwait(false);
            var strategy = s.StrategyId.Value;
            var openOrders = await db.PaperOrders.AsNoTracking()
                .CountAsync(o => o.AccountId == accountId && o.StrategyId == strategy && !Settled.Contains(o.State), cancellationToken).ConfigureAwait(false);
            var latest = await db.RiskAssessments.AsNoTracking()
                .Where(r => r.StrategyId == strategy)
                .OrderByDescending(r => r.EvaluatedAtUtc).ThenBy(r => r.AssessmentId)
                .Select(r => new { r.Decision, r.EvaluatedAtUtc })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            views.Add(View(s, "Measured", exposure, openOrders, latest?.Decision, latest?.EvaluatedAtUtc));
        }

        return new StrategyPanelView(views.Count == 0 ? "NoStrategies" : "Available", accountId, false, views);
    }

    public async Task<RealSecurityEligibilityFacts> ReadFactsAsync(SecurityId securityId, KillSwitchState killSwitch, DateTime asOfUtc, CancellationToken cancellationToken = default)
    {
        var environment = PaperEnvironmentGuard.Bind(configuration);
        bool? inMaster;

        try
        {
            inMaster = await db.Securities.AsNoTracking().AnyAsync(s => s.Id == securityId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            inMaster = null;
        }

        string? kind = null;
        AccountExecutionState? state = null;
        bool? reconciliation = null;

        if (await PaperPersistenceMigration.IsDeployedAsync(db, cancellationToken).ConfigureAwait(false))
        {
            var id = securityId.Value;
            kind = await db.PaperInstruments.AsNoTracking().Where(i => i.SecurityId == id).Select(i => i.InstrumentKind).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (persistence.Value.ObservedAccountId is { Length: > 0 } accountId
                && await db.PaperAccounts.AsNoTracking().Where(a => a.AccountId == accountId).Select(a => new { a.State, a.ReconciliationRequired }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } header)
            {
                state = Enum.TryParse<AccountExecutionState>(header.State, out var parsed) ? parsed : AccountExecutionState.Unknown;
                reconciliation = header.ReconciliationRequired;
            }
        }

        // PAPER-REAL-READINESS-DEPLOY-PLAN-1: the latest imported reference state, when migration 20 is applied. Unknown
        // instrument class stays null (NotEvaluable); a security the latest snapshot no longer lists is ended.
        bool? classSupported = null;
        bool? inLatestSnapshot = null;

        if (await PaperPersistenceMigration.IsReferenceDeployedAsync(db, cancellationToken).ConfigureAwait(false))
        {
            (inLatestSnapshot, classSupported) = await ReadReferenceAtAsync(db, securityId.Value, asOfUtc, cancellationToken).ConfigureAwait(false);
        }

        var maxAge = runtime.RiskPolicy?.Limits.For(Domain.Limits.LimitKind.MaxMarketDataAge, Capability.SimulatedExecution)?.Duration ?? TimeSpan.FromMinutes(15);

        // No real-security market data is acquired anywhere in this stage, the master records no instrument class, and no
        // order for a real security is ever assessed: those facts stay unknown (NotEvaluable), never assumed.
        return new RealSecurityEligibilityFacts(
            securityId, asOfUtc, inMaster, kind, classSupported, ListingStatus: null, MarketData: null, maxAge,
            AccountRisk: null, StrategyRisk: null, state, reconciliation, eligibility.Evaluate(securityId),
            environment.RealSecurityPaperEnabled, environment.LiveVenueEnabled, killSwitch, inLatestSnapshot);
    }

    /// <summary>
    /// INSTRUMENT-CLASS-FOUNDATION point-in-time hardening: the reference state of one security AT <paramref name="asOfUtc"/> in
    /// knowledge time - (whether the applicable snapshot lists it, whether its recorded structure is supported). Null/null
    /// when no snapshot was known at the cut-off; (false, null) when one was known but never listed the security.
    /// </summary>
    public static async Task<(bool? InLatestSnapshot, bool? ClassSupported)> ReadReferenceAtAsync(AppDbContext db, Guid securityId, DateTime asOfUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        bool? inLatestSnapshot = null;
        bool? classSupported = null;
        var id = securityId;
            var cutoff = ReferenceCutoff(asOfUtc);

            // INSTRUMENT-CLASS-FOUNDATION point-in-time hardening: the version that applied AT the requested cut-off, in
            // knowledge time - its snapshot must be as of the cut-off or earlier AND have been imported by then. A later
            // version (future evidence) is never read for an earlier cut-off; historical Unknown versions stay visible.
            var known = db.PaperReferenceSnapshots.AsNoTracking().Where(s => s.AsOfUtc <= cutoff && s.ImportedAtUtc <= cutoff);

            if (await db.PaperSecurityReferenceVersions.AsNoTracking()
                    .Where(v => v.SecurityId == id && v.EffectiveFromAsOfUtc <= cutoff && known.Any(s => s.SnapshotDigest == v.SnapshotDigest))
                    .OrderByDescending(v => v.Version)
                    .Select(v => new { v.Present, v.InstrumentClass }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } version)
            {
                inLatestSnapshot = version.Present;
                classSupported = InstrumentClassPolicy.Supported(Enum.TryParse<InstrumentClass>(version.InstrumentClass, out var parsed) ? parsed : InstrumentClass.Unknown);
            }
            else if (await known.AnyAsync(cancellationToken).ConfigureAwait(false))
            {
                inLatestSnapshot = false;
            }
        return (inLatestSnapshot, classSupported);
    }

    /// <summary>The cut-off as UTC; an unspecified kind is taken as UTC, a local time is converted - never shifted forward.</summary>
    internal static DateTime ReferenceCutoff(DateTime asOfUtc) => asOfUtc.Kind switch
    {
        DateTimeKind.Utc => asOfUtc,
        DateTimeKind.Local => asOfUtc.ToUniversalTime(),
        _ => DateTime.SpecifyKind(asOfUtc, DateTimeKind.Utc),
    };

    private static StrategyView View(StrategyDefinition s, string state, Domain.Risk.StrategyExposure? e, int? openOrders, string? latestDecision, DateTime? latestAt)
    {
        var limits = new List<StrategyLimitView>
        {
            Limit("StrategyMaxGrossNotional", s.Limits.MaxGrossNotional, e?.GrossNotional),
            Limit("StrategyMaxNetNotional", s.Limits.MaxNetNotional, e is null ? null : Math.Abs(e.NetNotional)),
            Limit("StrategyMaxOpenPositions", s.Limits.MaxOpenPositions, e?.OpenPositions),
            Limit("StrategyMaxSingleSecurityExposure", s.Limits.MaxSingleSecurityExposure, e?.Positions.Select(p => p.CostBasis + p.OpenBuyNotional).DefaultIfEmpty(0m).Max()),
            Limit("StrategyMaxDailyNewNotional", s.Limits.MaxDailyNewNotional, e?.DailyNewNotional),
            Limit("StrategyMaxLiquidityParticipation", s.Limits.MaxLiquidityParticipation, null),
        };

        return new StrategyView(s.StrategyId.Value, s.StrategyKey, s.Version, s.DisplayNameKey, s.Enabled, s.PaperEligible, s.LiveEligible, s.RiskPolicyReference,
            s.Currency.Code, state, e?.GrossNotional, e?.NetNotional, e?.OpenPositions, openOrders, e?.DailyNewNotional, limits, latestDecision, latestAt);
    }

    private static StrategyLimitView Limit(string kind, decimal? ceiling, decimal? observed) => new(kind, ceiling, observed,
        ceiling is null ? "NotConfigured" : observed is null ? "NotMeasured" : observed > ceiling ? "Exceeded" : "Within");
}
