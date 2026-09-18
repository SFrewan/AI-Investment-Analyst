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
using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Securities;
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
/// DOM-4E: Gate 6 evaluated three ways against the 65 landed CorporateActions.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A measurement, not a cutover.</strong> Gate 6's production path is unchanged by
/// everything here. The real evaluator runs three times over three split sets built from the same
/// prices, the same members, the same sessions and the same window, and the three results are
/// reported. Only <see cref="Gate6ShadowModes.ProductionMode"/> describes production, and it is
/// always <see cref="Gate6SplitMode.CurrentLegacy"/>.
/// </para>
/// <para>
/// <strong>What DOM-4E adds to DOM-3C.</strong> Three things, and nothing else. The split evidence
/// is the 65 landed actions rather than 19; it reaches Gate 6 through
/// <see cref="SplitAdjustmentPlan"/> at a stated instant rather than straight off the rows, so the
/// new path is point-in-time by construction; and precedence is keyed on the Security rather than on
/// the ticker, because DOM-4C proved that a vendor symbol can be a survivor key carried backwards
/// across a rename. The comparator, the safeguards and the refusal to promote the hybrid are DOM-3C's
/// and are reused as they stand.
/// </para>
/// <para>
/// <strong>Input equivalence is proved before any comparison is believed.</strong> The legacy
/// evaluation over the disposable copy must reproduce production's pinned digests and counts. If it
/// does not, the copy is not the same data and no difference between the modes could be attributed
/// to the split evidence, so the run fails rather than reporting a comparison.
/// </para>
/// <para>
/// <strong>Off unless asked for.</strong> Skipped unless <c>AIINV_GATE6_SHADOW_DOM4E=1</c>, because
/// it needs a fresh 520 MB disposable copy of the evidence database that the suite cannot create for
/// itself.
/// </para>
/// </remarks>
public sealed class Gate6Dom4eShadowTests
{
    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The knowledge instant the new path is evaluated at.
    /// </summary>
    /// <remarks>
    /// The day after the evaluation window closes, which is the instant a review of that window is
    /// asked about. Every landed action was published on its own effective session, all of which fall
    /// inside the window, so all 65 are knowable here - asserted rather than assumed.
    /// </remarks>
    private static readonly DateTime EvaluationInstant = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Production's Gate 6, pinned by DOM-4E §1. The disposable copy must reproduce both.</summary>
    private const string ProductionInputsDigest = "e014674e343a65fd0cb5f559dcef96b21b7b82b161485074e73a76827319d62f";

    private const string ProductionResultDigest = "71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711";

    /// <summary>Production's counts: members, series, fault members, fault events, Fault[2], no-series, silent.</summary>
    private static readonly int[] ProductionCounts = [400, 350, 108, 109, 102, 5, 0];

    /// <summary>The two same-date Fault[2] cases DOM-4E §13 names explicitly.</summary>
    private static readonly string[] NamedFaultCases = ["MDP.US", "CLRD.US"];

    private readonly ITestOutputHelper _output;

    public Gate6Dom4eShadowTests(ITestOutputHelper output) => _output = output;

    /// <summary>What the comparison phase must not have moved, measured on both sides of it.</summary>
    private sealed record ShadowRegression(
        int CorporateActionsBefore,
        int CorporateActionsAfter,
        int CompaniesBefore,
        int CompaniesAfter,
        int SecuritiesBefore,
        int SecuritiesAfter,
        int IdentifiersBefore,
        int IdentifiersAfter,
        int ListingsBefore,
        int ListingsAfter,
        int PersistedDeterminationsBefore,
        int PersistedDeterminationsAfter,
        int LogicalDeterminationsBefore,
        int LogicalDeterminationsAfter,
        int ResolvedBefore,
        int ResolvedAfter,
        int UnresolvedBefore,
        int UnresolvedAfter);

    /// <summary>One landed action, resolved in the disposable copy.</summary>
    private sealed record Landed(
        string VendorSymbol,
        DateOnly Effective,
        SplitRatioHalves Ratio,
        string ArchiveSha256,
        SecurityId SecurityId,
        string IdentityStage,
        string IdentityResolutionPath);

