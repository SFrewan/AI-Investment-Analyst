using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AI.Investment.Integration.Tests.Paper.Design.BoundedHistoryPrototype;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper.Design;

/// <summary>
/// PAPER-HARDENING-1B-DESIGN - proofs and benchmarks for the bounded-history design. NON-SHIPPING: the prototype in
/// <see cref="BoundedHistoryPrototype"/> is test-only; nothing here changes PaperAccount or the store.
/// </summary>
public sealed class BoundedHistoryDesignTests
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public BoundedHistoryDesignTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// A deterministic synthetic history through the real domain: two securities, buys, a 70-unit position sold 10 at a time
    /// (10-of-70, the last sale a full close), small odd sells, V2 reconciliations with relevant-only statements. Running
    /// states are captured whenever the sequence crosses a multiple of each threshold.
    /// </summary>
    internal static (PaperAccount Account, Dictionary<int, List<RunningState>> Captures) Generate(string id, long targetSequence, int[] thresholds)
    {
        var account = new PaperAccount(id, Usd);
        account.Fund(M(100_000_000m), T0);
        var captures = thresholds.ToDictionary(t => t, _ => new List<RunningState>());
        var next = thresholds.ToDictionary(t => t, t => (long)t);
        var empty = new byte[32];

        for (var i = 0; account.Sequence < targetSequence; i++)
        {
            var at = T0.AddMinutes(1 + (i * 2));
            var (security, side, quantity) = (i % 10) switch
            {
                0 => (B, RiskSide.Buy, 70m),
                >= 1 and <= 7 => (B, RiskSide.Sell, 10m),
                8 => (A, RiskSide.Buy, 3m),
                _ => (A, RiskSide.Sell, 1m),
            };

            var order = Admit(account, Intent(id, security, security == A ? "AAA" : "BBB", side, quantity, "g-" + i.ToString(CultureInfo.InvariantCulture), at),
                side == RiskSide.Buy ? 100.1m : 99.9m, at);
            FillFrom(account, order, 100m, 1_000m, at.AddSeconds(30));

            if (i % 25 == 24)
            {
                var relevant = account.ReconciliationRelevantOrders(account.ReconciliationWatermark);
                account.Reconcile(new ExternalStatement([.. relevant.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                    [.. account.Positions.Positions.Where(p => p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))], account.Cash), at.AddSeconds(45));
            }

            foreach (var t in thresholds)
            {
                if (account.Sequence >= next[t])
                {
                    captures[t].Add(Capture(account, empty, empty));
                    next[t] = (account.Sequence / t + 1) * t;
                }
            }
        }

        return (account, captures);
    }

    /// <summary>Every history head h[0..N] and ledger head l[0..L] in one pass.</summary>
    internal static (byte[][] History, byte[][] Ledger, SortedDictionary<long, byte[]> Records) Heads(PaperAccountSnapshot s)
    {
        var records = Records(s);
        var history = new byte[s.Sequence + 1][];
        history[0] = Genesis(HistoryGenesis, s.AccountId);

        for (long n = 1; n <= s.Sequence; n++)
        {
            history[n] = Link(HistoryLink, history[n - 1], n, records.TryGetValue(n, out var r) ? r : throw new InvalidOperationException($"sequence {n} has no owner"));
        }

        var ledger = new byte[s.Ledger.Count + 1][];
        ledger[0] = Genesis(LedgerGenesis, s.AccountId);

        for (var o = 0; o < s.Ledger.Count; o++)
        {
            ledger[o + 1] = Link(LedgerLink, ledger[o], o, LedgerRecord(s.AccountId, o, s.Ledger[o]));
        }

        return (history, ledger, records);
    }

    private static void AssertExactResume(RunningState snapshot, PaperAccount account)
    {
        var (balances, positions) = Resume(snapshot, account.Snapshot());
        var expected = CapitalLedger.Balances(account.Ledger, account.Currency).ToDictionary(b => b.Key.Name + "|" + b.Key.Kind, b => b.Value.Amount, StringComparer.Ordinal);

        Assert.Equal(expected.OrderBy(k => k.Key, StringComparer.Ordinal), balances.Where(b => b.Value != 0m || expected.ContainsKey(b.Key)).OrderBy(k => k.Key, StringComparer.Ordinal));

        foreach (var p in account.Positions.Positions)
        {
            var resumed = positions[p.SecurityId!.Value.Value];
            Assert.Equal((p.Quantity, p.CostBasis, p.RealisedPnL), (resumed.Quantity, resumed.CostBasis, resumed.RealisedPnL));
        }

        Assert.Equal(account.Positions.Positions.Count, positions.Count);
    }

    /// <summary>
    /// The design's core claims, in memory: the @2 chain is deterministic and resumable from any stored head; the running
    /// state resumes exactly (accounting-precision@1, 10-of-70 included); the snapshot digest binds every field; the runtime
    /// check cannot see prefix tampering but the deep verifier does; an out-of-order tail fill is detected, never folded.
    /// </summary>
    [Fact]
    public void The_bounded_history_design_is_deterministic_resumable_and_exact()
    {
        var (account, captures) = Generate("design-proof", 3_200, [250]);
        var s = account.Snapshot();
        var (history, ledger, records) = Heads(s);

        // One owner per sequence, 1..N, no gaps - the ordering the chain relies on.
        Assert.Equal(Enumerable.Range(1, (int)s.Sequence).Select(n => (long)n), records.Keys);

        // Deterministic: the same history, or the same history after a persistence round trip, gives the same heads.
        Assert.Equal(Hex(history[^1]), Hex(Heads(PaperAccount.Rehydrate(s).Snapshot()).History[^1]));

        foreach (var c in captures[250])
        {
            // Resumable: the head at S extended by the tail alone equals the full-history head.
            Assert.Equal(Hex(history[^1]), Hex(Extend(history[c.Sequence], records.Where(r => r.Key > c.Sequence), c.Sequence + 1)));

            // Exact: the running state at S plus the tail equals a full replay - cash, every ledger account, every position.
            AssertExactResume(c with { HistoryHead = Hex(history[c.Sequence]), LedgerHead = Hex(ledger[c.LedgerEntryCount]) }, account);
        }

        // 10-of-70 was exercised: B was bought 70 and sold to zero at least once, cost relieved exactly to zero.
        Assert.Contains(s.PositionEvents, e => e.SecurityId == B && e.Change == AI.Investment.Domain.Portfolio.PositionChange.Disposed);
        Assert.True(account.Positions.Positions.All(p => p.Quantity > 0m || p.CostBasis.Amount == 0m));

        // The snapshot digest binds account, sequence, schema version, chain commitment, policy and payload.
        var snapshot = captures[250][^1] with { HistoryHead = Hex(history[captures[250][^1].Sequence]) };
        var payload = Payload(snapshot);
        var commitment = Hex(Commitment(history[snapshot.Sequence], snapshot.Sequence, ledger[snapshot.LedgerEntryCount], snapshot.LedgerEntryCount));
        var digest = SnapshotDigest(snapshot.AccountId, snapshot.Sequence, 1, commitment, snapshot.AccountingPolicyVersion, payload);
        Assert.Equal(digest, SnapshotDigest(snapshot.AccountId, snapshot.Sequence, 1, commitment, snapshot.AccountingPolicyVersion, Payload(snapshot)));
        var altered = (byte[])payload.Clone();
        altered[^2] ^= 1;

        Assert.All(new[]
        {
            SnapshotDigest("other", snapshot.Sequence, 1, commitment, snapshot.AccountingPolicyVersion, payload),
            SnapshotDigest(snapshot.AccountId, snapshot.Sequence + 1, 1, commitment, snapshot.AccountingPolicyVersion, payload),
            SnapshotDigest(snapshot.AccountId, snapshot.Sequence, 2, commitment, snapshot.AccountingPolicyVersion, payload),
            SnapshotDigest(snapshot.AccountId, snapshot.Sequence, 1, Hex(history[1]), snapshot.AccountingPolicyVersion, payload),
            SnapshotDigest(snapshot.AccountId, snapshot.Sequence, 1, commitment, "accounting-precision@2", payload),
            SnapshotDigest(snapshot.AccountId, snapshot.Sequence, 1, commitment, snapshot.AccountingPolicyVersion, altered),
        }, d => Assert.NotEqual(digest, d));

        // Tamper model: an edited PRE-snapshot record. The bounded runtime path (snapshot digest + tail) cannot see it; the
        // deep verifier, recomputing from genesis, does.
        var tampered = s with { Audit = [.. s.Audit.Select(a => a.Sequence == 5 ? a with { Detail = a.Detail + " " } : a)] };
        var deep = Heads(tampered).History;
        Assert.NotEqual(Hex(history[^1]), Hex(deep[^1]));
        Assert.Equal(Hex(history[^1]), Hex(Extend(history[snapshot.Sequence], Records(tampered).Where(r => r.Key > snapshot.Sequence), snapshot.Sequence + 1)));

        // A tail gap is refused.
        Assert.Throws<InvalidOperationException>(() => Extend(history[snapshot.Sequence], records.Where(r => r.Key > snapshot.Sequence + 1), snapshot.Sequence + 1));

        // Position-order hazard: a fill after the snapshot whose time sorts before the snapshot's last position event cannot
        // be resumed exactly; it is detected (the loader falls back), never folded out of order.
        var late = Admit(account, Intent(account.AccountId, A, "AAA", RiskSide.Buy, 1m, "late", T0.AddMinutes(-5)), 100.1m, T0.AddMinutes(-5));
        FillFrom(account, late, 100m, 10m, T0.AddMinutes(-4));
        Assert.Contains(account.PositionEvents, e => e.VenueReference.Length > 0 && e.OccurredAtUtc == T0.AddMinutes(-4));
        Assert.Contains("PaperSnapshotPositionOrderViolated", Assert.Throws<InvalidOperationException>(() => Resume(snapshot, account.Snapshot())).Message, StringComparison.Ordinal);

        _output.WriteLine($"sequence {s.Sequence}, ledger {s.Ledger.Count}, captures {captures[250].Count}, head {Hex(history[^1])[..16]}, payload {payload.Length} B");
    }

    // ---- gated benchmark ---------------------------------------------------------------------------------------------

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Commands;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Commands);

            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private static (double P50, double P95) Percentiles(List<double> values)
    {
        var o = values.Order().ToList();

        return (o[(int)Math.Ceiling(0.5 * o.Count) - 1], o[(int)Math.Ceiling(0.95 * o.Count) - 1]);
    }

    /// <summary>
    /// Gated (AIINV_PAPER_1B_BENCH = output path; AIINV_TEST_POSTGRES): on a DISPOSABLE test-server database at migration 17,
    /// the current full LoadAsync at 100 .. 20,000 sequences and its refusal above 20,000, then the prototype snapshot+tail load
    /// at thresholds 250 / 500 / 1000 against the same rows.
    /// </summary>
    [SkippableFact]
    public async Task Benchmark_current_full_load_and_candidate_snapshot_thresholds()
    {
        var output = Environment.GetEnvironmentVariable("AIINV_PAPER_1B_BENCH");
        var baseCs = Environment.GetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable);
        Skip.If(string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(baseCs), "AIINV_PAPER_1B_BENCH / AIINV_TEST_POSTGRES are not set");

        await using var db = await DisposableDatabase.CreateAsync(baseCs!, "pp1");
        await db.MigrateToAsync(null);
        await db.ExecuteAsync("CREATE TABLE proto_snapshots (account_id text NOT NULL, snapshot_sequence bigint NOT NULL, payload bytea NOT NULL, PRIMARY KEY (account_id, snapshot_sequence))");

        int[] thresholds = [250, 500, 1000];
        var sizes = new long[] { 100, 1_000, 3_000, 10_000, 19_980, 26_000 };
        var results = new List<object>();

        foreach (var size in sizes)
        {
            var id = "bench-" + size.ToString(CultureInfo.InvariantCulture);
            var generation = Stopwatch.StartNew();
            var (account, captures) = Generate(id, size, thresholds);
            var genMs = generation.Elapsed.TotalMilliseconds;
            var s = account.Snapshot();

            var authorization = new ScopedWriteAuthorization();
            await using (var save = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(db.ConnectionString).Options, authorization))
            {
                using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
                {
                    Assert.Equal(PaperSaveOutcome.Saved, (await new EfPaperAccountStore(save).SaveAsync(account)).Outcome);
                }
            }

            var rows = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (var (table, column) in new[] { ("paper_orders", "account_id"), ("paper_order_transitions", "account_id"), ("paper_fills", "account_id"), ("paper_audit_entries", "account_id"),
                ("paper_reconciliation_items", "account_id"), ("paper_reconciliations", "account_id"), ("ledger_entries", "paper_account_id"), ("position_events", "paper_account_id") })
            {
                rows[table] = Convert.ToInt64(await db.ScalarAsync($"SELECT count(*) FROM {table} WHERE {column} = '{id}'"), CultureInfo.InvariantCulture);
            }

            // ---- current full load ---------------------------------------------------------------------------
            var counter = new CommandCounter();
            var timings = new List<double>();
            long allocated = 0;
            string fullLoad;

            try
            {
                for (var run = 0; run < 8; run++)
                {
                    await using var read = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(db.ConnectionString).AddInterceptors(counter).Options, new ScopedWriteAuthorization());
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    var w = Stopwatch.StartNew();
                    var loaded = await new EfPaperAccountStore(read).LoadAsync(id);
                    var ms = w.Elapsed.TotalMilliseconds;
                    var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;

                    Assert.Equal(account.StateDigest(), loaded!.StateDigest());

                    if (run > 0)
                    {
                        timings.Add(ms);
                        allocated = bytes;
                    }
                }

                fullLoad = "loaded";
            }
            catch (PaperHistoryTooLargeException e)
            {
                fullLoad = "refused: " + e.Message;
            }

            var (p50, p95) = timings.Count > 0 ? Percentiles(timings) : (double.NaN, double.NaN);

            // ---- prototype snapshot + tail load for each threshold ---------------------------------------------
            var (history, ledger, records) = Heads(s);
            var tails = new List<object>();

            foreach (var t in thresholds.Where(t => captures[t].Count > 0))
            {
                // Worst case for a threshold: the snapshot one threshold behind the head (the tail is a full threshold long).
                var snap = captures[t].LastOrDefault(c => c.Sequence <= s.Sequence - t) ?? captures[t][0];
                snap = snap with { HistoryHead = Hex(history[snap.Sequence]), LedgerHead = Hex(ledger[snap.LedgerEntryCount]) };
                var payload = Payload(snap);
                await db.ExecuteAsync($"DELETE FROM proto_snapshots WHERE account_id = '{id}'");

                await using (var c = new NpgsqlConnection(db.ConnectionString))
                {
                    await c.OpenAsync();
                    await using var insert = new NpgsqlCommand("INSERT INTO proto_snapshots VALUES (@a, @s, @p)", c);
                    insert.Parameters.AddWithValue("a", id);
                    insert.Parameters.AddWithValue("s", snap.Sequence);
                    insert.Parameters.AddWithValue("p", payload);
                    await insert.ExecuteNonQueryAsync();
                }

                var tailTimes = new List<double>();
                var tailRows = 0L;

                for (var run = 0; run < 8; run++)
                {
                    await using var c = new NpgsqlConnection(db.ConnectionString);
                    await c.OpenAsync();
                    var w = Stopwatch.StartNew();
                    await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
                    var count = 0L;

                    foreach (var sql in new[]
                    {
                        $"SELECT payload FROM proto_snapshots WHERE account_id = '{id}' ORDER BY snapshot_sequence DESC LIMIT 1",
                        $"SELECT * FROM paper_accounts WHERE account_id = '{id}'",
                        $"SELECT * FROM paper_audit_entries WHERE account_id = '{id}' AND sequence > {snap.Sequence} ORDER BY sequence",
                        $"SELECT * FROM paper_order_transitions WHERE account_id = '{id}' AND sequence > {snap.Sequence} ORDER BY sequence",
                        $"SELECT * FROM position_events WHERE paper_account_id = '{id}' AND sequence > {snap.Sequence} ORDER BY sequence",
                        $"SELECT * FROM ledger_entries WHERE paper_account_id = '{id}' AND paper_ordinal >= {snap.LedgerEntryCount} ORDER BY paper_ordinal",
                        $"SELECT * FROM paper_orders WHERE account_id = '{id}' AND (last_transition_sequence > {snap.Sequence} OR NOT state IN ('Filled','Cancelled','Rejected','Expired','Resolved'))",
                        $"SELECT f.* FROM paper_fills f WHERE f.account_id = '{id}' AND f.fill_id IN (SELECT subject FROM paper_audit_entries WHERE account_id = '{id}' AND kind = 'FillApplied' AND sequence > {snap.Sequence})",
                        $"SELECT * FROM paper_reconciliations WHERE account_id = '{id}' AND sequence > {snap.Sequence}",
                    })
                    {
                        await using var command = new NpgsqlCommand(sql, c, tx);
                        await using var reader = await command.ExecuteReaderAsync();

                        while (await reader.ReadAsync())
                        {
                            count++;
                        }
                    }

                    await tx.CommitAsync();

                    // The in-memory side: decode is a parse of the payload; fold the tail and extend the chain.
                    using var parsed = JsonDocument.Parse(payload);
                    _ = Resume(snap, s);
                    _ = Extend(history[snap.Sequence], records.Where(r => r.Key > snap.Sequence), snap.Sequence + 1);

                    if (run > 0)
                    {
                        tailTimes.Add(w.Elapsed.TotalMilliseconds);
                        tailRows = count;
                    }
                }

                var (tp50, tp95) = Percentiles(tailTimes);
                tails.Add(new
                {
                    threshold = t, snapshotSequence = snap.Sequence, tailSequences = s.Sequence - snap.Sequence, rowsRead = tailRows, p50Ms = Math.Round(tp50, 2), p95Ms = Math.Round(tp95, 2),
                    payloadBytes = payload.Length, snapshotsPer10kSequences = 10_000 / t, snapshotStorageBytesAtThisHistory = (long)payload.Length * (s.Sequence / t),
                });
            }

            var chain = Stopwatch.StartNew();
            _ = Heads(s);
            var chainMs = chain.Elapsed.TotalMilliseconds;

            results.Add(new
            {
                targetSequences = size, sequence = s.Sequence, ledgerEntries = s.Ledger.Count, positionEvents = s.PositionEvents.Count, orders = s.Orders.Count, auditEntries = s.Audit.Count,
                reconciliations = s.Reconciliations.Count, rowsPersisted = rows, rowsReadByFullLoad = rows.Values.Sum() + 1,
                fullLoad, fullLoadQueries = timings.Count > 0 ? counter.Commands / 8 : 0, fullLoadP50Ms = double.IsNaN(p50) ? (double?)null : Math.Round(p50, 2), fullLoadP95Ms = double.IsNaN(p95) ? (double?)null : Math.Round(p95, 2), fullLoadAllocatedBytes = allocated,
                deepChainRecomputeMs = Math.Round(chainMs, 2), generationMs = Math.Round(genMs, 0), tails,
            });
            _output.WriteLine($"{size}: seq {s.Sequence} full {fullLoad} p50 {p50:F1} ms alloc {allocated / 1024} KiB; tails {string.Join(" ", tails)}");
        }

        await File.WriteAllTextAsync(output!, JsonSerializer.Serialize(new { results }, Indented));
    }
}
