using System.Globalization;
using System.Net;
using System.Text.Json;
using AI.Investment.Application.Execution;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Tests.PaperScenario;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// PAPER-ENABLEMENT-1: the controlled synthetic scenario through the REAL application composition (Program's
/// ConfigureServices, AddInfrastructure, the environment guard and its startup validation) against the
/// ControlledPaperEnvironment - one application lifecycle per process. Gated: scripts/run-paper-enablement.ps1 sets
/// <c>AIINV_PAPER_SCENARIO_DB</c> (paper_runtime on ai_investment_paper or a disposable paper-cluster copy),
/// <c>AIINV_PAPER_SCENARIO_PHASE</c>, <c>AIINV_PAPER_SCENARIO_CHECKPOINT</c> and <c>AIINV_PAPER_SCENARIO_CLUSTER</c>
/// for this child process only. The user-secrets Production connection is present throughout as a decoy.
/// </summary>
public sealed class ControlledPaperRuntimeHarnessTests : IClassFixture<ApiFactory>
{
    private static readonly string? Target = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_DB");

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly ApiFactory _factory;
    private readonly ITestOutputHelper _output;

    public ControlledPaperRuntimeHarnessTests(ApiFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    private sealed class RealHost(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string target) : IControlledPaperScenarioHost
    {
        public async Task<T> WithRuntimeAsync<T>(Func<ControlledPaperRuntime, Task<T>> action)
        {
            // One scope per operation, as one request would have.
            await using var scope = host.Services.CreateAsyncScope();

            return await action(scope.ServiceProvider.GetRequiredService<ControlledPaperRuntime>());
        }

        public async Task<long> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(target);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);

            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        /// <summary>The existing operator kill switch: AIINV_KILL_SWITCH, read by the policy context and by the kill switch itself.</summary>
        public void SetKillSwitch(bool engaged) => Environment.SetEnvironmentVariable(SafetyOptions.KillSwitchEnvironmentVariable, engaged ? "1" : null);
    }

