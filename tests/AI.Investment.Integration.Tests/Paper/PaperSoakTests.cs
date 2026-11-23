using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Tests.PaperSoak;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>Shared composition for the in-process soak layers: everything real except the store (A) and the operator kill switch (a flag).</summary>
internal abstract class SoakHostBase : IPaperSoakHost
{
    protected SoakHostBase(SoakWorkload workload, SoakLatency latency)
    {
        Workload = workload;
        Latency = latency;
        Declaration = ControlledPaperDeclaration.Load(ControlledPaperScenarioTests.DeclarationPath());
    }

    protected SoakWorkload Workload { get; }

    protected SoakLatency Latency { get; }

    protected ControlledPaperDeclaration Declaration { get; }

    protected bool Killed { get; private set; }

    public bool SupportsFaults => true;

    public void SetKillSwitch(bool engaged) => Killed = engaged;

    public abstract Task<long?> ScalarAsync(string sql);

    /// <summary>PAPER-HARDENING-1A: a host that can fail INSIDE the transaction (between the account SQL and the risk SQL) does so for BeforeRisk.</summary>
    protected virtual bool FailsRiskInsideTransaction => false;

    protected abstract (IPaperAccountStore Store, IWriteAuthorization Authorization, IAsyncDisposable? Scope) Stores(SoakFault fault);

    public async Task<T> WithRuntimeAsync<T>(Func<ControlledPaperRuntime, Task<T>> action, SoakFault fault = SoakFault.None)
    {
        var (store, authorization, scope) = Stores(fault);

        try
        {
            var options = new ControlledPaperRuntimeOptions
            {
                Mode = ExecutionMode.Paper, AccountId = Workload.AccountId, Currency = Declaration.Currency, InitialFunding = Declaration.InitialFunding,
                RiskPolicy = Declaration.RiskPolicy, FillPolicy = Declaration.FillPolicy,
            };
            var venue = new SimulatedVenue(Options.Create(new SimulatedVenueOptions { AmbiguousIdempotencyKeys = [.. Workload.AmbiguousKeys] }), new Clock());
            var runtime = new ControlledPaperRuntime(options, new FaultStore(store, FailsRiskInsideTransaction ? (fault == SoakFault.BeforeRisk ? SoakFault.None : fault) : fault, Latency), authorization, new PolicyEngine(),
                new Policy(() => Killed), new Switch(() => Killed), new ControlledPaperInstrumentEligibility(Declaration), venue, Workload.Market());

            return await action(runtime);
        }
        finally
        {
            if (scope is not null)
            {
                await scope.DisposeAsync();
            }
        }
    }

    private sealed class FaultStore(IPaperAccountStore inner, SoakFault fault, SoakLatency latency) : IPaperAccountStore
    {
        public Task<PaperSaveResult> SaveAsync(PaperAccount account, CancellationToken cancellationToken = default) => SaveAsync(account, null, cancellationToken);

        public async Task<PaperSaveResult> SaveAsync(PaperAccount account, RecordedRiskAssessment? risk, CancellationToken cancellationToken = default)
        {
            // BeforeRisk on a host without an in-transaction seam: the unit of work fails before it commits - nothing is stored.
            if (fault == SoakFault.BeforeSave || (fault == SoakFault.BeforeRisk && risk is not null))
            {
                throw new InjectedSoakFaultException(fault);
            }

            var watch = Stopwatch.StartNew();
            var saved = await inner.SaveAsync(account, risk, cancellationToken);
            latency.Add("save", watch.Elapsed.TotalMilliseconds);

            return fault == SoakFault.AfterSave && saved.Outcome == PaperSaveOutcome.Saved ? throw new InjectedSoakFaultException(fault) : saved;
        }

        public Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default) => inner.LoadAsync(accountId, cancellationToken);
    }
    private sealed class Policy(Func<bool> killed) : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(PolicyContext.Create(
            "PaperSoak", killed() ? KillSwitchState.Engaged : KillSwitchState.Disengaged, [CapabilityPolicy.Create(Capability.SimulatedExecution, enabled: true, RiskTier.Medium)]));
    }

    private sealed class Switch(Func<bool> killed) : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(killed() ? KillSwitchState.Engaged : KillSwitchState.Disengaged);
    }

    private sealed class Clock : IClock
    {
        public DateTime UtcNow => SoakWorkload.Start;
    }
}

/// <summary>
/// Layer A: an in-memory store that persists by snapshot and loads the FULL history as an @2 account (PAPER-HARDENING-1B: what
/// the 1B store does below an account's first snapshot), with the production precision guard.
/// </summary>
internal sealed class InMemorySoakHost(SoakWorkload workload, SoakLatency latency) : SoakHostBase(workload, latency)
{
    private readonly Dictionary<string, PaperAccountSnapshot> _accounts = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _risk = [];

    public IReadOnlySet<Guid> RiskIds => _risk;

    public override Task<long?> ScalarAsync(string sql) => Task.FromResult<long?>(null);

    protected override (IPaperAccountStore, IWriteAuthorization, IAsyncDisposable?) Stores(SoakFault fault) =>
        (new Store(_accounts, _risk), new ScopedWriteAuthorization(), null);

