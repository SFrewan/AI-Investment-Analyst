using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Application.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// PAPER-ENV-1 / PAPER-ROLLOUT-1: the application's own guard against the real ControlledPaperEnvironment, which since PAPER-ROLLOUT-1 holds migrations 1-16 and no paper state. Gated: it runs only when
/// <c>AIINV_PAPER_ENV_VERIFY_DB</c> carries the paper_runtime connection (scripts/verify-paper-environment.ps1 sets
/// it for the child test process only). Read-only: nothing is written, nothing is migrated.
/// </summary>
public sealed class RealPaperEnvironmentTests
{
    private static readonly string? Paper = Environment.GetEnvironmentVariable("AIINV_PAPER_ENV_VERIFY_DB");

    [SkippableFact]
    public async Task The_real_paper_environment_passes_the_guard_holds_migration_sixteen_and_no_paper_state_with_execution_off()
    {
        Skip.If(string.IsNullOrWhiteSpace(Paper), "AIINV_PAPER_ENV_VERIFY_DB is not set (run scripts/verify-paper-environment.ps1)");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PaperEnvironmentOptions.ClassKey] = nameof(EnvironmentClass.ControlledPaperEnvironment),
            // The developer machine's Production value, as user-secrets would supply it: the guard must ignore it.
            ["Database:ConnectionString"] = "Host=127.0.0.1;Port=5432;Database=ai_investment",
            ["PaperEnvironment:DatabaseConnection"] = Paper,
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        AI.Investment.Infrastructure.DependencyInjection.AddInfrastructure(services, configuration);

        await using var provider = services.BuildServiceProvider();

        // Start-up validation, including the server's own answer to current_database(), passes.
        var options = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        Assert.Equal("ai_investment_paper", new NpgsqlConnectionStringBuilder(options.ConnectionString).Database);
        Assert.Equal(5433, new NpgsqlConnectionStringBuilder(options.ConnectionString).Port);

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.Equal("ai_investment_paper", new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()).Database);
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.Equal(16, applied.Count);
        Assert.Equal(AI.Investment.Infrastructure.Persistence.Paper.PaperPersistenceMigration.Id, applied[^1]);
        // PAPER-HARDENING-1A: migration 17 is created and not deployed - the real environment holds 16, and 17 is the only pending one.
        Assert.Equal([AI.Investment.Infrastructure.Persistence.Paper.PaperPersistenceMigration.HardeningId], await db.Database.GetPendingMigrationsAsync());

        // PAPER-ENABLEMENT-1: the environment holds the controlled synthetic scenario and nothing else - one declared account,
        // every order on a reserved controlled-paper identity, every ledger and position row marked with the paper identity.
        // PAPER-SOAK-1 adds dedicated synthetic soak accounts beside the evidence account; nothing else may exist.
        Assert.All(await db.PaperAccounts.Select(a => a.AccountId).ToListAsync(), id => Assert.Matches("^controlled-paper-(synthetic|soak)-[0-9]+$", id));
        Assert.All(await db.PaperOrders.Select(o => o.SecurityId).ToListAsync(), id => Assert.StartsWith("c0a7ed00-0000-0000-0000-", id.ToString("D"), StringComparison.Ordinal));
        Assert.Equal(0, await db.LedgerEntries.IgnoreQueryFilters().CountAsync(e => EF.Property<string?>(e, AI.Investment.Infrastructure.Persistence.Paper.PaperShadow.AccountId) == null));

        var environment = await scope.ServiceProvider.GetRequiredService<IRuntimeEnvironmentDescriptor>().DescribeAsync();

        Assert.Equal(
            ("ControlledPaperEnvironment", "Migration16Applied", "NotWired", "Disabled", "Blocked"),
            (environment.EnvironmentClass, environment.MigrationState, environment.PaperRuntimeWriter, environment.LiveExecution, environment.RealSecurityPaper));

        // The same guard refuses the real environment the moment a switch is turned on.
        Assert.Contains(PaperEnvironmentGuard.RuntimeWriterEnabled, PaperEnvironmentGuard.Evaluate(EnvironmentClass.ControlledPaperEnvironment,
            new PaperEnvironmentOptions { DatabaseConnection = Paper, PaperRuntimeWriterEnabled = true }, null));
    }
}
