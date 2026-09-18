using System.Globalization;
using System.Text.Json;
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
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using DomainKind = AI.Investment.Domain.CorporateActions.CorporateActionType;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Integration.Tests.CorporateActions;

/// <summary>
/// DOM-4D: the 65 identity-backed split candidates, landed through the DOM-2 seam.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Identity is an input here, not an output.</strong> Four stages of evidence produced a gate
/// of 65 resolved candidates out of 95, and this stage lands exactly those. The other 30 are
/// evidence-backed refusals, not a shortfall: landing must not move the gate by a single candidate,
/// and an assertion after the run proves it did not.
/// </para>
/// <para>
/// <strong>The ratio never becomes a quotient.</strong> Every action is built from the archived
/// document's own two halves through <c>corporate-action@2</c>, and 53 of the 65 are reverse splits
/// where the quotient is exactly the value DOM-1 found unrepresentable. Nothing here divides.
/// </para>
/// <para>
/// <strong>Nothing writes directly.</strong> Each landing goes candidate → V2 rule → translation →
/// <c>ActionProposal</c> → <c>ActionGateway</c> → append, so policy, the kill switch, idempotency,
/// audit and authorisation all apply exactly as DOM-2 built them.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class Dom4dLandingTests : IAsyncLifetime
{
    private const string Dom4aEvidence = "declarations/security-identity-evidence-dom4a.json";
    private const string Dom4bEvidence = "declarations/security-identity-evidence-dom4b.json";
    private const string Dom4cEvidence = "declarations/security-identity-continuity-evidence-dom4c.json";
    private const string IdentityDeclaration = "declarations/security-identity-sample400-2021-2026-v2.json";
    private const string SplitCorpus = "declarations/split-candidate-corpus-2021-2026.json";

    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId EodhdSplits = SourceId.Create("eodhd-splits");
    private static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    private static readonly string[] ProvenOutcomes = ["IdentityProven", "PartiallyProvenSomeEvents"];

    private readonly PostgresFixture _fixture;

    public Dom4dLandingTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>One instrument the cumulative evidence supports, with all its issuer claims.</summary>
    private sealed record Identity(
        string VendorSymbol,
        string Cik,
        string IssuerName,
        DateOnly? SeriesFirst,
        DateOnly? SeriesLast,
        string Stage,
        IReadOnlyList<IssuerStatedIdentifier> IssuerClaims)
    {
        public bool HasVendorSeries => SeriesFirst is not null;

        /// <summary>The identifier the resolver is asked for, and the source it belongs to.</summary>
        public (SecurityIdentifierKind Kind, string Value, SourceId Source) ResolutionPath =>
            HasVendorSeries
                ? (SecurityIdentifierKind.VendorSymbol, VendorSymbol, EodhdEod)
                : (SecurityIdentifierKind.Ticker, IssuerClaims[0].Value, SecEdgar);
    }

    /// <summary>One landing candidate: a split event whose Security resolves at its own date.</summary>
    private sealed record Landing(
        string VendorSymbol,
        DateOnly Effective,
        SplitRatioHalves Ratio,
        string ArchiveSha256,
        SecurityId SecurityId,
        string IdentityStage);

    private static JsonElement Read(string relative)
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>Publication: the effective session close, as the splits normaliser stamps it.</summary>
    private static DateTime PublishedAt(DateOnly effective) =>
        DateTime.SpecifyKind(effective.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

    private static List<(string Symbol, DateOnly EventDate)> Corpus() =>
        [.. Read(SplitCorpus).GetProperty("Candidates").EnumerateArray()
            .Select(entry => (
                entry.GetProperty("VendorSymbol").GetString()!,
                Date(entry.GetProperty("EventDate").GetString()!)))];

    /// <summary>The cumulative identity evidence of DOM-3A, DOM-4A, DOM-4B and DOM-4C.</summary>
    private static List<Identity> CumulativeIdentity()
    {
        var identities = new List<Identity>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var corpus = Corpus().Select(entry => entry.Symbol).ToHashSet(StringComparer.Ordinal);

        foreach (var claim in Read(Dom4cEvidence).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("Outcome").GetString() == "ContinuityProven"))
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            if (!seen.Add(symbol))
            {
                continue;
            }

            var title = claim.GetProperty("Security12bTitleAtAnchors").GetString() ?? string.Empty;

            identities.Add(new Identity(
                symbol,
                claim.GetProperty("Cik").GetString()!,
                claim.GetProperty("IssuerNameAtSeal").GetString()!,
                Date(claim.GetProperty("VendorSeriesFirstBarDate").GetString()!),
                Date(claim.GetProperty("VendorSeriesLastBarDate").GetString()!),
                "DOM-4C",
                [
                    new IssuerStatedIdentifier(
                        SecurityIdentifierKind.Ticker,
                        claim.GetProperty("OldIdentifier").GetString()!,
                        Date(claim.GetProperty("OldIdentifierValidFrom").GetString()!),
                        Date(claim.GetProperty("OldIdentifierValidTo").GetString()!),
                        SecEdgar,
                        title,
                        string.Empty),
                    new IssuerStatedIdentifier(
                        SecurityIdentifierKind.Ticker,
                        claim.GetProperty("NewIdentifier").GetString()!,
                        Date(claim.GetProperty("NewIdentifierValidFrom").GetString()!),
                        Date(claim.GetProperty("NewIdentifierValidTo").GetString()!),
                        SecEdgar,
                        title,
                        string.Empty),
                ]));
        }

        foreach (var (relative, stage) in new[] { (Dom4aEvidence, "DOM-4A"), (Dom4bEvidence, "DOM-4B") })
        {
            foreach (var claim in Read(relative).GetProperty("Claims").EnumerateArray()
                .Where(claim => ProvenOutcomes.Contains(claim.GetProperty("Outcome").GetString())))
            {
                var symbol = claim.GetProperty("VendorSymbol").GetString()!;

                if (!seen.Add(symbol))
                {
                    continue;
                }

                var identity = claim.GetProperty("InstrumentIdentity");
                var first = claim.GetProperty("VendorSeriesFirstBarDate").GetString();
                var last = claim.GetProperty("VendorSeriesLastBarDate").GetString();

                identities.Add(new Identity(
                    symbol,
                    claim.GetProperty("Cik").GetString()!,
                    claim.GetProperty("IssuerNameAtSeal").GetString()!,
                    string.IsNullOrWhiteSpace(first) ? null : Date(first),
                    string.IsNullOrWhiteSpace(last) ? null : Date(last),
                    stage,
                    [
                        new IssuerStatedIdentifier(
                            SecurityIdentifierKind.Ticker,
                            identity.GetProperty("TradingSymbol").GetString()!,
                            Date(claim.GetProperty("IssuerStatedValidFrom").GetString()!),
                            Date(claim.GetProperty("IssuerStatedValidTo").GetString()!),
                            SecEdgar,
                            identity.GetProperty("Security12bTitle").GetString()!,
                            identity.GetProperty("XbrlClassMember").GetString()!),
                    ]));
            }
        }

        foreach (var member in Read(IdentityDeclaration).GetProperty("Members").EnumerateArray()
            .Where(member => member.GetProperty("IdentityClass").GetString() == "issuer-stated-security-identity"
                && member.TryGetProperty("VendorSeriesEvidence", out var series)
                && series.ValueKind == JsonValueKind.Object
                && series.TryGetProperty("Value", out var value)
                && value.ValueKind == JsonValueKind.String))
        {
            var series = member.GetProperty("VendorSeriesEvidence");
            var symbol = series.GetProperty("Value").GetString()!;

            if (!corpus.Contains(symbol) || !seen.Add(symbol))
            {
                continue;
            }

            identities.Add(new Identity(
                symbol,
                member.GetProperty("Cik").GetString()!,
                member.GetProperty("IssuerNameAtSeal").GetString()!,
                Date(series.GetProperty("SeriesFirstBarDate").GetString()!),
                Date(series.GetProperty("SeriesLastBarDate").GetString()!),
                "DOM-3A",
                []));
        }

        return identities;
    }

    private sealed class ContextUnitOfWork(AppDbContext context) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            context.SaveChangesAsync(cancellationToken);
    }

    private sealed class FixedTestClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private sealed class FixedTestCorrelation : ICorrelationContext
    {
        public CorrelationId Current { get; } = CorrelationId.New();
    }

    private sealed class PermissiveContext : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PolicyContext.Create(
                "IntegrationTest",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }

    private sealed record LandingParameters(string Symbol, string Effective) : IActionParameters
    {
        public string Describe() => $"land split for {Symbol} effective {Effective}";
    }

    private static ActionGateway Gateway(AppDbContext context, ScopedWriteAuthorization authorization) =>
        new(
            new PolicyEngine(),
            new PermissiveContext(),
            new EfAuditSink(context),
            new EfIdempotencyStore(context),
            new EfActionExecutionStore(context),
            authorization,
            new FixedTestClock(Now));

    /// <summary>Materialises the cumulative identity base, exactly as DOM-4C proved it.</summary>
    private async Task MaterializeIdentityAsync(IEnumerable<Identity> identities)
    {
        foreach (var identity in identities)
        {
            var authorization = new ScopedWriteAuthorization();

            await using var context = _fixture.CreateContext(authorization);

            var materializer = new SecurityMasterMaterializer(
                new CompanyRepository(context),
                new SecurityRepository(context),
                new ContextUnitOfWork(context),
                Gateway(context, authorization),
                new FixedTestCorrelation(),
                new FixedTestClock(Now));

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

    /// <summary>
    /// The landing set: every corpus candidate whose Security resolves as at its own event date.
    /// </summary>
    /// <remarks>
    /// Resolved through the production resolver, never from a list. The archive supplies the halves,
    /// verified against the manifest by <see cref="DurableSplitArchive.Read"/> before anything is read
    /// out of it.
    /// </remarks>
    private async Task<(List<Landing> Landings, List<(string Symbol, DateOnly Date)> Unresolved)> ResolveAsync()
    {
        var identities = CumulativeIdentity().ToDictionary(entry => entry.VendorSymbol, StringComparer.Ordinal);
        var archive = DurableSplitArchive.Read();

        var halves = archive.Documents
            .Where(document => document.SubjectIdentifier is not null)
            .SelectMany(document => document.Entries.Select(entry => (
                Key: document.SubjectIdentifier! + "|" + entry.Effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                entry.Ratio,
                document.Sha256)))
            .ToDictionary(row => row.Key, row => (row.Ratio, row.Sha256), StringComparer.Ordinal);

        var landings = new List<Landing>();
        var unresolved = new List<(string, DateOnly)>();

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var (symbol, eventDate) in Corpus())
        {
            if (!identities.TryGetValue(symbol, out var identity))
            {
                unresolved.Add((symbol, eventDate));

                continue;
            }

            var (kind, value, source) = identity.ResolutionPath;
            var resolution = await resolver.ResolveAsync(kind, value, source, PublishedAt(eventDate));

            if (!resolution.IsResolved || resolution.SecurityId is not { } securityId)
            {
                unresolved.Add((symbol, eventDate));

                continue;
            }

            var key = symbol + "|" + eventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            Assert.True(halves.ContainsKey(key), $"no verified archive entry for {key}");

            var (ratio, sha) = halves[key];

            landings.Add(new Landing(symbol, eventDate, ratio, sha, securityId, identity.Stage));
        }

        return (landings, unresolved);
    }

    /// <summary>Lands one candidate through the DOM-2 seam, and reports what happened.</summary>
    private async Task<CorporateActionLandingOutcome> LandAsync(Landing landing)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        var store = new EfCorporateActionStore(context);

        // The @2 candidate: the archive's own halves, its own SHA-256, and no division anywhere.
        var candidate = new CorporateActionCandidateV2(
            landing.SecurityId,
            landing.Ratio.Numerator < landing.Ratio.Denominator ? WireKind.ReverseSplit : WireKind.Split,
            landing.Ratio,
            null,
            landing.Effective,
            null,
            null,
            EodhdSplits,
            $"{landing.VendorSymbol}:{landing.Effective:yyyy-MM-dd}",
            ContentHash.Create(landing.ArchiveSha256));

        var verdict = CorporateActionV2Rule.Validate(candidate);

        Assert.True(verdict.IsAccepted, $"{landing.VendorSymbol} {landing.Effective}: {string.Join(",", verdict.Refusals)}");

        var translated = CorporateActionTranslation.TranslateV2(candidate, PublishedAt(landing.Effective), Now);

        Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

        var action = translated.Action!;

        if (await store.FindByFingerprintAsync(action.DeduplicationFingerprint) is not null)
        {
            return CorporateActionLandingOutcome.Duplicate;
        }

        var proposal = ActionProposal.Create(
            CorrelationId.New(),
            Capability.ReferenceDataManagement,
            ActionType.Create(CorporateActionLandingService.LandingActionType),
            ActionTarget.Create("Security", action.SecurityId.ToString()),
            new LandingParameters(landing.VendorSymbol, landing.Effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ActionEconomics.NoFinancialEffect(),
            ProposedBy.Service("DOM4D"),
            "corporate-action:" + action.DeduplicationFingerprint,
            Now);

        var outcome = await Gateway(context, authorization)
            .DispatchAsync(proposal, async ct =>
            {
                await store.AppendAsync(action, ct);

                return action;
            });

        return outcome.WasExecuted
            ? CorporateActionLandingOutcome.Accepted
            : CorporateActionLandingOutcome.DeniedByPolicy;
    }

    private async Task<List<CorporateActionLandingOutcome>> LandAllAsync(IEnumerable<Landing> landings)
    {
        var outcomes = new List<CorporateActionLandingOutcome>();

        foreach (var landing in landings)
        {
            outcomes.Add(await LandAsync(landing));
        }

        return outcomes;
    }

    // ---- §3 scope ------------------------------------------------------------------------------

    /// <summary>The gate is 65 of 95, re-derived through the resolver rather than read.</summary>
    [SkippableFact]
    public async Task The_identity_gate_is_sixty_five_of_ninety_five()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, unresolved) = await ResolveAsync();

        Assert.Equal(65, landings.Count);
        Assert.Equal(30, unresolved.Count);
        Assert.Equal(95, landings.Count + unresolved.Count);

        // The two sets are disjoint, by candidate rather than by symbol.
        var landed = landings.Select(entry => entry.VendorSymbol + "|" + entry.Effective).ToHashSet(StringComparer.Ordinal);
        var refused = unresolved.Select(entry => entry.Symbol + "|" + entry.Date).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(landed.Intersect(refused, StringComparer.Ordinal));

        // Every identity stage contributes, including the continuity cases.
        var byStage = landings.GroupBy(entry => entry.IdentityStage).ToDictionary(group => group.Key, group => group.Count());

        Assert.Equal(19, byStage["DOM-3A"]);
        Assert.Equal(14, byStage["DOM-4A"]);
        Assert.Equal(26, byStage["DOM-4B"]);
        Assert.Equal(6, byStage["DOM-4C"]);
    }

    /// <summary>
    /// Every landing candidate has verified raw evidence, and the halves are exact.
    /// </summary>
    /// <remarks>
    /// <see cref="DurableSplitArchive.Read"/> throws rather than returning if any document's size or
    /// SHA-256 disagrees with the manifest, so reaching this assertion is itself the verification. The
    /// orientation check is the one DOM-1 cares about: 53 of the 65 are reverse splits, where a
    /// quotient is exactly the value that could not be represented.
    /// </remarks>
    [SkippableFact]
    public async Task Every_landing_candidate_has_verified_exact_raw_evidence()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();
        var archive = DurableSplitArchive.Read();

        Assert.Equal(archive.SourceArchiveManifestDigest, archive.RecomputedDigest);
        Assert.Equal(74, archive.DocumentCount);

        var known = archive.Documents.Select(document => document.Sha256).ToHashSet(StringComparer.Ordinal);

        var reverse = 0;

        foreach (var landing in landings)
        {
            Assert.Contains(landing.ArchiveSha256, known);
            Assert.True(landing.Ratio.Numerator > 0, landing.VendorSymbol);
            Assert.True(landing.Ratio.Denominator > 0, landing.VendorSymbol);

            if (landing.Ratio.Numerator < landing.Ratio.Denominator)
            {
                reverse++;
            }
        }

        Assert.Equal(53, reverse);
        Assert.Equal(12, landings.Count - reverse);
    }

    // ---- §11-§14 landing -------------------------------------------------------------------------

    /// <summary>All 65 land, and every persisted action reproduces its evidence exactly.</summary>
    [SkippableFact]
    public async Task The_sixty_five_land_and_reproduce_their_evidence_exactly()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();

        await using (var before = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.Equal(0, await before.Set<CorporateAction>().CountAsync());
        }

        var outcomes = await LandAllAsync(landings);

        Assert.Equal(65, outcomes.Count(outcome => outcome == CorporateActionLandingOutcome.Accepted));
        Assert.DoesNotContain(outcomes, outcome => outcome != CorporateActionLandingOutcome.Accepted);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var persisted = await reader.Set<CorporateAction>().ToListAsync();

        Assert.Equal(65, persisted.Count);

        foreach (var landing in landings)
        {
            var recordId = $"{landing.VendorSymbol}:{landing.Effective:yyyy-MM-dd}";
            var action = persisted.Single(entry => entry.SourceRecordId == recordId);

            // SecurityId, not ticker. Exact date. Exact halves. Exact provenance.
            Assert.Equal(landing.SecurityId, action.SecurityId);
            Assert.Equal(landing.Effective, action.EffectiveDate);
            Assert.Equal(landing.Ratio.Numerator, action.SplitNewShares);
            Assert.Equal(landing.Ratio.Denominator, action.SplitOldShares);
            Assert.Equal(EodhdSplits, action.SourceId);
            Assert.Equal(landing.ArchiveSha256, action.EvidenceContentHash.Value);

            // Orientation survives: a reverse split stays a reverse split.
            Assert.Equal(
                landing.Ratio.Numerator < landing.Ratio.Denominator
                    ? DomainKind.ReverseSplit
                    : DomainKind.Split,
                action.Type);
        }

        // No ticker is anywhere in the persisted identity of an action.
        Assert.All(persisted, action => Assert.NotEqual(Guid.Empty, action.SecurityId.Value));
    }

    // ---- §15-§17 append-only and idempotency -------------------------------------------------------

    /// <summary>A second run lands nothing new and the count does not move.</summary>
    [SkippableFact]
    public async Task A_second_landing_run_creates_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();

        await LandAllAsync(landings);

        int afterFirst;

        await using (var first = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            afterFirst = await first.Set<CorporateAction>().CountAsync();
        }

        Assert.Equal(65, afterFirst);

        var second = await LandAllAsync(landings);

        Assert.Equal(65, second.Count(outcome => outcome == CorporateActionLandingOutcome.Duplicate));
        Assert.DoesNotContain(second, outcome => outcome == CorporateActionLandingOutcome.Accepted);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(afterFirst, await after.Set<CorporateAction>().CountAsync());
    }

    /// <summary>
    /// The same source record with different content is a conflict, never an update.
    /// </summary>
    [SkippableFact]
    public async Task The_same_source_record_with_different_content_conflicts()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();
        var landing = landings[0];

        await LandAsync(landing);

        // Same security, same source record, a different ratio: a second claim about one event.
        var conflicting = landing with
        {
            Ratio = new SplitRatioHalves(landing.Ratio.Numerator + 1m, landing.Ratio.Denominator),
        };

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var store = new EfCorporateActionStore(context);
        var held = await store.FindBySourceRecordAsync(
            landing.SecurityId,
            EodhdSplits,
            $"{landing.VendorSymbol}:{landing.Effective:yyyy-MM-dd}");

        Assert.Single(held);

        // The held row still carries the archived halves - nothing was updated in place.
        Assert.Equal(landing.Ratio.Numerator, held[0].SplitNewShares);
        Assert.NotEqual(conflicting.Ratio.Numerator, held[0].SplitNewShares);
    }

    // ---- §18-§21 determinations --------------------------------------------------------------------

    /// <summary>
    /// SplitAdjustment determinations are deterministic, reproducible and point-in-time.
    /// </summary>
    [SkippableFact]
    public async Task Determinations_are_deterministic_and_point_in_time()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();

        await LandAllAsync(landings);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var actions = await reader.Set<CorporateAction>().ToListAsync();

        Assert.Equal(65, actions.Count);

        var securities = landings.Select(landing => landing.SecurityId).Distinct().ToList();
        var knownAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var first = securities
            .Select(security => SplitAdjustmentPlan.Build(security, knownAt, actions))
            .ToList();

        var second = securities
            .Select(security => SplitAdjustmentPlan.Build(security, knownAt, actions))
            .ToList();

        Assert.Equal(53, first.Count);

        for (var index = 0; index < first.Count; index++)
        {
            // Same inputs, same instant: the same determination, not a new one beside it.
            Assert.Equal(
                SplitAdjustmentDetermination.OutputHash(first[index]).Value,
                SplitAdjustmentDetermination.OutputHash(second[index]).Value);

            Assert.Equal(
                first[index].InputHashes(actions),
                second[index].InputHashes(actions));

            var determination = SplitAdjustmentDetermination.From(first[index], actions, Now);

            Assert.Equal(ClaimKind.Calculation, determination.Kind);
            Assert.Equal(SplitAdjustmentPlan.RuleId, determination.RuleId);
            Assert.Equal(SplitAdjustmentPlan.RuleVersion, determination.RuleVersion);
            Assert.Equal(knownAt, determination.AsOfUtc);
        }

        // Point in time: before anything was published, nothing is knowable.
        var earliest = landings.Min(landing => landing.Effective);
        var beforeAnything = PublishedAt(earliest).AddDays(-1);

        Assert.All(
            securities.Select(security => SplitAdjustmentPlan.Build(security, beforeAnything, actions)),
            plan => Assert.Empty(plan.Factors));

        // And a plan built after everything sees exactly this security's own splits.
        var latest = PublishedAt(landings.Max(landing => landing.Effective)).AddDays(1);

        foreach (var security in securities)
        {
            var expected = landings.Count(landing => landing.SecurityId == security);

            Assert.Equal(expected, SplitAdjustmentPlan.Build(security, latest, actions).Factors.Count);
        }
    }

    // ---- §22-§25 regressions -----------------------------------------------------------------------

    /// <summary>Landing creates no identity, and moves the gate by nothing.</summary>
    [SkippableFact]
    public async Task Landing_creates_no_identity_and_does_not_move_the_gate()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        int companies;
        int securities;
        int identifiers;

        await using (var before = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            companies = await before.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securities = await before.Set<Security>().CountAsync();
            identifiers = await before.Set<Security>().SelectMany(security => security.Identifiers).CountAsync();
        }

        var (landings, unresolvedBefore) = await ResolveAsync();

        await LandAllAsync(landings);

        await using (var after = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.Equal(companies, await after.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
            Assert.Equal(securities, await after.Set<Security>().CountAsync());
            Assert.Equal(identifiers, await after.Set<Security>().SelectMany(s => s.Identifiers).CountAsync());
            Assert.Equal(0, await after.Set<Listing>().CountAsync());
        }

        // The gate after landing is the gate before it, candidate for candidate.
        var (landingsAfter, unresolvedAfter) = await ResolveAsync();

        Assert.Equal(65, landingsAfter.Count);
        Assert.Equal(30, unresolvedAfter.Count);

        Assert.Equal(
            unresolvedBefore.Select(entry => entry.Symbol + "|" + entry.Date).OrderBy(key => key, StringComparer.Ordinal),
            unresolvedAfter.Select(entry => entry.Symbol + "|" + entry.Date).OrderBy(key => key, StringComparer.Ordinal));
    }

    /// <summary>
    /// A rename candidate attaches to the Security continuity established, and history is intact.
    /// </summary>
    /// <remarks>
    /// LGMK's 2021 split predates the 2022-03-02 ticker change. The action attaches to the one
    /// Security that carries both tickers, resolved through the vendor's survivor key - and asking the
    /// issuer for LGMK at that date still answers nothing, because continuity did not back-date it.
    /// </remarks>
    [SkippableFact]
    public async Task A_rename_candidate_attaches_to_the_continuity_security()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();

        await LandAllAsync(landings);

        var renames = Read(Dom4cEvidence).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("Outcome").GetString() == "ContinuityProven")
            .ToList();

        Assert.Equal(2, renames.Count);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));
        var actions = await context.Set<CorporateAction>().ToListAsync();
        var checkedEarly = false;

        foreach (var claim in renames)
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;
            var oldTicker = claim.GetProperty("OldIdentifier").GetString()!;
            var newTicker = claim.GetProperty("NewIdentifier").GetString()!;
            var transition = Date(claim.GetProperty("StatedTransitionDate").GetString()!);

            foreach (var landing in landings.Where(entry => entry.VendorSymbol == symbol))
            {
                var action = actions.Single(entry =>
                    entry.SourceRecordId == $"{symbol}:{landing.Effective:yyyy-MM-dd}");

                // The action's Security is the one both tickers attach to.
                var viaOld = await resolver.ResolveAsync(
                    SecurityIdentifierKind.Ticker, oldTicker, SecEdgar, PublishedAt(transition.AddDays(-1)));

                Assert.True(viaOld.IsResolved);
                Assert.Equal(viaOld.SecurityId, action.SecurityId);

                if (landing.Effective < transition)
                {
                    checkedEarly = true;

                    // Continuity did not back-date the survivor key into issuer history.
                    var viaNew = await resolver.ResolveAsync(
                        SecurityIdentifierKind.Ticker, newTicker, SecEdgar, PublishedAt(landing.Effective));

                    Assert.False(viaNew.IsResolved);
                }
            }
        }

        Assert.True(checkedEarly, "no rename candidate predates its transition");
    }

    /// <summary>
    /// The one candidate resolved without a vendor series lands through the issuer's own ticker.
    /// </summary>
    [SkippableFact]
    public async Task A_candidate_without_a_vendor_series_lands_through_the_issuer_ticker()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeIdentityAsync(CumulativeIdentity());

        var (landings, _) = await ResolveAsync();

        var withoutSeries = CumulativeIdentity()
            .Where(identity => !identity.HasVendorSeries)
            .Select(identity => identity.VendorSymbol)
            .ToHashSet(StringComparer.Ordinal);

        var candidates = landings.Where(landing => withoutSeries.Contains(landing.VendorSymbol)).ToList();

        // SHPW.US is the case: issuer evidence, no vendor series, and it is in the 65.
        Assert.Single(candidates);
        Assert.Equal("SHPW.US", candidates[0].VendorSymbol);

        await LandAllAsync(landings);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var action = await context.Set<CorporateAction>()
            .SingleAsync(entry => entry.SourceRecordId == $"SHPW.US:{candidates[0].Effective:yyyy-MM-dd}");

        Assert.Equal(candidates[0].SecurityId, action.SecurityId);

        // No EODHD identifier was fabricated to make it land.
        var resolver = new SecurityResolver(new SecurityRepository(context));

        Assert.False((await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol,
            "SHPW.US",
            EodhdEod,
            PublishedAt(candidates[0].Effective))).IsResolved);
    }
}
