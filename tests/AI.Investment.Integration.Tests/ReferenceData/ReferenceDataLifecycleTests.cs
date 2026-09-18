using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.Investment.Integration.Tests.ReferenceData;

/// <summary>
/// The Company and Security lifecycle policy DOM-6A resolved, against a real database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The policy is narrower than "append-only", and deriving it was the point.</strong> DOM-5C
/// left open whether Company and Security should join the append-only guard. They should not, because
/// <c>Company</c> is deliberately current-state - it carries no version and no validity interval, and
/// the aggregate's own remarks record that making it temporal is a separate decision with its own
/// gate. Its name and descriptive profile are meant to be editable through the named operations the
/// domain provides.
/// </para>
/// <para>
/// <strong>What is refused is deletion and identity reassignment</strong>, because those are the two
/// changes that would make evidence already in the database mean something else. 68 corporate actions,
/// 94 identifier assertions and every determination resolve through these rows. Deleting one, or
/// pointing a Security at a different issuer, silently restates all of it.
/// </para>
/// <para>
/// <strong>Against a real database, because the guard runs at <c>SaveChanges</c>.</strong> An
/// in-memory assertion about the model would not exercise it, and the point is that generic
/// persistence cannot go round the policy.
/// </para>
/// </remarks>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class ReferenceDataLifecycleTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    private readonly PostgresFixture _fixture;

    public ReferenceDataLifecycleTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<(CompanyId Company, SecurityId Security)> SeedAsync()
    {
        var company = CompanyId.New();
        var security = SecurityId.New();

        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
        {
            context.Companies.Add(Company.Create(company, "Lifecycle issuer", Now, cik: Cik.Create("0000000042")));
            context.Securities.Add(Security.Create(security, company, Now));
            await context.SaveChangesAsync();
        }

        return (company, security);
    }

    /// <summary>Runs an authorised write and returns whatever it threw, or null.</summary>
    private async Task<Exception?> AuthorisedAsync(Func<AppDbContext, Task> act)
    {
        var authorization = new ScopedWriteAuthorization();

        await using var context = _fixture.CreateContext(authorization);

        try
        {
            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(Now)))
            {
                await act(context);
                await context.SaveChangesAsync();
            }

            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    // ---- what is refused ---------------------------------------------------------------------

    /// <summary>A Company cannot be deleted, even inside an authorised window.</summary>
    [SkippableFact]
    public async Task Deleting_a_company_is_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (companyId, _) = await SeedAsync();

        var failure = await AuthorisedAsync(async context =>
            context.Companies.Remove(await context.Companies.SingleAsync(c => c.Id == companyId)));

        var refusal = Assert.IsType<UnauthorizedWriteException>(failure);

        Assert.Contains("may not be deleted", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Company:Deleted", refusal.Message, StringComparison.Ordinal);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(1, await after.Companies.CountAsync(c => c.Id == companyId));
    }

    /// <summary>A Security cannot be deleted, even when nothing yet refers to it.</summary>
    /// <remarks>
    /// The case the foreign key cannot catch. DOM-5B's constraint refuses a delete the database can
    /// see - a Security some corporate action cites - and DOM-5C measured that the append-only guard
    /// incidentally catches one whose identifiers cascade. Neither covers a Security with no
    /// identifiers and no actions, which is what this deletes.
    /// </remarks>
    [SkippableFact]
    public async Task Deleting_a_security_is_refused_even_with_nothing_referring_to_it()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (_, securityId) = await SeedAsync();

        await using (var check = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            // No identifiers, so no cascade, and no corporate actions, so no foreign key.
            Assert.Empty(await check.Securities.AsNoTracking().SelectMany(s => s.Identifiers).ToListAsync());
        }

        var failure = await AuthorisedAsync(async context =>
            context.Securities.Remove(await context.Securities.SingleAsync(s => s.Id == securityId)));

        var refusal = Assert.IsType<UnauthorizedWriteException>(failure);

        Assert.Contains("Security:Deleted", refusal.Message, StringComparison.Ordinal);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(1, await after.Securities.CountAsync(s => s.Id == securityId));
    }

    /// <summary>A Company's CIK cannot be reassigned through generic persistence.</summary>
    /// <remarks>
    /// There is no domain operation that changes a CIK - it is set once in <c>Create</c> - so the only
    /// way to attempt this is to write the property directly, which is exactly the path the guard
    /// closes. A CIK change would silently re-point every piece of issuer evidence.
    /// </remarks>
    [SkippableFact]
    public async Task Reassigning_a_company_cik_is_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (companyId, _) = await SeedAsync();

        var failure = await AuthorisedAsync(async context =>
        {
            var company = await context.Companies.SingleAsync(c => c.Id == companyId);

            context.Entry(company).Property(nameof(Company.Cik)).CurrentValue = Cik.Create("0000000099");
        });

        var refusal = Assert.IsType<UnauthorizedWriteException>(failure);

        Assert.Contains("identity may not be reassigned", refusal.Message, StringComparison.Ordinal);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal("0000000042", (await after.Companies.SingleAsync(c => c.Id == companyId)).Cik!.Value);
    }

    /// <summary>A Security cannot be moved to a different issuer.</summary>
    [SkippableFact]
    public async Task Reassigning_a_security_to_another_issuer_is_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (companyId, securityId) = await SeedAsync();

        var other = CompanyId.New();

        await AuthorisedAsync(context =>
        {
            context.Companies.Add(Company.Create(other, "Another issuer", Now, cik: Cik.Create("0000000077")));

            return Task.CompletedTask;
        });

        var failure = await AuthorisedAsync(async context =>
        {
            var security = await context.Securities.SingleAsync(s => s.Id == securityId);

            context.Entry(security).Property(nameof(Security.CompanyId)).CurrentValue = other;
        });

        var refusal = Assert.IsType<UnauthorizedWriteException>(failure);

        Assert.Contains("identity may not be reassigned", refusal.Message, StringComparison.Ordinal);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Equal(companyId, (await after.Securities.SingleAsync(s => s.Id == securityId)).CompanyId);
    }

    // ---- what remains allowed ----------------------------------------------------------------

    /// <summary>
    /// A Company's name and profile can still change, because Company is current-state by design.
    /// </summary>
    /// <remarks>
    /// The control for every refusal above. Without it, the guard could be refusing everything and the
    /// tests would look the same. The architecture is explicit that a company's descriptive state is
    /// current-state and that making it temporal is a separate decision - so this must keep working.
    /// </remarks>
    [SkippableFact]
    public async Task Renaming_a_company_and_updating_its_profile_remain_allowed()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (companyId, _) = await SeedAsync();

        var failure = await AuthorisedAsync(async context =>
        {
            var company = await context.Companies.SingleAsync(c => c.Id == companyId);

            company.Rename("Lifecycle issuer, renamed", Now.AddDays(1));
            company.UpdateProfile("Technology", "Software", "US", "A description.", Now.AddDays(1));
        });

        Assert.Null(failure);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        var stored = await after.Companies.SingleAsync(c => c.Id == companyId);

        Assert.Equal("Lifecycle issuer, renamed", stored.Name);
        Assert.Equal("Technology", stored.Sector);

        // The identity it was created with is untouched by a descriptive change.
        Assert.Equal("0000000042", stored.Cik!.Value);
    }

    /// <summary>An identifier can be asserted, and history is never rewritten.</summary>
    [SkippableFact]
    public async Task Identifier_assertions_append_and_cannot_be_deleted()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (_, securityId) = await SeedAsync();

        var appended = await AuthorisedAsync(async context =>
        {
            var security = await context.Securities.SingleAsync(s => s.Id == securityId);

            security.AssertIdentifier(SecurityIdentifier.Assert(
                SecurityIdentifierKind.Ticker,
                "LIFE",
                new DateOnly(2024, 1, 1),
                new DateOnly(2024, 12, 31),
                SourceId.Create("sec-edgar")));
        });

        Assert.Null(appended);

        // And removing one is refused: the identifiers are append-only reference data.
        var removal = await AuthorisedAsync(async context =>
        {
            var security = await context.Securities.Include(s => s.Identifiers).SingleAsync(s => s.Id == securityId);

            context.Entry(security.Identifiers[0]).State = EntityState.Deleted;
        });

        Assert.IsType<UnauthorizedWriteException>(removal);

        await using var after = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Single(await after.Securities.AsNoTracking().SelectMany(s => s.Identifiers).ToListAsync());
    }

    /// <summary>Creating reference data still requires an authorisation window.</summary>
    /// <remarks>
    /// The lifecycle policy narrows what an authorised write may do; it does not make an unauthorised
    /// one possible. Both halves matter, so both are asserted.
    /// </remarks>
    [SkippableFact]
    public async Task Creating_reference_data_without_authorisation_is_still_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var context = _fixture.CreateContext(new ScopedWriteAuthorization());

        context.Companies.Add(Company.Create(CompanyId.New(), "Unauthorised issuer", Now));

        var refusal = await Assert.ThrowsAsync<UnauthorizedWriteException>(() => context.SaveChangesAsync());

        Assert.Contains("without an authorised action execution", refusal.Message, StringComparison.Ordinal);
    }
}
