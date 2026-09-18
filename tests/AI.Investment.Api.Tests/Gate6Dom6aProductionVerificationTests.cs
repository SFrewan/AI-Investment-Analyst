using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-6A: the three Gate 6 modes re-measured against deployed production, reading only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The same comparator, with the write phase removed rather than replaced.</strong> DOM-4E's
/// driver materialises identity and lands actions before it compares, because its target is an empty
/// clone. Production already holds both, so this skips straight to the part that reads:
/// <c>SplitAdjustmentPlan</c> at a stated instant, <c>Gate6ShadowModes.ComposeByIdentity</c>, and
/// <c>GateSixFaultTwoEvaluation</c> - the identical components, in the identical order. Nothing here
/// composes a split set of its own or judges a member differently; if it did, its agreement with
/// DOM-5B would prove nothing.
/// </para>
/// <para>
/// <strong>Read-only, and structurally so.</strong> No materializer, no gateway, no store append, and
/// no <c>SaveChanges</c>. The connection carries <c>default_transaction_read_only=on</c>, so the
/// session could not write even if a future edit tried to.
/// </para>
/// <para>
/// <strong>What it is for.</strong> DOM-5B measured these three modes on a clone. This closes the loop
/// by measuring them on the rows production actually received, from a cold process, after the
/// deployment transaction ended - which is the one thing a rehearsal cannot establish.
/// </para>
/// </remarks>
public sealed class Gate6Dom6aProductionVerificationTests
{
    /// <summary>Set to <c>1</c> to run the read-only production verification.</summary>
    internal const string GateVariable = "AIINV_GATE6_VERIFY_DOM6A";

    /// <summary>The production connection string, which must request a read-only session.</summary>
    internal const string ConnectionStringVariable = "AIINV_GATE6_VERIFY_DOM6A_DB";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime EvaluationInstant = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string ProductionInputsDigest = "e014674e343a65fd0cb5f559dcef96b21b7b82b161485074e73a76827319d62f";

    private const string ProductionResultDigest = "71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711";

    private static readonly int[] ProductionCounts = [400, 350, 108, 109, 102, 5, 0];

    private readonly ITestOutputHelper _output;

    public Gate6Dom6aProductionVerificationTests(ITestOutputHelper output) => _output = output;

