using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Tests.PaperSoak;

/// <summary>SplitMix64: a tiny, fully specified PRNG, so the workload never depends on a framework's Random implementation.</summary>
public sealed class SplitMix64(ulong seed)
{
    private ulong _state = seed;

    public ulong Next()
    {
        var z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;

        return z ^ (z >> 31);
    }

    /// <summary>Uniform in [min, max).</summary>
    public int Between(int min, int max) => min + (int)(Next() % (ulong)(max - min));

    public T Pick<T>(IReadOnlyList<T> items) => items[Between(0, items.Count)];
}

public enum SoakKind
{
    Buy, Advance, Sell, Close, RetrySame, RetryConflict, RedeliverFill, InsufficientCash, Oversell,
    StaleBuy, FutureBuy, BoundaryBuy, AmbiguousBuy, OutOfPolicyScale, RealSecurityProbe,
    ReconcileMatched, ReconcileQuantityMismatch, ReconcileCashMismatch, Resolve,
    SetState, KillOn, KillOff, FaultBeforeSave, FaultAfterSave, FaultBeforeRisk,
}

public enum SnapshotAge { Fresh, Boundary, Stale, Future }

/// <summary>One generated action. <see cref="Numerator"/>/<see cref="Denominator"/> give a sell's fraction of what is held.</summary>
public sealed record SoakAction(long Seq, SoakKind Kind, int Instrument, decimal Quantity, int Numerator, int Denominator, decimal LiquidityFraction,
    SnapshotAge Age, DateTime AtUtc, string Key, long RefSeq, AccountExecutionState? State)
{
    public string Canonical() => string.Join('|', Seq, Kind, Instrument, Quantity.ToString(CultureInfo.InvariantCulture), Numerator, Denominator,
        LiquidityFraction.ToString(CultureInfo.InvariantCulture), Age, AtUtc.ToString("O", CultureInfo.InvariantCulture), Key, RefSeq, State?.ToString() ?? "-");
}

/// <summary>
/// PAPER-SOAK-1: the deterministic workload - actions and every market snapshot they may use - from (policy version, seed,
/// account, count) alone. Snapshot numbering: action seq x 4 + instrument (0..2), + 3 for the real-shaped probe.
/// </summary>
public sealed class SoakWorkload
{
    public const string PolicyVersion = "paper-soak@1";
    public const ulong DefaultSeed = 20261122UL;

    public static readonly SecurityId[] Instruments =
    [
        new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001")),
        new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000002")),
        new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000003")),
    ];

    public static readonly string[] Labels = ["CPA", "CPB", "CPC"];

    public static readonly SecurityId RealShapedProbe = new(Guid.Parse("4e1d5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7"));

    private static readonly decimal[] BasePrice = [100.0007m, 33.3333m, 7.1429m];

    private static readonly decimal[] BuyQuantities = [3m, 6m, 7m, 9m, 11m, 13m, 17m, 19m, 23m, 1m, 2m, 5m];

    private static readonly (int N, int D)[] SellFractions = [(1, 3), (1, 6), (1, 7), (2, 9), (1, 11), (3, 13), (5, 17), (7, 19), (11, 23), (1, 2)];

    private SoakWorkload(string accountId, ulong seed, IReadOnlyList<SoakAction> actions, IReadOnlyDictionary<long, PaperMarketSnapshot> snapshots, IReadOnlyList<string> ambiguousKeys)
    {
        AccountId = accountId;
        Seed = seed;
        Actions = actions;
        Snapshots = snapshots;
        AmbiguousKeys = ambiguousKeys;

        var lines = new List<string> { "version=" + PolicyVersion, "seed=" + seed, "account=" + accountId };
        lines.AddRange(actions.Select(a => a.Canonical()));
        lines.AddRange(snapshots.OrderBy(s => s.Key).Select(s => "snapshot|" + s.Key + "|" + s.Value.Digest()));
        Digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();
    }

    public string AccountId { get; }

    public ulong Seed { get; }

    public IReadOnlyList<SoakAction> Actions { get; }

    public IReadOnlyDictionary<long, PaperMarketSnapshot> Snapshots { get; }

    public IReadOnlyList<string> AmbiguousKeys { get; }

    public string Digest { get; }

    public static DateTime Start { get; } = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    public static long SnapshotFor(long seq, int instrument) => seq * 4 + instrument;

    public static SoakWorkload Generate(string accountId, int count, ulong seed = DefaultSeed, int accountIndex = 0, bool faults = true)
    {
        var rng = new SplitMix64(seed ^ (0x5041504552534F41UL * (ulong)(accountIndex + 1)));
        var actions = new List<SoakAction>();
        var snapshots = new Dictionary<long, PaperMarketSnapshot>();
        var ambiguous = new List<string>();
        var usd = Currency.Create("USD");
        var price = (decimal[])BasePrice.Clone();
        var orderSeqs = new List<long>();

        for (long seq = 0; seq < count; seq++)
        {
            var at = Start.AddSeconds(seq * 20);
            var cycle = (int)(seq % 200);
            var kind = ScheduledKind(cycle, seq, faults) ?? Weighted(rng);
            var instrument = rng.Between(0, 3);
            var age = kind switch { SoakKind.StaleBuy => SnapshotAge.Stale, SoakKind.FutureBuy => SnapshotAge.Future, SoakKind.BoundaryBuy => SnapshotAge.Boundary, _ => SnapshotAge.Fresh };
            var (n, d) = rng.Pick(SellFractions);
            var quantity = kind == SoakKind.OutOfPolicyScale ? 0.001m : rng.Pick(BuyQuantities);
            var liquidity = rng.Pick([0.25m, 0.5m, 1m, 1m, 1m]);
            var refSeq = orderSeqs.Count > 0 ? orderSeqs[rng.Between(0, orderSeqs.Count)] : -1;
            AccountExecutionState? state = cycle switch
            {
                100 => AccountExecutionState.NoNewPositions,
                140 => AccountExecutionState.CloseOnly,
                170 => AccountExecutionState.Killed,
                120 or 155 or 175 => AccountExecutionState.Normal,
                _ => null,
            };

            if (kind == SoakKind.SetState && state is null)
            {
                kind = SoakKind.Buy;
            }

            var key = accountId + "-" + seq.ToString("D6", CultureInfo.InvariantCulture);

            if (kind == SoakKind.AmbiguousBuy)
            {
                ambiguous.Add(key);
            }

            if (kind is SoakKind.Buy or SoakKind.Sell or SoakKind.Close or SoakKind.AmbiguousBuy or SoakKind.BoundaryBuy or SoakKind.FaultBeforeSave or SoakKind.FaultAfterSave or SoakKind.FaultBeforeRisk)
            {
                orderSeqs.Add(seq);
            }

            actions.Add(new SoakAction(seq, kind, instrument, quantity, n, d, liquidity, age, at, key, refSeq, state));

            // Every instrument's snapshot at this action's time, shifted by the action's age class; plus the probe.
            var observed = age switch
            {
                SnapshotAge.Boundary => at.AddMinutes(-15),
                SnapshotAge.Stale => at.AddMinutes(-15).AddSeconds(-1),
                SnapshotAge.Future => at.AddSeconds(30),
                _ => at.AddSeconds(-rng.Between(0, 60)),
            };

            // The action's own instrument offers only part of a buy's quantity (partial fills); everything else is liquid.
            var buyish = kind is SoakKind.Buy or SoakKind.AmbiguousBuy or SoakKind.BoundaryBuy or SoakKind.FaultBeforeSave or SoakKind.FaultAfterSave or SoakKind.FaultBeforeRisk;

            for (var i = 0; i < 3; i++)
            {
                var step = (rng.Between(0, 201) - 100) / 10_000m;
                price[i] = Math.Max(1m, Math.Round(price[i] * (1m + step / 100m), 4, MidpointRounding.ToEven));
                var available = buyish && i == instrument ? Math.Max(1m, Math.Floor(quantity * liquidity)) : 1_000_000m;
                snapshots[SnapshotFor(seq, i)] = new PaperMarketSnapshot(Instruments[i], Money.Create(price[i], usd), observed, available);
            }

            snapshots[SnapshotFor(seq, 3)] = new PaperMarketSnapshot(RealShapedProbe, Money.Create(10m, usd), observed, 1_000_000m);
        }

        return new SoakWorkload(accountId, seed, actions, snapshots, ambiguous);
    }

