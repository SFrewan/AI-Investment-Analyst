using System.Globalization;
using System.Text;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-3C: the legacy Gate 6 split path and the CorporateAction path, evaluated side by side.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A comparison, not a cutover.</strong> Gate 6 is not changed by anything here. The real
/// evaluator is run three times over three split sets built from the same prices, the same members,
/// the same window and the same sessions, and the three results are reported. Which of them
/// describes production is decided by <see cref="Gate6ShadowModes.ProductionMode"/> and is always
/// <see cref="Gate6SplitMode.CurrentLegacy"/>.
/// </para>
/// <para>
/// <strong>The target is a disposable copy, never production.</strong> The flow writes - it
/// materialises the identity-backed securities and appends CorporateActions through the real
/// gateway - so <see cref="Gate6ShadowTarget"/> refuses any database that is protected or whose
/// name does not carry the disposable suffix. Production is read by nothing here at all.
/// </para>
/// <para>
/// <strong>Input equivalence is proved before any comparison is believed.</strong> The legacy
/// evaluation over the shadow copy must reproduce production's pinned inputs and result digests. If
/// it does not, the copy is not the same data and no difference between the modes could be
/// attributed to the split evidence, so the run fails rather than reporting a comparison.
/// </para>
/// <para>
/// <strong>Off unless asked for.</strong> Skipped unless <c>AIINV_GATE6_SHADOW=1</c>, because it
/// needs a 520 MB disposable copy of the evidence database that the suite cannot create for itself.
/// </para>
/// </remarks>
public sealed class Gate6ShadowEquivalenceTests
{
    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);

    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId EodhdSplits = SourceId.Create("eodhd-splits");

    /// <summary>Production's Gate 6, pinned by DOM-3C §1. The shadow copy must reproduce both.</summary>
    private const string ProductionInputsDigest = "e014674e343a65fd0cb5f559dcef96b21b7b82b161485074e73a76827319d62f";

    private const string ProductionResultDigest = "71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711";

    /// <summary>The identity-backed symbols DOM-3A resolved, with the evidence each was resolved on.</summary>
    private sealed record IdentifiedSymbol(string Symbol, string Cik, string SeriesFirst, string SeriesLast);

    private static readonly IdentifiedSymbol[] Symbols =
    [
        new("AXDX.US", "0000727207", "2021-09-01", "2025-05-15"),
        new("BIOR.US", "0001580063", "2021-09-01", "2026-03-27"),
        new("BRDS.US", "0001861449", "2021-09-01", "2024-02-21"),
        new("CFMS.US", "0001305773", "2021-09-01", "2023-09-14"),
        new("CLRD.US", "0000895665", "2021-09-01", "2026-08-31"),
        new("CYRN.US", "0001084577", "2021-09-01", "2023-05-05"),
        new("DM.US", "0001754820", "2021-09-01", "2025-04-01"),
        new("HOFV.US", "0001708176", "2021-09-01", "2026-01-02"),
        new("MDP.US", "0000065011", "2021-09-01", "2021-12-02"),
        new("MRSN.US", "0001442836", "2021-09-01", "2026-01-05"),
        new("NVEE.US", "0001532961", "2021-09-01", "2025-08-01"),
        new("NXTP.US", "0001372183", "2021-09-01", "2026-08-31"),
        new("SEEL.US", "0001017491", "2021-09-01", "2024-11-18"),
        new("SOND.US", "0001819395", "2021-09-01", "2026-01-23"),
        new("STAF.US", "0001499717", "2021-09-01", "2025-07-18"),
    ];

    private readonly ITestOutputHelper _output;

    public Gate6ShadowEquivalenceTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task The_legacy_and_corporate_action_split_paths_are_compared_without_changing_gate_six()
    {
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable),
            $"The DOM-3C Gate 6 shadow comparison is off. Set {Gate6ShadowTarget.GateVariable}=1 and "
            + $"{Gate6ShadowTarget.ConnectionStringVariable} to a disposable copy to run it.");

        var connectionString = Environment.GetEnvironmentVariable(Gate6ShadowTarget.ConnectionStringVariable);
        var database = Gate6ShadowTarget.RequireDisposableTarget(
            name => name == Gate6ShadowTarget.ConnectionStringVariable
                ? connectionString
                : Environment.GetEnvironmentVariable(name));

        _output.WriteLine($"Shadow target: {database}");

        // ---- 1. the evidence: archived halves, verified against the tracked manifest ------------------------------

        var archive = DurableSplitArchive.Read();

        Assert.Equal(archive.SourceArchiveManifestDigest, archive.RecomputedDigest);

        var identified = Symbols.Select(s => s.Symbol).ToHashSet(StringComparer.Ordinal);

        var candidates = archive.Splits
            .Where(row => identified.Contains(row.Symbol))
            .OrderBy(row => row.Symbol, StringComparer.Ordinal)
            .ThenBy(row => row.Effective)
            .ToList();

        Assert.Equal(19, candidates.Count);

        // ---- 2. materialise the identity-backed securities in the disposable copy ---------------------------------

        foreach (var symbol in Symbols)
        {
            var authorization = new ScopedWriteAuthorization();
            await using var context = CreateContext(connectionString!, authorization);

            var materializer = new SecurityMasterMaterializer(
                new CompanyRepository(context),
                new SecurityRepository(context),
                new ContextUnitOfWork(context),
                Gateway(context, authorization),
                new FixedCorrelation(),
                new FixedClock(Now));

            var result = await materializer.MaterializeAsync(
                new SymbolMaterialization(
                    symbol.Symbol,
                    symbol.Cik,
                    IdentityEvidenceCategory.SufficientForSecurityAndIdentifier,
                    "issuer-stated-security-identity with a held series",
                    DateOnly.Parse(symbol.SeriesFirst, CultureInfo.InvariantCulture),
                    DateOnly.Parse(symbol.SeriesLast, CultureInfo.InvariantCulture),
                    candidates.Count(c => c.Symbol == symbol.Symbol)),
                $"ISSUER {symbol.Cik}");

            Assert.True(
                result.Outcome is MaterializationOutcome.Created or MaterializationOutcome.AlreadyPresent,
                $"{symbol.Symbol}: {result.Outcome} - {result.Detail}");
        }

        // ---- 3. land the nineteen through the real safety seam ----------------------------------------------------

        var landed = 0;
        var duplicates = 0;

        foreach (var candidate in candidates)
        {
            var authorization = new ScopedWriteAuthorization();
            await using var context = CreateContext(connectionString!, authorization);

            var publishedAt = candidate.Effective.ToDateTime(new TimeOnly(21, 0), DateTimeKind.Utc);

            var resolution = await new SecurityResolver(new SecurityRepository(context)).ResolveAsync(
                SecurityIdentifierKind.VendorSymbol, candidate.Symbol, EodhdEod, publishedAt);

            Assert.True(resolution.IsResolved, $"{candidate.Symbol}: identity did not resolve in the shadow copy.");

            var wire = new CorporateActionCandidateV2(
                resolution.SecurityId,
                candidate.Ratio.IsReverse ? WireKind.ReverseSplit : WireKind.Split,
                candidate.Ratio,
                null,
                candidate.Effective,
                null,
                null,
                EodhdSplits,
                $"{candidate.Symbol}:{candidate.Effective:yyyy-MM-dd}",
                ArchiveHash(candidate.Symbol));

            Assert.True(CorporateActionV2Rule.Validate(wire).IsAccepted);

            var translated = CorporateActionTranslation.TranslateV2(wire, publishedAt, Now);

            Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

            var action = translated.Action!;
            var store = new EfCorporateActionStore(context);

            if (await store.FindByFingerprintAsync(action.DeduplicationFingerprint) is not null)
            {
                duplicates++;
                continue;
            }

            var proposal = ActionProposal.Create(
                CorrelationId.New(),
                Capability.ReferenceDataManagement,
                ActionType.Create(CorporateActionLandingService.LandingActionType),
                ActionTarget.Create("Security", action.SecurityId.ToString()),
                new ShadowLandingParameters(candidate.Symbol, candidate.Effective),
                ActionEconomics.NoFinancialEffect(),
                ProposedBy.Service("DOM3C-shadow"),
                "corporate-action:" + action.DeduplicationFingerprint,
                Now);

            var outcome = await Gateway(context, authorization).DispatchAsync(proposal, async ct =>
            {
                await store.AppendAsync(action, ct);
                return action;
            });

            Assert.True(outcome.WasExecuted, $"{candidate.Symbol}: {outcome.Reason}");
            landed++;
        }

        _output.WriteLine($"Landed {landed}, already held {duplicates}.");

        // ---- 4. read the shadow copy: prices, stored splits, runs, and the accepted actions -----------------------

        // A ScopedWriteAuthorization with no window open authorises nothing, so the reader cannot write.
        await using var reader = CreateContext(connectionString!, new ScopedWriteAuthorization());

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var rows = (await reader.Observations
                .AsNoTracking()
                .Where(o => o.Attribute == ObservationDeduplication.PriceAttribute
                    || o.Attribute == ObservationDeduplication.SplitAttribute)
                .Select(o => new
                {
                    o.Subject.Identifier,
                    o.Attribute,
                    o.Value.Kind,
                    o.Value.Canonical,
                    o.Provenance.AsOfUtc,
                    o.Provenance.PublishedAtUtc,
                    o.Provenance.RetrievedAtUtc,
                })
                .ToListAsync())
            .Select(r => new GateSixStoredObservationRow(
                r.Identifier, r.Attribute, r.Kind, r.Canonical, r.AsOfUtc, r.PublishedAtUtc, r.RetrievedAtUtc))
            .ToList();

        var runs = (await reader.IngestionRuns.AsNoTracking().ToListAsync())
            .Select(r => new GateSixIngestionRunRow(r.Request.Subject.Identifier, r.Request.Category, r.Outcome))
            .ToList();

        var accepted = await AcceptedSplitsAsync(reader);

        Assert.Equal(19, accepted.Count);

        // ---- 5. §15: the shadow copy is production, for every input Gate 6 judges ---------------------------------

        var legacy = GateSixStoreInputMapper.Map(members, rows, runs);
        var legacyResult = GateSixFaultTwoEvaluation.Evaluate(legacy.Inputs);

        Assert.Equal(ProductionInputsDigest, legacyResult.InputsDigest);
        Assert.Equal(ProductionResultDigest, legacyResult.ResultDigest);

        // ---- 6. the three modes, over identical prices, members, sessions and window ------------------------------

        var compositions = new[] { Gate6SplitMode.CurrentLegacy, Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow }
            .Select(mode => Gate6ShadowModes.Compose(mode, legacy.Inputs, accepted))
            .ToList();

        var results = compositions.ToDictionary(
            composition => composition.Mode,
            composition => GateSixFaultTwoEvaluation.Evaluate(composition.Inputs));

        // Only the ratio was ever allowed to differ: every mode judges the same sessions and closes.
        foreach (var composition in compositions)
        {
            Assert.Equal(legacy.Inputs.Count, composition.Inputs.Count);
        }

        // ---- 7. nothing here is Gate 6 behaviour -----------------------------------------------------------------

        Gate6ShadowModes.EnsureNotProductionBehaviour(Gate6ShadowModes.ProductionMode);

        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            Assert.Throws<InvalidOperationException>(() => Gate6ShadowModes.EnsureNotProductionBehaviour(mode));
        }

        // ---- 8. the deterministic side-by-side artifact ------------------------------------------------------------

        var report = Render(database, archive, candidates, accepted, compositions, results, legacyResult);
        var path = Universe.RepositoryPath("artifacts", "verify", "dom-3c-gate6-shadow-comparison.md");

        await File.WriteAllTextAsync(path, report);

        _output.WriteLine(report);
        _output.WriteLine($"Artifact: {path}");
    }

    /// <summary>Every accepted split CorporateAction in the shadow copy, resolved back to its symbol.</summary>
    /// <remarks>
    /// The symbol comes from the identifier table the materialisation wrote, so an action can only be
    /// compared against a stored split when its Security actually carries that vendor symbol. An
    /// action whose Security carries none is returned to nobody and would surface as a count
    /// mismatch, never as a silently dropped event.
    /// </remarks>
    private static async Task<List<Gate6AcceptedSplit>> AcceptedSplitsAsync(AppDbContext context)
    {
        var actions = await context.CorporateActions.AsNoTracking().ToListAsync();

        var identifiers = await context.Securities
            .AsNoTracking()
            .SelectMany(security => security.Identifiers.Select(identifier => new
            {
                security.Id,
                identifier.Kind,
                identifier.Value,
            }))
            .Where(row => row.Kind == SecurityIdentifierKind.VendorSymbol)
            .ToListAsync();

        var symbolBySecurity = identifiers
            .GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Value).Order(StringComparer.Ordinal).First());

        return
        [
            .. actions
                .Where(action => CorporateAction.IsSplit(action.Type))
                .Where(action => symbolBySecurity.ContainsKey(action.SecurityId))
                .Select(action => new Gate6AcceptedSplit(
                    symbolBySecurity[action.SecurityId],
                    action.EffectiveDate,
                    action.SplitNewShares!.Value,
                    action.SplitOldShares!.Value))
                .OrderBy(split => split.Symbol, StringComparer.Ordinal)
                .ThenBy(split => split.Effective)
        ];
    }

    /// <summary>The §22 side-by-side artifact. Deterministic: no clock, no path, no machine.</summary>
    private static string Render(
        string database,
        DurableSplitArchive.VerifiedArchive archive,
        List<(string Symbol, DateOnly Effective, SplitRatioHalves Ratio)> candidates,
        List<Gate6AcceptedSplit> accepted,
        List<Gate6ModeComposition> compositions,
        Dictionary<Gate6SplitMode, GateSixFaultTwoResult> results,
        GateSixFaultTwoResult legacyResult)
    {
        var text = new StringBuilder();

        text.AppendLine("# DOM-3C Gate 6 shadow comparison");
        text.AppendLine();
        text.AppendLine("Shadow only. Gate 6 production behaviour is unchanged; the production mode is "
            + Gate6ShadowModes.ProductionMode + ".");
        text.AppendLine();
        text.AppendLine(Invariant($"- shadow database: `{database}`"));
        text.AppendLine(Invariant($"- archive manifest digest: `{archive.SourceArchiveManifestDigest}`"));
        text.AppendLine(Invariant($"- archived documents verified: {archive.Documents.Count}"));
        text.AppendLine(Invariant($"- identity-backed candidates: {candidates.Count}"));
        text.AppendLine(Invariant($"- accepted CorporateActions read back: {accepted.Count}"));
        text.AppendLine();

        text.AppendLine("## Side by side");
        text.AppendLine();
        text.AppendLine("| mode | InputsDigest | ResultDigest | Members | Series | FaultMembers | FaultEvents | Fault2 | NoSeries | SilentRefusals |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");

        foreach (var composition in compositions)
        {
            var result = results[composition.Mode];

            text.AppendLine(
                Invariant($"| {Name(composition.Mode)} | `{result.InputsDigest}` | `{result.ResultDigest}` | {result.MemberCount} ")
                + Invariant($"| {result.WithSeries} | {result.FaultMembers} | {result.FaultEvents} | {result.FaultTwoEvents} ")
                + Invariant($"| {result.NoSeriesEvents} | {result.SilentRefusals} |"));
        }

        text.AppendLine();
        text.AppendLine("## Composition accounting");
        text.AppendLine();

        foreach (var composition in compositions)
        {
            text.AppendLine(
                Invariant($"- **{Name(composition.Mode)}**: replaced {composition.ReplacedEvents.Count}, ")
                + Invariant($"dropped {composition.DroppedEvents.Count}, added {composition.AddedEvents.Count}, ")
                + Invariant($"members affected {composition.AffectedMembers.Count}"));
        }

        text.AppendLine();
        text.AppendLine("## Changed members and events, against CurrentLegacy");
        text.AppendLine();

        foreach (var composition in compositions.Where(c => c.Mode != Gate6SplitMode.CurrentLegacy))
        {
            var result = results[composition.Mode];

            text.AppendLine(Invariant($"### {Name(composition.Mode)}"));
            text.AppendLine();
            text.AppendLine(Invariant($"- replaced events: {Join(composition.ReplacedEvents)}"));
            text.AppendLine(Invariant($"- dropped events: {Join(composition.DroppedEvents)}"));
            text.AppendLine(Invariant($"- added events: {Join(composition.AddedEvents)}"));
            text.AppendLine(Invariant($"- verdict changes: {Join(ChangedMembers(legacyResult, result))}"));
            text.AppendLine();
        }

        text.AppendLine("## Fault[2] events, every mode");
        text.AppendLine();
        text.AppendLine("| mode | cik | symbol | previous | current | prev close | curr close | move |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");

        var interesting = accepted.Select(a => a.Symbol).ToHashSet(StringComparer.Ordinal);

        foreach (var composition in compositions)
        {
            foreach (var outcome in results[composition.Mode].Members
                .Where(m => m.FaultTwo is not null && interesting.Contains(m.FaultTwo!.Symbol))
                .OrderBy(m => m.Member.Cik, StringComparer.Ordinal))
            {
                var e = outcome.FaultTwo!;

                text.AppendLine(
                    Invariant($"| {Name(composition.Mode)} | {e.Cik} | {e.Symbol} | {e.PreviousSessionDate:yyyy-MM-dd} ")
                    + Invariant($"| {e.CurrentSessionDate:yyyy-MM-dd} | {e.PreviousClose} | {e.CurrentClose} | {e.Move} |"));
            }
        }

        return text.ToString();
    }

    private static IReadOnlyList<string> ChangedMembers(GateSixFaultTwoResult before, GateSixFaultTwoResult after)
    {
        var byMember = after.Members.ToDictionary(m => m.Member.Cik, StringComparer.Ordinal);

        return
        [
            .. before.Members
                .Where(m => byMember.TryGetValue(m.Member.Cik, out var other)
                    && (other.Verdict.IsFault != m.Verdict.IsFault
                        || other.Refusal != m.Refusal
                        || (other.FaultTwo is null) != (m.FaultTwo is null)))
                .Select(m => Invariant($"{m.Member.Cik}/{m.Member.Symbol ?? "-"}"))
                .Order(StringComparer.Ordinal)
        ];
    }

    private static string Join(IReadOnlyList<string> values) => values.Count == 0 ? "none" : string.Join(", ", values);

    private static string Name(Gate6SplitMode mode) => mode switch
    {
        Gate6SplitMode.CurrentLegacy => "CurrentLegacy",
        Gate6SplitMode.NewOnly => "NewOnly",
        Gate6SplitMode.HybridShadow => "HybridShadow",
        _ => mode.ToString(),
    };

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

    private static AppDbContext CreateContext(string connectionString, IWriteAuthorization authorization) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, authorization);

    /// <summary>The archived document's content hash for a symbol, exactly as DOM-3B computed it.</summary>
    /// <remarks>
    /// Synthetic, and kept synthetic on purpose. Binding this to the archived document's real
    /// SHA-256 would be better evidence and is the obvious next step, but the value is one of the
    /// <c>@2</c> hash's inputs, so changing it would move all nineteen <c>@2</c> hashes - which
    /// DOM-3C §11 requires to be unchanged. It is recorded as a LOW in the report instead.
    /// </remarks>
    private static ContentHash ArchiveHash(string symbol) =>
        ContentHash.Compute(Encoding.UTF8.GetBytes($"eodhd-splits-document:{symbol}"));

    private static ActionGateway Gateway(AppDbContext context, ScopedWriteAuthorization authorization) =>
        new(
            new PolicyEngine(),
            new PermissiveContext(),
            new EfAuditSink(context),
            new EfIdempotencyStore(context),
            new EfActionExecutionStore(context),
            authorization,
            new FixedClock(Now));

    private sealed record ShadowLandingParameters(string Symbol, DateOnly Effective) : IActionParameters
    {
        public string Describe() => Invariant($"land split for {Symbol} effective {Effective:yyyy-MM-dd}");
    }

    private sealed class ContextUnitOfWork(AppDbContext context) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            context.SaveChangesAsync(cancellationToken);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private sealed class FixedCorrelation : ICorrelationContext
    {
        public CorrelationId Current { get; } = CorrelationId.New();
    }


    private sealed class PermissiveContext : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PolicyContext.Create(
                "Dom3cShadow",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }
}
