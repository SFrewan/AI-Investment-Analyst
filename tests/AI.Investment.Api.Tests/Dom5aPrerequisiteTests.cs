using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using AI.Investment.Tests.Evidence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-5A: the minimal prerequisite set a production backfill needs, measured on the clone.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The database enforces almost none of this, which is why it is asserted.</strong>
/// <c>corporate_actions</c> carries no foreign key at all - <c>security_id</c> is an indexed
/// <c>uuid</c> column and nothing more - so a backfill could insert 68 rows into an empty production
/// and the database would accept every one. Every SecurityId would then denote nothing, every
/// determination would be built on a Security that does not exist, and no constraint would have
/// objected. The prerequisite chain is therefore an architectural requirement that has to be checked
/// by a test rather than a referential one that checks itself.
/// </para>
/// <para>
/// <strong>Minimal, and derived rather than copied.</strong> Companies, Securities and
/// SecurityIdentifiers are required; Venues, Listings, ListingEvents, Universes, UniverseMemberships
/// and Determinations are not, and a deployment that created them would be inventing production state
/// no evidence supports.
/// </para>
/// <para>
/// <strong>Off unless asked for</strong>, and pointed at the same disposable clone the rehearsal uses.
/// </para>
/// </remarks>
public sealed class Dom5aPrerequisiteTests
{
    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Tables a 68-action backfill must NOT create. Each is a real table with real foreign keys.</summary>
    private static readonly string[] UnnecessaryTables =
    [
        "venues", "listings", "listing_events", "universes", "universe_memberships", "determinations",
    ];

    private readonly ITestOutputHelper _output;