    private static SoakKind? ScheduledKind(int cycle, long seq, bool faults) => cycle switch
    {
        100 or 120 or 140 or 155 or 170 or 175 => SoakKind.SetState,
        185 => SoakKind.KillOn,
        195 => SoakKind.KillOff,
        60 => SoakKind.ReconcileQuantityMismatch,
        66 or 86 => SoakKind.Resolve,
        80 => SoakKind.ReconcileCashMismatch,
        50 or 150 => SoakKind.ReconcileMatched,
        _ when seq % 97 == 7 => SoakKind.AmbiguousBuy,
        _ when seq % 97 == 12 => SoakKind.Resolve,
        _ when seq % 113 == 3 => SoakKind.RealSecurityProbe,
        _ when faults && seq % 137 == 21 => SoakKind.FaultBeforeSave,
        _ when faults && seq % 139 == 22 => SoakKind.FaultAfterSave,
        _ when faults && seq % 149 == 23 => SoakKind.FaultBeforeRisk,
        _ => null,
    };

    private static SoakKind Weighted(SplitMix64 rng)
    {
        var r = rng.Between(0, 100);

        return r switch
        {
            < 32 => SoakKind.Buy,
            < 46 => SoakKind.Advance,
            < 64 => SoakKind.Sell,
            < 69 => SoakKind.Close,
            < 75 => SoakKind.RetrySame,
            < 78 => SoakKind.RetryConflict,
            < 82 => SoakKind.RedeliverFill,
            < 85 => SoakKind.InsufficientCash,
            < 88 => SoakKind.Oversell,
            < 90 => SoakKind.StaleBuy,
            < 92 => SoakKind.FutureBuy,
            < 94 => SoakKind.BoundaryBuy,
            < 96 => SoakKind.OutOfPolicyScale,
            _ => SoakKind.ReconcileMatched,
        };
    }

    /// <summary>The workload's market data, for a runtime composed in-process.</summary>
    public IControlledPaperMarketData Market() => new SoakMarket(Snapshots);

    private sealed class SoakMarket(IReadOnlyDictionary<long, PaperMarketSnapshot> snapshots) : IControlledPaperMarketData
    {
        public PaperMarketSnapshot? Snapshot(long sequence) => snapshots.GetValueOrDefault(sequence);
    }

    /// <summary>The workload as a controlled-paper declaration (for the real application), with pinned snapshot digests.</summary>
    public string Declaration(decimal initialFunding)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"Schema\": \"controlled-paper-declaration@1\",\n  \"Stage\": \"PAPER-SOAK-1\",\n  \"EnvironmentClass\": \"ControlledPaperEnvironment\",\n  \"SyntheticOnly\": true,\n");
        sb.Append(CultureInfo.InvariantCulture, $"  \"Account\": {{ \"AccountId\": \"{AccountId}\", \"Currency\": \"USD\", \"InitialFunding\": {initialFunding}, \"SyntheticCapital\": true, \"RealMoney\": false, \"Margin\": false }},\n");
        sb.Append("  \"Instruments\": [\n");
        sb.Append(string.Join(",\n", Instruments.Select((id, i) => $"    {{ \"SecurityId\": \"{id.Value:D}\", \"DisplaySymbol\": \"{Labels[i]}\", \"DisplayName\": \"Controlled Paper Instrument {Labels[i][2]}\" }}")));
        sb.Append("\n  ],\n");
        sb.Append("  \"RiskPolicy\": { \"Version\": \"pe1-controlled-paper@1\", \"Currency\": \"USD\", \"MaxPositionSize\": 200000, \"MaxMarketDataAgeMinutes\": 15, \"QuantityIncrement\": 1 },\n");
        sb.Append("  \"FillPolicy\": { \"SlippageBasisPoints\": 10, \"PriceDecimals\": 4, \"MaxSnapshotAgeMinutes\": 60 },\n");
        sb.Append("  \"MarketSnapshots\": [\n");
        sb.Append(string.Join(",\n", Snapshots.OrderBy(s => s.Key).Select(s =>
            string.Create(CultureInfo.InvariantCulture, $"    {{ \"Sequence\": {s.Key}, \"SecurityId\": \"{s.Value.SecurityId.Value:D}\", \"ObservedAtUtc\": \"{s.Value.ObservedAtUtc:yyyy-MM-ddTHH:mm:ssZ}\", \"Price\": {s.Value.ReferencePrice.Amount}, \"AvailableQuantity\": {s.Value.AvailableQuantity}{(s.Value.SecurityId == RealShapedProbe ? ", \"Probe\": \"real-shaped v4 identity: must be refused\"" : string.Empty)} }}"))));
        sb.Append("\n  ],\n  \"MarketSnapshotDigests\": {\n");
        sb.Append(string.Join(",\n", Snapshots.OrderBy(s => s.Key).Select(s => $"    \"{s.Key}\": \"{s.Value.Digest()}\"")));
        sb.Append(CultureInfo.InvariantCulture, $"\n  }},\n  \"SoakPolicyVersion\": \"{PolicyVersion}\",\n  \"SoakSeed\": {Seed},\n  \"SoakWorkloadDigest\": \"{Digest}\",\n  \"Secrets\": \"none\"\n}}\n");

        return sb.ToString();
    }
}

