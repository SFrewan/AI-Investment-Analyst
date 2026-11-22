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
        Skip.If(string.IsNullOrWhiteSpace(Target) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AIINV_PAPER_PRECISION_STEP")), "AIINV_PAPER_SCENARIO_DB is not set (scripts/rollout-paper-environment.ps1 -Step Scenario)");

        var phase = int.Parse(Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_PHASE")!, CultureInfo.InvariantCulture);
        var checkpointPath = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CHECKPOINT")!;
        var cluster = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CLUSTER")!;
        var target = new NpgsqlConnectionStringBuilder(Target);

        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        Assert.True(target.Database == PaperEnvironmentGuard.PaperDatabaseName || AI.Investment.Infrastructure.Persistence.Paper.PaperDeploymentPreflight.IsDisposableName(target.Database!), target.Database);

        var previous = phase == 1 ? null : ControlledPaperScenario.Deserialize(await File.ReadAllTextAsync(checkpointPath + ".p" + (phase - 1) + ".json"));

        await using var host = Host(_factory, Target!, target.Database!, cluster);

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

    /// <summary>The real application composition, configured as the ControlledPaperEnvironment paper host with the writer enabled.</summary>
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(ApiFactory factory, string connection, string database, string cluster) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PaperEnvironmentOptions.ClassKey] = nameof(EnvironmentClass.ControlledPaperEnvironment),
                // A Production-shaped decoy, as the developer machine's user-secrets supply: the guard must never use it.
                ["Database:ConnectionString"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=postgres",
                ["PaperEnvironment:DatabaseConnection"] = connection,
                ["PaperEnvironment:ExpectedDatabaseName"] = database,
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

    /// <summary>
    /// PAPER-PRECISION-1: one controlled difficult partial sale on the RETAINED synthetic account, through the real
    /// application, one step per process: "sell" (CPB 1 of 6, a repeating allocation), "verify" (after a restart: reload,
    /// conservation, digest, dashboard), "close" (the final close absorbs the residual; disposable copies only).
    /// </summary>
    [SkippableFact]
    public async Task A_controlled_difficult_partial_sale_on_the_retained_synthetic_account()
    {
        var step = Environment.GetEnvironmentVariable("AIINV_PAPER_PRECISION_STEP");
        Skip.If(string.IsNullOrWhiteSpace(Target) || string.IsNullOrWhiteSpace(step), "AIINV_PAPER_SCENARIO_DB and AIINV_PAPER_PRECISION_STEP are not set");

        var checkpointPath = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CHECKPOINT")!;
        var cluster = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CLUSTER")!;
        var target = new NpgsqlConnectionStringBuilder(Target);
        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        var disposable = AI.Investment.Infrastructure.Persistence.Paper.PaperDeploymentPreflight.IsDisposableName(target.Database!);
        Assert.True(target.Database == PaperEnvironmentGuard.PaperDatabaseName || disposable, target.Database);

        await using var host = Host(_factory, Target!, target.Database!, cluster);
        var real = new RealHost(host, Target!);
        var usd = AI.Investment.Domain.ValueObjects.Currency.Create("USD");
        var cpb = ControlledPaperScenario.Cpb;
        var at = new DateTime(2026, 11, 23, 16, 0, 30, DateTimeKind.Utc);

        // Loading the retained history under the new policy is itself the replay proof: rehydration refuses any history
        // whose replay does not reproduce the stored state digest.
        var account = (await real.WithRuntimeAsync(r => r.LoadAsync()))!;
        var before = account.Positions.For(cpb, usd);
        _output.WriteLine($"loaded: sequence {account.Sequence} state {account.StateDigest()} CPB {before.Quantity} cost {before.CostBasis} cash {account.Cash} realised {account.RealisedPnL}");

        switch (step)
        {
            case "sell":
            {
                Assert.Equal((6m, 301.301m, 94_505.377m, 412.278m), (before.Quantity, before.CostBasis.Amount, account.Cash.Amount, account.RealisedPnL.Amount));
                var expected = AI.Investment.Domain.Portfolio.AccountingPrecisionPolicyV1.RelievedCost(before.CostBasis, before.Quantity, 1m);
                Assert.Equal(50.2168m, expected.Amount);

                var sold = await real.WithRuntimeAsync(r => r.SubmitAsync(new ControlledPaperOrderCommand("pp1-sell-cpb-1-of-6", cpb, "CPB", AI.Investment.Domain.Risk.RiskSide.Sell, 1m, 9, at)));
                _output.WriteLine($"sell: {sold.Outcome} {sold.Refusal} {sold.Detail}");
                Assert.Equal(ControlledPaperOutcome.Persisted, sold.Outcome);

                account = (await real.WithRuntimeAsync(r => r.LoadAsync()))!;
                var after = account.Positions.For(cpb, usd);
                Assert.Equal(before.CostBasis, expected.Add(after.CostBasis));
                Assert.Equal((5m, 251.0842m, 94_556.326m, 413.0102m), (after.Quantity, after.CostBasis.Amount, account.Cash.Amount, account.RealisedPnL.Amount));
                break;
            }

            case "verify":
            {
                var previous = JsonDocument.Parse(await File.ReadAllTextAsync(checkpointPath + ".precision-sell.json")).RootElement;
                Assert.Equal(previous.GetProperty("state").GetString(), account.StateDigest());
                Assert.Equal(previous.GetProperty("audit").GetString(), account.AuditDigest());
                Assert.Equal((5m, 251.0842m, 94_556.326m, 413.0102m), (before.Quantity, before.CostBasis.Amount, account.Cash.Amount, account.RealisedPnL.Amount));
                break;
            }

            case "close":
            {
                Assert.True(disposable, "the residual close is rehearsed on a disposable copy only");
                var closed = await real.WithRuntimeAsync(r => r.SubmitAsync(new ControlledPaperOrderCommand("pp1-close-cpb", cpb, "CPB", AI.Investment.Domain.Risk.RiskSide.Sell, 5m, 9, at.AddSeconds(30))));
                Assert.Equal(ControlledPaperOutcome.Persisted, closed.Outcome);
                account = (await real.WithRuntimeAsync(r => r.LoadAsync()))!;
                var after = account.Positions.For(cpb, usd);
                Assert.Equal((0m, 0m, 94_811.071m, 416.671m), (after.Quantity, after.CostBasis.Amount, account.Cash.Amount, account.RealisedPnL.Amount));
                Assert.Contains(account.Audit, a => a.Detail.EndsWith("|relieved=USD:251.0842|accounting=accounting-precision@1", StringComparison.Ordinal));
                break;
            }

            default:
                throw new InvalidOperationException("unknown step " + step);
        }

        await ControlledPaperScenario.AssertPaperMarkerInvariantAsync(real);

        using var client = host.CreateDefaultClientWithKey();
        var paper = await GetAsync(client, "/api/observability/paper");
        Assert.Equal(("Persisted", "Paper"), (paper.GetProperty("persistenceState").GetString(), paper.GetProperty("executionMode").GetString()));
        Assert.Equal(account.StateDigest(), paper.GetProperty("stateDigest").GetString());

        var record = new { step, sequence = account.Sequence, state = account.StateDigest(), audit = account.AuditDigest(), cash = account.Cash.Amount, realised = account.RealisedPnL.Amount,
            cpbQuantity = account.Positions.For(cpb, usd).Quantity, cpbCost = account.Positions.For(cpb, usd).CostBasis.Amount, dashboardStateDigest = paper.GetProperty("stateDigest").GetString() };
        _output.WriteLine("precision " + JsonSerializer.Serialize(record));
        await File.WriteAllTextAsync(checkpointPath + ".precision-" + step + ".json", JsonSerializer.Serialize(record, Indented));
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
