using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using DomainSecurity = AI.Investment.Domain.Securities.Security;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-5B: the foreign key, injected against rather than argued about.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A constraint nobody has tried to violate is a claim, not a guarantee.</strong> DOM-5A
/// proved 0 dangling references by counting them, which shows the landing path behaved - not that
/// anything would have stopped it if it had not. These tests do the two things that were previously
/// possible and must now be refused: insert an action naming a security that does not exist, and
/// delete a security that an action names.
/// </para>
/// <para>
/// <strong>Both go through the production write path.</strong> The insert uses
/// <c>EfCorporateActionStore</c> inside an authorisation window, and the delete uses the tracked
/// entity, so what is being tested is what production would do rather than a hand-written statement
/// that happens to fail.
/// </para>
/// <para>
/// <strong>Off unless asked for</strong>, and pointed at the DOM-5B clone, which carries both
/// migrations and the landed 68.
/// </para>
/// </remarks>
public sealed class Dom5bReferentialIntegrityTests
{
    /// <summary>PostgreSQL's foreign-key violation. Asserted by code, not by message text.</summary>
    private const string ForeignKeyViolation = "23503";

    private const string ConstraintName = "FK_corporate_actions_securities_security_id";

    private static readonly DateTime Now = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    private static readonly SourceId Eodhd = SourceId.Create("eodhd-splits");

    private readonly ITestOutputHelper _output;

    public Dom5bReferentialIntegrityTests(ITestOutputHelper output) => _output = output;

    private static string ConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(Gate6ShadowTarget.Dom5bConnectionStringVariable)!;

        // The same guard every disposable target goes through: not protected, and named _tests.
        Gate6ShadowTarget.RequireDisposableTarget(
            name => name == Gate6ShadowTarget.Dom5bConnectionStringVariable
                ? connectionString
                : Environment.GetEnvironmentVariable(name),
            Gate6ShadowTarget.Dom5bConnectionStringVariable);