/// <summary>A deterministic fault, injected by a host's store decorators, never by shipping code.</summary>
public enum SoakFault { None, BeforeSave, AfterSave, BeforeRisk }

public sealed class InjectedSoakFaultException(SoakFault fault) : Exception("injected soak fault: " + fault)
{
    public SoakFault Fault { get; } = fault;
}

/// <summary>What the soak engine needs from a host.</summary>
public interface IPaperSoakHost
{
    /// <summary>A fresh runtime scope; <paramref name="fault"/> is honoured only by hosts with fault decorators.</summary>
    Task<T> WithRuntimeAsync<T>(Func<ControlledPaperRuntime, Task<T>> action, SoakFault fault = SoakFault.None);

    /// <summary>A read-only scalar on the paper database, or null where there is none (the in-memory layer).</summary>
    Task<long?> ScalarAsync(string sql);

    void SetKillSwitch(bool engaged);

    bool SupportsFaults { get; }

    /// <summary>
    /// PAPER-HARDENING-1B: the deep history verifier's findings for the account (a database host recomputes both chains from
    /// genesis and checks every snapshot, the anchor and the header); none where there is no database.
    /// </summary>
    Task<IReadOnlyList<string>> VerifyHistoryAsync(string accountId) => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>Latency samples per operation, in milliseconds.</summary>
public sealed class SoakLatency
{
    private readonly Dictionary<string, List<double>> _samples = new(StringComparer.Ordinal);

    public void Add(string operation, double ms)
    {
        lock (_samples)
        {
            if (!_samples.TryGetValue(operation, out var list))
            {
                _samples[operation] = list = [];
            }

            list.Add(ms);
        }
    }

    public IReadOnlyDictionary<string, List<double>> Samples => _samples;

    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(v => v).ToList();

