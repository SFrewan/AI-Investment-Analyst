using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Common;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.Investment.Integration.Tests.Securities;

/// <summary>
/// Identity materialisation against a real database, including the second run.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory tests prove the plan's refusals and the materializer's logic. Two things can only
/// be proved here: that a <c>SecurityIdentifier</c> assertion actually round-trips - it is an owned
/// collection that was <c>Ignore</c>d before G2, so a silently dropped identifier would look exactly
/// like success - and that the point-in-time resolution the whole stage exists to enable works
/// against SQL rather than against a list.
/// </para>
/// <para>
/// The three fixtures are the real evidence shapes taken from the sealed declaration: one member
/// with an issuer-stated security identity and a vendor series, one with the identity but no series,
/// and one with issuer evidence only.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class SecurityMasterMaterializationPersistenceTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");
    private static readonly SourceId EodhdSplits = SourceId.Create("eodhd-splits");

    private readonly PostgresFixture _fixture;

    public SecurityMasterMaterializationPersistenceTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>SEEL.US — issuer-stated security identity, vendor series 2021-09-01..2024-11-18.</summary>
    private static SymbolMaterialization Sufficient() =>
        new("SEEL.US", "0001017491", IdentityEvidenceCategory.SufficientForSecurityAndIdentifier,
            "issuer-stated-security-identity with a held series",
            new DateOnly(2021, 9, 1), new DateOnly(2024, 11, 18), 3);

    /// <summary>SHPW.US — identity stated, but no eodhd-eod series exists under the key.</summary>
    private static SymbolMaterialization SecurityOnly() =>
        new("SHPW.US", "0001784851", IdentityEvidenceCategory.SecurityOnlyIntervalMissing,
            "issuer-stated-security-identity with no held series",
            null, null, 1);

    /// <summary>A member the declaration classes issuer-identity-only. CIK to security is refused.</summary>
    private static SymbolMaterialization IssuerOnly() =>
        new("ZZZZ.US", "0000000123", IdentityEvidenceCategory.InsufficientIssuerOnly,
            "issuer-identity-only: one company may issue several securities",
            new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31), 1);

    /// <summary>Saves through the context under test.</summary>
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

    /// <summary>Reference-data management permitted, kill switch disengaged.</summary>
    private sealed class PermissiveContext : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PolicyContext.Create(
                "IntegrationTest",
                KillSwitchState.Disengaged,
                [CapabilityPolicy.Create(Capability.ReferenceDataManagement, enabled: true, RiskTier.Low)]));
    }

    /// <summary>
    /// The REAL gateway, over the real EF audit sink, idempotency store and execution store.
    /// </summary>
    /// <remarks>
    /// Assembled rather than stubbed because the point of an integration test is that the write
    /// genuinely passes policy, the kill switch, idempotency and audit on its way to the database -
    /// a stub that opened an authorisation window would prove only that the repository works.
    /// </remarks>
    private static SecurityMasterMaterializer CreateMaterializer(
        AppDbContext context,
        ScopedWriteAuthorization authorization)
    {
        var clock = new FixedTestClock(Now);

        var gateway = new ActionGateway(
            new PolicyEngine(),
            new PermissiveContext(),
            new EfAuditSink(context),
            new EfIdempotencyStore(context),
            new EfActionExecutionStore(context),
            authorization,
            clock);

        return new SecurityMasterMaterializer(
            new CompanyRepository(context),
            new SecurityRepository(context),
            new ContextUnitOfWork(context),
            gateway,
            new FixedTestCorrelation(),
            clock);
    }

    [SkippableFact]
    public async Task A_materialised_identifier_assertion_round_trips()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();

        await using (var context = _fixture.CreateContext(authorization))
        {
            var materializer = CreateMaterializer(context, authorization);

            var result = await materializer.MaterializeAsync(Sufficient(), "SEELOS THERAPEUTICS, INC.");

            Assert.Equal(MaterializationOutcome.Created, result.Outcome);
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var security = await reader.Securities.AsNoTracking().SingleAsync();
        var identifier = Assert.Single(security.Identifiers);

        // The assertion survived the owned-collection mapping G2 added.
        Assert.Equal(SecurityIdentifierKind.VendorSymbol, identifier.Kind);
        Assert.Equal("SEEL.US", identifier.Value);
        Assert.Equal("eodhd-eod", identifier.SourceId.Value);
        Assert.Equal(new DateOnly(2021, 9, 1), identifier.ValidFrom);
        Assert.Equal(new DateOnly(2024, 11, 18), identifier.ValidTo);

        Assert.Equal(1, await reader.Companies.CountAsync());
    }

    [SkippableFact]
    public async Task A_second_run_creates_no_additional_identity()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        for (var run = 0; run < 2; run++)
        {
            var authorization = new ScopedWriteAuthorization();
            await using var context = _fixture.CreateContext(authorization);
            var materializer = CreateMaterializer(context, authorization);

            var result = await materializer.MaterializeAsync(Sufficient(), "SEELOS THERAPEUTICS, INC.");

            Assert.Equal(
                run == 0 ? MaterializationOutcome.Created : MaterializationOutcome.AlreadyPresent,
                result.Outcome);
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(1, await reader.Securities.CountAsync());
        Assert.Equal(1, await reader.Companies.CountAsync());
    }

    [SkippableFact]
    public async Task A_member_without_a_series_gets_a_security_and_no_identifier()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();

        await using (var context = _fixture.CreateContext(authorization))
        {
            var result = await CreateMaterializer(context, authorization)
                .MaterializeAsync(SecurityOnly(), "SHAPEWAYS HOLDINGS, INC.");

            Assert.Equal(MaterializationOutcome.Created, result.Outcome);
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        var security = await reader.Securities.AsNoTracking().SingleAsync();

        // No interval exists to bound an assertion, and none was invented.
        Assert.Empty(security.Identifiers);
    }

    [SkippableFact]
    public async Task An_issuer_only_member_writes_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();

        await using (var context = _fixture.CreateContext(authorization))
        {
            var result = await CreateMaterializer(context, authorization)
                .MaterializeAsync(IssuerOnly(), "SOME ISSUER, INC.");

            Assert.Equal(MaterializationOutcome.NotMaterialisable, result.Outcome);
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(0, await reader.Securities.CountAsync());
        Assert.Equal(0, await reader.Companies.CountAsync());
    }

    /// <summary>
    /// The gate this whole stage exists for: after materialisation the vendor symbol resolves, as at
    /// a date the evidence covers, from the source that asserted it.
    /// </summary>
    [SkippableFact]
    public async Task After_materialisation_the_symbol_resolves_against_sql()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();

        await using (var context = _fixture.CreateContext(authorization))
        {
            await CreateMaterializer(context, authorization)
                .MaterializeAsync(Sufficient(), "SEELOS THERAPEUTICS, INC.");
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());
        var resolver = new SecurityResolver(new SecurityRepository(reader));

        var inside = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", EodhdEod,
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(inside.IsResolved);

        // After the evidenced series ends, the assertion does not cover the date.
        var beyond = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", EodhdEod,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(beyond.IsResolved);

        // The splits feed is a distinct registered source and asserts nothing. A corporate action
        // sourced eodhd-splits must resolve against the eodhd-eod assertion, never against itself.
        var wrongSource = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "SEEL.US", EodhdSplits,
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(wrongSource.IsResolved);

        // And an unmaterialised symbol still resolves to nothing, which is what 76 of the 95 split
        // candidates do.
        var absent = await resolver.ResolveAsync(
            SecurityIdentifierKind.VendorSymbol, "NVDA.US", EodhdEod,
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(absent.IsResolved);
    }

    [SkippableFact]
    public async Task No_corporate_action_is_written_by_identity_materialisation()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var authorization = new ScopedWriteAuthorization();

        await using (var context = _fixture.CreateContext(authorization))
        {
            await CreateMaterializer(context, authorization)
                .MaterializeAsync(Sufficient(), "SEELOS THERAPEUTICS, INC.");
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(0, await reader.CorporateActions.CountAsync());
        Assert.Equal(0, await reader.Determinations.CountAsync());
        Assert.Equal(0, await reader.ListingEvents.CountAsync());
        Assert.Equal(0, await reader.Listings.CountAsync());
        Assert.Equal(0, await reader.Venues.CountAsync());
    }
}