    /// <summary>Atomic like the real store: the account snapshot and the assessment id are stored together or not at all.</summary>
    private sealed class Store(Dictionary<string, PaperAccountSnapshot> accounts, HashSet<Guid> risk) : IPaperAccountStore
    {
        public Task<PaperSaveResult> SaveAsync(PaperAccount account, CancellationToken cancellationToken = default) => SaveAsync(account, null, cancellationToken);

        public Task<PaperSaveResult> SaveAsync(PaperAccount account, RecordedRiskAssessment? assessment, CancellationToken cancellationToken = default)
        {
            var s = account.Snapshot();

            if (PaperRecordMapping.PrecisionProblem(account.Records()) is { } problem)
            {
                return Task.FromResult(new PaperSaveResult(PaperSaveOutcome.PrecisionExceeded, problem));
            }

            if (accounts.TryGetValue(s.AccountId, out var stored))
            {
                if (s.Sequence == stored.Sequence)
                {
                    return Task.FromResult(new PaperSaveResult(PaperSaveOutcome.NothingToSave, "identical"));
                }

                if (s.Sequence < stored.Sequence || account.AuditDigest(stored.Sequence) != stored.AuditDigest)
                {
                    return Task.FromResult(new PaperSaveResult(PaperSaveOutcome.ConcurrentWriteRejected, "diverged"));
                }
            }

            accounts[s.AccountId] = s;

            if (assessment is not null)
            {
                risk.Add(assessment.Assessment.AssessmentId);
            }

            return Task.FromResult(new PaperSaveResult(PaperSaveOutcome.Saved, "saved"));
        }

        public Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(accounts.TryGetValue(accountId, out var s) ? PaperTestHistory.ReloadV2(s) : null);
    }

}

/// <summary>Layer B: the real EF stores on a disposable paper-cluster database, as paper_runtime.</summary>
internal sealed class DatabaseSoakHost(SoakWorkload workload, SoakLatency latency, string connection) : SoakHostBase(workload, latency), IPaperSoakHost
{
    /// <summary>PAPER-HARDENING-1B: the deep verifier, read only, over the authoritative rows.</summary>
    public async Task<IReadOnlyList<string>> VerifyHistoryAsync(string accountId)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, new ScopedWriteAuthorization());

        return (await new PaperHistoryVerifier(db).VerifyAsync(accountId, verifyState: true)).Findings;
    }

    public override async Task<long?> ScalarAsync(string sql)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    protected override bool FailsRiskInsideTransaction => true;

    protected override (IPaperAccountStore, IWriteAuthorization, IAsyncDisposable?) Stores(SoakFault fault)
    {
        var authorization = new ScopedWriteAuthorization();
        var builder = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection);

        if (fault == SoakFault.BeforeRisk)
        {
            builder.AddInterceptors(SoakTransactionFaults.BeforeRisk());
        }

        var db = new AppDbContext(builder.Options, authorization);

        return (new EfPaperAccountStore(db), authorization, db);
    }
}

/// <summary>PAPER-SOAK-1 layers A and B, the workload's reproducibility, and the soak declaration generator.</summary>
public sealed class PaperSoakTests
{
    private readonly ITestOutputHelper _output;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static readonly decimal[] AwkwardQuantities = [3m, 6m, 7m, 9m, 11m, 13m, 17m, 19m, 23m];

    private static readonly int[] AwkwardDenominators = [3, 6, 7, 9, 11, 13, 17, 19, 23];