        return connectionString;
    }

    private static AppDbContext Context(string connectionString, IWriteAuthorization authorization) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, authorization);

    /// <summary>A decision that opens the write guard, so the refusal under test is the database's.</summary>
    /// <remarks>
    /// Every injection here must get all the way to PostgreSQL. If the application guard refused
    /// first, the test would pass while proving nothing about the constraint, so the window is opened
    /// deliberately and the assertion is on the SQLSTATE that comes back.
    /// </remarks>
    private static PolicyDecision Authorising(DateTime nowUtc) =>
        PolicyDecision.Execute(
            ActionProposal.Create(
                CorrelationId.New(),
                Capability.ReferenceDataManagement,
                ActionType.Create("dom5b.referential-integrity-injection"),
                ActionTarget.Create("Security"),
                new InjectionParameters(),
                ActionEconomics.NoFinancialEffect(),
                ProposedBy.Service("dom5b-injection", "1.0"),
                Guid.NewGuid().ToString("n"),
                nowUtc),
            "permitted so the database is the thing that refuses",
            ["dom5b@1"],
            nowUtc);

    private sealed record InjectionParameters : IActionParameters
    {
        public string Describe() => "DOM-5B referential-integrity injection";
    }

    private static void RequireGate() =>
        Skip.IfNot(
            Gate6ShadowTarget.IsGateOpen(Environment.GetEnvironmentVariable, Gate6ShadowTarget.Dom5bGateVariable),
            $"The DOM-5B rehearsal is off. Set {Gate6ShadowTarget.Dom5bGateVariable}=1 and "
            + $"{Gate6ShadowTarget.Dom5bConnectionStringVariable} to the production clone to run it.");

    /// <summary>A synthetic split, so a refusal is about the reference and not about the evidence.</summary>
    private static CorporateAction Split(SecurityId security, DateOnly effective) =>
        CorporateAction.Record(
            CorporateActionId.New(),
            security,
            CorporateActionType.ReverseSplit,
            CorporateActionDates.Create(
                effective,
                DateTime.SpecifyKind(effective.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc),
                DateTime.SpecifyKind(effective.ToDateTime(new TimeOnly(21, 0)), DateTimeKind.Utc)),
            CorporateActionEvidence.Create(
                Eodhd,
                $"DOM5B-INJECTION:{effective:yyyy-MM-dd}",
                ContentHash.Compute(System.Text.Encoding.UTF8.GetBytes($"dom5b-injection:{security.Value}:{effective}")),
                "corporate-action@2"),
            SplitRatio.Create(1m, 20m));

    /// <summary>Finds the PostgreSQL error inside whatever EF wrapped it in.</summary>
    private static PostgresException? Postgres(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }

    // ---- the constraint itself ---------------------------------------------------------------

    /// <summary>
    /// The constraint exists in the database, names the right columns, and restricts on delete.
    /// </summary>
    /// <remarks>
    /// Read out of <c>information_schema</c> rather than out of the EF model, because the model is
    /// what the application believes and this is what the database will actually enforce. A
    /// deployment that applied the migration to a database whose EF model said something else would
    /// be caught here and nowhere else.
    /// </remarks>
    [SkippableFact]
    public async Task The_constraint_exists_in_the_database_and_restricts_on_delete()
    {
        RequireGate();

        await using var context = Context(ConnectionString(), new ScopedWriteAuthorization());

        var described = await context.Database
            .SqlQueryRaw<string>(
                "select rc.constraint_name || '|' || kcu.column_name || '|' || ccu.table_name || '|' "
                + "|| ccu.column_name || '|' || rc.delete_rule || '|' || rc.update_rule as \"Value\" "
                + "from information_schema.referential_constraints rc "
                + "join information_schema.key_column_usage kcu on kcu.constraint_name = rc.constraint_name "
                + "join information_schema.constraint_column_usage ccu on ccu.constraint_name = rc.constraint_name "
                + "where kcu.table_name = 'corporate_actions'")
            .ToListAsync();

        var single = Assert.Single(described);

        _output.WriteLine($"corporate_actions foreign key: {single}");

        Assert.Equal($"{ConstraintName}|security_id|securities|id|RESTRICT|NO ACTION", single);

        // RESTRICT rather than NO ACTION, which is what EF's DeleteBehavior.Restrict produces here
        // and is the stricter of the two: it is checked immediately and cannot be deferred to the
        // end of a transaction. What matters most is what it is not - neither CASCADE nor SET NULL,
        // either of which would destroy or blank immutable evidence as a side effect.
        Assert.DoesNotContain("CASCADE", single, StringComparison.Ordinal);
        Assert.DoesNotContain("SET NULL", single, StringComparison.Ordinal);
    }

    /// <summary>Every landed action resolves, and now the database is the one saying so.</summary>
    [SkippableFact]
    public async Task Every_landed_action_resolves_to_a_security()
    {
        RequireGate();

        await using var context = Context(ConnectionString(), new ScopedWriteAuthorization());

        var actions = await context.Set<CorporateAction>().CountAsync();

        var dangling = await context.Database
            .SqlQueryRaw<int>(
                "select count(*)::int as \"Value\" from corporate_actions ca "
                + "where not exists (select 1 from securities s where s.id = ca.security_id)")
            .SingleAsync();

        _output.WriteLine($"actions {actions}, dangling {dangling}");

        Assert.Equal(68, actions);
        Assert.Equal(0, dangling);
    }

    // ---- injection 1: the orphan -------------------------------------------------------------

    /// <summary>
    /// Appending an action for a security that does not exist is refused by the database.
    /// </summary>
    /// <remarks>
    /// This is the write DOM-5A showed nothing would have stopped. It goes through
    /// <c>EfCorporateActionStore</c> inside an open authorisation window, so every application-level
    /// check that would normally run has run and permitted it; the refusal comes from the constraint.
    /// </remarks>
    [SkippableFact]
    public async Task An_action_naming_a_security_that_does_not_exist_is_refused()
    {
        RequireGate();

        var connectionString = ConnectionString();

        int before;

        await using (var count = Context(connectionString, new ScopedWriteAuthorization()))
        {
            before = await count.Set<CorporateAction>().CountAsync();
        }

        var authorization = new ScopedWriteAuthorization();

        await using var context = Context(connectionString, authorization);

        var store = new EfCorporateActionStore(context);

        // A security id that is well-formed and denotes nothing. Fixed rather than random so a
        // failure names the same value every time.
        var absent = SecurityId.Create(Guid.Parse("dddddddd-5b00-4000-8000-000000000001"));

        Assert.Equal(
            0,
            await context.Set<DomainSecurity>().CountAsync(s => s.Id == absent));

        var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(async () =>
        {
            using (authorization.Authorize(Authorising(Now)))
            {
                await store.AppendAsync(Split(absent, new DateOnly(2024, 4, 4)));
                await context.SaveChangesAsync();
            }
        });

        var postgres = Postgres(failure);

        Assert.NotNull(postgres);
        Assert.Equal(ForeignKeyViolation, postgres.SqlState);
        Assert.Equal(ConstraintName, postgres.ConstraintName);

        _output.WriteLine($"orphan refused: {postgres.SqlState} on {postgres.ConstraintName}");

        // And nothing was written. The failed transaction left the table exactly as it was.
        await using var after = Context(connectionString, new ScopedWriteAuthorization());

        Assert.Equal(before, await after.Set<CorporateAction>().CountAsync());
    }

    // ---- injection 2: the delete -------------------------------------------------------------

    /// <summary>A security that at least one landed action names, taken from the data.</summary>
    /// <remarks>
    /// Chosen by query rather than fixed, so this follows whatever the backfill produced instead of
    /// assuming a particular member survives into a later corpus.
    /// </remarks>
    private static async Task<SecurityId> ReferencedSecurityAsync(AppDbContext context) =>
        SecurityId.Create(
            await context.Database
                .SqlQueryRaw<Guid>(
                    "select ca.security_id as \"Value\" from corporate_actions ca "
                    + "order by ca.security_id limit 1")
                .FirstAsync());

    /// <summary>
    /// Through the application, the delete is refused before it reaches the database at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Measured, and not what was expected.</strong> Deleting a Security cascades the
    /// identifiers it owns, and <c>SecurityIdentifier</c> is in the write guard's append-only set -
    /// so <c>GuardWrites</c> refuses on <c>SecurityIdentifier:Deleted</c> before EF ever issues the
    /// statement the foreign key would have rejected. The application layer was already closed
    /// against this, which DOM-5A did not establish.
    /// </para>
    /// <para>
    /// That is not a reason the constraint was unnecessary. It closes the path through EF and only
    /// that path; the test below takes the one that goes round it.
    /// </para>
    /// </remarks>
    [SkippableFact]
    public async Task Deleting_a_security_through_the_application_is_refused_by_the_write_guard()
    {
        RequireGate();

        var connectionString = ConnectionString();

        var authorization = new ScopedWriteAuthorization();

        await using var context = Context(connectionString, authorization);

        var referenced = await ReferencedSecurityAsync(context);
        var security = await context.Securities.SingleAsync(s => s.Id == referenced);

        var refusal = await Assert.ThrowsAsync<UnauthorizedWriteException>(async () =>
        {
            using (authorization.Authorize(Authorising(Now)))
            {
                context.Securities.Remove(security);
                await context.SaveChangesAsync();
            }
        });

        Assert.Contains("SecurityIdentifier:Deleted", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("append-only", refusal.Message, StringComparison.Ordinal);

        _output.WriteLine($"write guard refused the cascade: {refusal.Message}");
    }

    /// <summary>
    /// Round the application, the database refuses it too, and the actions survive.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This is the path the constraint was added for.</strong> A statement issued straight at
    /// the database - by a migration, a cleanup script, a console, or anybody with the credential -
    /// does not pass <c>GuardWrites</c>. Before DOM-5B it would have succeeded: the identifiers
    /// cascade away, nothing else refers to the Security, and the corporate actions would have been
    /// left pointing at a row that no longer existed, silently and with no record.
    /// </para>
    /// <para>
    /// Note which way the precedence runs. The evidence is not deleted along with the reference row;
    /// the reference row is refused deletion because the evidence exists.
    /// </para>
    /// </remarks>
    [SkippableFact]
    public async Task Deleting_a_security_an_action_names_is_refused_by_the_database()
    {
        RequireGate();

        var connectionString = ConnectionString();

        SecurityId referenced;
        int actionsBefore;
        int securitiesBefore;
        int identifiersBefore;

        await using (var read = Context(connectionString, new ScopedWriteAuthorization()))
        {
            referenced = await ReferencedSecurityAsync(read);
            actionsBefore = await read.Set<CorporateAction>().CountAsync();
            securitiesBefore = await read.Securities.CountAsync();
            identifiersBefore = await read.Securities.SelectMany(s => s.Identifiers).CountAsync();
        }

        await using var context = Context(connectionString, new ScopedWriteAuthorization());

        // Deliberately raw, and deliberately parameterised: this is the write that goes round every
        // application-level check, which is exactly the one the constraint has to stop.
        var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
            context.Database.ExecuteSqlRawAsync(
                "delete from securities where id = {0}",
                referenced.Value));

        var postgres = Postgres(failure);

        Assert.NotNull(postgres);
        Assert.Equal(ForeignKeyViolation, postgres.SqlState);
        Assert.Equal(ConstraintName, postgres.ConstraintName);
        Assert.Equal("corporate_actions", postgres.TableName);

        _output.WriteLine($"database refused: {postgres.SqlState} on {postgres.ConstraintName}");

        // Nothing moved: not the actions, not the securities, and not the identifiers the
        // security owns - which is the part that would have gone quietly, since that relationship
        // cascades.
        await using var after = Context(connectionString, new ScopedWriteAuthorization());

        Assert.Equal(actionsBefore, await after.Set<CorporateAction>().CountAsync());
        Assert.Equal(securitiesBefore, await after.Securities.CountAsync());
        Assert.Equal(identifiersBefore, await after.Securities.SelectMany(s => s.Identifiers).CountAsync());
        Assert.Equal(1, await after.Securities.CountAsync(s => s.Id == referenced));
    }

    /// <summary>
    /// A security no action names can still be deleted, so the refusal is the constraint and not a
    /// blanket prohibition.
    /// </summary>
    /// <remarks>
    /// The control for the test above. Without it, a delete that failed for some unrelated reason
    /// would look like the foreign key working. Performed and then rolled back, so the clone's state
    /// is what the rehearsal left.
    /// </remarks>
    [SkippableFact]
    public async Task A_security_no_action_names_is_not_protected_by_this_constraint()
    {
        RequireGate();

        var connectionString = ConnectionString();

        var authorization = new ScopedWriteAuthorization();

        await using var context = Context(connectionString, authorization);

        await using var transaction = await context.Database.BeginTransactionAsync();

        var company = CompanyId.New();
        var unreferenced = SecurityId.Create(Guid.Parse("dddddddd-5b00-4000-8000-000000000002"));

        using (authorization.Authorize(Authorising(Now)))
        {
            context.Companies.Add(Company.Create(company, "DOM-5B control issuer", Now));
            context.Securities.Add(DomainSecurity.Create(unreferenced, company, Now));
            await context.SaveChangesAsync();

            var staged = await context.Securities.SingleAsync(s => s.Id == unreferenced);

            context.Securities.Remove(staged);
            await context.SaveChangesAsync();
        }

        Assert.Equal(0, await context.Securities.CountAsync(s => s.Id == unreferenced));

        // Rolled back regardless: this test proves a capability, it does not change the rehearsal.
        await transaction.RollbackAsync();

        await using var after = Context(connectionString, new ScopedWriteAuthorization());

        Assert.Equal(0, await after.Securities.CountAsync(s => s.Id == unreferenced));
        Assert.Equal(0, await after.Set<Company>().CountAsync(c => c.Id == company));
    }
}