    [SkippableFact]
    public async Task One_lifecycle_of_the_controlled_synthetic_scenario_through_the_real_application()
    {
        Skip.If(string.IsNullOrWhiteSpace(Target), "AIINV_PAPER_SCENARIO_DB is not set (scripts/run-paper-enablement.ps1)");

        var phase = int.Parse(Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_PHASE")!, CultureInfo.InvariantCulture);
        var checkpointPath = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CHECKPOINT")!;
        var cluster = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CLUSTER")!;
        var target = new NpgsqlConnectionStringBuilder(Target);

        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        Assert.True(target.Database == PaperEnvironmentGuard.PaperDatabaseName || AI.Investment.Infrastructure.Persistence.Paper.PaperDeploymentPreflight.IsDisposableName(target.Database!), target.Database);

        var previous = phase == 1 ? null : ControlledPaperScenario.Deserialize(await File.ReadAllTextAsync(checkpointPath + ".p" + (phase - 1) + ".json"));

        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PaperEnvironmentOptions.ClassKey] = nameof(EnvironmentClass.ControlledPaperEnvironment),
                // A Production-shaped decoy, as the developer machine's user-secrets supply: the guard must never use it.
                ["Database:ConnectionString"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=postgres",
                ["PaperEnvironment:DatabaseConnection"] = Target,
                ["PaperEnvironment:ExpectedDatabaseName"] = target.Database,
                ["PaperEnvironment:ExecutionMode"] = "Paper",
                ["PaperEnvironment:PaperRuntimeWriterEnabled"] = "true",
                ["PaperEnvironment:RealSecurityPaperEnabled"] = "false",
                ["PaperEnvironment:LiveVenueEnabled"] = "false",
                ["PaperEnvironment:ClusterSystemIdentifier"] = cluster,
                ["PaperEnvironment:ControlledPaperDeclarationPath"] = AI.Investment.Api.Tests.PaperHarnessPaths.Declaration(),
                ["PaperPersistence:ObservedAccountId"] = ControlledPaperScenario.AccountId,
                ["Safety:KillSwitchEngaged"] = "false",
                ["Safety:Capabilities:0:Capability"] = "SimulatedExecution",
                ["Safety:Capabilities:0:Enabled"] = "true",
                ["Safety:Capabilities:0:MaxAutoExecuteRiskTier"] = "Medium",
                ["SimulatedVenue:AmbiguousIdempotencyKeys:0"] = ControlledPaperScenario.AmbiguousKey,
                ["Providers:Eodhd:Enabled"] = "false",
                ["Providers:SecEdgar:Enabled"] = "false",
                ["DataPlane:SeedSourcesOnStartup"] = "false",
                ["OperationsHost:RunCycles"] = "false",
                ["OperationsHost:RunOutboxDispatcher"] = "false",
            })));

        // Start: the guard and its startup validation run here; nothing is written by starting.
        var startup = new RealHost(host, Target!);
        var before = await startup.ScalarAsync("SELECT (SELECT count(*) FROM paper_audit_entries) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM paper_orders)");
        using var client = host.CreateDefaultClientWithKey();
        using (var health = await client.GetAsync(new Uri("/health/ready", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        Assert.Equal(before, await startup.ScalarAsync("SELECT (SELECT count(*) FROM paper_audit_entries) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM paper_orders)"));

        // §34: the application's own database is the paper cluster, on 5433 - never the decoy.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var c = new NpgsqlConnectionStringBuilder(Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetConnectionString(db.Database));
            Assert.Equal((5433, target.Database), (c.Port, c.Database));
            Assert.Equal(cluster + "|5433", (await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.SqlQueryRaw<string>(db.Database,
                "SELECT (SELECT system_identifier FROM pg_control_system())::text || '|' || inet_server_port()::text AS \"Value\"").ToListAsync())[0]);
        }

        var checkpoint = await ControlledPaperScenario.RunPhaseAsync(phase, startup, previous, _output.WriteLine);

        // §30: the dashboard reads what was persisted - read-only, with the walls visible.
        var status = await GetAsync(client, "/api/observability/status");
        var paper = await GetAsync(client, "/api/observability/paper");
        var risk = await GetAsync(client, "/api/observability/risk");
        var environment = status.GetProperty("environment");

        Assert.Equal(("ControlledPaperEnvironment", "Migration16Applied", "Enabled", "Disabled", "Blocked", "DeclaredControlledInstrumentsOnly"),
            (environment.GetProperty("environmentClass").GetString(), environment.GetProperty("migrationState").GetString(), environment.GetProperty("paperRuntimeWriter").GetString(),
             environment.GetProperty("liveExecution").GetString(), environment.GetProperty("realSecurityPaper").GetString(), environment.GetProperty("paperInstrumentScope").GetString()));
        Assert.Equal(("Paper", "Blocked", "Blocked", "Persisted"), (status.GetProperty("executionMode").GetString(), status.GetProperty("realSecurityPaperEligibility").GetString(),
            status.GetProperty("liveReadiness").GetString(), status.GetProperty("paperPersistence").GetString()));
        Assert.False(status.GetProperty("readyToTrade").GetBoolean());
        Assert.Equal(("Persisted", "Paper"), (paper.GetProperty("persistenceState").GetString(), paper.GetProperty("executionMode").GetString()));
        Assert.Equal(checkpoint.StateDigest, paper.GetProperty("stateDigest").GetString());
        Assert.NotEmpty(paper.GetProperty("fills").EnumerateArray());
        Assert.All(paper.GetProperty("fills").EnumerateArray(), f => Assert.True(f.GetProperty("referencePrice").GetDecimal() > 0m));
        Assert.Equal("Available", risk.GetProperty("state").GetString());
        Assert.False(risk.GetProperty("authorizesExecution").GetBoolean());

        // Still read-only: no mutation verb on the dashboard's surface.
        using (var post = await client.PostAsync(new Uri("/api/observability/paper", UriKind.Relative), new StringContent("{}")))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        }

        _output.WriteLine($"checkpoint P{phase}: sequence {checkpoint.Sequence} state {checkpoint.StateDigest} audit {checkpoint.AuditDigest} semantic {checkpoint.SemanticDigest} cash {checkpoint.Cash}");
        await File.WriteAllTextAsync(checkpointPath + ".p" + phase + ".json", ControlledPaperScenario.Serialize(checkpoint));
        await File.WriteAllTextAsync(checkpointPath + ".p" + phase + ".dashboard.json", JsonSerializer.Serialize(new { status, paper, risk }, Indented));
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(new Uri(route, UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}

internal static class PaperHarnessPaths
{
    public static string Declaration()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Repository root not found."), "declarations", "deployment", "paper-enablement-1-controlled-paper.json");
    }
}