    public PaperSoakTests(ITestOutputHelper output) => _output = output;

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    internal static object Process(string label)
    {
        var managed = GC.GetTotalMemory(forceFullCollection: true);
        using var p = System.Diagnostics.Process.GetCurrentProcess();

        return new { label, managedHeapBytes = managed, workingSetBytes = p.WorkingSet64, privateBytes = p.PrivateMemorySize64, threads = p.Threads.Count, handles = p.HandleCount,
            gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2) };
    }

    [Fact]
    public void The_workload_is_reproducible_from_version_seed_and_sequence_alone()
    {
        var a = SoakWorkload.Generate("soak-repro", 600);
        var b = SoakWorkload.Generate("soak-repro", 600);
        var other = SoakWorkload.Generate("soak-repro", 600, seed: 1);

        Assert.Equal(a.Digest, b.Digest);
        Assert.NotEqual(a.Digest, other.Digest);
        Assert.Equal(SoakWorkload.PolicyVersion, "paper-soak@1");
        Assert.Equal(20261122UL, SoakWorkload.DefaultSeed);

        // Every category of §5 is present, and every buy quantity set covers the awkward denominators of §6.
        foreach (SoakKind kind in Enum.GetValues<SoakKind>())
        {
            Assert.Contains(a.Actions, x => x.Kind == kind);
        }

        Assert.All(AwkwardQuantities, q => Assert.Contains(a.Actions, x => x.Kind == SoakKind.Buy && x.Quantity == q));
        Assert.All(AwkwardDenominators, d => Assert.Contains(a.Actions, x => x.Kind == SoakKind.Sell && x.Denominator == d));
    }

    /// <summary>The digests recorded in declarations/deployment/paper-soak-1.json are reproduced from (version, seed, account) alone.</summary>
    [Fact]
    public void The_recorded_soak_workload_digests_are_reproduced_from_the_seed()
    {
        Assert.Equal("474cd26d5c493db22ef49fb485e9568125dbe87ce70e02daffdf3ba463000807", SoakWorkload.Generate("soak-a-00", 1000, accountIndex: 0).Digest);
        Assert.Equal("3c01ba177c8bd3e579e72470b8220cda95c845955a0db95ba120e73bbef7a88f", SoakWorkload.Generate("soak-a-09", 1000, accountIndex: 9).Digest);
        Assert.Equal("d8eecae53bab01684742ce5e57b966123983dff52689579ad30af748af2e63a1", SoakWorkload.Generate("soak-b-0", 500, accountIndex: 100).Digest);
        Assert.Equal("c0ebd74ae1f3ac34d0c87eeab9d956ce986705832c156d4dd0d592f0e04db0d3", SoakWorkload.Generate("controlled-paper-soak-2", 420, accountIndex: 1001, faults: false).Digest);
        Assert.Equal("c89a05c15e4b7211fd5250717fe8ea579ab88122f854f26d268449c3004240f3", SoakWorkload.Generate("controlled-paper-soak-1", 420, accountIndex: 1000, faults: false).Digest);
    }
    /// <summary>A bounded Layer A in the full suite: 600 actions, every category, zero unexpected outcomes, conservation throughout.</summary>
    [Fact]
    public async Task A_bounded_soak_has_no_unexpected_outcome_and_conserves_cost()
    {
        var latency = new SoakLatency();
        var workload = SoakWorkload.Generate("soak-suite", 600);
        var engine = new PaperSoakEngine(new InMemorySoakHost(workload, latency), workload, latency, _output.WriteLine);

        await engine.RunAsync(0, 600, SoakWorkload.Start.AddMinutes(-1));

        Assert.Empty(engine.Counters.Unexpected);
        Assert.Empty(engine.Counters.InvariantFailures);
        Assert.True(engine.Counters.Disposals > 0 && engine.Counters.RepeatingAllocations > 0 && engine.Counters.FullCloses > 0);
        Assert.Equal(0, engine.Counters.DuplicateOrderEconomicEffects + engine.Counters.DuplicateFillEconomicEffects + engine.Counters.AmbiguousOrdersAutoRetried + engine.Counters.KillSwitchWrites);
    }

    /// <summary>Layer A: gated by AIINV_PAPER_SOAK_LAYER_A (output path). 10 accounts x 1,000 actions, then a replay of account 0.</summary>
    [SkippableFact]
    public async Task Layer_A_fast_soak()
    {
        var output = Env("AIINV_PAPER_SOAK_LAYER_A");
        Skip.If(string.IsNullOrWhiteSpace(output), "AIINV_PAPER_SOAK_LAYER_A is not set");

        var latency = new SoakLatency();
        var accounts = new List<object>();
        var totals = new SoakCounters();
        var memory = new List<object> { Process("start") };
        var watch = Stopwatch.StartNew();

        for (var i = 0; i < 10; i++)
        {
            var workload = SoakWorkload.Generate("soak-a-" + i.ToString("D2", CultureInfo.InvariantCulture), 1000, accountIndex: i);
            var host = new InMemorySoakHost(workload, latency);
            var engine = new PaperSoakEngine(host, workload, latency, _output.WriteLine);
            await engine.RunAsync(0, 1000, SoakWorkload.Start.AddMinutes(-1));
            var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
            accounts.Add(Summary(workload, engine.Counters, account));
            Accumulate(totals, engine.Counters);
            memory.Add(Process("after account " + i));
        }

        // §28: replay account 0 from the same seed on a fresh store.
        var replayWorkload = SoakWorkload.Generate("soak-a-00", 1000, accountIndex: 0);
        var replayHost = new InMemorySoakHost(replayWorkload, new SoakLatency());
        var replay = new PaperSoakEngine(replayHost, replayWorkload, new SoakLatency(), _output.WriteLine);
        await replay.RunAsync(0, 1000, SoakWorkload.Start.AddMinutes(-1));
        var replayAccount = (await replayHost.WithRuntimeAsync(r => r.LoadAsync()))!;

        var result = new { layer = "A", seconds = watch.Elapsed.TotalSeconds, accounts, totals = Totals(totals), replay = Summary(replayWorkload, replay.Counters, replayAccount),
            latency = latency.Samples.Keys.Order(StringComparer.Ordinal).Select(latency.Describe).ToList(), memory };
        await File.WriteAllTextAsync(output!, JsonSerializer.Serialize(result, Indented));

        Assert.Empty(totals.Unexpected);
        Assert.Empty(totals.InvariantFailures);
        Assert.True(totals.Attempts >= 10_000);
    }

    /// <summary>Layer B: gated by AIINV_PAPER_SOAK_DB (paper_runtime on a disposable paper-cluster copy) and AIINV_PAPER_SOAK_LAYER_B (output).</summary>
    [SkippableFact]
    public async Task Layer_B_persistence_soak()
    {
        var connection = Env("AIINV_PAPER_SOAK_DB");
        var output = Env("AIINV_PAPER_SOAK_LAYER_B");
        Skip.If(string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(output), "AIINV_PAPER_SOAK_DB / AIINV_PAPER_SOAK_LAYER_B are not set");

        var target = new NpgsqlConnectionStringBuilder(connection);
        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        Assert.True(PaperDeploymentPreflight.IsDisposableName(target.Database!), "Layer B runs on a disposable paper-cluster copy only");

        var latency = new SoakLatency();
        var totals = new SoakCounters();
        var accounts = new List<object>();
        var samples = new List<object>();
        var watch = Stopwatch.StartNew();
        var size = new DatabaseSoakHost(SoakWorkload.Generate("x", 1), latency, connection!);
        var sizeBefore = await size.ScalarAsync("SELECT pg_database_size(current_database())");
        var rowsBefore = await Rows(size);

        for (var i = 0; i < 4; i++)
        {
            var workload = SoakWorkload.Generate("soak-b-" + i.ToString(CultureInfo.InvariantCulture), 500, accountIndex: 100 + i);
            var host = new DatabaseSoakHost(workload, latency, connection!);
            var engine = new PaperSoakEngine(host, workload, latency, _output.WriteLine);

            // Ten-plus logical restarts: run in blocks of 50; between blocks a fresh load must reproduce the committed digests.
            string? lastState = null;
            string? lastAudit = null;

            for (var block = 0; block < 10; block++)
            {
                if (lastState is not null)
                {
                    var reloaded = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
                    engine.Counters.Restarts++;

                    if (reloaded.StateDigest() != lastState || reloaded.AuditDigest() != lastAudit)
                    {
                        engine.Counters.RecoveryFailures++;
                    }
                }

                await engine.RunAsync(block * 50, (block + 1) * 50, SoakWorkload.Start.AddMinutes(-1));
                var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
                (lastState, lastAudit) = (account.StateDigest(), account.AuditDigest());
                samples.Add(new { account = workload.AccountId, block, process = Process("block"), connections = await Connections(host) });
            }

            var final = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
            accounts.Add(Summary(workload, engine.Counters, final));
            Accumulate(totals, engine.Counters);
        }

        var result = new
        {
            layer = "B", seconds = watch.Elapsed.TotalSeconds, accounts, totals = Totals(totals),
            database = new { sizeBefore, sizeAfter = await size.ScalarAsync("SELECT pg_database_size(current_database())"), rowsBefore, rowsAfter = await Rows(size) },
            latency = latency.Samples.Keys.Order(StringComparer.Ordinal).Select(latency.Describe).ToList(), samples,
        };
        await File.WriteAllTextAsync(output!, JsonSerializer.Serialize(result, Indented));

        Assert.Empty(totals.Unexpected);
        Assert.Empty(totals.InvariantFailures);
        Assert.Equal(0, totals.RecoveryFailures);
        Assert.True(totals.Attempts >= 2_000);
    }

    /// <summary>
    /// PAPER-HARDENING-1B §45: the soak on a disposable MIGRATION-18 paper-cluster copy (a restore of the real-paper backup, taken
    /// 16 -> 17 -> 18 with the reviewed scripts), as paper_runtime under policy-3 grants. Four new @2 accounts x 500 actions =
    /// 2,000 attempts: buys, partial fills, partial sells, full closes, ambiguity, reconciliation, duplicate orders and fills,
    /// injected faults (BeforeRisk inside the one transaction, before and after the save), the kill switch, restarts every 50
    /// actions, a concurrent BOUNDED dashboard reader per account, and the deep verifier at every checkpoint. Each account
    /// crosses the 500-sequence threshold several times. Gated: AIINV_PAPER_SOAK_DB and AIINV_PAPER_HARDENING18_SOAK.
    /// </summary>
    [SkippableFact]
    public async Task Hardening_soak_on_migration_eighteen()
    {
        var connection = Env("AIINV_PAPER_SOAK_DB");
        var output = Env("AIINV_PAPER_HARDENING18_SOAK");
        Skip.If(string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(output), "AIINV_PAPER_SOAK_DB / AIINV_PAPER_HARDENING18_SOAK are not set");

        var target = new NpgsqlConnectionStringBuilder(connection);
        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        Assert.True(PaperDeploymentPreflight.IsDisposableName(target.Database!), "the migration-18 soak runs on a disposable paper-cluster copy only");

        var latency = new SoakLatency();
        var totals = new SoakCounters();
        var accounts = new List<object>();
        var watch = Stopwatch.StartNew();
        var size = new DatabaseSoakHost(SoakWorkload.Generate("x", 1), latency, connection!);
        Assert.Equal(18L, await size.ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\""));
        var sizeBefore = await size.ScalarAsync("SELECT pg_database_size(current_database())");
        var reads = 0;
        var readFailures = new List<string>();
        var unexpectedRebuilds = 0;
        var tornReads = 0;

        for (var i = 0; i < 4; i++)
        {
            var workload = SoakWorkload.Generate("soak-18-" + i.ToString(CultureInfo.InvariantCulture), 500, accountIndex: 400 + i);
            var host = new DatabaseSoakHost(workload, latency, connection!);
            var engine = new PaperSoakEngine(host, workload, latency, _output.WriteLine);

            using var stop = new CancellationTokenSource();
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        // The dashboard's bounded read (one REPEATABLE READ snapshot) and the bounded risk consistency.
                        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, new ScopedWriteAuthorization());
                        var read = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = workload.AccountId }), new ControlledPaperRuntimeOptions())
                            .ReadAsync(KillSwitchState.Disengaged, SoakWorkload.Start);
                        var consistency = await new EfRiskAssessmentSource(db).ConsistencyAsync();

                        if (read.Persistence == PaperPersistenceState.HistoryUnavailable)
                        {
                            Interlocked.Increment(ref unexpectedRebuilds);
                        }

                        if (read.View is { } view && (view.Orders.Count > OperationsObservatory.MaxRows || view.Fills.Count > OperationsObservatory.MaxRows || view.Audit.Count > OperationsObservatory.MaxRows))
                        {
                            lock (readFailures)
                            {
                                readFailures.Add("unbounded dashboard list");
                            }
                        }

                        if (consistency.State != RiskProjectionConsistency.Healthy && consistency.State != RiskProjectionConsistency.NotChecked)
                        {
                            lock (readFailures)
                            {
                                readFailures.Add("risk projection " + consistency.State + " missing " + consistency.MissingAssessmentRows);
                            }
                        }

                        Interlocked.Increment(ref reads);
                    }