    [SkippableFact]
    public async Task The_three_modes_are_compared_against_the_sixty_five_landed_actions()
    {
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable, Gate6ShadowTarget.Dom4eGateVariable),
            $"The DOM-4E Gate 6 shadow comparison is off. Set {Gate6ShadowTarget.Dom4eGateVariable}=1 and "
            + $"{Gate6ShadowTarget.Dom4eConnectionStringVariable} to a fresh disposable copy to run it.");

        var connectionString = Environment.GetEnvironmentVariable(Gate6ShadowTarget.Dom4eConnectionStringVariable);

        var database = Gate6ShadowTarget.RequireDisposableTarget(
            name => name == Gate6ShadowTarget.Dom4eConnectionStringVariable
                ? connectionString
                : Environment.GetEnvironmentVariable(name),
            Gate6ShadowTarget.Dom4eConnectionStringVariable);

        _output.WriteLine($"Shadow target: {database}");

        // ---- §5 the landing scope, bound to DOM-4D's three digests before anything else ------------------------

        var declared = Dom4dLandingSet.DeclaredLandings();
        var excluded = Dom4dLandingSet.DeclaredExclusions();
        var corpus = Dom4dLandingSet.Corpus();

        Assert.Equal(65, declared.Count);
        Assert.Equal(30, excluded.Count);
        Assert.Equal(95, corpus.Count);
        Assert.Equal(53, declared.Count(entry => entry.Ratio.Numerator < entry.Ratio.Denominator));
        Assert.Equal(12, declared.Count(entry => entry.Ratio.Numerator > entry.Ratio.Denominator));

        var declaredKeys = declared.Select(entry => Dom4dLandingSet.Key(entry.VendorSymbol, entry.Effective))
            .ToHashSet(StringComparer.Ordinal);

        var excludedKeys = excluded.Select(entry => Dom4dLandingSet.Key(entry.Symbol, entry.EventDate))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(declaredKeys.Intersect(excludedKeys, StringComparer.Ordinal));

        Assert.Equal(
            corpus.Select(entry => Dom4dLandingSet.Key(entry.Symbol, entry.EventDate)).OrderBy(k => k, StringComparer.Ordinal),
            declaredKeys.Union(excludedKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal));

        // ---- §3 the disposable target starts fresh --------------------------------------------------------------

        // A second run against the same copy is refused rather than tolerated: the reconstruction is
        // what the comparison measures, so it has to happen here and not have happened before. The
        // operator recreates the copy - CREATE DATABASE ... TEMPLATE ai_investment, then the existing
        // DOM-1 migration - which costs a minute and removes a whole class of stale-state question.
        await using (var fresh = CreateContext(connectionString!, new ScopedWriteAuthorization()))
        {
            Assert.True(
                await fresh.Observations.AnyAsync(),
                "the shadow target holds no observations, so it is not a copy of the evidence base");

            Assert.Equal(0, await fresh.Set<CorporateAction>().CountAsync());
            Assert.Equal(0, await fresh.Securities.CountAsync());
        }

        // ---- §3 reconstruct the cumulative identity of DOM-3A, DOM-4A, DOM-4B and DOM-4C ------------------------

        var identities = Dom4dLandingSet.CumulativeIdentity();

        await MaterializeIdentityAsync(connectionString!, identities);

        // ---- §5 re-derive the gate through the production resolver, never from the declaration ------------------

        var (landings, unresolved) = await ResolveAsync(connectionString!, identities);

        Assert.Equal(65, landings.Count);
        Assert.Equal(30, unresolved.Count);
        Assert.Equal(0, landings.Count - landings.Select(l => Dom4dLandingSet.Key(l.VendorSymbol, l.Effective)).Distinct(StringComparer.Ordinal).Count());

        // The re-derived set IS the declared set, candidate for candidate, stage for stage, path for path.
        Assert.Equal(
            declared.Select(entry => $"{entry.VendorSymbol}|{entry.Effective:yyyy-MM-dd}|{entry.IdentityStage}|{entry.IdentityResolutionPath}"),
            landings.OrderBy(l => l.VendorSymbol, StringComparer.Ordinal).ThenBy(l => l.Effective)
                .Select(l => $"{l.VendorSymbol}|{l.Effective:yyyy-MM-dd}|{l.IdentityStage}|{l.IdentityResolutionPath}"));

        var byStage = landings.GroupBy(l => l.IdentityStage).ToDictionary(g => g.Key, g => g.Count());

        Assert.Equal(19, byStage["DOM-3A"]);
        Assert.Equal(14, byStage["DOM-4A"]);
        Assert.Equal(26, byStage["DOM-4B"]);
        Assert.Equal(6, byStage["DOM-4C"]);

        // ---- §3 land the 65 through the DOM-2 seam --------------------------------------------------------------

        var landed = 0;

        foreach (var landing in landings)
        {
            if (await LandAsync(connectionString!, landing))
            {
                landed++;
            }
        }

        Assert.Equal(65, landed);

        // ---- §22 the count the comparison must not move ---------------------------------------------------------

        List<CorporateAction> actions;
        Dictionary<SecurityId, string> symbolBySecurity;
        int companiesBefore;
        int securitiesBefore;
        int identifiersBefore;
        int listingsBefore;
        int persistedDeterminationsBefore;

        await using (var reader = CreateContext(connectionString!, new ScopedWriteAuthorization()))
        {
            actions = await reader.Set<CorporateAction>().AsNoTracking().ToListAsync();
            companiesBefore = await reader.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securitiesBefore = await reader.Securities.CountAsync();
            identifiersBefore = await reader.Securities.SelectMany(s => s.Identifiers).CountAsync();
            listingsBefore = await reader.Set<Listing>().CountAsync();
            persistedDeterminationsBefore = await reader.Set<AI.Investment.Domain.Evidence.Determination>().CountAsync();
        }

        Assert.Equal(65, actions.Count);

        // §10: the join from a Gate 6 member's symbol to a Security is the identity DOM-4D established
        // for that symbol's own events - not a ticker comparison, and injective in both directions.
        symbolBySecurity = landings
            .GroupBy(l => l.SecurityId)
            .ToDictionary(g => g.Key, g => Assert.Single(g.Select(l => l.VendorSymbol).Distinct(StringComparer.Ordinal)));

        Assert.Equal(53, symbolBySecurity.Count);

        var securityIdBySymbol = symbolBySecurity
            .ToDictionary(pair => pair.Value, pair => pair.Key.Value.ToString(), StringComparer.Ordinal);

        Assert.Equal(53, securityIdBySymbol.Count);

        // ---- §20 the 53 determinations, recomputed and required to reproduce ------------------------------------

        var securities = landings.Select(l => l.SecurityId).Distinct().OrderBy(id => id.Value).ToList();

        Assert.Equal(53, securities.Count);

        var plans = securities.Select(id => SplitAdjustmentPlan.Build(id, EvaluationInstant, actions)).ToList();
        var again = securities.Select(id => SplitAdjustmentPlan.Build(id, EvaluationInstant, actions)).ToList();

        for (var index = 0; index < plans.Count; index++)
        {
            Assert.False(plans[index].IsRefused, plans[index].Detail);

            Assert.Equal(
                SplitAdjustmentDetermination.OutputHash(plans[index]).Value,
                SplitAdjustmentDetermination.OutputHash(again[index]).Value);

            Assert.Equal(plans[index].InputHashes(actions), again[index].InputHashes(actions));

            var determination = SplitAdjustmentDetermination.From(plans[index], actions, Now);

            Assert.Equal(ClaimKind.Calculation, determination.Kind);
            Assert.Equal(SplitAdjustmentPlan.RuleId, determination.RuleId);
            Assert.Equal(SplitAdjustmentPlan.RuleVersion, determination.RuleVersion);
            Assert.Equal(EvaluationInstant, determination.AsOfUtc);
        }

        // Every landed action contributes exactly one factor: nothing is flattened away.
        Assert.Equal(65, plans.Sum(plan => plan.Factors.Count));

        // §6: before anything was published, the new path sees nothing at all.
        var beforeAnything = Dom4dLandingSet.PublishedAt(landings.Min(l => l.Effective)).AddSeconds(-1);

        Assert.All(
            securities.Select(id => SplitAdjustmentPlan.Build(id, beforeAnything, actions)),
            plan => Assert.Empty(plan.Factors));

        // ---- §8 the new path's split evidence: determination factors, never raw rows ---------------------------

        var accepted = AcceptedFrom(plans, actions, symbolBySecurity);

        Assert.Equal(65, accepted.Count);

        // ---- §4 input equivalence: the disposable copy IS production, for every input Gate 6 judges -------------

        await using var store = CreateContext(connectionString!, new ScopedWriteAuthorization());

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

        Assert.Equal(ProductionInputsDigest, legacyResult.InputsDigest);
        Assert.Equal(ProductionResultDigest, legacyResult.ResultDigest);

        Assert.Equal(
            ProductionCounts,
            new[]
            {
                legacyResult.MemberCount,
                legacyResult.WithSeries,
                legacyResult.FaultMembers,
                legacyResult.FaultEvents,
                legacyResult.FaultTwoEvents,
                legacyResult.NoSeriesEvents,
                legacyResult.SilentRefusals,
            });

        var shadowInputDigest = ShadowInputDigest(legacyResult, accepted);

        // ---- §7-§9 the three modes, over identical prices, members, sessions and window ------------------------

        var compositions = new[] { Gate6SplitMode.CurrentLegacy, Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow }
            .Select(mode => Gate6ShadowModes.ComposeByIdentity(mode, legacy.Inputs, accepted, securityIdBySymbol))
            .ToList();

        var results = compositions.ToDictionary(
            composition => composition.Mode,
            composition => GateSixFaultTwoEvaluation.Evaluate(composition.Inputs));

        // Only the ratio was ever allowed to differ: every mode judges the same members.
        foreach (var composition in compositions)
        {
            Assert.Equal(legacy.Inputs.Count, composition.Inputs.Count);
        }

        Assert.Equal(legacyResult.InputsDigest, results[Gate6SplitMode.CurrentLegacy].InputsDigest);

        // ---- §19 nothing here is Gate 6 behaviour ---------------------------------------------------------------

        Gate6ShadowModes.EnsureNotProductionBehaviour(Gate6ShadowModes.ProductionMode);

        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            Assert.Throws<InvalidOperationException>(() => Gate6ShadowModes.EnsureNotProductionBehaviour(mode));
        }

        // ---- §21-§23 the comparison created nothing --------------------------------------------------------------

        int actionsAfter;
        int companiesAfter;
        int securitiesAfter;
        int identifiersAfter;
        int listingsAfter;
        int persistedDeterminationsAfter;

        await using (var after = CreateContext(connectionString!, new ScopedWriteAuthorization()))
        {
            actionsAfter = await after.Set<CorporateAction>().CountAsync();
            companiesAfter = await after.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securitiesAfter = await after.Securities.CountAsync();
            identifiersAfter = await after.Securities.SelectMany(s => s.Identifiers).CountAsync();
            listingsAfter = await after.Set<Listing>().CountAsync();
            persistedDeterminationsAfter = await after.Set<AI.Investment.Domain.Evidence.Determination>().CountAsync();
        }

        Assert.Equal(65, actionsAfter);
        Assert.Equal(companiesBefore, companiesAfter);
        Assert.Equal(securitiesBefore, securitiesAfter);
        Assert.Equal(identifiersBefore, identifiersAfter);
        Assert.Equal(listingsBefore, listingsAfter);
        Assert.Equal(persistedDeterminationsBefore, persistedDeterminationsAfter);

        var (landingsAfter, unresolvedAfter) = await ResolveAsync(connectionString!, identities);

        Assert.Equal(65, landingsAfter.Count);
        Assert.Equal(30, unresolvedAfter.Count);

        // The logical determination count is recomputed, not re-created: same securities, same instant.
        var plansAfter = securities.Select(id => SplitAdjustmentPlan.Build(id, EvaluationInstant, actions)).ToList();

        Assert.Equal(plans.Count, plansAfter.Count);

        Assert.Equal(
            plans.Select(plan => SplitAdjustmentDetermination.OutputHash(plan).Value),
            plansAfter.Select(plan => SplitAdjustmentDetermination.OutputHash(plan).Value));

        var regression = new ShadowRegression(
            65,
            actionsAfter,
            companiesBefore,
            companiesAfter,
            securitiesBefore,
            securitiesAfter,
            identifiersBefore,
            identifiersAfter,
            listingsBefore,
            listingsAfter,
            persistedDeterminationsBefore,
            persistedDeterminationsAfter,
            plans.Count,
            plansAfter.Count,
            landings.Count,
            landingsAfter.Count,
            unresolved.Count,
            unresolvedAfter.Count);

        // ---- §11-§18 and §24 the deterministic comparison artifact ----------------------------------------------

        var report = Render(
            database,
            shadowInputDigest,
            declared,
            landings,
            accepted,
            plans,
            legacy.Inputs,
            compositions,
            results,
            legacyResult,
            regression);

        var path = Universe.RepositoryPath("artifacts", "verify", "dom-4e-gate6-shadow-comparison.md");

        await File.WriteAllTextAsync(path, report);

        _output.WriteLine(report);
        _output.WriteLine($"Artifact: {path}");
    }

    // ---- reconstruction ------------------------------------------------------------------------------------------

    private static async Task MaterializeIdentityAsync(string connectionString, IEnumerable<Dom4dIdentity> identities)
    {
        foreach (var identity in identities)
        {
            var authorization = new ScopedWriteAuthorization();

            await using var context = CreateContext(connectionString, authorization);

            var materializer = new SecurityMasterMaterializer(
                new CompanyRepository(context),
                new SecurityRepository(context),
                new ContextUnitOfWork(context),
                Gateway(context, authorization),
                new FixedCorrelation(),
                new FixedClock(Now));

            var plan = new SymbolMaterialization(
                identity.VendorSymbol,
                identity.Cik,
                identity.HasVendorSeries
                    ? IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                    : IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
                identity.Stage + ": evidence-backed instrument identity",
                identity.SeriesFirst,
                identity.SeriesLast,
                0);

            await materializer.MaterializeAsync(plan, identity.IssuerName, identity.IssuerClaims);
        }
    }

    /// <summary>The landing set: every corpus candidate whose Security resolves as at its own event date.</summary>
    private static async Task<(List<Landed> Landings, List<(string Symbol, DateOnly Date)> Unresolved)> ResolveAsync(
        string connectionString,
        IReadOnlyList<Dom4dIdentity> identities)
    {
        var bySymbol = identities.ToDictionary(entry => entry.VendorSymbol, StringComparer.Ordinal);
        var halves = Dom4dLandingSet.ArchiveHalves();

        var landings = new List<Landed>();
        var unresolved = new List<(string, DateOnly)>();

        await using var context = CreateContext(connectionString, new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var (symbol, eventDate) in Dom4dLandingSet.Corpus())
        {
            if (!bySymbol.TryGetValue(symbol, out var identity))
            {
                unresolved.Add((symbol, eventDate));

                continue;
            }

            var (kind, value, source) = identity.ResolutionPath;
            var resolution = await resolver.ResolveAsync(kind, value, source, Dom4dLandingSet.PublishedAt(eventDate));

            if (!resolution.IsResolved || resolution.SecurityId is not { } securityId)
            {
                unresolved.Add((symbol, eventDate));

                continue;
            }

            var key = Dom4dLandingSet.Key(symbol, eventDate);

            Assert.True(halves.ContainsKey(key), $"no verified archive entry for {key}");

            var (ratio, sha) = halves[key];

            landings.Add(new Landed(
                symbol,
                eventDate,
                ratio,
                sha,
                securityId,
                identity.Stage,
                identity.HasVendorSeries
                    ? identity.Stage == "DOM-4C"
                        ? "eodhd-eod VendorSymbol (series extent), Security established by issuer continuity"
                        : "eodhd-eod VendorSymbol (series extent)"
                    : "sec-edgar Ticker (issuer-stated interval)"));
        }

        return (landings, unresolved);
    }

    /// <summary>Lands one candidate through the DOM-2 seam. False when it was already held.</summary>
    private static async Task<bool> LandAsync(string connectionString, Landed landing)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = CreateContext(connectionString, authorization);

        var store = new EfCorporateActionStore(context);

        var candidate = new CorporateActionCandidateV2(
            landing.SecurityId,
            landing.Ratio.Numerator < landing.Ratio.Denominator ? WireKind.ReverseSplit : WireKind.Split,
            landing.Ratio,
            null,
            landing.Effective,
            null,
            null,
            Dom4dLandingSet.EodhdSplits,
            $"{landing.VendorSymbol}:{landing.Effective:yyyy-MM-dd}",
            ContentHash.Create(landing.ArchiveSha256));

        Assert.True(CorporateActionV2Rule.Validate(candidate).IsAccepted);

        var translated = CorporateActionTranslation.TranslateV2(
            candidate, Dom4dLandingSet.PublishedAt(landing.Effective), Now);

        Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

        var action = translated.Action!;

        if (await store.FindByFingerprintAsync(action.DeduplicationFingerprint) is not null)
        {
            return false;
        }

        var proposal = ActionProposal.Create(
            CorrelationId.New(),
            Capability.ReferenceDataManagement,
            ActionType.Create(CorporateActionLandingService.LandingActionType),
            ActionTarget.Create("Security", action.SecurityId.ToString()),
            new ShadowLandingParameters(landing.VendorSymbol, landing.Effective),
            ActionEconomics.NoFinancialEffect(),
            ProposedBy.Service("DOM4E-shadow"),
            "corporate-action:" + action.DeduplicationFingerprint,
            Now);

        var outcome = await Gateway(context, authorization).DispatchAsync(proposal, async ct =>
        {
            await store.AppendAsync(action, ct);

            return action;
        });

        Assert.True(outcome.WasExecuted, $"{landing.VendorSymbol}: {outcome.Reason}");

        return true;
    }

    /// <summary>
    /// The new path's split evidence, taken from the determination plans rather than from the rows.
    /// </summary>
    /// <remarks>
    /// §8 is explicit that the new path runs <c>CorporateAction → SplitAdjustment Determination</c>,
    /// and this is where that holds: the factors are whatever
    /// <see cref="SplitAdjustmentPlan.Build(SecurityId, DateTime, IReadOnlyList{CorporateAction})"/>
    /// judged knowable at the evaluation instant, so a claim published later cannot reach Gate 6 even
    /// though its row is sitting in the same table.
    /// </remarks>
    private static List<Gate6AcceptedSplit> AcceptedFrom(
        List<SplitAdjustmentPlan> plans,
        List<CorporateAction> actions,
        Dictionary<SecurityId, string> symbolBySecurity)
    {
        var byId = actions.ToDictionary(action => action.Id.Value);

        return
        [
            .. plans
                .SelectMany(plan => plan.Factors.Select(factor => new Gate6AcceptedSplit(
                    symbolBySecurity[plan.SecurityId],
                    factor.EffectiveDate,
                    factor.NewShares,
                    factor.OldShares,
                    plan.SecurityId.Value.ToString(),
                    byId[factor.SourceActionId.Value].SourceRecordId)))
                .OrderBy(split => split.Symbol, StringComparer.Ordinal)
                .ThenBy(split => split.Effective)
        ];
    }

    // ---- §4 the shadow input digest ------------------------------------------------------------------------------

    /// <summary>
    /// Everything the comparison is a comparison OF, in one value.
    /// </summary>
    /// <remarks>
    /// The legacy digests already bind universe membership, the member identifiers, the price
    /// observations, the legacy split inputs, the no-series state and the evaluation window - the
    /// member input lines carry all of them. What this adds is the other half of the comparison: the
    /// three DOM-4D digests that fix the landing scope, the evaluation instant the new path was asked
    /// about, and every event the new path actually contributes.
    /// </remarks>
    private static string ShadowInputDigest(GateSixFaultTwoResult legacy, List<Gate6AcceptedSplit> accepted)
    {
        var declaration = Dom4dLandingSet.Read(Dom4dLandingSet.LandingDeclaration);

        var text = new StringBuilder();

        text.Append("dom4e-gate6-shadow-input@1").Append('\n');
        text.Append("legacy.inputs=").Append(legacy.InputsDigest).Append('\n');
        text.Append("legacy.result=").Append(legacy.ResultDigest).Append('\n');
        text.Append("landing=").Append(declaration.GetProperty("DOM4DLandingDeclarationDigest").GetString()).Append('\n');
        text.Append("resolved=").Append(declaration.GetProperty("DOM4DResolvedCandidateSetDigest").GetString()).Append('\n');
        text.Append("candidates=").Append(declaration.GetProperty("CorporateActionV2CandidateDigest").GetString()).Append('\n');
        text.Append("archive=").Append(declaration.GetProperty("BoundSplitArchiveManifestDigest").GetString()).Append('\n');
        text.Append("window=").Append(Instant(WindowStart)).Append('/').Append(Instant(WindowEnd)).Append('\n');
        text.Append("known-at=").Append(Instant(EvaluationInstant)).Append('\n');
        text.Append("accepted=").Append(accepted.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        // The SecurityId is a surrogate assigned when identity is materialised and is not stable
        // across runs - the DOM-4D declaration says so and pins none - so the digest names the event
        // by the identifiers that ARE stable. That the events are keyed by Security rather than by
        // ticker is asserted in the comparator and in its tests, not encoded in a hash of a GUID.
        foreach (var split in accepted)
        {
            text.Append("event|")
                .Append(split.Symbol).Append('|')
                .Append(split.Effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                .Append(Number(split.Numerator)).Append('|')
                .Append(Number(split.Denominator)).Append('|')
                .Append(split.SourceRecordId)
                .Append('\n');
        }

        return GateSixFaultTwoEvaluation.Sha256(text.ToString());
    }

    // ---- the artifact ---------------------------------------------------------------------------------------------

    private static string Render(
        string database,
        string shadowInputDigest,
        List<Dom4dDeclaredLanding> declared,
        List<Landed> landings,
        List<Gate6AcceptedSplit> accepted,
        List<SplitAdjustmentPlan> plans,
        IReadOnlyList<GateSixSeriesInput> legacyInputs,
        List<Gate6ModeComposition> compositions,
        Dictionary<Gate6SplitMode, GateSixFaultTwoResult> results,
        GateSixFaultTwoResult legacyResult,
        ShadowRegression regression)
    {
        var text = new StringBuilder();

        text.AppendLine("# DOM-4E Gate 6 shadow comparison against the 65 landed CorporateActions");
        text.AppendLine();
        text.AppendLine("Shadow only. Gate 6 production behaviour is unchanged; the production mode is "
            + Gate6ShadowModes.ProductionMode + ".");
        text.AppendLine();
        text.AppendLine(Invariant($"- shadow database: `{database}`"));
        text.AppendLine(Invariant($"- DOM4EShadowInputDigest: `{shadowInputDigest}`"));
        text.AppendLine(Invariant($"- evaluation window: {WindowStart:yyyy-MM-dd} to {WindowEnd:yyyy-MM-dd}"));
        text.AppendLine(Invariant($"- new-path knowledge instant: {EvaluationInstant:yyyy-MM-ddTHH:mm:ssZ}"));
        text.AppendLine(Invariant($"- declared landings: {declared.Count}; re-derived: {landings.Count}"));
        text.AppendLine(Invariant($"- determinations: {plans.Count}; factors: {plans.Sum(p => p.Factors.Count)}"));
        text.AppendLine(Invariant($"- accepted events reaching the new path: {accepted.Count}"));
        text.AppendLine(Invariant($"- identity in the target: {regression.CompaniesBefore} companies, ")
            + Invariant($"{regression.SecuritiesBefore} securities, {regression.IdentifiersBefore} identifiers, ")
            + Invariant($"{regression.ListingsBefore} listings"));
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

        var landedEventKeys = accepted.Select(split => Gate6ShadowModes.EventKey(split.Symbol, split.Effective))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var composition in compositions.Where(c => c.Mode != Gate6SplitMode.CurrentLegacy))
        {
            var result = results[composition.Mode];

            text.AppendLine(Invariant($"### {Name(composition.Mode)}"));
            text.AppendLine();
            text.AppendLine(Invariant($"- replaced events: {Join(composition.ReplacedEvents)}"));
            text.AppendLine(Invariant($"- dropped events: {Join(composition.DroppedEvents)}"));
            text.AppendLine(Invariant($"- added events: {Join(composition.AddedEvents)}"));
            text.AppendLine(Invariant($"- verdict changes: {Join(ChangedMembers(legacyResult, result))}"));

            // §17: every dropped event is either one of the 30 the identity gate refused, or a split
            // that has no CorporateAction for some other reason. Both are coverage, never semantics.
            var coverage = composition.DroppedEvents.Count(key => !landedEventKeys.Contains(key));

            text.AppendLine(Invariant($"- dropped events outside the landed 65 (coverage-caused): {coverage}"));
            text.AppendLine("- replaced events inside the landed 65 (semantics-caused): "
                + Invariant($"{composition.ReplacedEvents.Count(key => landedEventKeys.Contains(key))}"));
            text.AppendLine();
        }

        text.AppendLine("## The 65 landed events, side by side");
        text.AppendLine();
        text.AppendLine("The SecurityId is the surrogate this run assigned when identity was materialised. It is not "
            + "stable across runs and is shown because §11 asks what each event is keyed by, not as a pinned value.");
        text.AppendLine();
        text.AppendLine("| SecurityId | symbol | effective | numerator | denominator | legacy ratio | new ratio "
            + "| exactly equal | member Fault2 legacy | NewOnly | Hybrid |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");

        var storedBySymbol = legacyInputs
            .Where(input => input.Member.Symbol is not null)
            .ToDictionary(input => input.Member.Symbol!, input => input.Splits, StringComparer.Ordinal);

        var memberBySymbol = legacyInputs
            .Where(input => input.Member.Symbol is not null)
            .ToDictionary(input => input.Member.Symbol!, input => input.Member.Cik, StringComparer.Ordinal);

        foreach (var split in accepted)
        {
            var stored = storedBySymbol.TryGetValue(split.Symbol, out var splits)
                ? splits.FirstOrDefault(s => DateOnly.FromDateTime(s.EffectiveAtUtc) == split.Effective)
                : null;

            var legacyRatio = stored is null ? "absent" : Number(stored.Ratio);
            var equal = stored is not null && stored.Ratio == split.Ratio;

            text.AppendLine(
                $"| {split.SecurityId} "
                + Invariant($"| {split.Symbol} | {split.Effective:yyyy-MM-dd} | {Number(split.Numerator)} ")
                + $"| {Number(split.Denominator)} | {legacyRatio} | {Number(split.Ratio)} "
                + $"| {(stored is null ? "n/a" : equal ? "yes" : "NO")} "
                + $"| {FaultState(results[Gate6SplitMode.CurrentLegacy], memberBySymbol, split.Symbol)} "
                + $"| {FaultState(results[Gate6SplitMode.NewOnly], memberBySymbol, split.Symbol)} "
                + $"| {FaultState(results[Gate6SplitMode.HybridShadow], memberBySymbol, split.Symbol)} |");
        }

        text.AppendLine();
        text.AppendLine("## Reverse-split focus");
        text.AppendLine();

        var reverse = accepted.Where(split => split.Numerator < split.Denominator).ToList();

        text.AppendLine(Invariant($"- ReverseSplitsEvaluated: {reverse.Count}"));

        foreach (var composition in compositions.Where(c => c.Mode != Gate6SplitMode.CurrentLegacy))
        {
            var changed = reverse
                .Where(split => FaultState(results[Gate6SplitMode.CurrentLegacy], memberBySymbol, split.Symbol)
                    != FaultState(results[composition.Mode], memberBySymbol, split.Symbol))
                .Select(split => Gate6ShadowModes.EventKey(split.Symbol, split.Effective))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();

            text.AppendLine(Invariant($"- ReverseSplitFault2Changes under {Name(composition.Mode)}: {changed.Count} ")
                + $"({Join(changed)})");
        }

        text.AppendLine();
        text.AppendLine("## MDP.US and CLRD.US");
        text.AppendLine();
        text.AppendLine("| symbol | mode | Fault2 | previous | current | prev close | curr close | move |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");

        foreach (var symbol in NamedFaultCases)
        {
            foreach (var composition in compositions)
            {
                var outcome = results[composition.Mode].Members
                    .FirstOrDefault(m => m.Member.Symbol == symbol);

                var fault = outcome?.FaultTwo;

                text.AppendLine(fault is null
                    ? $"| {symbol} | {Name(composition.Mode)} | no | - | - | - | - | - |"
                    : $"| {symbol} | {Name(composition.Mode)} | yes "
                        + Invariant($"| {fault.PreviousSessionDate:yyyy-MM-dd} | {fault.CurrentSessionDate:yyyy-MM-dd} ")
                        + $"| {Number(fault.PreviousClose)} | {Number(fault.CurrentClose)} | {Number(fault.Move)} |");
            }
        }

        text.AppendLine();
        text.AppendLine("## Fault[2] set deltas");
        text.AppendLine();

        var legacyFaults = FaultSet(results[Gate6SplitMode.CurrentLegacy]);

        foreach (var composition in compositions.Where(c => c.Mode != Gate6SplitMode.CurrentLegacy))
        {
            var faults = FaultSet(results[composition.Mode]);

            text.AppendLine($"- **{Name(composition.Mode)}** removed: "
                + Join([.. legacyFaults.Except(faults, StringComparer.Ordinal).Order(StringComparer.Ordinal)]));

            text.AppendLine($"- **{Name(composition.Mode)}** created: "
                + Join([.. faults.Except(legacyFaults, StringComparer.Ordinal).Order(StringComparer.Ordinal)]));
        }

        text.AppendLine();
        text.AppendLine("## Newly created Fault[2], classified");
        text.AppendLine();
        text.AppendLine("Causes, as DOM-4E §15 names them: **A** missing split coverage, **B** changed lossless "
            + "split semantics, **C** point-in-time availability difference, **D** identity mapping difference, "
            + "**E** evaluator defect.");
        text.AppendLine();

        var cikToSymbol = legacyInputs
            .Where(input => input.Member.Symbol is not null)
            .ToDictionary(input => input.Member.Cik, input => input.Member.Symbol!, StringComparer.Ordinal);

        foreach (var composition in compositions.Where(c => c.Mode != Gate6SplitMode.CurrentLegacy))
        {
            var created = FaultSet(results[composition.Mode]).Except(legacyFaults, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();

            if (created.Count == 0)
            {
                text.AppendLine($"- **{Name(composition.Mode)}**: none.");

                continue;
            }

            foreach (var cik in created)
            {
                var symbol = cikToSymbol.TryGetValue(cik, out var name) ? name : "-";

                var droppedHere = composition.DroppedEvents
                    .Where(key => key.StartsWith(symbol + "@", StringComparison.Ordinal))
                    .ToList();

                var replacedHere = composition.ReplacedEvents
                    .Where(key => key.StartsWith(symbol + "@", StringComparison.Ordinal))
                    .ToList();

                var addedHere = composition.AddedEvents
                    .Where(key => key.StartsWith(symbol + "@", StringComparison.Ordinal))
                    .ToList();

                var cause = droppedHere.Count > 0 && replacedHere.Count == 0 && addedHere.Count == 0
                    ? "A - missing split coverage"
                    : replacedHere.Count > 0 && droppedHere.Count == 0
                        ? "B - changed lossless split semantics"
                        : "unclassified: see the event lists, and do not collapse the causes";

                text.AppendLine($"- **{Name(composition.Mode)}** {cik}/{symbol}: {cause}. "
                    + $"dropped [{Join(droppedHere)}], replaced [{Join(replacedHere)}], added [{Join(addedHere)}].");
            }
        }

        text.AppendLine();
        text.AppendLine("## Regressions across the comparison phase");
        text.AppendLine();
        text.AppendLine(Invariant($"- CorporateActions: {regression.CorporateActionsBefore} -> {regression.CorporateActionsAfter}"));
        text.AppendLine(Invariant($"- companies: {regression.CompaniesBefore} -> {regression.CompaniesAfter}"));
        text.AppendLine(Invariant($"- securities: {regression.SecuritiesBefore} -> {regression.SecuritiesAfter}"));
        text.AppendLine(Invariant($"- identifiers: {regression.IdentifiersBefore} -> {regression.IdentifiersAfter}"));
        text.AppendLine(Invariant($"- listings: {regression.ListingsBefore} -> {regression.ListingsAfter}"));
        text.AppendLine(Invariant($"- determinations persisted: {regression.PersistedDeterminationsBefore} -> ")
            + Invariant($"{regression.PersistedDeterminationsAfter}"));
        text.AppendLine(Invariant($"- determinations logical: {regression.LogicalDeterminationsBefore} -> ")
            + Invariant($"{regression.LogicalDeterminationsAfter}"));
        text.AppendLine(Invariant($"- identity gate: {regression.ResolvedBefore}/{regression.UnresolvedBefore}/0 -> ")
            + Invariant($"{regression.ResolvedAfter}/{regression.UnresolvedAfter}/0"));

        text.AppendLine();
        text.AppendLine("## Hybrid equivalence to CurrentLegacy");
        text.AppendLine();

        var hybrid = results[Gate6SplitMode.HybridShadow];
        var current = results[Gate6SplitMode.CurrentLegacy];

        text.AppendLine($"- InputsDigest identical: {YesNo(hybrid.InputsDigest == current.InputsDigest)}");
        text.AppendLine($"- ResultDigest identical: {YesNo(hybrid.ResultDigest == current.ResultDigest)}");
        text.AppendLine($"- fault-member set identical: {YesNo(SetsMatch(current, hybrid, m => m.Verdict.IsFault))}");
        text.AppendLine($"- Fault[2] set identical: {YesNo(FaultSet(current).SetEquals(FaultSet(hybrid)))}");
        text.AppendLine("- no-series set identical: "
            + YesNo(SetsMatch(current, hybrid, m => m.Verdict.Faults.Contains(CoverageEvaluation.NoSeries))));
        text.AppendLine(Invariant($"- silent-refusal count: {current.SilentRefusals} / {hybrid.SilentRefusals}"));

        text.AppendLine();
        text.AppendLine("## Coverage");
        text.AppendLine();
        text.AppendLine(Invariant($"- known split candidates: {declared.Count + 30}"));
        text.AppendLine(Invariant($"- CorporateAction-backed: {declared.Count}"));
        text.AppendLine(Invariant($"- not CorporateAction-backed: 30"));
        text.AppendLine("- CorporateActionCoverageCompleteForKnownSplits: NO");

        return text.ToString();
    }

    private static string FaultState(
        GateSixFaultTwoResult result,
        Dictionary<string, string> memberBySymbol,
        string symbol)
    {
        if (!memberBySymbol.TryGetValue(symbol, out var cik))
        {
            return "not-a-member";
        }

        var outcome = result.Members.FirstOrDefault(m => m.Member.Cik == cik);

        return outcome?.FaultTwo is not null ? "yes" : "no";
    }

    private static HashSet<string> FaultSet(GateSixFaultTwoResult result) =>
        result.Members.Where(m => m.FaultTwo is not null).Select(m => m.Member.Cik).ToHashSet(StringComparer.Ordinal);

    private static bool SetsMatch(
        GateSixFaultTwoResult left,
        GateSixFaultTwoResult right,
        Func<GateSixMemberOutcome, bool> predicate) =>
        left.Members.Where(predicate).Select(m => m.Member.Cik).ToHashSet(StringComparer.Ordinal)
            .SetEquals(right.Members.Where(predicate).Select(m => m.Member.Cik));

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

    private static string YesNo(bool value) => value ? "YES" : "NO";

    private static string Name(Gate6SplitMode mode) => mode switch
    {
        Gate6SplitMode.CurrentLegacy => "CurrentLegacy",
        Gate6SplitMode.NewOnly => "NewOnly",
        Gate6SplitMode.HybridShadow => "HybridShadow",
        _ => mode.ToString(),
    };

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Instant(DateTime instant) => instant.ToString("O", CultureInfo.InvariantCulture);

    private static AppDbContext CreateContext(string connectionString, IWriteAuthorization authorization) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, authorization);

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
                "Dom4eShadow",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }
}
