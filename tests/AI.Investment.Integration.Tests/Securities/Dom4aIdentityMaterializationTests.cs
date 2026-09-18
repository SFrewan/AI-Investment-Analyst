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
/// DOM-4A end to end, in the tests database: issuer evidence to Security to point-in-time resolution.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What DOM-4A changes is the evidence, not the algorithm.</strong> Seventy-six split
/// candidates were unresolved because no held source said which INSTRUMENT a historical vendor symbol
/// denoted, and fifty-three of the fifty-eight symbols were stuck behind one refusal the identity
/// declaration makes on purpose: a CIK identifies a Company and never a Security, because one issuer
/// may register several classes. Re-running the resolver against the same evidence would have
/// produced the same seventy-six forever.
/// </para>
/// <para>
/// <strong>The evidence that moves them is the Section 12(b) cover table, read as inline XBRL.</strong>
/// <c>dei:Security12bTitle</c>, <c>dei:TradingSymbol</c> and <c>dei:SecurityExchangeName</c> are
/// tagged facts, and each sits under an XBRL context whose explicit member names which registered
/// class it describes. SHPW.US is the case that shows why that matters: its cover page states common
/// stock as SHPW and warrants as "SHPW WS" under two different members, so the vendor symbol binds to
/// one instrument and provably not the other. Nothing here is a fuzzy match on an issuer name or a
/// nearest symbol, which is what makes it admissible under DOM-4A §16.
/// </para>
/// <para>
/// <strong>Validity is two dated statements, never one.</strong> A cover page filed after the event
/// proves what the symbol meant then, not at the event - SHPW's five already-held documents identify
/// the instrument perfectly and every one postdates its split by nine months, and they also say
/// NASDAQ where the June 2023 filings say New York Stock Exchange. So an interval is accepted only
/// when the issuer stated the same class and symbol on a filing at or before the event and again at
/// or after it, and the interval is exactly those two dates.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class Dom4aIdentityMaterializationTests : IAsyncLifetime
{
    private const string EvidencePath = "declarations/security-identity-evidence-dom4a.json";
    private const string IdentityDeclarationPath = "declarations/security-identity-sample400-2021-2026-v2.json";

    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    private readonly PostgresFixture _fixture;

    public Dom4aIdentityMaterializationTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// One proven symbol, with everything needed to materialise and then resolve it.
    /// </summary>
    /// <remarks>
    /// <see cref="SeriesFirst"/> is null for a symbol the vendor never carried a price series for.
    /// SHPW.US is the one such case here, and it is the interesting one: with no series there is no
    /// vendor interval to bound a VendorSymbol assertion, so the only identifier it can carry is the
    /// issuer's own - which is the stronger authority anyway, and which DOM-4A is the first stage to
    /// have evidence for.
    /// </remarks>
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
        IReadOnlyList<DateOnly> EventDates)
    {
        /// <summary>The bare ticker the issuer stated, without the vendor's market suffix.</summary>
        public string IssuerTicker => VendorSymbol.EndsWith(".US", StringComparison.Ordinal)
            ? VendorSymbol[..^3]
            : VendorSymbol;

        public bool HasVendorSeries => SeriesFirst is not null;

        /// <summary>How many identifier assertions this symbol's evidence supports.</summary>
        public int ExpectedIdentifiers => HasVendorSeries ? 2 : 1;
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

    /// <summary>The IdentityProven claims, joined to the sealed declaration for their series extent.</summary>
    private static List<Proven> ProvenSymbols()
    {
        var proven = new List<Proven>();

        foreach (var claim in Read(EvidencePath).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("Outcome").GetString() == "IdentityProven"))
        {
            var identity = claim.GetProperty("InstrumentIdentity");

            // The series extent is carried on the claim itself, empty where the vendor never held a
            // series under this key. The declaration is not re-read for it here: a claim that had to
            // be joined back to another document to be usable would be an incomplete claim.
            var first = claim.GetProperty("VendorSeriesFirstBarDate").GetString();
            var last = claim.GetProperty("VendorSeriesLastBarDate").GetString();

            proven.Add(new Proven(
                claim.GetProperty("VendorSymbol").GetString()!,
                claim.GetProperty("Cik").GetString()!,
                claim.GetProperty("IssuerNameAtSeal").GetString()!,
                identity.GetProperty("Security12bTitle").GetString()!,
                identity.GetProperty("XbrlClassMember").GetString()!,
                Date(claim.GetProperty("IssuerStatedValidFrom").GetString()!),
                Date(claim.GetProperty("IssuerStatedValidTo").GetString()!),
                string.IsNullOrWhiteSpace(first) ? null : Date(first),
                string.IsNullOrWhiteSpace(last) ? null : Date(last),
                [.. claim.GetProperty("SplitEventDates").EnumerateArray().Select(date => Date(date.GetString()!))]));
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

    /// <summary>Materialises every proven symbol once, through the real path and the real seam.</summary>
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

                // A vendor assertion needs a vendor interval. Where no series exists there is nothing
                // to bound one with, so the plan proposes the Security alone and invents no interval.
                symbol.HasVendorSeries
                    ? IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                    : IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
                "DOM-4A: the issuer stated this instrument on dated filings either side of the event",
                symbol.SeriesFirst,
                symbol.SeriesLast,
                symbol.EventDates.Count);

            // The issuer statement travels as its own claim, with its own source and its own two
            // dated endpoints. It is never merged into the vendor assertion.
            var issuerStated = new IssuerStatedIdentifier(
                SecurityIdentifierKind.Ticker,
                symbol.IssuerTicker,
                symbol.ValidFrom,
                symbol.ValidTo,
                SecEdgar,
                symbol.Title,
                symbol.Member);

            results.Add(await materializer.MaterializeAsync(plan, symbol.IssuerName, [issuerStated]));
        }

        return results;
    }

    // ---- §20 materialisation -------------------------------------------------------------------

    /// <summary>Every proven symbol materialises, with both identifier claims and neither merged.</summary>
    [SkippableFact]
    public async Task Proven_identities_materialize_with_both_claims_kept_separate()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = ProvenSymbols();

        Assert.NotEmpty(proven);

        var results = await MaterializeAsync(proven);

        Assert.All(results, result => Assert.Equal(MaterializationOutcome.Created, result.Outcome));

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var securities = await reader.Set<Security>().Include(security => security.Identifiers).ToListAsync();

        Assert.Equal(proven.Count, securities.Count);

        foreach (var symbol in proven)
        {
            var vendor = securities
                .SelectMany(security => security.Identifiers)
                .Where(identifier => identifier.Kind == SecurityIdentifierKind.VendorSymbol
                    && identifier.Value == symbol.VendorSymbol)
                .ToList();

            if (symbol.HasVendorSeries)
            {
                Assert.Single(vendor);
                Assert.Equal(EodhdEod, vendor[0].SourceId);
                Assert.Equal(symbol.SeriesFirst, vendor[0].ValidFrom);
                Assert.Equal(symbol.SeriesLast, vendor[0].ValidTo);
            }
            else
            {
                // No series, so no interval, so no assertion. Not an empty one, and not a guessed one.
                Assert.Empty(vendor);
            }

            var issuer = securities
                .SelectMany(security => security.Identifiers)
                .Where(identifier => identifier.Kind == SecurityIdentifierKind.Ticker
                    && identifier.Value == symbol.IssuerTicker)
                .ToList();

            Assert.Single(issuer);
            Assert.Equal(SecEdgar, issuer[0].SourceId);

            // The interval is the two dates the issuer actually stated it on. Not the series extent,
            // not the acquisition window, and not open-ended.
            Assert.Equal(symbol.ValidFrom, issuer[0].ValidFrom);
            Assert.Equal(symbol.ValidTo, issuer[0].ValidTo);
            Assert.NotNull(issuer[0].ValidTo);
        }

        // One Company per CIK, and no Listing or Venue was invented for any of them.
        Assert.Equal(
            proven.Select(symbol => symbol.Cik).Distinct(StringComparer.Ordinal).Count(),
            await reader.Set<AI.Investment.Domain.Companies.Company>().CountAsync());

        Assert.Equal(0, await reader.Set<Listing>().CountAsync());
    }

    // ---- §21 idempotency -----------------------------------------------------------------------

    /// <summary>A second identical run creates nothing and overwrites nothing.</summary>
    [SkippableFact]
    public async Task A_second_run_creates_no_additional_identity()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = ProvenSymbols();

        await MaterializeAsync(proven);

        await using (var reader = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.Equal(proven.Count, await reader.Set<Security>().CountAsync());
        }

        var second = await MaterializeAsync(proven);

        Assert.All(
            second,
            result => Assert.Equal(MaterializationOutcome.AlreadyPresent, result.Outcome));

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(proven.Count, await after.Set<Security>().CountAsync());

        Assert.Equal(
            proven.Sum(symbol => symbol.ExpectedIdentifiers),
            await after.Set<Security>().SelectMany(security => security.Identifiers).CountAsync());
    }

    // ---- §22 point-in-time resolution ----------------------------------------------------------

    /// <summary>
    /// Every split event of every proven symbol resolves, as at its own event date.
    /// </summary>
    /// <remarks>
    /// Resolved through <see cref="SecurityResolver"/> - the same resolver corporate-action landing
    /// uses - and as at the event, never as at today. The assertion that the event falls inside the
    /// issuer-stated interval is the point: a symbol that resolves only because it is the current
    /// mapping would pass a resolver call and fail this.
    /// </remarks>
    [SkippableFact]
    public async Task Every_proven_split_event_resolves_as_at_its_own_event_date()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = ProvenSymbols();

        await MaterializeAsync(proven);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));
        var resolved = 0;

        foreach (var symbol in proven)
        {
            foreach (var eventDate in symbol.EventDates)
            {
                var asOf = DateTime.SpecifyKind(eventDate.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

                // Whichever claim the evidence supports answers. A symbol the vendor never
                // carried has only the issuer's statement, and that is the better authority anyway.
                var resolution = symbol.HasVendorSeries
                    ? await resolver.ResolveAsync(
                        SecurityIdentifierKind.VendorSymbol,
                        symbol.VendorSymbol,
                        EodhdEod,
                        asOf)
                    : await resolver.ResolveAsync(
                        SecurityIdentifierKind.Ticker,
                        symbol.IssuerTicker,
                        SecEdgar,
                        asOf);

                Assert.True(resolution.IsResolved, $"{symbol.VendorSymbol} @ {eventDate:yyyy-MM-dd}: {resolution.Failure}");
                Assert.False(resolution.IsAmbiguous);

                // And the issuer's own statement brackets the event, which is what makes the
                // resolution historical rather than a present-day mapping.
                Assert.InRange(eventDate, symbol.ValidFrom, symbol.ValidTo);

                resolved++;
            }
        }

        Assert.Equal(proven.Sum(symbol => symbol.EventDates.Count), resolved);
    }

    /// <summary>A date before the issuer-stated interval does not resolve against that claim.</summary>
    [SkippableFact]
    public async Task A_date_before_the_issuer_stated_interval_does_not_resolve_against_it()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = ProvenSymbols();

        await MaterializeAsync(proven);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var symbol in proven)
        {
            var before = symbol.ValidFrom.AddDays(-1);

            var resolution = await resolver.ResolveAsync(
                SecurityIdentifierKind.Ticker,
                symbol.IssuerTicker,
                SecEdgar,
                DateTime.SpecifyKind(before.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc));

            Assert.False(
                resolution.IsResolved,
                $"{symbol.VendorSymbol}: the issuer had not stated this symbol on {before:yyyy-MM-dd}");

            Assert.Equal(SecurityResolutionFailure.OutsideIdentifierValidity, resolution.Failure);
        }
    }

    /// <summary>A date after the issuer-stated interval does not resolve against that claim either.</summary>
    [SkippableFact]
    public async Task A_date_after_the_issuer_stated_interval_does_not_resolve_against_it()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = ProvenSymbols();

        await MaterializeAsync(proven);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var symbol in proven)
        {
            var after = symbol.ValidTo.AddDays(1);

            var resolution = await resolver.ResolveAsync(
                SecurityIdentifierKind.Ticker,
                symbol.IssuerTicker,
                SecEdgar,
                DateTime.SpecifyKind(after.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc));

            Assert.False(resolution.IsResolved, symbol.VendorSymbol);
            Assert.Equal(SecurityResolutionFailure.OutsideIdentifierValidity, resolution.Failure);
        }
    }

    /// <summary>The issuer's claim and the vendor's claim never answer for one another.</summary>
    [SkippableFact]
    public async Task The_issuer_claim_and_the_vendor_claim_are_not_interchangeable()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var proven = ProvenSymbols();

        await MaterializeAsync(proven);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));
        var symbol = proven[0];
        var asOf = DateTime.SpecifyKind(symbol.ValidFrom.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

        // The issuer's ticker, asked of the vendor.
        var wrongSource = await resolver.ResolveAsync(
            SecurityIdentifierKind.Ticker,
            symbol.IssuerTicker,
            EodhdEod,
            asOf);

        Assert.False(wrongSource.IsResolved);

        // The vendor's key, asked of the issuer.
        var wrongKey = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol,
            symbol.VendorSymbol,
            SecEdgar,
            asOf);

        Assert.False(wrongKey.IsResolved);
    }
}
