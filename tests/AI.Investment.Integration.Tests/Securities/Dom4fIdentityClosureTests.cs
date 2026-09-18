using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.Investment.Integration.Tests.Securities;

/// <summary>
/// DOM-4F: the Gate 6-relevant identity gap, re-derived, closed where the evidence allows, and re-measured.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two coverage questions, never one.</strong> The global corpus is 95 candidates; the sealed
/// 400-member universe holds 91 of them. A stage that reported only the global number would make the
/// Gate 6 cutover look further away than it is, and one that reported only the sealed number would
/// retire an identity debt nobody paid. Both are computed here and both are asserted.
/// </para>
/// <para>
/// <strong>The gate is re-derived through the production resolver.</strong> Before and after, over all
/// 95 candidates, against the cumulative evidence of DOM-3A, DOM-4A, DOM-4B, DOM-4C and - after - DOM-4F.
/// No number is read from a declaration and then asserted against itself.
/// </para>
/// <para>
/// <strong>Resolution stays event-specific.</strong> DOM-4F's members carry the issuer's ticker over
/// the interval their two anchors bound and no vendor identifier at all, so a member with three split
/// events and one proven interval resolves exactly the events that interval covers.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class Dom4fIdentityClosureTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    private readonly PostgresFixture _fixture;

    public Dom4fIdentityClosureTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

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

    /// <summary>Materialises an identity set through the real seam. No direct EF write anywhere.</summary>
    private async Task<int> MaterializeAsync(IEnumerable<Dom4dIdentity> identities)
    {
        var materialised = 0;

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

            var result = await materializer.MaterializeAsync(plan, identity.IssuerName, identity.IssuerClaims);

            if (result.Outcome == MaterializationOutcome.Created)
            {
                materialised++;
            }
        }

        return materialised;
    }

    /// <summary>The identity gate over all 95 candidates, through the production resolver.</summary>
    private async Task<(List<string> Resolved, List<string> Unresolved)> GateAsync(IReadOnlyList<Dom4dIdentity> identities)
    {
        var bySymbol = identities.ToDictionary(entry => entry.VendorSymbol, StringComparer.Ordinal);

        var resolved = new List<string>();
        var unresolved = new List<string>();

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var (symbol, eventDate) in Dom4dLandingSet.Corpus())
        {
            var key = Dom4dLandingSet.Key(symbol, eventDate);

            if (!bySymbol.TryGetValue(symbol, out var identity))
            {
                unresolved.Add(key);

                continue;
            }

            var (kind, value, source) = identity.ResolutionPath;
            var resolution = await resolver.ResolveAsync(kind, value, source, Dom4dLandingSet.PublishedAt(eventDate));

            (resolution.IsResolved ? resolved : unresolved).Add(key);
        }

        return (resolved, unresolved);
    }

    // ---- §2-§4 the baseline, and the two coverage questions ----------------------------------------

    /// <summary>The pre-DOM-4F gate is 65/30/0, re-derived rather than read.</summary>
    [SkippableFact]
    public async Task The_global_identity_baseline_is_sixty_five_of_ninety_five()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: false);

        await MaterializeAsync(identities);

        var (resolved, unresolved) = await GateAsync(identities);

        Assert.Equal(65, resolved.Count);
        Assert.Equal(30, unresolved.Count);
        Assert.Equal(95, resolved.Count + unresolved.Count);
        Assert.Empty(resolved.Intersect(unresolved, StringComparer.Ordinal));
    }

    /// <summary>
    /// The sealed universe holds 91 of the 95, and the four outside it are named.
    /// </summary>
    /// <remarks>
    /// The membership rule is the universe's own, and the join is by symbol. The four outside are not
    /// DOM-4F targets and their identity debt is not retired by being out of scope - it simply does not
    /// block the sealed-400 Gate 6 question.
    /// </remarks>
    [Fact]
    public void The_sealed_universe_holds_ninety_one_of_the_ninety_five()
    {
        var universe = Dom4dLandingSet.SealedUniverse();
        var corpus = Dom4dLandingSet.Corpus();

        var inside = corpus.Where(entry => universe.ContainsKey(entry.Symbol)).ToList();
        var outside = corpus.Where(entry => !universe.ContainsKey(entry.Symbol)).ToList();

        Assert.Equal(91, inside.Count);
        Assert.Equal(4, outside.Count);

        Assert.Equal(
            ["AMZN.US", "GOOGL.US", "NVDA.US", "TSLA.US"],
            outside.Select(entry => entry.Symbol).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    /// <summary>The Gate 6-relevant gap is 26 candidates across 16 members, derived from the join.</summary>
    [SkippableFact]
    public async Task The_gate_six_relevant_gap_is_twenty_six_candidates_across_sixteen_members()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: false);

        await MaterializeAsync(identities);

        var (_, unresolved) = await GateAsync(identities);
        var universe = Dom4dLandingSet.SealedUniverse();

        var inside = unresolved.Where(key => universe.ContainsKey(key.Split('|')[0])).ToList();
        var outside = unresolved.Where(key => !universe.ContainsKey(key.Split('|')[0])).ToList();

        Assert.Equal(26, inside.Count);
        Assert.Equal(4, outside.Count);
        Assert.Equal(16, inside.Select(key => key.Split('|')[0]).Distinct(StringComparer.Ordinal).Count());
    }

    // ---- §27-§31 materialisation, idempotency and re-evaluation ------------------------------------

    /// <summary>
    /// DOM-4F's identities materialise through the seam, and the gate moves by exactly what was proven.
    /// </summary>
    [SkippableFact]
    public async Task The_gate_moves_by_exactly_the_candidates_dom4f_proved()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var before = Dom4dLandingSet.CumulativeIdentity(includeDom4f: false);

        await MaterializeAsync(before);

        var (resolvedBefore, unresolvedBefore) = await GateAsync(before);

        Assert.Equal(65, resolvedBefore.Count);

        var after = Dom4dLandingSet.CumulativeIdentity(includeDom4f: true);

        await MaterializeAsync(after);

        var (resolvedAfter, unresolvedAfter) = await GateAsync(after);

        var newly = resolvedAfter.Except(resolvedBefore, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        // Every newly resolved candidate is one the declaration says DOM-4F proved, and no other.
        Assert.Equal(DeclaredlyProven(), newly);

        Assert.Equal(resolvedBefore.Count + newly.Count, resolvedAfter.Count);
        Assert.Equal(unresolvedBefore.Count - newly.Count, unresolvedAfter.Count);
        Assert.Equal(95, resolvedAfter.Count + unresolvedAfter.Count);

        // Nothing that resolved before stopped resolving.
        Assert.Empty(resolvedBefore.Except(resolvedAfter, StringComparer.Ordinal));
    }

    /// <summary>
    /// A member with one proven interval resolves the events it covers and refuses the rest.
    /// </summary>
    /// <remarks>
    /// AIMD is the case: three split candidates, and an issuer statement bracketing only the later two.
    /// The 2022 event predates the issuer's first Section 12(b) cover table, and widening the interval
    /// to reach it would assert something no filing states.
    /// </remarks>
    [SkippableFact]
    public async Task A_proven_interval_resolves_only_the_events_it_covers()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: true);

        await MaterializeAsync(identities);

        var (resolved, unresolved) = await GateAsync(identities);

        Assert.Contains("AIMD.US|2023-12-14", resolved);
        Assert.Contains("AIMD.US|2025-06-30", resolved);
        Assert.Contains("AIMD.US|2022-08-09", unresolved);
    }

    /// <summary>§29: the cumulative materialisation is idempotent, and a second run creates nothing.</summary>
    [SkippableFact]
    public async Task The_cumulative_materialization_is_idempotent()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var identities = Dom4dLandingSet.CumulativeIdentity(includeDom4f: true);

        await MaterializeAsync(identities);

        int companies;
        int securities;
        int identifiers;

        await using (var before = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            companies = await before.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securities = await before.Set<Security>().CountAsync();
            identifiers = await before.Set<Security>().SelectMany(security => security.Identifiers).CountAsync();
        }

        var created = await MaterializeAsync(identities);

        Assert.Equal(0, created);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(companies, await after.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
        Assert.Equal(securities, await after.Set<Security>().CountAsync());
        Assert.Equal(identifiers, await after.Set<Security>().SelectMany(s => s.Identifiers).CountAsync());

        // §28: no Listing or Venue is fabricated by identity materialisation.
        Assert.Equal(0, await after.Set<Listing>().CountAsync());
    }

    /// <summary>
    /// §28: vendor and issuer provenance stay apart on the identifiers DOM-4F writes.
    /// </summary>
    [SkippableFact]
    public async Task Dom4f_identifiers_are_issuer_stated_and_carry_no_vendor_claim()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var dom4f = Dom4dLandingSet.Dom4fIdentities();

        Assert.NotEmpty(dom4f);

        await MaterializeAsync(Dom4dLandingSet.CumulativeIdentity(includeDom4f: true));

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        var resolver = new SecurityResolver(new SecurityRepository(context));

        foreach (var identity in dom4f)
        {
            var claim = identity.IssuerClaims[0];

            // The issuer's own ticker resolves over the interval its anchors bound.
            var viaIssuer = await resolver.ResolveAsync(
                SecurityIdentifierKind.Ticker,
                claim.Value,
                Dom4dLandingSet.SecEdgar,
                Dom4dLandingSet.PublishedAt(claim.ValidFrom));

            Assert.True(viaIssuer.IsResolved, identity.VendorSymbol);

            // No vendor identifier was fabricated to make it land.
            var viaVendor = await resolver.ResolveAsync(
                SecurityIdentifierKind.VendorSymbol,
                identity.VendorSymbol,
                Dom4dLandingSet.EodhdEod,
                Dom4dLandingSet.PublishedAt(claim.ValidFrom));

            Assert.False(viaVendor.IsResolved, identity.VendorSymbol);

            // And nothing is asserted outside the interval the two anchors bound.
            var beforeInterval = await resolver.ResolveAsync(
                SecurityIdentifierKind.Ticker,
                claim.Value,
                Dom4dLandingSet.SecEdgar,
                Dom4dLandingSet.PublishedAt(claim.ValidFrom.AddDays(-1)));

            Assert.False(beforeInterval.IsResolved, identity.VendorSymbol);
        }
    }

    /// <summary>§32: DOM-4F lands no CorporateAction. Identity first.</summary>
    [SkippableFact]
    public async Task No_corporate_action_is_landed_by_this_stage()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await MaterializeAsync(Dom4dLandingSet.CumulativeIdentity(includeDom4f: true));

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(0, await context.Set<AI.Investment.Domain.CorporateActions.CorporateAction>().CountAsync());
    }

    /// <summary>The candidates the DOM-4F declaration says it proved, as corpus keys.</summary>
    private static List<string> DeclaredlyProven()
    {
        var proven = new List<string>();

        foreach (var claim in Dom4dLandingSet.Read(Dom4dLandingSet.Dom4fEvidence).GetProperty("Claims").EnumerateArray())
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            foreach (var date in claim.GetProperty("ResolvedEventDates").EnumerateArray())
            {
                proven.Add(string.Create(CultureInfo.InvariantCulture, $"{symbol}|{date.GetString()}"));
            }
        }

        return [.. proven.Order(StringComparer.Ordinal)];
    }
}
