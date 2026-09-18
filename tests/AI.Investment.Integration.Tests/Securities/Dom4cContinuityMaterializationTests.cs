using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.Investment.Integration.Tests.Securities;

/// <summary>
/// DOM-4C: two proven renames, four stages of evidence, and all 95 candidates re-resolved.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A rename is one Security with two histories, not two Securities.</strong> The issuer said
/// its ticker changed from NXTD to LGMK and from MIGI to BGDE, so each pair attaches to a single
/// Security as two immutable assertions with adjacent intervals. Nothing is mutated, nothing is
/// replaced, and the new symbol is not made valid for time it did not cover.
/// </para>
/// <para>
/// <strong>The boundary is the issuer's own date, and it is exact.</strong> LogicMark's filing reads
/// "Trading under the new ticker symbol began on March 2, 2022", so NXTD runs to the 1st and LGMK
/// starts on the 2nd. The identifier model is inclusive at both ends, so adjacent days express the
/// transition without overlap: on the 1st only NXTD resolves, on the 2nd only LGMK, and never both.
/// </para>
/// <para>
/// <strong>Continuity does not back-date the survivor key.</strong> EODHD carries the whole series
/// under the later symbol, and proving continuity proves that series belongs to this Security - not
/// that the issuer used that ticker in 2021. The vendor assertion resolves the old event because the
/// vendor's own series covers it; the issuer's ticker history is left alone.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class Dom4cContinuityMaterializationTests : IAsyncLifetime
{
    private const string Dom4aEvidence = "declarations/security-identity-evidence-dom4a.json";
    private const string Dom4bEvidence = "declarations/security-identity-evidence-dom4b.json";
    private const string Dom4cEvidence = "declarations/security-identity-continuity-evidence-dom4c.json";
    private const string IdentityDeclaration = "declarations/security-identity-sample400-2021-2026-v2.json";
    private const string SplitCorpus = "declarations/split-candidate-corpus-2021-2026.json";

    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    private static readonly string[] ProvenOutcomes = ["IdentityProven", "PartiallyProvenSomeEvents"];

    private readonly PostgresFixture _fixture;

    public Dom4cContinuityMaterializationTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>One instrument the cumulative evidence supports, with every issuer claim it carries.</summary>
    private sealed record Proven(
        string VendorSymbol,
        string Cik,
        string IssuerName,
        DateOnly? SeriesFirst,
        DateOnly? SeriesLast,
        string Stage,
        IReadOnlyList<IssuerStatedIdentifier> IssuerClaims)
    {
        public bool HasVendorSeries => SeriesFirst is not null;

        public int ExpectedIdentifiers => (HasVendorSeries ? 1 : 0) + IssuerClaims.Count;
    }

    private static JsonElement Read(string relative)
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    private static List<(string Symbol, DateOnly EventDate)> Corpus() =>
        [.. Read(SplitCorpus).GetProperty("Candidates").EnumerateArray()
            .Select(entry => (
                entry.GetProperty("VendorSymbol").GetString()!,
                Date(entry.GetProperty("EventDate").GetString()!)))];

    /// <summary>The proven continuity cases, with their two issuer intervals.</summary>
    private static List<JsonElement> ProvenContinuity() =>
        [.. Read(Dom4cEvidence).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("Outcome").GetString() == "ContinuityProven")];

    /// <summary>
    /// Everything DOM-3A, DOM-4A, DOM-4B and DOM-4C together support materialising.
    /// </summary>
    /// <remarks>
    /// A DOM-4C case supersedes nothing: its symbols were unresolved before, so it adds Securities
    /// rather than replacing any. Its two issuer claims travel together on one entry, which is what
    /// makes them land on one Security.
    /// </remarks>
    private static List<Proven> CumulativeProven()
    {
        var proven = new List<Proven>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var corpus = Corpus().Select(entry => entry.Symbol).ToHashSet(StringComparer.Ordinal);

        // DOM-4C first: a rename carries two issuer claims and must not be shadowed by a later pass.
        foreach (var claim in ProvenContinuity())
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            if (!seen.Add(symbol))
            {
                continue;
            }

            var title = claim.GetProperty("Security12bTitleAtAnchors").GetString() ?? string.Empty;

            proven.Add(new Proven(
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

                proven.Add(new Proven(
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

        // DOM-3A: a vendor claim and no dated issuer interval, so no Ticker assertion.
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

            proven.Add(new Proven(
                symbol,
                member.GetProperty("Cik").GetString()!,
                member.GetProperty("IssuerNameAtSeal").GetString()!,
                Date(series.GetProperty("SeriesFirstBarDate").GetString()!),
                Date(series.GetProperty("SeriesLastBarDate").GetString()!),
                "DOM-3A",
                []));
        }

        return proven;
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

    private static ActionGateway Gateway(AppDbContext context, ScopedWriteAuthorization authorization) =>
        new(
            new PolicyEngine(),
            new PermissiveContext(),
            new EfAuditSink(context),
            new EfIdempotencyStore(context),
            new EfActionExecutionStore(context),
            authorization,
            new FixedTestClock(Now));

    private async Task<List<MaterializationResult>> MaterializeAsync(IEnumerable<Proven> symbols)
    {
        var results = new List<MaterializationResult>();

        foreach (var symbol in symbols)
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
                symbol.VendorSymbol,
                symbol.Cik,
                symbol.HasVendorSeries
                    ? IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                    : IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
                symbol.Stage + ": evidence-backed instrument identity",
                symbol.SeriesFirst,
                symbol.SeriesLast,
                0);

            results.Add(await materializer.MaterializeAsync(plan, symbol.IssuerName, symbol.IssuerClaims));
        }

        return results;
    }

    // ---- the materializer API ---------------------------------------------------------------------

    /// <summary>Zero, one and two issuer claims are all accepted, and two land on one Security.</summary>
    [SkippableFact]
    public async Task One_security_carries_both_historical_tickers()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var continuity = CumulativeProven().Where(symbol => symbol.Stage == "DOM-4C").ToList();

        Assert.Equal(2, continuity.Count);
        Assert.All(continuity, symbol => Assert.Equal(2, symbol.IssuerClaims.Count));

        await MaterializeAsync(CumulativeProven());

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var securities = await reader.Set<Security>().Include(security => security.Identifiers).ToListAsync();

        foreach (var symbol in continuity)
        {
            var old = symbol.IssuerClaims[0];
            var renamed = symbol.IssuerClaims[1];

            // Exactly one Security carries the old ticker, and it is the same one that carries the new.
            var carryingOld = securities
                .Where(security => security.Identifiers.Any(identifier =>
                    identifier.Kind == SecurityIdentifierKind.Ticker && identifier.Value == old.Value))
                .ToList();

            var carryingNew = securities
                .Where(security => security.Identifiers.Any(identifier =>
                    identifier.Kind == SecurityIdentifierKind.Ticker && identifier.Value == renamed.Value))
                .ToList();

            Assert.Single(carryingOld);
            Assert.Single(carryingNew);
            Assert.Equal(carryingOld[0].Id, carryingNew[0].Id);

            // Three assertions on that one Security: the vendor key and both issuer tickers.
            var identifiers = carryingOld[0].Identifiers;

            Assert.Equal(3, identifiers.Count);
            Assert.Single(identifiers, identifier => identifier.Kind == SecurityIdentifierKind.VendorSymbol);

            // Neither issuer assertion was mutated to accommodate the other.
            var persistedOld = identifiers.Single(identifier => identifier.Value == old.Value);
            var persistedNew = identifiers.Single(identifier => identifier.Value == renamed.Value);

            Assert.Equal(old.ValidFrom, persistedOld.ValidFrom);
            Assert.Equal(old.ValidTo, persistedOld.ValidTo);
            Assert.Equal(renamed.ValidFrom, persistedNew.ValidFrom);
            Assert.Equal(renamed.ValidTo, persistedNew.ValidTo);
            Assert.Equal(SecEdgar, persistedOld.SourceId);
            Assert.Equal(SecEdgar, persistedNew.SourceId);
        }

        // And nothing was fabricated alongside them.
        Assert.Equal(0, await reader.Set<Listing>().CountAsync());
    }

    /// <summary>An interval that ends before it begins is refused, and nothing is written.</summary>
    [SkippableFact]
    public async Task An_inverted_interval_refuses()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var symbol = CumulativeProven().First(entry => entry.Stage == "DOM-4C");
        var claim = symbol.IssuerClaims[0];

        var result = await MaterializeAsync([symbol with
        {
            IssuerClaims = [claim with { ValidFrom = claim.ValidTo.AddDays(1) }],
        }]);

        Assert.Equal(MaterializationOutcome.NotMaterialisable, result[0].Outcome);
        Assert.Contains("ends before it begins", result[0].Detail, StringComparison.Ordinal);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(0, await reader.Set<Security>().CountAsync());
    }

    /// <summary>
    /// Two issuer claims whose intervals overlap are refused rather than merged.
    /// </summary>
    /// <remarks>
    /// This is the failure a careless caller produces by widening an interval "to be safe": both
    /// tickers would then resolve on the overlapping days, and a point-in-time reference model that
    /// answers twice is worse than one that answers not at all.
    /// </remarks>
    [SkippableFact]
    public async Task Overlapping_issuer_claims_refuse()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var symbol = CumulativeProven().First(entry => entry.Stage == "DOM-4C");
        var old = symbol.IssuerClaims[0];
        var renamed = symbol.IssuerClaims[1];

        // One day of overlap is enough.
        var result = await MaterializeAsync([symbol with
        {
            IssuerClaims = [old with { ValidTo = renamed.ValidFrom }, renamed],
        }]);

        Assert.Equal(MaterializationOutcome.NotMaterialisable, result[0].Outcome);
        Assert.Contains("overlapping dates", result[0].Detail, StringComparison.Ordinal);

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(0, await reader.Set<Security>().CountAsync());
    }

    /// <summary>The same identifier asserted twice is refused.</summary>
    [SkippableFact]
    public async Task A_duplicated_issuer_claim_refuses()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var symbol = CumulativeProven().First(entry => entry.Stage == "DOM-4C");
        var claim = symbol.IssuerClaims[0];

        var result = await MaterializeAsync([symbol with { IssuerClaims = [claim, claim] }]);

        Assert.Equal(MaterializationOutcome.NotMaterialisable, result[0].Outcome);
        Assert.Contains("asserted twice", result[0].Detail, StringComparison.Ordinal);
    }

    // ---- the transition boundary ------------------------------------------------------------------

    /// <summary>
    /// On the day before the transition only the old ticker resolves; on the day itself only the new.
    /// </summary>
    [SkippableFact]
    public async Task The_transition_boundary_is_exact_and_never_ambiguous()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var continuity = ProvenContinuity();

        Assert.Equal(2, continuity.Count);

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var claim in continuity)
        {
            var transition = Date(claim.GetProperty("StatedTransitionDate").GetString()!);
            var old = claim.GetProperty("OldIdentifier").GetString()!;
            var renamed = claim.GetProperty("NewIdentifier").GetString()!;

            // The declared intervals are adjacent, with no shared day.
            Assert.Equal(transition.AddDays(-1), Date(claim.GetProperty("OldIdentifierValidTo").GetString()!));
            Assert.Equal(transition, Date(claim.GetProperty("NewIdentifierValidFrom").GetString()!));

            var dayBefore = At(transition.AddDays(-1));
            var dayOf = At(transition);

            var oldBefore = await resolver.ResolveAsync(SecurityIdentifierKind.Ticker, old, SecEdgar, dayBefore);
            var newBefore = await resolver.ResolveAsync(SecurityIdentifierKind.Ticker, renamed, SecEdgar, dayBefore);
            var oldOn = await resolver.ResolveAsync(SecurityIdentifierKind.Ticker, old, SecEdgar, dayOf);
            var newOn = await resolver.ResolveAsync(SecurityIdentifierKind.Ticker, renamed, SecEdgar, dayOf);

            Assert.True(oldBefore.IsResolved, $"{old} must resolve the day before the change");
            Assert.False(newBefore.IsResolved, $"{renamed} must not resolve before the change");
            Assert.False(oldOn.IsResolved, $"{old} must not resolve on the change date");
            Assert.True(newOn.IsResolved, $"{renamed} must resolve on the change date");

            // Same instrument on both sides, and never two answers at once.
            Assert.Equal(oldBefore.SecurityId, newOn.SecurityId);
            Assert.False(oldBefore.IsAmbiguous);
            Assert.False(newOn.IsAmbiguous);
        }
    }

    /// <summary>
    /// Continuity does not back-date the survivor key into the issuer's history.
    /// </summary>
    /// <remarks>
    /// The critical distinction. EODHD keys the whole series under the later symbol, and the old split
    /// event resolves through that vendor assertion because the vendor's series covers the date - not
    /// because the issuer used that ticker then. Asking the issuer for the new ticker at the old event
    /// must still answer nothing.
    /// </remarks>
    [SkippableFact]
    public async Task Continuity_does_not_back_date_the_survivor_key()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));
        var checkedAny = false;

        foreach (var claim in ProvenContinuity())
        {
            var vendorSymbol = claim.GetProperty("VendorSymbol").GetString()!;
            var renamed = claim.GetProperty("NewIdentifier").GetString()!;
            var transition = Date(claim.GetProperty("StatedTransitionDate").GetString()!);

            foreach (var date in claim.GetProperty("SplitEventDates").EnumerateArray()
                .Select(value => Date(value.GetString()!))
                .Where(date => date < transition))
            {
                checkedAny = true;

                // The issuer never said this ticker then, so the issuer claim answers nothing.
                var issuer = await resolver.ResolveAsync(
                    SecurityIdentifierKind.Ticker, renamed, SecEdgar, At(date));

                Assert.False(issuer.IsResolved, $"{renamed} must not resolve at {date:yyyy-MM-dd}");
                Assert.Equal(SecurityResolutionFailure.OutsideIdentifierValidity, issuer.Failure);

                // The vendor's own series does cover it, and that is the path the candidate takes.
                var vendor = await resolver.ResolveAsync(
                    SecurityIdentifierKind.VendorSymbol, vendorSymbol, EodhdEod, At(date));

                Assert.True(vendor.IsResolved, $"{vendorSymbol} must resolve through the vendor series");
            }
        }

        Assert.True(checkedAny, "no proven case carries an event before its transition");
    }

    /// <summary>The two sources never answer for one another.</summary>
    [SkippableFact]
    public async Task The_vendor_and_issuer_claims_stay_separate()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var claim in ProvenContinuity())
        {
            var vendorSymbol = claim.GetProperty("VendorSymbol").GetString()!;
            var renamed = claim.GetProperty("NewIdentifier").GetString()!;
            var asOf = At(Date(claim.GetProperty("NewIdentifierValidFrom").GetString()!));

            Assert.False((await resolver.ResolveAsync(
                SecurityIdentifierKind.Ticker, renamed, EodhdEod, asOf)).IsResolved);

            Assert.False((await resolver.ResolveAsync(
                SecurityIdentifierKind.VendorSymbol, vendorSymbol, SecEdgar, asOf)).IsResolved);
        }
    }

    // ---- idempotency and the full gate ------------------------------------------------------------

    /// <summary>A second cumulative run creates nothing, including the rename assertions.</summary>
    [SkippableFact]
    public async Task A_second_cumulative_run_creates_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = CumulativeProven();

        await MaterializeAsync(proven);

        await using (var first = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.Equal(proven.Count, await first.Set<Security>().CountAsync());
            Assert.Equal(
                proven.Sum(symbol => symbol.ExpectedIdentifiers),
                await first.Set<Security>().SelectMany(security => security.Identifiers).CountAsync());
        }

        var second = await MaterializeAsync(proven);

        Assert.All(second, result => Assert.Equal(MaterializationOutcome.AlreadyPresent, result.Outcome));

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(proven.Count, await after.Set<Security>().CountAsync());
        Assert.Equal(
            proven.Select(symbol => symbol.Cik).Distinct(StringComparer.Ordinal).Count(),
            await after.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
        Assert.Equal(
            proven.Sum(symbol => symbol.ExpectedIdentifiers),
            await after.Set<Security>().SelectMany(security => security.Identifiers).CountAsync());
    }

    /// <summary>All 95 candidates re-evaluated, and the gate moves by exactly what was proven.</summary>
    [SkippableFact]
    public async Task All_ninety_five_candidates_are_re_evaluated_after_continuity()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = CumulativeProven().ToDictionary(symbol => symbol.VendorSymbol, StringComparer.Ordinal);

        await MaterializeAsync(proven.Values);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));
        var corpus = Corpus();

        Assert.Equal(95, corpus.Count);

        var resolved = 0;
        var ambiguous = 0;
        var unresolved = 0;

        foreach (var (symbol, eventDate) in corpus)
        {
            var useVendor = !proven.TryGetValue(symbol, out var entry) || entry.HasVendorSeries;

            var resolution = useVendor
                ? await resolver.ResolveAsync(SecurityIdentifierKind.VendorSymbol, symbol, EodhdEod, At(eventDate))
                : await resolver.ResolveAsync(
                    SecurityIdentifierKind.Ticker,
                    entry!.IssuerClaims[0].Value,
                    SecEdgar,
                    At(eventDate));

            if (resolution.IsAmbiguous)
            {
                ambiguous++;
            }
            else if (resolution.IsResolved)
            {
                resolved++;
                Assert.True(proven.ContainsKey(symbol), symbol);
            }
            else
            {
                unresolved++;
                Assert.NotEqual(SecurityResolutionFailure.None, resolution.Failure);
            }
        }

        Assert.Equal(95, resolved + unresolved + ambiguous);
        Assert.Equal(0, ambiguous);

        // DOM-4B left 59 / 36 / 0. DOM-4C proves two renames carrying six candidates between them.
        Assert.Equal(65, resolved);
        Assert.Equal(30, unresolved);
    }

    /// <summary>The three refusals stay refused, and CLSDQ is not forced through.</summary>
    [SkippableFact]
    public async Task The_three_refusals_remain_unresolved()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var refused = Read(Dom4cEvidence).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("Outcome").GetString() != "ContinuityProven")
            .ToList();

        Assert.Equal(3, refused.Count);

        // CLSDQ is not a rename at all: no former name, no window, no request, and no continuity.
        var clsdq = refused.Single(claim => claim.GetProperty("VendorSymbol").GetString() == "CLSDQ.US");

        Assert.Equal("NoRelevantFiling", clsdq.GetProperty("Outcome").GetString());
        Assert.Equal(JsonValueKind.Null, clsdq.GetProperty("IssuerNameChangeBoundary").ValueKind);
        Assert.Empty(clsdq.GetProperty("Documents").EnumerateArray());

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var claim in refused)
        {
            // Nothing was asserted for any of them, and their candidates still resolve to nothing.
            // The quote lives inside ContinuityEvidence, so a refusal carries no evidence block at all
            // rather than a block with an empty quote in it.
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("ContinuityEvidence").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("StatedTransitionDate").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("OldIdentifierValidFrom").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("NewIdentifierValidFrom").ValueKind);

            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            foreach (var date in claim.GetProperty("SplitEventDates").EnumerateArray())
            {
                var resolution = await resolver.ResolveAsync(
                    SecurityIdentifierKind.VendorSymbol, symbol, EodhdEod, At(Date(date.GetString()!)));

                Assert.False(resolution.IsResolved, symbol);
            }
        }
    }

    private static DateTime At(DateOnly date) =>
        DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);
}