        return sorted[Math.Clamp((int)Math.Ceiling(p / 100d * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    public string Describe(string operation)
    {
        if (!_samples.TryGetValue(operation, out var all) || all.Count == 0)
        {
            return operation + ": none";
        }

        var quarter = Math.Max(1, all.Count / 4);
        var early = all.Take(quarter).ToList();
        var late = all.Skip(all.Count - quarter).ToList();

        return string.Create(CultureInfo.InvariantCulture,
            $"{operation}: n={all.Count} p50={Percentile(all, 50):F2} p95={Percentile(all, 95):F2} p99={Percentile(all, 99):F2} max={all.Max():F2} early-p50={Percentile(early, 50):F2} late-p50={Percentile(late, 50):F2}");
    }
}

/// <summary>Everything one soak run counts.</summary>
public sealed class SoakCounters
{
    public Dictionary<string, int> ByKind { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> ByOutcome { get; } = new(StringComparer.Ordinal);
    public List<string> Unexpected { get; } = [];
    public List<string> InvariantFailures { get; } = [];
    public int Attempts { get; set; }
    public int Accepted { get; set; }
    public int ExpectedRefusals { get; set; }
    public int NoOps { get; set; }
    public int DuplicateOrderAttempts { get; set; }
    public int DuplicateOrderEconomicEffects { get; set; }
    public int DuplicateFillAttempts { get; set; }
    public int DuplicateFillEconomicEffects { get; set; }
    public int AmbiguousOrdersCreated { get; set; }
    public int AmbiguousOrdersAutoRetried { get; set; }
    public int Reconciliations { get; set; }
    public int ReconciliationMismatches { get; set; }
    public int Resolutions { get; set; }
    public int InjectedFaults { get; set; }
    public int FaultRecoveries { get; set; }
    public int RiskReadModelGaps { get; set; }
    public int PrecisionGapRegressions { get; set; }
    public int OutOfPolicyRefusals { get; set; }
    public int Disposals { get; set; }
    public int RepeatingAllocations { get; set; }
    public int FullCloses { get; set; }
    public int KillSwitchWriteAttempts { get; set; }
    public int KillSwitchWrites { get; set; }
    public int StaleOrFutureLeaks { get; set; }
    public int Checkpoints { get; set; }
    public int Restarts { get; set; }
    public int RecoveryFailures { get; set; }

    /// <summary>PAPER-HARDENING-1B: deep-verifier findings (snapshot, anchor, header or chain disagreement).</summary>
    public int SnapshotIntegrityFailures { get; set; }
    public int UnexpectedExceptions { get; set; }
    public List<string> OutcomeLines { get; } = [];

    public void Count(string kind, string outcome)
    {
        ByKind[kind] = ByKind.GetValueOrDefault(kind) + 1;
        ByOutcome[outcome] = ByOutcome.GetValueOrDefault(outcome) + 1;
    }

    /// <summary>The run's meaning: every action's classification and outcome code, in order.</summary>
    public string OutcomeDigest() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', OutcomeLines)))).ToLowerInvariant();
}

/// <summary>
/// PAPER-SOAK-1: executes a workload against one account through <see cref="ControlledPaperRuntime"/>, predicting from the
/// paper path's gate order exactly which outcome every action must have, and checking the accounting invariants.
/// </summary>
public sealed partial class PaperSoakEngine
{
    private readonly IPaperSoakHost _host;
    private readonly SoakWorkload _workload;
    private readonly SoakLatency _latency;
    private readonly Action<string> _log;
    private bool _kill;

    public PaperSoakEngine(IPaperSoakHost host, SoakWorkload workload, SoakLatency latency, Action<string> log)
    {
        _host = host;
        _workload = workload;
        _latency = latency;
        _log = log;
    }

    public SoakCounters Counters { get; } = new();

    private static readonly Currency Usd = Currency.Create("USD");

    private async Task<T> TimedAsync<T>(string operation, Func<Task<T>> action)
    {
        var watch = Stopwatch.StartNew();
        var result = await action();
        _latency.Add(operation, watch.Elapsed.TotalMilliseconds);

        return result;
    }

    private Task<PaperAccount?> LoadAsync() => TimedAsync("reload", () => _host.WithRuntimeAsync(r => r.LoadAsync()));

    /// <summary>Runs actions [from, to). The kill switch state is carried by the engine; it starts disengaged.</summary>
    public async Task RunAsync(int from, int to, DateTime bootstrapAt, int checkpointEvery = 50)
    {
        var boot = await _host.WithRuntimeAsync(r => r.BootstrapAsync(bootstrapAt));

        if (boot.Outcome is not (ControlledPaperOutcome.Persisted or ControlledPaperOutcome.NoChange))
        {
            Counters.Unexpected.Add("bootstrap: " + boot.Outcome + " " + boot.Refusal + " " + boot.Detail);
        }

        for (var i = from; i < to && i < _workload.Actions.Count; i++)
        {
            var action = _workload.Actions[i];

            try
            {
                await ExecuteAsync(action);
            }
#pragma warning disable CA1031 // A soak counts every unexpected exception rather than stopping at the first.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Counters.UnexpectedExceptions++;
                Counters.Unexpected.Add($"{action.Seq} {action.Kind}: exception {exception.GetType().Name}: {exception.Message}");
            }

            if ((i + 1) % checkpointEvery == 0)
            {
                await CheckpointAsync("seq " + action.Seq);
            }
        }

        await CheckpointAsync("end " + to);
    }

    private sealed record Economics(decimal Cash, string Positions, int Fills, int Orders, long Sequence)
    {
        /// <summary>
        /// PAPER-HARDENING-1B: order and fill counts are the authoritative ones - a resumed @2 account holds only its active
        /// orders in memory - so a database host counts the rows; the in-memory layer's accounts hold their full history.
        /// </summary>
        public static Economics Of(PaperAccount a, long? orders = null, long? fills = null) => new(a.Cash.Amount,
            string.Join(';', a.Positions.Positions.Select(p => p.SecurityId!.Value.Value.ToString("N")[..4] + ":" + p.Quantity.ToString(CultureInfo.InvariantCulture) + "@" + p.CostBasis.Amount.ToString(CultureInfo.InvariantCulture))),
            fills is { } f ? (int)f : a.Orders.Sum(o => o.Fills.Count), orders is { } o ? (int)o : a.Orders.Count, a.Sequence);

        public bool SameEconomics(Economics other) => Cash == other.Cash && Positions == other.Positions && Fills == other.Fills && Orders == other.Orders;
    }

    private async Task<Economics> EconomicsAsync(PaperAccount a) => Economics.Of(a,
        await _host.ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{_workload.AccountId}'"),
        await _host.ScalarAsync($"SELECT count(*) FROM paper_fills WHERE account_id = '{_workload.AccountId}'"));

    private async Task ExecuteAsync(SoakAction action)
    {
        Counters.Attempts++;
        var account = (await LoadAsync())!;
        var before = await EconomicsAsync(account);

        switch (action.Kind)
        {
            case SoakKind.KillOn or SoakKind.KillOff:
                _kill = action.Kind == SoakKind.KillOn;
                _host.SetKillSwitch(_kill);
                Record(action, "Operator", "kill-switch " + (_kill ? "engaged" : "cleared"));
                Counters.Accepted++;
                return;

            case SoakKind.SetState:
            {
                var r = await TimedAsync("state", () => _host.WithRuntimeAsync(rt => rt.ChangeStateAsync(action.State!.Value, action.AtUtc, "soak period")));
                ExpectWrite(action, r, before);
                return;
            }

            case SoakKind.ReconcileMatched or SoakKind.ReconcileQuantityMismatch or SoakKind.ReconcileCashMismatch:
            {
                var statement = Statement(account, action.Kind);
                var r = await TimedAsync("reconcile", () => _host.WithRuntimeAsync(rt => rt.ReconcileAsync(statement, action.AtUtc)));
                Counters.Reconciliations++;

                if (ExpectWrite(action, r, before) && r.Reconciliation is { } result)
                {
                    var after = (await EconomicsAsync((await LoadAsync())!));

                    if (!after.SameEconomics(before))
                    {
                        Fail(action, "a reconciliation changed the books");
                    }

                    var outstanding = account.ReconciliationRequired || account.Orders.Any(o => o.NeedsReconciliation);

                    if (action.Kind != SoakKind.ReconcileMatched && result.Clean)
                    {
                        Fail(action, "a mismatching statement reconciled clean");
                    }

                    if (action.Kind == SoakKind.ReconcileMatched && !outstanding && !result.Clean)
                    {
                        Fail(action, "an agreeing statement did not reconcile clean");
                    }

                    if (!result.Clean)
                    {
                        Counters.ReconciliationMismatches++;
                    }
                }

                return;
            }

            case SoakKind.Resolve:
            {
                if (!account.ReconciliationRequired && !account.Orders.Any(o => o.NeedsReconciliation))
                {
                    NoOp(action, "nothing outstanding");
                    return;
                }

                var r = await TimedAsync("resolve", () => _host.WithRuntimeAsync(rt => rt.ResolveReconciliationAsync(Statement(account, SoakKind.ReconcileMatched), action.AtUtc, "soak: external statement agrees")));

                if (ExpectWrite(action, r, before))
                {
                    var after = (await LoadAsync())!;
                    Counters.Resolutions++;

                    if (after.ReconciliationRequired || after.Orders.Any(o => o.NeedsReconciliation) || r.Reconciliation is not { Clean: true })
                    {
                        Fail(action, "an agreeing resolution did not clear the reconciliation");
                    }

                    if (await EconomicsAsync(after) is var resolved && !resolved.SameEconomics(before))
                    {
                        Fail(action, "a resolution changed the books: " + before + " -> " + resolved);
                    }
                }

                return;
            }

            case SoakKind.Advance:
            {
                var open = account.Orders.Where(o => o.IsOpen).OrderBy(o => o.Intent.CreatedAtUtc).ThenBy(o => o.Intent.OrderIntentId).FirstOrDefault();

                if (open is null)
                {
                    NoOp(action, "no open order");
                    return;
                }

                var index = Array.IndexOf(SoakWorkload.Instruments, open.Intent.SecurityId);
                var r = await TimedAsync("fill", () => _host.WithRuntimeAsync(rt => rt.AdvanceAsync(open.Intent.IdempotencyKey, SoakWorkload.SnapshotFor(action.Seq, index), action.AtUtc)));
                ExpectWrite(action, r, before);
                return;
            }

            case SoakKind.RedeliverFill:
            {
                var reference = action.RefSeq >= 0 ? _workload.Actions[(int)action.RefSeq].Key : null;
                // PAPER-HARDENING-1B: the order is found wherever it is - in memory or before the snapshot.
                var fills = reference is null ? null : account.FindByIdempotencyKey(reference)?.Fills;
                var fill = fills is { Count: > 0 } ? fills[0] : null;

                if (fill is null)
                {
                    NoOp(action, "no fill to redeliver");
                    return;
                }

                Counters.DuplicateFillAttempts++;
                var r = await TimedAsync("redeliver", () => _host.WithRuntimeAsync(rt => rt.RedeliverFillAsync(fill.FillId, action.AtUtc)));

                if (ExpectWrite(action, r, before))
                {
                    if (r.Detail != "duplicate ignored" || !(await EconomicsAsync((await LoadAsync())!)).SameEconomics(before))
                    {
                        Counters.DuplicateFillEconomicEffects++;
                        Fail(action, "a redelivered fill had an economic effect");
                    }
                }

                return;
            }

            default:
                await OrderAsync(action, account, before);
                return;
        }
    }

    private async Task OrderAsync(SoakAction action, PaperAccount account, Economics before)
    {
        var command = Command(action, account, out var skip);

        if (command is null)
        {
            NoOp(action, skip);
            return;
        }

        var expected = Expected(action, account, command);
        var fault = action.Kind switch
        {
            SoakKind.FaultBeforeSave => SoakFault.BeforeSave,
            SoakKind.FaultAfterSave => SoakFault.AfterSave,
            SoakKind.FaultBeforeRisk => SoakFault.BeforeRisk,
            _ => SoakFault.None,
        };

        if (action.Kind is SoakKind.RetrySame or SoakKind.RetryConflict)
        {
            Counters.DuplicateOrderAttempts++;
        }

        if (fault != SoakFault.None && _host.SupportsFaults && expected == "Persisted")
        {
            Counters.InjectedFaults++;

            try
            {
                await _host.WithRuntimeAsync(rt => rt.SubmitAsync(command), fault);
                Fail(action, "the injected fault did not fire");
            }
            catch (Exception e) when (e is InjectedSoakFaultException || e.InnerException is InjectedSoakFaultException)
            {
                // An in-transaction fault surfaces through the persistence layer (wrapped by EF); it is the same injected fault.
            }

            var mid = (await LoadAsync())!;
            var committed = mid.FindByIdempotencyKey(command.IdempotencyKey) is not null;

            // PAPER-HARDENING-1A: only an interruption AFTER the commit leaves the order durable. A failure before the save, or
            // inside its transaction before the risk rows (BeforeRisk), leaves nothing - the account and its assessment are one unit.
            if (committed != (fault == SoakFault.AfterSave))
            {
                Fail(action, "after " + fault + " the order is " + (committed ? "committed" : "absent"));
            }

            // The caller retries the identical command: an uncommitted unit commits once now; after-save sees the order and repeats nothing.
            var retry = await TimedAsync("submit", () => _host.WithRuntimeAsync(rt => rt.SubmitAsync(command)));
            var expectedRetry = fault == SoakFault.AfterSave ? ControlledPaperOutcome.NoChange : ControlledPaperOutcome.Persisted;

            if (retry.Outcome != expectedRetry)
            {
                Fail(action, $"retry after {fault}: {retry.Outcome} {retry.Refusal} {retry.Detail}");
            }
            else
            {
                Counters.FaultRecoveries++;
            }

            var after = (await LoadAsync())!;

            if (after.FindByIdempotencyKey(command.IdempotencyKey) is null || (await EconomicsAsync(after)).Orders != before.Orders + 1)
            {
                Counters.DuplicateOrderEconomicEffects++;
                Fail(action, "the fault retry did not leave exactly one order");
            }

            // PAPER-HARDENING-1A: after every recovery the order's assessment is in the read model - exactly once.
            if (await _host.ScalarAsync($"SELECT count(*) FROM risk_assessments WHERE assessment_id = '{after.FindByIdempotencyKey(command.IdempotencyKey)!.Intent.RiskAssessmentId:D}'") is long riskRows && riskRows != 1)
            {
                Counters.RiskReadModelGaps++;
                Fail(action, $"after {fault} the order's assessment is stored {riskRows} times");
            }

            Record(action, "FaultRecovered", fault + " -> " + retry.Outcome);
            Counters.Accepted++;
            return;
        }

        var held = command.Side == RiskSide.Sell ? account.Positions.For(command.SecurityId, Usd) : null;
        var result = await TimedAsync("submit", () => _host.WithRuntimeAsync(rt => rt.SubmitAsync(command)));
        var actual = result.Outcome == ControlledPaperOutcome.Persisted ? "Persisted"
            : result.Outcome == ControlledPaperOutcome.NoChange ? "NoChange"
            : result.Detail.StartsWith("PrecisionExceeded", StringComparison.Ordinal) ? "PrecisionExceeded"
            : result.Refusal.ToString();

        if (actual != expected)
        {
            if (actual == "PrecisionExceeded")
            {
                Counters.PrecisionGapRegressions++;
            }

            Fail(action, $"expected {expected}, got {actual}: {result.Detail}");
            return;
        }

        var after2 = result.Outcome == ControlledPaperOutcome.Refused && actual != "PrecisionExceeded" ? null : (await LoadAsync())!;

        switch (actual)
        {
            case "Persisted":
                Counters.Accepted++;
                if (result.Order is { } order && order.Transitions.Any(t => t.To == PaperOrderState.Ambiguous))
                {
                    Counters.AmbiguousOrdersCreated++;
                }

                if (held is not null)
                {
                    CheckDisposal(action, held, after2!.Positions.For(command.SecurityId, Usd), after2.Find(result.Order!.Intent.OrderIntentId)!);
                }

                break;

            case "NoChange":
                Counters.NoOps++;
                if (!(await EconomicsAsync(after2!)).SameEconomics(before))
                {
                    Counters.DuplicateOrderEconomicEffects++;
                    Fail(action, "a duplicate request had an economic effect");
                }

                break;

            default:
                Counters.ExpectedRefusals++;
                if (actual == "PrecisionExceeded")
                {
                    Counters.OutOfPolicyRefusals++;
                }

                if (result.Order is not null || (await EconomicsAsync((await LoadAsync())!)) is var e && !e.SameEconomics(before))
                {
                    if (action.Kind is SoakKind.StaleBuy or SoakKind.FutureBuy)
                    {
                        Counters.StaleOrFutureLeaks++;
                    }

                    Fail(action, "a refused order changed the books");
                }

                break;
        }

        Record(action, actual, result.Detail);
    }

    /// <summary>accounting-precision@1 conservation on every disposal.</summary>
    private void CheckDisposal(SoakAction action, Position before, Position after, PaperOrder order)
    {
        var sold = order.FilledQuantity;

        if (sold <= 0m)
        {
            return;
        }

        Counters.Disposals++;
        var relieved = before.CostBasis.Subtract(after.CostBasis);

        // A sell order may have filled in parts across actions; the relief of THIS action is what the policy gives for it.
        var expected = AccountingPrecisionPolicyV1.RelievedCost(before.CostBasis, before.Quantity, before.Quantity - after.Quantity);

        if (relieved != expected || after.CostBasis.Amount < 0m || (after.Quantity == 0m && after.CostBasis.Amount != 0m))
        {
            Fail(action, $"conservation: relieved {relieved} expected {expected} after {after}");
        }

        if (after.Quantity == 0m)
        {
            Counters.FullCloses++;
        }
        else if (decimal.Round(before.CostBasis.Amount * (before.Quantity - after.Quantity) / before.Quantity, 4) != before.CostBasis.Amount * (before.Quantity - after.Quantity) / before.Quantity)
        {
            Counters.RepeatingAllocations++;
        }
    }

    /// <summary>The command for an order-shaped action, resolving state-dependent quantities deterministically from the books.</summary>
    private ControlledPaperOrderCommand? Command(SoakAction action, PaperAccount account, out string skip)
    {
        skip = string.Empty;
        var instrument = SoakWorkload.Instruments[action.Instrument];
        var label = SoakWorkload.Labels[action.Instrument];
        var snapshot = SoakWorkload.SnapshotFor(action.Seq, action.Instrument);
        var available = account.Held(instrument) - account.PendingSellQuantity(instrument);

        switch (action.Kind)
        {
            case SoakKind.Buy or SoakKind.AmbiguousBuy or SoakKind.StaleBuy or SoakKind.FutureBuy or SoakKind.BoundaryBuy or SoakKind.OutOfPolicyScale
                or SoakKind.FaultBeforeSave or SoakKind.FaultAfterSave or SoakKind.FaultBeforeRisk:
                return new(action.Key, instrument, label, RiskSide.Buy, action.Quantity, snapshot, action.AtUtc);

            case SoakKind.RealSecurityProbe:
                return new(action.Key, SoakWorkload.RealShapedProbe, "REAL", RiskSide.Buy, 1m, SoakWorkload.SnapshotFor(action.Seq, 3), action.AtUtc);

            case SoakKind.Sell:
            {
                var q = Math.Floor(available * action.Numerator / action.Denominator);
                q = q < 1m && available >= 1m ? 1m : q;

                if (q < 1m)
                {
                    skip = "nothing held to sell";
                    return null;
                }

                return new(action.Key, instrument, label, RiskSide.Sell, q, snapshot, action.AtUtc);
            }

            case SoakKind.Close:
                if (available < 1m)
                {
                    skip = "nothing held to close";
                    return null;
                }

                return new(action.Key, instrument, label, RiskSide.Sell, available, snapshot, action.AtUtc);

            case SoakKind.Oversell:
                return new(action.Key, instrument, label, RiskSide.Sell, available + 1m + action.Quantity, snapshot, action.AtUtc);

            case SoakKind.InsufficientCash:
            {
                var price = Reservation(snapshot);
                var free = account.Cash.Subtract(account.ReservedCash).Amount;
                return new(action.Key, instrument, label, RiskSide.Buy, Math.Floor(free / price) + 1m, snapshot, action.AtUtc);
            }

            case SoakKind.RetrySame or SoakKind.RetryConflict:
            {
                var original = action.RefSeq >= 0 ? account.FindByIdempotencyKey(_workload.Actions[(int)action.RefSeq].Key) : null;

                if (original is null)
                {
                    skip = "no placed order to retry";
                    return null;
                }

                var i = original.Intent;
                var index = Math.Max(0, Array.IndexOf(SoakWorkload.Instruments, i.SecurityId));

                return new(i.IdempotencyKey, i.SecurityId, i.DisplayInstrument, i.Side, action.Kind == SoakKind.RetrySame ? i.Quantity : i.Quantity + 1m,
                    SoakWorkload.SnapshotFor(action.Seq, index), action.AtUtc);
            }

            default:
                skip = "not an order";
                return null;
        }
    }

    private decimal Reservation(long snapshot) =>
        Math.Round(_workload.Snapshots[snapshot].ReferencePrice.Amount * 1.001m, 4, MidpointRounding.ToEven);

    /// <summary>The outcome the paper path must give, from its gate order: idempotency, kill switch, eligibility, risk, admission.</summary>
    private string Expected(SoakAction action, PaperAccount account, ControlledPaperOrderCommand command)
    {
        var existing = account.FindByIdempotencyKey(command.IdempotencyKey);

        if (existing is not null && existing.Intent.SecurityId == command.SecurityId && existing.Intent.Side == command.Side && existing.Intent.Quantity == command.Quantity)
        {
            return "NoChange";
        }

        // PaperExecutionService checks idempotency before the kill switch: a conflict is a conflict even while killed.
        if (existing is not null)
        {
            return nameof(PaperRefusalCode.IdempotencyConflict);
        }

        if (_kill)
        {
            Counters.KillSwitchWriteAttempts++;
            return nameof(PaperRefusalCode.KillSwitchEngaged);
        }

        if (!ControlledPaperInstrument.IsReservedIdentity(command.SecurityId))
        {
            return nameof(PaperRefusalCode.ShariahExecutionEligibilityUnresolved);
        }

        if (action.Kind == SoakKind.StaleBuy)
        {
            return nameof(PaperRefusalCode.RiskRefused);
        }

        if (action.Kind == SoakKind.FutureBuy)
        {
            return nameof(PaperRefusalCode.RiskNotEvaluable);
        }

        var snapshot = _workload.Snapshots[SoakWorkload.SnapshotFor(action.Seq, Math.Max(0, Array.IndexOf(SoakWorkload.Instruments, command.SecurityId)))];

        if (snapshot.ReferencePrice.Amount * command.Quantity > 200_000m)
        {
            return nameof(PaperRefusalCode.RiskRefused);
        }

        if (account.State is AccountExecutionState.Killed or AccountExecutionState.Unknown)
        {
            return nameof(PaperRefusalCode.AccountKilled);
        }

        if (account.ReconciliationRequired)
        {
            return nameof(PaperRefusalCode.ReconciliationRequired);
        }

        if (command.Side == RiskSide.Buy)
        {
            if (account.State == AccountExecutionState.NoNewPositions)
            {
                return nameof(PaperRefusalCode.NoNewPositions);
            }

            if (account.State == AccountExecutionState.CloseOnly)
            {
                return nameof(PaperRefusalCode.CloseOnlyViolation);
            }

            if (account.HasUnresolvedAmbiguity(command.SecurityId))
            {
                return nameof(PaperRefusalCode.AmbiguousPriorOrder);
            }

            var cost = Reservation(SoakWorkload.SnapshotFor(action.Seq, Array.IndexOf(SoakWorkload.Instruments, command.SecurityId))) * command.Quantity;

            if (cost > account.Cash.Subtract(account.ReservedCash).Amount)
            {
                return nameof(PaperRefusalCode.InsufficientCash);
            }

            return action.Kind == SoakKind.OutOfPolicyScale ? "PrecisionExceeded" : "Persisted";
        }

        return command.Quantity > account.Held(command.SecurityId) - account.PendingSellQuantity(command.SecurityId)
            ? nameof(PaperRefusalCode.InsufficientHoldings)
            : "Persisted";
    }

    /// <summary>A non-order write (state, reconcile, resolve, advance, redeliver): kill switch refuses and writes nothing; otherwise it persists or changes nothing.</summary>
    private bool ExpectWrite(SoakAction action, ControlledPaperResult r, Economics before)
    {
        if (_kill)
        {
            Counters.KillSwitchWriteAttempts++;

            if (r.Outcome != ControlledPaperOutcome.Refused || r.Refusal != PaperRefusalCode.KillSwitchEngaged)
            {
                Counters.KillSwitchWrites++;
                Fail(action, $"kill switch engaged but {r.Outcome} {r.Refusal}");
                return false;
            }

            Counters.ExpectedRefusals++;
            Record(action, nameof(PaperRefusalCode.KillSwitchEngaged), r.Detail);
            return false;
        }

        if (r.Outcome is not (ControlledPaperOutcome.Persisted or ControlledPaperOutcome.NoChange))
        {
            Fail(action, $"{r.Outcome} {r.Refusal} {r.Detail}");
            return false;
        }

        Counters.Accepted++;
        Record(action, r.Outcome.ToString(), r.Detail);
        return true;
    }

    private static ExternalStatement Statement(PaperAccount account, SoakKind kind)
    {
        var first = account.Orders.FirstOrDefault(o => o.FilledQuantity > 0m);

        // PAPER-HARDENING-1A, reconciliation-persistence@2: the statement lists only what is relevant after the successful
        // watermark - settled history already agreed is not re-listed - plus, for a quantity mismatch, the order it misreports
        // (a statement's claim about a settled order is still compared).
        var relevant = account.ReconciliationRelevantOrders(account.ReconciliationWatermark).ToList();

        if (kind == SoakKind.ReconcileQuantityMismatch && first is not null && !relevant.Contains(first))
        {
            relevant.Add(first);
        }

        var orders = relevant.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId,
            kind == SoakKind.ReconcileQuantityMismatch && first is not null && o.Intent.OrderIntentId == first.Intent.OrderIntentId ? o.FilledQuantity + 1m : o.FilledQuantity)).ToList();

        if (kind == SoakKind.ReconcileQuantityMismatch && first is null)
        {
            // Nothing filled yet: the external side reports an order the books do not hold.
            orders.Add(new ExternalOrderRecord(new Guid("5a5a5a5a-0000-0000-0000-000000000001"), 1m));
        }

        return new(
            [.. orders],
            [.. account.Positions.Positions.Where(p => p.SecurityId is not null && p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
            kind == SoakKind.ReconcileCashMismatch ? account.Cash.Add(Money.Create(1m, account.Currency)) : account.Cash);
    }

    private void Record(SoakAction action, string outcome, string detail)
    {
        Counters.Count(action.Kind.ToString(), outcome);
        Counters.OutcomeLines.Add(action.Seq + "|" + action.Kind + "|" + outcome);
        _ = detail;
    }

    private void NoOp(SoakAction action, string why)
    {
        Counters.NoOps++;
        Record(action, "NoOp", why);
    }

    private void Fail(SoakAction action, string why)
    {
        Counters.Unexpected.Add($"{action.Seq} {action.Kind}: {why}");
        Record(action, "UNEXPECTED", why);
        _log("UNEXPECTED " + action.Seq + " " + action.Kind + ": " + why);
    }

    /// <summary>§8 / §9: the accounting invariants, and on a database the paper-marker and duplicate-row invariants.</summary>
    public async Task CheckpointAsync(string label)
    {
        Counters.Checkpoints++;
        var account = (await LoadAsync())!;
        var problems = new List<string>();

        if (account.Cash.Amount < 0m)
        {
            problems.Add("negative cash");
        }

        foreach (var p in account.Positions.Positions)
        {
            if (p.Quantity < 0m || p.CostBasis.Amount < 0m || (p.Quantity == 0m && p.CostBasis.Amount != 0m))
            {
                problems.Add("position " + p);
            }
        }

        // Ledger fold vs positions fold: the Positions ledger account equals the replayed carrying cost exactly, and the
        // realised ledger accounts equal the replayed realised P&L - two independent folds of the same history.
        var carrying = account.Positions.Positions.Aggregate(0m, (s, p) => s + p.CostBasis.Amount);

        if (account.PositionsAtCost.Amount != carrying)
        {
            problems.Add($"ledger positions {account.PositionsAtCost} != replayed cost {carrying}");
        }

        // PAPER-HARDENING-1B: from the ledger balances (snapshot plus tail for a resumed account), not the in-memory entries.
        var running = account.RunningState();
        var gains = running.Balance(AI.Investment.Domain.Capital.LedgerAccount.RealisedGains).Amount - running.Balance(AI.Investment.Domain.Capital.LedgerAccount.RealisedLosses).Amount;

        if (gains != account.RealisedPnL.Amount)
        {
            problems.Add($"ledger realised {gains} != replayed realised {account.RealisedPnL}");
        }

        var fills = account.Orders.SelectMany(o => o.Fills).ToList();

        if (fills.Select(f => f.FillId).Distinct(StringComparer.Ordinal).Count() != fills.Count)
        {
            problems.Add("duplicate FillId");
        }

        if (account.Orders.Select(o => o.Intent.IdempotencyKey).Distinct(StringComparer.Ordinal).Count() != account.Orders.Count)
        {
            problems.Add("duplicate order key");
        }

        foreach (var o in account.Orders.Where(o => o.Transitions.Any(t => t.To == PaperOrderState.Ambiguous)))
        {
            if (o.Fills.Count > 0)
            {
                Counters.AmbiguousOrdersAutoRetried++;
                problems.Add("an ambiguous order received a fill");
            }
        }

        // A full-history account reproduces its @1 digest through the @1 reload; every account reproduces its @2 state on a
        // fresh reload; a database host also runs the deep verifier (both chains from genesis, every snapshot and the anchor).
        if (!account.IsResumed && account.StateDigest() != PaperAccount.Rehydrate(account.Snapshot()).StateDigest())
        {
            problems.Add("state digest not reproduced");
        }

        if (account.StateDigestV2() != (await LoadAsync())!.StateDigestV2())
        {
            problems.Add("@2 state digest not reproduced on reload");
        }

        foreach (var finding in await _host.VerifyHistoryAsync(_workload.AccountId))
        {
            Counters.SnapshotIntegrityFailures++;
            problems.Add("deep verifier: " + finding);
        }

        if (await _host.ScalarAsync("SELECT (SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL OR paper_ordinal IS NULL) + (SELECT count(*) FROM position_events WHERE paper_account_id IS NULL OR security_id IS NULL OR sequence IS NULL)") is long unmarked && unmarked != 0)
        {
            problems.Add(unmarked + " unmarked ledger/position rows");
        }

        // PAPER-HARDENING-1A: every assessment the account's audit names is in the read model with the same digest.
        if (await _host.ScalarAsync(
                "SELECT count(*) FROM paper_audit_entries a LEFT JOIN risk_assessments r ON r.assessment_id = substring(a.detail from 'assessment=([0-9a-f-]{36})')::uuid " +
                $"WHERE a.account_id = '{_workload.AccountId}' AND a.kind = 'RiskAssessed' AND (r.assessment_id IS NULL OR r.assessment_digest <> substring(a.detail from '\\|digest=([0-9a-f]{{64}})$'))") is long gaps && gaps != 0)
        {
            Counters.RiskReadModelGaps += (int)gaps;
            problems.Add(gaps + " risk projection gaps");
        }

        // Every applied fill is exactly one fill row, and every admitted intent exactly one order row (authoritative counts).
        if (await _host.ScalarAsync($"SELECT count(*) FROM paper_fills WHERE account_id = '{_workload.AccountId}'") is long fillRows
            && await _host.ScalarAsync($"SELECT count(*) FROM paper_audit_entries WHERE account_id = '{_workload.AccountId}' AND kind = 'FillApplied'") is long applied && fillRows != applied)
        {
            problems.Add($"fill rows {fillRows} != FillApplied entries {applied}");
        }

        if (await _host.ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{_workload.AccountId}'") is long orderRows
            && await _host.ScalarAsync($"SELECT count(*) FROM paper_audit_entries WHERE account_id = '{_workload.AccountId}' AND kind = 'IntentAdmitted'") is long admitted && orderRows != admitted)
        {
            problems.Add($"order rows {orderRows} != IntentAdmitted entries {admitted}");
        }

        if (!account.IsResumed && await _host.ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{_workload.AccountId}'") is long allRows && allRows != account.Orders.Count)
        {
            problems.Add($"order rows {allRows} != account orders {account.Orders.Count}");
        }

        foreach (var problem in problems)
        {
            Counters.InvariantFailures.Add(label + ": " + problem);
            _log("INVARIANT " + label + ": " + problem);
        }
    }

    /// <summary>The meaning of the account, independent of the random proposal, decision and assessment ids a run mints.</summary>
    public static string SemanticDigest(PaperAccount account)
    {
        var deterministic = new HashSet<string>(account.Orders.SelectMany(o => new[] { o.Intent.OrderIntentId.ToString("D"), o.Intent.SecurityId.Value.ToString("D") }), StringComparer.OrdinalIgnoreCase);
        string Mask(string text) => Hex64().Replace(GuidPattern().Replace(text, m => deterministic.Contains(m.Value) ? m.Value : "<id>"), "<digest>");

        // PAPER-HARDENING-1B: a resumed account has no @1 digest and holds only its tail; its meaning is its @2 state.
        if (account.IsResumed)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("state2=" + account.StateDigestV2() + "\ncash=" + account.Cash.Amount.ToString(CultureInfo.InvariantCulture)
                + "\nrealised=" + account.RealisedPnL.Amount.ToString(CultureInfo.InvariantCulture)))).ToLowerInvariant();
        }

        var lines = new List<string> { "state=" + account.StateDigest(), "cash=" + account.Cash.Amount.ToString(CultureInfo.InvariantCulture), "realised=" + account.RealisedPnL.Amount.ToString(CultureInfo.InvariantCulture) };
        lines.AddRange(account.Orders.Select(o => string.Join('|', "order", o.Intent.IdempotencyKey, o.Intent.Side, o.Intent.Quantity, o.FilledQuantity, o.State,
            string.Join(',', o.Fills.Select(f => f.FillNumber + ":" + f.Quantity + "@" + f.Price.Amount + "/" + f.ReferencePrice.Amount)))));
        lines.AddRange(account.Reconciliations.Select(r => "reconciliation|" + r.Sequence + "|" + string.Join(';', r.Result.Items.Select(i => i.Subject + "=" + i.Status))));
        lines.AddRange(account.Audit.Select(a => "audit|" + a.Sequence + "|" + a.AtUtc.ToString("O", CultureInfo.InvariantCulture) + "|" + a.Kind + "|" + Mask(a.Subject) + "|" + Mask(a.Detail)));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\b[0-9a-f]{64}\b")]
    private static partial Regex Hex64();
}