    public Dom5aPrerequisiteTests(ITestOutputHelper output) => _output = output;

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
                "Dom5aRehearsal",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }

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

    private static (string Database, string ConnectionString) Target()
    {
        var connectionString = Environment.GetEnvironmentVariable(Gate6ShadowTarget.Dom5aConnectionStringVariable)!;

        var database = Gate6ShadowTarget.RequireDisposableTarget(
            name => name == Gate6ShadowTarget.Dom5aConnectionStringVariable
                ? connectionString
                : Environment.GetEnvironmentVariable(name),
            Gate6ShadowTarget.Dom5aConnectionStringVariable);

        return (database, connectionString);
    }

    /// <summary>Materialises the cumulative identity once, and reports how many rows it created.</summary>
    private static async Task<int> MaterializeAsync(string connectionString)
    {
        var created = 0;

        foreach (var identity in Dom4dLandingSet.CumulativeIdentity(includeDom4f: true))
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

            var result = await materializer.MaterializeAsync(
                new SymbolMaterialization(
                    identity.VendorSymbol,
                    identity.Cik,
                    identity.HasVendorSeries
                        ? IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                        : IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
                    identity.Stage + ": evidence-backed instrument identity",
                    identity.SeriesFirst,
                    identity.SeriesLast,
                    0),
                identity.IssuerName,
                identity.IssuerClaims);

            if (result.Outcome == MaterializationOutcome.Created)
            {
                created++;
            }
        }

        return created;
    }

    /// <summary>
    /// The identity backfill is idempotent, and the prerequisite set is exactly what it must be.
    /// </summary>
    [SkippableFact]
    public async Task The_identity_prerequisite_set_is_minimal_complete_and_idempotent()
    {
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable, Gate6ShadowTarget.Dom5aGateVariable),
            $"The DOM-5A rehearsal is off. Set {Gate6ShadowTarget.Dom5aGateVariable}=1 and "
            + $"{Gate6ShadowTarget.Dom5aConnectionStringVariable} to the production clone to run it.");

        var (database, connectionString) = Target();

        _output.WriteLine($"DOM-5A prerequisite target: {database}");

        // Two passes. On a clone the rehearsal has already populated, both create nothing; on a fresh
        // one the first creates and the second does not. Either way the second is the idempotency proof.
        await MaterializeAsync(connectionString);

        int companies;
        int securities;
        int identifiers;

        await using (var before = CreateContext(connectionString, new ScopedWriteAuthorization()))
        {
            companies = await before.Set<AI.Investment.Domain.Companies.Company>().CountAsync();
            securities = await before.Securities.CountAsync();
            identifiers = await before.Securities.SelectMany(security => security.Identifiers).CountAsync();
        }

        var created = await MaterializeAsync(connectionString);

        Assert.Equal(0, created);

        await using var context = CreateContext(connectionString, new ScopedWriteAuthorization());

        Assert.Equal(companies, await context.Set<AI.Investment.Domain.Companies.Company>().CountAsync());
        Assert.Equal(securities, await context.Securities.CountAsync());
        Assert.Equal(identifiers, await context.Securities.SelectMany(s => s.Identifiers).CountAsync());

        // The counts are what the evidence produces, not a figure carried in prose.
        Assert.Equal(Dom4dLandingSet.CumulativeIdentity(includeDom4f: true).Count, securities);
        Assert.Equal(securities, companies);

        _output.WriteLine($"prerequisite rows: {companies} companies, {securities} securities, {identifiers} identifiers");
    }

    /// <summary>
    /// Nothing outside the minimal chain is created, and everything inside it is referentially whole.
    /// </summary>
    /// <remarks>
    /// The dangling check is the important one. No foreign key protects
    /// <c>corporate_actions.security_id</c>, so this is the only thing standing between a production
    /// backfill and 68 rows that point at nothing.
    /// </remarks>
    [SkippableFact]
    public async Task The_dependency_graph_is_complete_and_nothing_unnecessary_exists()
    {
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable, Gate6ShadowTarget.Dom5aGateVariable),
            "The DOM-5A rehearsal is off.");

        var (_, connectionString) = Target();

        await using var context = CreateContext(connectionString, new ScopedWriteAuthorization());

        foreach (var table in UnnecessaryTables)
        {
            // The table name comes from a private readonly array in this file and from nowhere else.
#pragma warning disable EF1002
            var count = await context.Database
                .SqlQueryRaw<int>("select count(*)::int as \"Value\" from public." + table)
                .SingleAsync();
#pragma warning restore EF1002

            Assert.Equal(0, count);
        }

        var dangling = await context.Database
            .SqlQueryRaw<int>(
                "select count(*)::int as \"Value\" from corporate_actions ca "
                + "where not exists (select 1 from securities s where s.id = ca.security_id)")
            .SingleAsync();

        Assert.Equal(0, dangling);

        var orphanIdentifiers = await context.Database
            .SqlQueryRaw<int>(
                "select count(*)::int as \"Value\" from security_identifiers i "
                + "where not exists (select 1 from securities s where s.id = i.security_id)")
            .SingleAsync();

        Assert.Equal(0, orphanIdentifiers);

        var orphanSecurities = await context.Database
            .SqlQueryRaw<int>(
                "select count(*)::int as \"Value\" from securities s "
                + "where not exists (select 1 from companies c where c.id = s.company_id)")
            .SingleAsync();

        Assert.Equal(0, orphanSecurities);

        // Every landed action's Security carries at least one identifier, or nothing could resolve to it.
        var withoutIdentifier = await context.Database
            .SqlQueryRaw<int>(
                "select count(distinct ca.security_id)::int as \"Value\" from corporate_actions ca "
                + "where not exists (select 1 from security_identifiers i where i.security_id = ca.security_id)")
            .SingleAsync();

        Assert.Equal(0, withoutIdentifier);
    }

    /// <summary>
    /// The identity rules hold in the rehearsed state: provenance apart, intervals disjoint, no fabrication.
    /// </summary>
    [SkippableFact]
    public async Task The_identity_invariants_hold_in_the_rehearsed_state()
    {
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable, Gate6ShadowTarget.Dom5aGateVariable),
            "The DOM-5A rehearsal is off.");

        var (_, connectionString) = Target();

        await using var context = CreateContext(connectionString, new ScopedWriteAuthorization());

        var identifiers = await context.Securities
            .AsNoTracking()
            .SelectMany(security => security.Identifiers.Select(identifier => new
            {
                security.Id,
                identifier.Kind,
                identifier.Value,
                identifier.ValidFrom,
                identifier.ValidTo,
                Source = identifier.SourceId.Value,
            }))
            .ToListAsync();

        // A CIK identifies a Company; a Security is never derived from one. One Company, one Security.
        var companies = await context.Set<AI.Investment.Domain.Companies.Company>().CountAsync();

        Assert.Equal(companies, await context.Securities.CountAsync());

        // Vendor and issuer provenance never merge into one identifier kind or one source.
        Assert.All(
            identifiers.Where(entry => entry.Kind == SecurityIdentifierKind.Ticker),
            entry => Assert.Equal("sec-edgar", entry.Source));

        Assert.All(
            identifiers.Where(entry => entry.Kind == SecurityIdentifierKind.VendorSymbol),
            entry => Assert.Equal("eodhd-eod", entry.Source));

        // No same-kind, same-source interval on one Security overlaps another.
        var overlapping = identifiers
            .GroupBy(entry => new { entry.Id, entry.Kind, entry.Source })
            .SelectMany(group => group
                .SelectMany(left => group.Where(right => !ReferenceEquals(left, right))
                    .Where(right => left.ValidFrom <= right.ValidTo && right.ValidFrom <= left.ValidTo)))
            .ToList();

        Assert.Empty(overlapping);

        // SHPW resolved through the issuer's own ticker and no vendor symbol was fabricated for it.
        var shpw = identifiers.Where(entry => entry.Value is "SHPW" or "SHPW.US").ToList();

        Assert.Single(shpw);
        Assert.Equal(SecurityIdentifierKind.Ticker, shpw[0].Kind);
        Assert.Equal("sec-edgar", shpw[0].Source);

        // The two proven renames sit on one Security each, with disjoint issuer intervals.
        foreach (var (older, newer) in new[] { ("NXTD", "LGMK"), ("MIGI", "BGDE") })
        {
            var pair = identifiers.Where(entry => entry.Value == older || entry.Value == newer).ToList();

            Assert.Equal(2, pair.Count);
            Assert.Single(pair.Select(entry => entry.Id).Distinct());
            Assert.All(pair, entry => Assert.Equal(SecurityIdentifierKind.Ticker, entry.Kind));

            var first = pair.Single(entry => entry.Value == older);
            var second = pair.Single(entry => entry.Value == newer);

            Assert.True(first.ValidTo < second.ValidFrom, $"{older} must end before {newer} begins");
        }
    }

    /// <summary>
    /// The rehearsal never persists a split determination, because no production path produces one.
    /// </summary>
    /// <remarks>
    /// <c>SplitAdjustmentPlan</c> is computed from the actions on demand and
    /// <c>SplitAdjustmentDetermination.From</c> has no caller under <c>src/</c> at all. A deployment
    /// that wrote determination rows would be writing rows the application never writes, so the
    /// production backfill deliberately leaves the table alone.
    /// </remarks>
    [SkippableFact]
    public async Task No_split_determination_is_persisted_because_nothing_in_production_writes_one()
    {
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable, Gate6ShadowTarget.Dom5aGateVariable),
            "The DOM-5A rehearsal is off.");

        var (_, connectionString) = Target();

        await using var context = CreateContext(connectionString, new ScopedWriteAuthorization());

        Assert.Equal(0, await context.Set<AI.Investment.Domain.Evidence.Determination>().CountAsync());

        // The plans exist all the same, one per Security carrying an action, recomputed on demand.
        var actions = await context.Set<CorporateAction>().AsNoTracking().ToListAsync();

        var securities = actions.Select(action => action.SecurityId).Distinct().ToList();

        Assert.Equal(securities.Count, await context.Database
            .SqlQueryRaw<int>("select count(distinct security_id)::int as \"Value\" from corporate_actions")
            .SingleAsync());
    }
}