#pragma warning disable CA1031 // The soak counts every failure a concurrent reader sees (a torn read would be one).
                    catch (Exception e)
#pragma warning restore CA1031
                    {
                        Interlocked.Increment(ref tornReads);

                        lock (readFailures)
                        {
                            readFailures.Add(e.GetType().Name + ": " + e.Message);
                        }
                    }

                    await Task.Delay(50);
                }
            });

            string? lastState = null;
            string? lastCommitment = null;

            for (var block = 0; block < 10; block++)
            {
                if (lastState is not null)
                {
                    // A restart: a fresh runtime composition reloads the account (snapshot + tail).
                    var reloaded = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
                    engine.Counters.Restarts++;

                    if (reloaded.StateDigestV2() != lastState || reloaded.RunningState().Commitment != lastCommitment)
                    {
                        engine.Counters.RecoveryFailures++;
                    }
                }

                await engine.RunAsync(block * 50, (block + 1) * 50, SoakWorkload.Start.AddMinutes(-1));
                var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
                (lastState, lastCommitment) = (account.StateDigestV2(), account.RunningState().Commitment);
            }

            await stop.CancelAsync();
            await reader;

            var final = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
            var snapshots = await size.ScalarAsync($"SELECT count(*) FROM paper_account_snapshots WHERE account_id = '{workload.AccountId}'");
            var deep = await host.VerifyHistoryAsync(workload.AccountId);
            engine.Counters.SnapshotIntegrityFailures += deep.Count;

            accounts.Add(new
            {
                account = workload.AccountId, sequence = final.Sequence, baseSequence = final.BaseSequence, resumed = final.IsResumed, snapshots,
                orders = await size.ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{workload.AccountId}'"),
                fills = await size.ScalarAsync($"SELECT count(*) FROM paper_fills WHERE account_id = '{workload.AccountId}'"),
                cash = final.Cash.Amount, realised = final.RealisedPnL.Amount, stateDigestV2 = final.StateDigestV2(), deepVerifier = deep.Count == 0 ? "Green" : string.Join("; ", deep),
                counters = Totals(engine.Counters),
            });
            Accumulate(totals, engine.Counters);
        }

        long? Scalar(string sql) => size.ScalarAsync(sql).GetAwaiter().GetResult();
        await using var checkDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, new ScopedWriteAuthorization());
        var risk = await new RiskProjectionConsistencyChecker(checkDb).CheckAsync(null, verifyLimitDigests: true);
        var unmarked = Scalar("SELECT (SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL OR paper_ordinal IS NULL) + (SELECT count(*) FROM position_events WHERE paper_account_id IS NULL OR security_id IS NULL OR sequence IS NULL)");

        var result = new
        {
            layer = "hardening-18", migration = 18, seconds = watch.Elapsed.TotalSeconds, accounts, totals = Totals(totals),
            dashboard = new { reads, failures = readFailures.Count, tornReads, unexpectedRebuilds, samples = readFailures.Take(20).ToList() },
            risk = new { risk.State, risk.AuthoritativeAssessmentCount, risk.ProjectionAssessmentCount, risk.MissingAssessmentRows, risk.UnexpectedAssessmentRows, risk.AssessmentDigestMismatches, risk.MissingLimitResults, risk.UnexpectedLimitResults },
            markers = new { unmarkedRows = unmarked },
            snapshots = Scalar("SELECT count(*) FROM paper_account_snapshots"),
            database = new { sizeBefore, sizeAfter = await size.ScalarAsync("SELECT pg_database_size(current_database())") },
            latency = latency.Samples.Keys.Order(StringComparer.Ordinal).Select(latency.Describe).ToList(),
        };
        await File.WriteAllTextAsync(output!, JsonSerializer.Serialize(result, Indented));

        Assert.True(totals.Attempts >= 2_000);
        Assert.Empty(totals.Unexpected);
        Assert.Empty(totals.InvariantFailures);
        Assert.Equal(0, totals.RiskReadModelGaps);
        Assert.Equal(0, totals.DuplicateOrderEconomicEffects + totals.DuplicateFillEconomicEffects);
        Assert.Equal(0, totals.RecoveryFailures);
        Assert.Equal(0, totals.SnapshotIntegrityFailures);
        Assert.Equal(0, tornReads);
        Assert.Equal(0, unexpectedRebuilds);
        Assert.Empty(readFailures);
        Assert.Equal(RiskProjectionConsistency.Healthy, risk.State);
        Assert.Equal(0L, unmarked);
        Assert.True(Scalar("SELECT count(*) FROM paper_account_snapshots WHERE kind = 'Threshold'") >= 8, "the soak must cross the snapshot threshold repeatedly");
    }

    /// <summary>
    /// PAPER-HARDENING-1A §37: the bounded hardening soak on a disposable MIGRATION-17 paper-cluster copy, as paper_runtime under
    /// policy-2 grants. Layer B's workload (2,000 attempts, restarts, faults - BeforeRisk now inside the one transaction -
    /// ambiguity, V2 reconciliation with relevant-only statements) with a concurrent dashboard reader per account, and the
    /// risk projection, marker, growth and torn-read census at the end. Gated: AIINV_PAPER_SOAK_DB and AIINV_PAPER_HARDENING_SOAK.
    /// </summary>
    [SkippableFact]
    public async Task Hardening_soak_on_migration_seventeen()
    {
        var connection = Env("AIINV_PAPER_SOAK_DB");
        var output = Env("AIINV_PAPER_HARDENING_SOAK");
        Skip.If(string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(output), "AIINV_PAPER_SOAK_DB / AIINV_PAPER_HARDENING_SOAK are not set");

        var target = new NpgsqlConnectionStringBuilder(connection);
        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        Assert.True(PaperDeploymentPreflight.IsDisposableName(target.Database!), "the hardening soak runs on a disposable paper-cluster copy only");

        var latency = new SoakLatency();
        var totals = new SoakCounters();
        var accounts = new List<object>();
        var samples = new List<object>();
        var watch = Stopwatch.StartNew();
        var size = new DatabaseSoakHost(SoakWorkload.Generate("x", 1), latency, connection!);
        Assert.Equal(17L, await size.ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\""));
        var sizeBefore = await size.ScalarAsync("SELECT pg_database_size(current_database())");
        var rowsBefore = await Rows(size);
        var reads = 0;
        var readFailures = new List<string>();
        var v1Theoretical = 0L;

        for (var i = 0; i < 4; i++)
        {
            var workload = SoakWorkload.Generate("soak-h-" + i.ToString(CultureInfo.InvariantCulture), 500, accountIndex: 200 + i);
            var host = new DatabaseSoakHost(workload, latency, connection!);
            var engine = new PaperSoakEngine(host, workload, latency, _output.WriteLine);

            using var stop = new CancellationTokenSource();
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        // The dashboard's reads: the account (REPEATABLE READ), the bounded risk consistency, and the projection.
                        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, new ScopedWriteAuthorization());
                        var observed = await new EfPaperExecutionStateSource(db, new EfPaperAccountStore(db), Options.Create(new PaperPersistenceOptions { ObservedAccountId = workload.AccountId })).ReadAsync();
                        var consistency = await new EfRiskAssessmentSource(db).ConsistencyAsync();

                        if (observed.State is { } state)
                        {
                            var view = OperationsObservatory.Project(state, KillSwitchState.Disengaged, SoakWorkload.Start);

                            if (view.Orders.Count > OperationsObservatory.MaxRows || view.Fills.Count > OperationsObservatory.MaxRows || view.Audit.Count > OperationsObservatory.MaxRows)
                            {
                                lock (readFailures)
                                {
                                    readFailures.Add("unbounded dashboard list");
                                }
                            }
                        }

                        if (consistency.State != RiskProjectionConsistency.Healthy && consistency.State != RiskProjectionConsistency.NotChecked)
                        {
                            lock (readFailures)
                            {
                                readFailures.Add("risk projection " + consistency.State + " missing " + consistency.MissingAssessmentRows);
                            }
                        }

                        Interlocked.Increment(ref reads);
                    }