    /// <summary>The three modes, over production's own rows, with nothing written.</summary>
    [SkippableFact]
    public async Task The_three_modes_reproduce_their_measured_semantics_against_production()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The DOM-6A production verification is off. Set {GateVariable}=1 and "
            + $"{ConnectionStringVariable} to a read-only production connection to run it.");

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;

        Assert.False(string.IsNullOrWhiteSpace(connectionString), ConnectionStringVariable);

        // The session must be read-only. Asserted on the connection string before anything opens, and
        // again from the server's own view of the session below.
        Assert.Contains("default_transaction_read_only=on", connectionString, StringComparison.OrdinalIgnoreCase);

        await using var store = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
            new ScopedWriteAuthorization());

        var readOnly = await store.Database
            .SqlQueryRaw<string>("select current_setting('transaction_read_only') as \"Value\"")
            .SingleAsync();

        Assert.Equal("on", readOnly);

        var database = await store.Database
            .SqlQueryRaw<string>("select current_database() as \"Value\"")
            .SingleAsync();

        _output.WriteLine($"DOM-6A verification target: {database} (read-only session confirmed)");

        // ---- production's own rows -------------------------------------------------------------
        var actions = await store.Set<CorporateAction>().AsNoTracking().ToListAsync();

        Assert.Equal(68, actions.Count);

        // Resolve each corpus candidate the way the landing did: as at its own publication instant,
        // against the identity production already holds. Reads only.
        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: true);
        var bySymbol = identities.ToDictionary(entry => entry.VendorSymbol, StringComparer.Ordinal);
        var resolver = new SecurityResolver(new SecurityRepository(store));

        var landings = new List<(string Symbol, DateOnly Effective, SecurityId SecurityId)>();

        foreach (var (symbol, eventDate) in Dom4dLandingSet.Corpus())
        {
            if (!bySymbol.TryGetValue(symbol, out var identity))
            {
                continue;
            }

            var (kind, value, source) = identity.ResolutionPath;
            var resolution = await resolver.ResolveAsync(kind, value, source, Dom4dLandingSet.PublishedAt(eventDate));

            if (resolution.IsResolved && resolution.SecurityId is { } securityId)
            {
                landings.Add((symbol, eventDate, securityId));
            }
        }

        Assert.Equal(68, landings.Count);

        var symbolBySecurity = landings
            .GroupBy(entry => entry.SecurityId)
            .ToDictionary(
                group => group.Key,
                group => Assert.Single(group.Select(entry => entry.Symbol).Distinct(StringComparer.Ordinal)));

        Assert.Equal(55, symbolBySecurity.Count);

        var securityIdBySymbol = symbolBySecurity
            .ToDictionary(pair => pair.Value, pair => pair.Key.Value.ToString(), StringComparer.Ordinal);

        // ---- the split evidence, off the determination plans rather than the rows ----------------
        var securities = landings.Select(entry => entry.SecurityId).Distinct().OrderBy(id => id.Value).ToList();

        var plans = securities.Select(id => SplitAdjustmentPlan.Build(id, EvaluationInstant, actions)).ToList();

        Assert.All(plans, plan => Assert.False(plan.IsRefused, plan.Detail));
        Assert.Equal(68, plans.Sum(plan => plan.Factors.Count));

        var byId = actions.ToDictionary(action => action.Id.Value);

        var accepted = plans
            .SelectMany(plan => plan.Factors.Select(factor => new Gate6AcceptedSplit(
                symbolBySecurity[plan.SecurityId],
                factor.EffectiveDate,
                factor.NewShares,
                factor.OldShares,
                plan.SecurityId.Value.ToString(),
                byId.TryGetValue(factor.SourceActionId.Value, out var action) ? action.SourceRecordId : null)))
            .ToList();

        Assert.Equal(68, accepted.Count);

        // ---- the legacy inputs, straight off the observation store -------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var rows = (await store.Observations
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

        var runs = (await store.IngestionRuns.AsNoTracking().ToListAsync())
            .Select(r => new GateSixIngestionRunRow(r.Request.Subject.Identifier, r.Request.Category, r.Outcome))
            .ToList();

        var legacy = GateSixStoreInputMapper.Map(members, rows, runs);
        var legacyResult = GateSixFaultTwoEvaluation.Evaluate(legacy.Inputs);

        // Production's canonical result, from production, after the deployment.
        Assert.Equal(ProductionInputsDigest, legacyResult.InputsDigest);
        Assert.Equal(ProductionResultDigest, legacyResult.ResultDigest);

        Assert.Equal(
            ProductionCounts,
            new[]
            {
                legacyResult.MemberCount, legacyResult.WithSeries, legacyResult.FaultMembers,
                legacyResult.FaultEvents, legacyResult.FaultTwoEvents, legacyResult.NoSeriesEvents,
                legacyResult.SilentRefusals,
            });

        // ---- the three modes ---------------------------------------------------------------------
        var compositions = new[] { Gate6SplitMode.CurrentLegacy, Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow }
            .Select(mode => Gate6ShadowModes.ComposeByIdentity(mode, legacy.Inputs, accepted, securityIdBySymbol))
            .ToList();

        var results = compositions.ToDictionary(
            composition => composition.Mode,
            composition => GateSixFaultTwoEvaluation.Evaluate(composition.Inputs));

        foreach (var composition in compositions)
        {
            Assert.Equal(legacy.Inputs.Count, composition.Inputs.Count);

            var result = results[composition.Mode];

            _output.WriteLine(
                $"{composition.Mode}: inputs {result.InputsDigest[..8]} result {result.ResultDigest[..8]} "
                + $"{result.MemberCount}/{result.WithSeries}/{result.FaultMembers}/{result.FaultEvents}/"
                + $"{result.FaultTwoEvents}/{result.NoSeriesEvents}/{result.SilentRefusals} "
                + $"(replaced {composition.ReplacedEvents.Count}, dropped {composition.DroppedEvents.Count})");
        }

        // CurrentLegacy is production, and reproduces it exactly.
        Assert.Equal(legacyResult.ResultDigest, results[Gate6SplitMode.CurrentLegacy].ResultDigest);

        // HybridShadow remains equivalent, as previously measured.
        Assert.Equal(legacyResult.InputsDigest, results[Gate6SplitMode.HybridShadow].InputsDigest);
        Assert.Equal(legacyResult.ResultDigest, results[Gate6SplitMode.HybridShadow].ResultDigest);

        // NewOnly: the same verdicts over different evidence. Both halves are asserted, because the
        // interesting fact is that they disagree - equal counts, unequal digest.
        var newOnly = results[Gate6SplitMode.NewOnly];

        Assert.Equal(legacyResult.FaultMembers, newOnly.FaultMembers);
        Assert.Equal(legacyResult.FaultEvents, newOnly.FaultEvents);
        Assert.Equal(legacyResult.FaultTwoEvents, newOnly.FaultTwoEvents);

        Assert.NotEqual(legacyResult.InputsDigest, newOnly.InputsDigest);
        Assert.NotEqual(legacyResult.ResultDigest, newOnly.ResultDigest);

        // And the 23 that remain unresolved are still absent from what NewOnly could see.
        var dropped = compositions.Single(c => c.Mode == Gate6SplitMode.NewOnly).DroppedEvents;

        Assert.Equal(23, dropped.Count);
        Assert.Empty(compositions.Single(c => c.Mode == Gate6SplitMode.NewOnly).ReplacedEvents);

        _output.WriteLine($"NewOnly dropped {dropped.Count} events across "
            + $"{dropped.Select(e => e.Split('@')[0]).Distinct(StringComparer.Ordinal).Count()} members");

        // Nothing was written: the row counts are what they were when the run started.
        Assert.Equal(68, await store.Set<CorporateAction>().CountAsync());
        Assert.Equal(55, await store.Securities.CountAsync());
        Assert.Equal(0, await store.Set<AI.Investment.Domain.Evidence.Determination>().CountAsync());
    }
}
