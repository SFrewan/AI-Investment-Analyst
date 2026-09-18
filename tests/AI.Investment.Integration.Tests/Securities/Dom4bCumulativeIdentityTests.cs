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
/// The cumulative identity base — DOM-3A, DOM-4A and DOM-4B together — against all 95 split candidates.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Everything is rebuilt from declarations, never from whatever a previous fixture left
/// behind.</strong> The three stages built their evidence separately and a test that assumed prior
/// rows survived would pass or fail on test ordering rather than on evidence.
/// </para>
/// <para>
/// <strong>The corpus is 95 and stays 95.</strong> Each candidate is resolved as at its own event
/// date through the resolver corporate-action landing uses, and every unresolved one carries a named
/// reason. A symbol may resolve some of its events and not others, which is why resolution is decided
/// per candidate and never per symbol.
/// </para>
/// <para>
/// <strong>Five symbols resolve to a name the vendor no longer uses.</strong> SNDA.US, DVLT.US,
/// BGDE.US, CLSDQ.US and LGMK.US are renames: the issuer stated CSU, WISA, MIGI, CLSD and NXTD on
/// dated filings either side of their events, and the vendor key is the later name carried backwards
/// over the whole series. They stay unresolved, because a rename is not evidence that two symbols
/// denote one security — it is the question continuity evidence would have to answer.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class Dom4bCumulativeIdentityTests : IAsyncLifetime
{
    private const string Dom4aEvidence = "declarations/security-identity-evidence-dom4a.json";
    private const string Dom4bEvidence = "declarations/security-identity-evidence-dom4b.json";
    private const string IdentityDeclaration = "declarations/security-identity-sample400-2021-2026-v2.json";
    private const string SplitCorpus = "declarations/split-candidate-corpus-2021-2026.json";

    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    private readonly PostgresFixture _fixture;

    public Dom4bCumulativeIdentityTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>One instrument the cumulative evidence base supports materialising.</summary>
    private sealed record Proven(
        string VendorSymbol,
        string Cik,
        string IssuerName,
        string Title,
        string Member,
        DateOnly ValidFrom,
        DateOnly ValidTo,
        DateOnly? SeriesFirst,
        DateOnly? SeriesLast,
        string Stage)
    {
        public string IssuerTicker => VendorSymbol.EndsWith(".US", StringComparison.Ordinal)
            ? VendorSymbol[..^3]
            : VendorSymbol;

        public bool HasVendorSeries => SeriesFirst is not null;

        /// <summary>Whether this symbol's evidence includes a dated issuer statement.</summary>
        /// <remarks>
        /// DOM-3A's members have an issuer-stated identity and no date for it, which is why the
        /// declaration refused to persist a Ticker assertion for them. They carry the vendor claim
        /// alone; only the two issuer-evidenced stages carry both.
        /// </remarks>
        public bool HasIssuerInterval => Stage != "DOM-3A";

        public int ExpectedIdentifiers => (HasVendorSeries ? 1 : 0) + (HasIssuerInterval ? 1 : 0);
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

    /// <summary>The 95 historical split candidates, read from the sealed corpus.</summary>
    private static List<(string Symbol, DateOnly EventDate)> Corpus() =>
        [.. Read(SplitCorpus).GetProperty("Candidates").EnumerateArray()
            .Select(entry => (
                entry.GetProperty("VendorSymbol").GetString()!,
                Date(entry.GetProperty("EventDate").GetString()!)))];

    /// <summary>
    /// Every instrument the cumulative evidence base proves, from DOM-3A, DOM-4A and DOM-4B together.
    /// </summary>
    private static List<Proven> CumulativeProven()
    {
        var proven = new List<Proven>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Only symbols the corpus actually carries. The sealed declaration accepts 76 members on
        // DOM-3A's standard, but 61 of them carry no split candidate, and materialising them would be
        // building identity for questions nobody asked.
        var corpus = Corpus().Select(entry => entry.Symbol).ToHashSet(StringComparer.Ordinal);

        // DOM-4A and DOM-4B: issuer-stated instrument identity with a dated interval.
        foreach (var (relative, stage) in new[] { (Dom4aEvidence, "DOM-4A"), (Dom4bEvidence, "DOM-4B") })
        {
            foreach (var claim in Read(relative).GetProperty("Claims").EnumerateArray()
                .Where(claim => claim.GetProperty("Outcome").GetString()
                    is "IdentityProven" or "PartiallyProvenSomeEvents"))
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
                    identity.GetProperty("Security12bTitle").GetString()!,
                    identity.GetProperty("XbrlClassMember").GetString()!,
                    Date(claim.GetProperty("IssuerStatedValidFrom").GetString()!),
                    Date(claim.GetProperty("IssuerStatedValidTo").GetString()!),
                    string.IsNullOrWhiteSpace(first) ? null : Date(first),
                    string.IsNullOrWhiteSpace(last) ? null : Date(last),
                    stage));
            }
        }

        // DOM-3A: members whose issuer-stated identity and vendor series the sealed declaration
        // already accepted. No issuer interval was ever evidenced for these, so they carry the vendor
        // assertion alone - which is exactly what DOM-3A materialised and what resolves their events.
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
                member.GetProperty("SecurityIdentifierEvidence").GetProperty("SecurityTitleObserved").GetString() ?? "equity",
                string.Empty,
                DateOnly.MinValue,
                DateOnly.MinValue,
                Date(series.GetProperty("SeriesFirstBarDate").GetString()!),
                Date(series.GetProperty("SeriesLastBarDate").GetString()!),
                "DOM-3A"));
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

            // Only the issuer-evidenced stages carry a dated issuer statement. DOM-3A's members have
            // an issuer-stated identity but no interval for it, and none is invented here.
            IssuerStatedIdentifier? issuerStated = symbol.Stage == "DOM-3A"
                ? null
                : new IssuerStatedIdentifier(
                    SecurityIdentifierKind.Ticker,
                    symbol.IssuerTicker,
                    symbol.ValidFrom,
                    symbol.ValidTo,
                    SecEdgar,
                    symbol.Title,
                    symbol.Member);

            results.Add(await materializer.MaterializeAsync(
                plan,
                symbol.IssuerName,
                issuerStated is null ? [] : [issuerStated]));
        }

        return results;
    }

    // ---- §25/§26 cumulative materialisation -----------------------------------------------------

    /// <summary>The whole evidence base materialises, and nothing is fabricated alongside it.</summary>
    [SkippableFact]
    public async Task The_cumulative_evidence_base_materializes()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = CumulativeProven();

        Assert.NotEmpty(proven);

        var results = await MaterializeAsync(proven);

        Assert.All(results, result => Assert.Equal(MaterializationOutcome.Created, result.Outcome));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(proven.Count, await reader.Set<Security>().CountAsync());

        Assert.Equal(
            proven.Select(symbol => symbol.Cik).Distinct(StringComparer.Ordinal).Count(),
            await reader.Set<AI.Investment.Domain.Companies.Company>().CountAsync());

        Assert.Equal(
            proven.Sum(symbol => symbol.ExpectedIdentifiers),
            await reader.Set<Security>().SelectMany(security => security.Identifiers).CountAsync());

        // Nothing invented: no Listing and no Venue is evidenced by any of this.
        Assert.Equal(0, await reader.Set<Listing>().CountAsync());
    }

    // ---- §27 idempotency --------------------------------------------------------------------------

    /// <summary>A second cumulative run creates nothing and overwrites nothing.</summary>
    [SkippableFact]
    public async Task A_second_cumulative_run_creates_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = CumulativeProven();

        await MaterializeAsync(proven);

        await using (var first = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.Equal(proven.Count, await first.Set<Security>().CountAsync());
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

    // ---- §28/§29/§30 the complete resolution gate -------------------------------------------------

    /// <summary>
    /// All 95 candidates are re-evaluated as at their own event dates, and every one is accounted for.
    /// </summary>
    [SkippableFact]
    public async Task All_ninety_five_candidates_are_resolved_or_refused_with_a_reason()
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
            var asOf = DateTime.SpecifyKind(eventDate.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

            // The split candidate is keyed by the VENDOR symbol, so that is what is asked. A symbol
            // with no vendor series is asked of the issuer instead, because that is the only claim
            // its evidence supports - and the difference is recorded rather than blurred.
            var useVendor = !proven.TryGetValue(symbol, out var entry) || entry.HasVendorSeries;

            var resolution = useVendor
                ? await resolver.ResolveAsync(SecurityIdentifierKind.VendorSymbol, symbol, EodhdEod, asOf)
                : await resolver.ResolveAsync(SecurityIdentifierKind.Ticker, entry!.IssuerTicker, SecEdgar, asOf);

            if (resolution.IsAmbiguous)
            {
                ambiguous++;
            }
            else if (resolution.IsResolved)
            {
                resolved++;

                // Whatever resolved must be an instrument the evidence names, as at this event.
                Assert.True(proven.ContainsKey(symbol), symbol);

                // And where the issuer dated its statement, the event falls inside it.
                if (proven[symbol].Stage != "DOM-3A")
                {
                    Assert.InRange(eventDate, proven[symbol].ValidFrom, proven[symbol].ValidTo);
                }
            }
            else
            {
                unresolved++;

                // A refusal always names its reason; there is no silent null.
                Assert.NotEqual(SecurityResolutionFailure.None, resolution.Failure);
            }
        }

        Assert.Equal(95, resolved + unresolved + ambiguous);
        Assert.Equal(0, ambiguous);

        // The measured gate, pinned: 59 of 95 resolve on the cumulative evidence base.
        Assert.Equal(59, resolved);
        Assert.Equal(36, unresolved);
    }

    /// <summary>
    /// A rename is refused rather than bridged: the vendor key resolves to nothing at the event.
    /// </summary>
    /// <remarks>
    /// The five are the interesting failures. Their issuers stated a different symbol on dated filings
    /// either side of the event, so the vendor key is a later name carried backwards. Attaching the
    /// split anyway would be an inference from a symbol nobody used at the time.
    /// </remarks>
    [SkippableFact]
    public async Task A_vendor_key_that_postdates_the_issuer_statement_resolves_to_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var renames = Read(Dom4bEvidence).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("RefusalDetail").ValueKind != JsonValueKind.Null
                && claim.GetProperty("RefusalDetail").GetString() == "VendorSymbolNotIssuerStatedAtEvent")
            .ToList();

        Assert.Equal(5, renames.Count);

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var claim in renames)
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;
            var stated = claim.GetProperty("IssuerStatedSymbolAtAnchors").GetString()!;

            // The issuer's symbol is a real, different one - not blank, and not the vendor key.
            Assert.NotEmpty(stated);
            Assert.NotEqual(symbol[..^3], stated);

            foreach (var date in claim.GetProperty("SplitEventDates").EnumerateArray())
            {
                var asOf = DateTime.SpecifyKind(
                    Date(date.GetString()!).ToDateTime(new TimeOnly(20, 0)),
                    DateTimeKind.Utc);

                var resolution = await resolver.ResolveAsync(
                    SecurityIdentifierKind.VendorSymbol,
                    symbol,
                    EodhdEod,
                    asOf);

                Assert.False(resolution.IsResolved, $"{symbol} must not resolve: the issuer said {stated}");
            }
        }
    }

    /// <summary>The issuer's claim and the vendor's claim never answer for one another.</summary>
    [SkippableFact]
    public async Task The_issuer_claim_and_the_vendor_claim_stay_separate()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = CumulativeProven().Where(symbol => symbol.Stage != "DOM-3A").ToList();

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var symbol in proven.Take(10))
        {
            var asOf = DateTime.SpecifyKind(symbol.ValidFrom.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

            Assert.False((await resolver.ResolveAsync(
                SecurityIdentifierKind.Ticker, symbol.IssuerTicker, EodhdEod, asOf)).IsResolved);

            Assert.False((await resolver.ResolveAsync(
                SecurityIdentifierKind.VendorSymbol, symbol.VendorSymbol, SecEdgar, asOf)).IsResolved);
        }
    }

    /// <summary>A date outside the issuer's dated statements does not resolve against them.</summary>
    [SkippableFact]
    public async Task A_date_outside_the_issuer_interval_does_not_resolve()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = CumulativeProven().Where(symbol => symbol.Stage != "DOM-3A").ToList();

        await MaterializeAsync(CumulativeProven());

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var symbol in proven)
        {
            foreach (var outside in new[] { symbol.ValidFrom.AddDays(-1), symbol.ValidTo.AddDays(1) })
            {
                var resolution = await resolver.ResolveAsync(
                    SecurityIdentifierKind.Ticker,
                    symbol.IssuerTicker,
                    SecEdgar,
                    DateTime.SpecifyKind(outside.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc));

                Assert.False(resolution.IsResolved, $"{symbol.VendorSymbol} @ {outside:yyyy-MM-dd}");
                Assert.Equal(SecurityResolutionFailure.OutsideIdentifierValidity, resolution.Failure);
            }
        }
    }
}