#pragma warning disable CA1031 // The soak counts every failure a concurrent reader sees (a torn read would be one).
                    catch (Exception e)
#pragma warning restore CA1031
                    {
                        lock (readFailures)
                        {
                            readFailures.Add(e.GetType().Name + ": " + e.Message);
                        }
                    }

                    await Task.Delay(50);
                }
            });

            string? lastState = null;
            string? lastAudit = null;

            for (var block = 0; block < 10; block++)
            {
                if (lastState is not null)
                {
                    var reloaded = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
                    engine.Counters.Restarts++;

                    if (reloaded.StateDigest() != lastState || reloaded.AuditDigest() != lastAudit)
                    {
                        engine.Counters.RecoveryFailures++;
                    }
                }

                await engine.RunAsync(block * 50, (block + 1) * 50, SoakWorkload.Start.AddMinutes(-1));
                var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
                (lastState, lastAudit) = (account.StateDigest(), account.AuditDigest());
                samples.Add(new { account = workload.AccountId, block, process = Process("block"), connections = await Connections(host) });
            }

            await stop.CancelAsync();
            await reader;

            var final = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;

            // What reconciliation-persistence@1 would have stored: every order existing at each reconciliation, the
            // positions and cash - read from the account's own audit of what each one compared.
            foreach (var r in final.Reconciliations)
            {
                var existing = final.Orders.Count(o => o.Transitions.Min(t => t.Sequence) < r.Sequence);
                var detail = final.Audit.Single(a => a.Kind == PaperAuditKind.Reconciled && a.Sequence == r.Sequence).Detail;
                v1Theoretical += existing + detail.Split(';').Count(p => p.StartsWith("position:", StringComparison.Ordinal)) + 1;
            }

            accounts.Add(Summary(workload, engine.Counters, final));
            Accumulate(totals, engine.Counters);
        }

        long? Scalar(string sql) => size.ScalarAsync(sql).GetAwaiter().GetResult();
        await using var checkDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, new ScopedWriteAuthorization());
        var risk = await new RiskProjectionConsistencyChecker(checkDb).CheckAsync(null, verifyLimitDigests: true);
        var unmarked = Scalar("SELECT (SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL OR paper_ordinal IS NULL) + (SELECT count(*) FROM position_events WHERE paper_account_id IS NULL OR security_id IS NULL OR sequence IS NULL)");

        // The guard, as this very role: an unmarked shared-table insert is refused by the database.
        string guard;

        try
        {
            await size.ScalarAsync("INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description) " +
                "VALUES (gen_random_uuid(), 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', now(), 'unmarked probe') RETURNING 1");
            guard = "ALLOWED";
        }
        catch (PostgresException e)
        {
            guard = e.SqlState + "/" + e.ConstraintName;
        }

        var growth = new
        {
            v2SummaryRows = Scalar("SELECT count(*) FROM paper_reconciliations"),
            v2ExceptionItems = Scalar("SELECT count(*) FROM paper_reconciliation_items i WHERE EXISTS (SELECT 1 FROM paper_reconciliations s WHERE s.account_id = i.account_id AND s.sequence = i.sequence)"),
            v2Mismatched = Scalar("SELECT count(*) FROM paper_reconciliations WHERE status = 'Mismatched'"),
            maxRelevantOrders = Scalar("SELECT max(relevant_order_count) FROM paper_reconciliations"),
            v1ItemsTheoretical = v1Theoretical,
        };

        var result = new
        {
            layer = "hardening", migration = 17, seconds = watch.Elapsed.TotalSeconds, accounts, totals = Totals(totals),
            dashboard = new { reads, failures = readFailures.Count, samples = readFailures.Take(20).ToList() },
            risk = new { risk.State, risk.AuthoritativeAssessmentCount, risk.ProjectionAssessmentCount, risk.MissingAssessmentRows, risk.UnexpectedAssessmentRows, risk.AssessmentDigestMismatches, risk.MissingLimitResults, risk.UnexpectedLimitResults },
            markers = new { unmarkedRows = unmarked, unmarkedInsertAsPaperRuntime = guard }, growth,
            database = new { sizeBefore, sizeAfter = await size.ScalarAsync("SELECT pg_database_size(current_database())"), rowsBefore, rowsAfter = await Rows(size) },
            latency = latency.Samples.Keys.Order(StringComparer.Ordinal).Select(latency.Describe).ToList(), samples,
        };
        await File.WriteAllTextAsync(output!, JsonSerializer.Serialize(result, Indented));

        Assert.Empty(totals.Unexpected);
        Assert.Empty(totals.InvariantFailures);
        Assert.Equal(0, totals.RecoveryFailures);
        Assert.Equal(0, totals.RiskReadModelGaps);
        Assert.Equal(0, totals.DuplicateOrderEconomicEffects + totals.DuplicateFillEconomicEffects);
        Assert.True(totals.Attempts >= 2_000);
        Assert.True(reads > 100, "the concurrent reader ran " + reads + " reads");
        Assert.Empty(readFailures);
        Assert.Equal(RiskProjectionConsistency.Healthy, risk.State);
        Assert.Equal(0L, unmarked);
        Assert.Equal("23514/paper_marker_guard", guard);
        Assert.True(growth.v2SummaryRows + growth.v2ExceptionItems < v1Theoretical, "V2 storage is below what V1 would have stored");
    }

    /// <summary>Writes the Layer C soak declaration (gated by AIINV_PAPER_SOAK_GENERATE = output path).</summary>
    [SkippableFact]
    public async Task Generate_the_layer_C_soak_declaration()
    {
        var output = Env("AIINV_PAPER_SOAK_GENERATE");
        Skip.If(string.IsNullOrWhiteSpace(output), "AIINV_PAPER_SOAK_GENERATE is not set");

        var account = Env("AIINV_PAPER_SOAK_ACCOUNT") is { Length: > 0 } a ? a : PaperSoakLayerC.AccountId;
        var workload = SoakWorkload.Generate(account, PaperSoakLayerC.Actions, accountIndex: 999 + int.Parse(account[^1..], CultureInfo.InvariantCulture), faults: false);
        var json = workload.Declaration(PaperSoakLayerC.InitialFunding);
        await File.WriteAllTextAsync(output!, json);

        // The generated declaration loads through the production loader, digests and all.
        var declaration = ControlledPaperDeclaration.Load(output!);
        Assert.Equal(account, declaration.AccountId);
        _output.WriteLine($"declaration {declaration.Sha256} workload {workload.Digest} snapshots {declaration.Snapshots.Count} ambiguous {workload.AmbiguousKeys.Count}");
    }

    internal static object Summary(SoakWorkload workload, SoakCounters c, PaperAccount account) => new
    {
        account = workload.AccountId, workloadDigest = workload.Digest, outcomeDigest = c.OutcomeDigest(), stateDigest = account.CurrentStateDigest(), semanticDigest = PaperSoakEngine.SemanticDigest(account),
        sequence = account.Sequence, cash = account.Cash.Amount, realised = account.RealisedPnL.Amount, orders = account.Orders.Count, fills = account.Orders.Sum(o => o.Fills.Count),
        partialFillOrders = account.Orders.Count(o => o.Fills.Count > 1 || (o.FilledQuantity > 0m && o.FilledQuantity < o.Intent.Quantity)),
        completedOrders = account.Orders.Count(o => o.State == PaperOrderState.Filled), reconciliations = account.Reconciliations.Count,
        positions = account.Positions.Positions.Select(p => new { p.Instrument, p.Quantity, cost = p.CostBasis.Amount, realised = p.RealisedPnL.Amount }).ToList(),
        counters = Totals(c),
    };

    internal static void Accumulate(SoakCounters into, SoakCounters from)
    {
        foreach (var (k, v) in from.ByKind) { into.ByKind[k] = into.ByKind.GetValueOrDefault(k) + v; }
        foreach (var (k, v) in from.ByOutcome) { into.ByOutcome[k] = into.ByOutcome.GetValueOrDefault(k) + v; }
        into.Unexpected.AddRange(from.Unexpected);
        into.InvariantFailures.AddRange(from.InvariantFailures);
        into.Attempts += from.Attempts; into.Accepted += from.Accepted; into.ExpectedRefusals += from.ExpectedRefusals; into.NoOps += from.NoOps;
        into.DuplicateOrderAttempts += from.DuplicateOrderAttempts; into.DuplicateOrderEconomicEffects += from.DuplicateOrderEconomicEffects;
        into.DuplicateFillAttempts += from.DuplicateFillAttempts; into.DuplicateFillEconomicEffects += from.DuplicateFillEconomicEffects;
        into.AmbiguousOrdersCreated += from.AmbiguousOrdersCreated; into.AmbiguousOrdersAutoRetried += from.AmbiguousOrdersAutoRetried;
        into.Reconciliations += from.Reconciliations; into.ReconciliationMismatches += from.ReconciliationMismatches; into.Resolutions += from.Resolutions;
        into.InjectedFaults += from.InjectedFaults; into.FaultRecoveries += from.FaultRecoveries; into.RiskReadModelGaps += from.RiskReadModelGaps;
        into.PrecisionGapRegressions += from.PrecisionGapRegressions; into.OutOfPolicyRefusals += from.OutOfPolicyRefusals; into.Disposals += from.Disposals;
        into.RepeatingAllocations += from.RepeatingAllocations; into.FullCloses += from.FullCloses; into.KillSwitchWriteAttempts += from.KillSwitchWriteAttempts;
        into.KillSwitchWrites += from.KillSwitchWrites; into.StaleOrFutureLeaks += from.StaleOrFutureLeaks; into.Checkpoints += from.Checkpoints;
        into.Restarts += from.Restarts; into.RecoveryFailures += from.RecoveryFailures; into.UnexpectedExceptions += from.UnexpectedExceptions;
        into.SnapshotIntegrityFailures += from.SnapshotIntegrityFailures;
    }

    internal static object Totals(SoakCounters c) => new
    {
        c.Attempts, c.Accepted, c.ExpectedRefusals, c.NoOps, unexpected = c.Unexpected.Count, unexpectedSamples = c.Unexpected.Take(20).ToList(), invariantFailures = c.InvariantFailures.Take(20).ToList(),
        c.DuplicateOrderAttempts, c.DuplicateOrderEconomicEffects, c.DuplicateFillAttempts, c.DuplicateFillEconomicEffects, c.AmbiguousOrdersCreated, c.AmbiguousOrdersAutoRetried,
        c.Reconciliations, c.ReconciliationMismatches, c.Resolutions, c.InjectedFaults, c.FaultRecoveries, c.RiskReadModelGaps, c.PrecisionGapRegressions, c.OutOfPolicyRefusals,
        c.Disposals, c.RepeatingAllocations, c.FullCloses, c.KillSwitchWriteAttempts, c.KillSwitchWrites, c.StaleOrFutureLeaks, c.Checkpoints, c.Restarts, c.RecoveryFailures,
        c.UnexpectedExceptions, c.SnapshotIntegrityFailures, byKind = c.ByKind.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(), byOutcome = c.ByOutcome.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(),
    };

    private static async Task<object> Rows(DatabaseSoakHost host)
    {
        var tables = new[] { "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items", "risk_assessments", "risk_limit_results", "ledger_entries", "position_events" };
        var rows = new Dictionary<string, object>(StringComparer.Ordinal);

        foreach (var t in tables)
        {
            rows[t] = new { rows = await host.ScalarAsync($"SELECT count(*) FROM {t}"), bytes = await host.ScalarAsync($"SELECT pg_total_relation_size('{t}')") };
        }

        return rows;
    }

    private static async Task<object> Connections(DatabaseSoakHost host) => new
    {
        total = await host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database()"),
        idleInTransaction = await host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'"),
        longTransactions = await host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND xact_start < now() - interval '30 seconds'"),
    };
}

/// <summary>The Layer C account and workload size.</summary>
public static class PaperSoakLayerC
{
    public const string AccountId = "controlled-paper-soak-1";

    public const int Actions = 420;

    public const decimal InitialFunding = 100_000m;
}
