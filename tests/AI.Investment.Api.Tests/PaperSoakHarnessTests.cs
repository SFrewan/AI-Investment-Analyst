using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Tests.PaperSoak;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// PAPER-SOAK-1 Layer C: one lifecycle of the soak account's workload through the REAL application composition on the
/// ControlledPaperEnvironment, one process per lifecycle (scripts/rollout-paper-environment.ps1 -Step SoakLayerC). Gated on
/// <c>AIINV_PAPER_SOAK_PHASE</c>. Phases 1-5 run actions 0-399 on ai_investment_paper; phase 6 continues 400-419 on a
/// disposable restore of the post-soak backup.
/// </summary>
public sealed class PaperSoakHarnessTests : IClassFixture<ApiFactory>
{
    private static string AccountId => Environment.GetEnvironmentVariable("AIINV_PAPER_SOAK_ACCOUNT") is { Length: > 0 } a ? a : "controlled-paper-soak-1";

    /// <summary>soak-1 -> 1000, soak-2 -> 1001: the account's stream of the fixed seed.</summary>
    private static int AccountIndex => 999 + int.Parse(AccountId[^1..], CultureInfo.InvariantCulture);

    public const int Actions = 420;

    private const int PhaseSize = 80;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly ApiFactory _factory;
    private readonly ITestOutputHelper _output;

    public PaperSoakHarnessTests(ApiFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    private sealed class RealSoakHost(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string target) : IPaperSoakHost
    {
        public bool SupportsFaults => false;

        public async Task<T> WithRuntimeAsync<T>(Func<ControlledPaperRuntime, Task<T>> action, SoakFault fault = SoakFault.None)
        {
            await using var scope = host.Services.CreateAsyncScope();

            return await action(scope.ServiceProvider.GetRequiredService<ControlledPaperRuntime>());
        }

        public async Task<long?> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(target);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);

            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public void SetKillSwitch(bool engaged) => Environment.SetEnvironmentVariable(SafetyOptions.KillSwitchEnvironmentVariable, engaged ? "1" : null);
    }

    private sealed class TimingStore(IPaperAccountStore inner, SoakLatency latency) : IPaperAccountStore
    {
        public Task<PaperSaveResult> SaveAsync(PaperAccount account, CancellationToken cancellationToken = default) => SaveAsync(account, null, cancellationToken);

        public async Task<PaperSaveResult> SaveAsync(PaperAccount account, AI.Investment.Application.Observability.RecordedRiskAssessment? risk, CancellationToken cancellationToken = default)
        {
            var watch = Stopwatch.StartNew();
            var result = await inner.SaveAsync(account, risk, cancellationToken);
            latency.Add("save", watch.Elapsed.TotalMilliseconds);

            return result;
        }

        public Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default) => inner.LoadAsync(accountId, cancellationToken);
    }

    private static object Process(string label)
    {
        var managed = GC.GetTotalMemory(forceFullCollection: true);
        using var p = System.Diagnostics.Process.GetCurrentProcess();

        return new { label, managedHeapBytes = managed, workingSetBytes = p.WorkingSet64, privateBytes = p.PrivateMemorySize64, threads = p.Threads.Count, handles = p.HandleCount,
            gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2) };
    }

    [SkippableFact]
    public async Task One_soak_lifecycle_through_the_real_application()
    {
        var phaseText = Environment.GetEnvironmentVariable("AIINV_PAPER_SOAK_PHASE");
        var target = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_DB");
        Skip.If(string.IsNullOrWhiteSpace(phaseText) || string.IsNullOrWhiteSpace(target), "AIINV_PAPER_SOAK_PHASE is not set (scripts/rollout-paper-environment.ps1 -Step SoakLayerC)");

        var phase = int.Parse(phaseText!, CultureInfo.InvariantCulture);
        var cluster = Environment.GetEnvironmentVariable("AIINV_PAPER_SCENARIO_CLUSTER")!;
        var declarationPath = Environment.GetEnvironmentVariable("AIINV_PAPER_SOAK_DECLARATION")!;
        var outDir = Environment.GetEnvironmentVariable("AIINV_PAPER_SOAK_OUT")!;
        var c = new NpgsqlConnectionStringBuilder(target);
        Assert.Equal(("paper_runtime", 5433), (c.Username, c.Port));
        Assert.True(phase == 6 ? PaperDeploymentPreflight.IsDisposableName(c.Database!) : c.Database == PaperEnvironmentGuard.PaperDatabaseName, "phases 1-5 on ai_investment_paper, the continuation on a disposable restore");

        var workload = SoakWorkload.Generate(AccountId, Actions, accountIndex: AccountIndex, faults: false);
        using (var declared = JsonDocument.Parse(await File.ReadAllTextAsync(declarationPath)))
        {
            Assert.Equal(workload.Digest, declared.RootElement.GetProperty("SoakWorkloadDigest").GetString());
        }

        var latency = new SoakLatency();
        var memory = new List<object> { Process("phase start") };
        var settings = new Dictionary<string, string?>
        {
            [PaperEnvironmentOptions.ClassKey] = nameof(EnvironmentClass.ControlledPaperEnvironment),
            ["Database:ConnectionString"] = "Host=127.0.0.1;Port=5432;Database=ai_investment;Username=postgres",
            ["PaperEnvironment:DatabaseConnection"] = target,
            ["PaperEnvironment:ExpectedDatabaseName"] = c.Database,
            ["PaperEnvironment:ExecutionMode"] = "Paper",
            ["PaperEnvironment:PaperRuntimeWriterEnabled"] = "true",
            ["PaperEnvironment:RealSecurityPaperEnabled"] = "false",
            ["PaperEnvironment:LiveVenueEnabled"] = "false",
            ["PaperEnvironment:ClusterSystemIdentifier"] = cluster,
            ["PaperEnvironment:ControlledPaperDeclarationPath"] = declarationPath,
            ["PaperPersistence:ObservedAccountId"] = AccountId,
            ["Safety:KillSwitchEngaged"] = "false",
            ["Safety:Capabilities:0:Capability"] = "SimulatedExecution",
            ["Safety:Capabilities:0:Enabled"] = "true",
            ["Safety:Capabilities:0:MaxAutoExecuteRiskTier"] = "Medium",
            ["Providers:Eodhd:Enabled"] = "false",
            ["Providers:SecEdgar:Enabled"] = "false",
            ["DataPlane:SeedSourcesOnStartup"] = "false",
            ["OperationsHost:RunCycles"] = "false",
            ["OperationsHost:RunOutboxDispatcher"] = "false",
        };

        for (var i = 0; i < workload.AmbiguousKeys.Count; i++)
        {
            settings["SimulatedVenue:AmbiguousIdempotencyKeys:" + i.ToString(CultureInfo.InvariantCulture)] = workload.AmbiguousKeys[i];
        }

        await using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services => services.AddScoped<IPaperAccountStore>(sp => new TimingStore(new EfPaperAccountStore(sp.GetRequiredService<AppDbContext>()), latency)));
        });

        var real = new RealSoakHost(host, target!);
        var engine = new PaperSoakEngine(real, workload, latency, _output.WriteLine);
        using var client = host.CreateDefaultClientWithKey();
        var restart = new Dictionary<string, object?>();

        // Every lifecycle after the first: recover, prove the committed history unchanged, and re-issue the previous
        // lifecycle's last placed order - its acknowledgement "lost" - which must repeat nothing.
        var account = await real.WithRuntimeAsync(r => r.LoadAsync());

        if (phase > 1)
        {
            using var previous = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outDir, "layer-c-phase" + (phase - 1) + ".json")));
            var p = previous.RootElement;
            Assert.NotNull(account);
            restart["stateEqual"] = p.GetProperty("stateDigest").GetString() == account!.StateDigest();
            restart["auditEqual"] = p.GetProperty("auditDigest").GetString() == account.AuditDigest();
            restart["fundingRows"] = await real.ScalarAsync($"SELECT count(*) FROM ledger_entries WHERE paper_account_id = '{AccountId}' AND description LIKE 'Initial funding%'");
            Assert.True((bool)restart["stateEqual"]! && (bool)restart["auditEqual"]!, "the committed history changed across the restart");
            Assert.Equal(1L, restart["fundingRows"]);

            if (p.TryGetProperty("lostAck", out var lost) && lost.ValueKind == JsonValueKind.Object)
            {
                var command = new ControlledPaperOrderCommand(lost.GetProperty("key").GetString()!, new AI.Investment.Domain.Securities.SecurityId(Guid.Parse(lost.GetProperty("security").GetString()!)),
                    lost.GetProperty("label").GetString(), Enum.Parse<RiskSide>(lost.GetProperty("side").GetString()!), lost.GetProperty("quantity").GetDecimal(),
                    lost.GetProperty("snapshot").GetInt64(), DateTime.Parse(lost.GetProperty("at").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
                var retried = await real.WithRuntimeAsync(r => r.SubmitAsync(command));
                restart["lostAckRetry"] = retried.Outcome.ToString();
                Assert.Equal(ControlledPaperOutcome.NoChange, retried.Outcome);
                Assert.Equal(account.StateDigest(), (await real.WithRuntimeAsync(r => r.LoadAsync()))!.StateDigest());
            }
        }

        var (from, to) = phase == 6 ? (400, 420) : ((phase - 1) * PhaseSize, phase * PhaseSize);
        var dashboard = new List<double>();

        async Task ReadDashboardAsync()
        {
            var watch = Stopwatch.StartNew();

            foreach (var route in new[] { "/api/observability/status", "/api/observability/paper", "/api/observability/risk" })
            {
                using var response = await client.GetAsync(new Uri(route, UriKind.Relative));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            dashboard.Add(watch.Elapsed.TotalMilliseconds);
        }

        for (var block = from; block < to; block += 20)
        {
            await engine.RunAsync(block, Math.Min(block + 20, to), SoakWorkload.Start.AddMinutes(-1), checkpointEvery: 20);
            await ReadDashboardAsync();
            memory.Add(Process("after " + Math.Min(block + 20, to)));
        }

        account = (await real.WithRuntimeAsync(r => r.LoadAsync()))!;

        // The dashboard at the end of the lifecycle: Paper, synthetic-only, walls visible, bounded lists, read-only.
        using var statusResponse = await client.GetAsync(new Uri("/api/observability/status", UriKind.Relative));
        var status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync()).RootElement.Clone();
        using var paperResponse = await client.GetAsync(new Uri("/api/observability/paper", UriKind.Relative));
        var paper = JsonDocument.Parse(await paperResponse.Content.ReadAsStringAsync()).RootElement.Clone();
        var environment = status.GetProperty("environment");
        Assert.Equal(("Paper", "Enabled", "DeclaredControlledInstrumentsOnly", "Blocked", "Disabled"),
            (status.GetProperty("executionMode").GetString(), environment.GetProperty("paperRuntimeWriter").GetString(), environment.GetProperty("paperInstrumentScope").GetString(),
             environment.GetProperty("realSecurityPaper").GetString(), environment.GetProperty("liveExecution").GetString()));
        Assert.Equal(AccountId, paper.GetProperty("account").GetProperty("accountId").GetString());
        Assert.Equal(account.StateDigest(), paper.GetProperty("stateDigest").GetString());
        Assert.True(paper.GetProperty("orders").GetArrayLength() <= 200 && paper.GetProperty("fills").GetArrayLength() <= 200 && paper.GetProperty("audit").GetArrayLength() <= 200);
        using (var post = await client.PostAsync(new Uri("/api/observability/paper", UriKind.Relative), new StringContent("{}")))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        }

        // The last placed order of this lifecycle is the next lifecycle's "lost acknowledgement".
        var last = workload.Actions.Skip(from).Take(to - from).LastOrDefault(a => account.FindByIdempotencyKey(a.Key) is { } o && o.Intent.Side == RiskSide.Buy);
        object? lostAck = null;

        if (last is not null)
        {
            var o = account.FindByIdempotencyKey(last.Key)!;
            var index = Array.IndexOf(SoakWorkload.Instruments, o.Intent.SecurityId);
            lostAck = new { key = o.Intent.IdempotencyKey, security = o.Intent.SecurityId.Value.ToString("D"), label = o.Intent.DisplayInstrument, side = o.Intent.Side.ToString(),
                quantity = o.Intent.Quantity, snapshot = SoakWorkload.SnapshotFor(last.Seq, index), at = last.AtUtc.ToString("O", CultureInfo.InvariantCulture) };
        }

        memory.Add(Process("phase end"));
        var result = new
        {
            phase, from, to, database = c.Database, workloadDigest = workload.Digest, stateDigest = account.StateDigest(), auditDigest = account.AuditDigest(),
            semanticDigest = PaperSoakEngine.SemanticDigest(account), sequence = account.Sequence, cash = account.Cash.Amount, realised = account.RealisedPnL.Amount,
            orders = account.Orders.Count, fills = account.Orders.Sum(o => o.Fills.Count), restart, lostAck, counters = Counters(engine.Counters),
            outcomeDigest = engine.Counters.OutcomeDigest(), latency = latency.Samples.Keys.Order(StringComparer.Ordinal).Select(latency.Describe).ToList(),
            latencySamples = latency.Samples, dashboardMs = dashboard, memory,
            dashboardOrders = paper.GetProperty("orders").GetArrayLength(), dashboardFills = paper.GetProperty("fills").GetArrayLength(), dashboardAudit = paper.GetProperty("audit").GetArrayLength(),
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "layer-c-phase" + phase + ".json"), JsonSerializer.Serialize(result, Indented));
        _output.WriteLine($"soak phase {phase}: actions {from}-{to} unexpected {engine.Counters.Unexpected.Count} invariants {engine.Counters.InvariantFailures.Count} state {account.StateDigest()} sequence {account.Sequence}");

        Assert.Empty(engine.Counters.Unexpected);
        Assert.Empty(engine.Counters.InvariantFailures);
    }

    private static object Counters(SoakCounters x) => new
    {
        x.Attempts, x.Accepted, x.ExpectedRefusals, x.NoOps, unexpected = x.Unexpected, invariantFailures = x.InvariantFailures, x.DuplicateOrderAttempts, x.DuplicateOrderEconomicEffects,
        x.DuplicateFillAttempts, x.DuplicateFillEconomicEffects, x.AmbiguousOrdersCreated, x.AmbiguousOrdersAutoRetried, x.Reconciliations, x.ReconciliationMismatches, x.Resolutions,
        x.PrecisionGapRegressions, x.OutOfPolicyRefusals, x.Disposals, x.RepeatingAllocations, x.FullCloses, x.KillSwitchWriteAttempts, x.KillSwitchWrites, x.StaleOrFutureLeaks,
        x.Checkpoints, x.UnexpectedExceptions, byKind = x.ByKind, byOutcome = x.ByOutcome,
    };
}
