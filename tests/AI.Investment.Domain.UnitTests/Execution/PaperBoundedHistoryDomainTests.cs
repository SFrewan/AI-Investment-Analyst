using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Execution;

/// <summary>
/// PAPER-HARDENING-1B in the domain (no database): the canonical encoding, the @2 digests and chains, the running state,
/// Position.Restore, resuming from a snapshot, the position-order boundary and the historical lookup rules.
/// </summary>
public sealed class PaperBoundedHistoryDomainTests
{
    private static readonly DateTime T0 = new(2026, 11, 3, 14, 0, 0, DateTimeKind.Utc);
    private static readonly Currency Usd = Currency.Create("USD");
    private static readonly SecurityId A = new(Guid.Parse("a1a1a1a1-0000-4000-8000-00000000000a"));
    private static readonly SecurityId B = new(Guid.Parse("b2b2b2b2-0000-4000-8000-00000000000b"));
    private static readonly PaperFillPolicyV1 Policy = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    /// <summary>A deterministic GUID from a label, so whole histories (and their chain heads) are reproducible across runs.</summary>
    private static Guid G(string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(label)).AsSpan(0, 16));

    private static PaperOrder Admit(PaperAccount account, SecurityId security, RiskSide side, decimal quantity, string key, decimal reservation, DateTime at)
    {
        var intent = OrderIntent.Create(account.AccountId, G("p" + key), security, security == A ? "AAA" : "BBB", side, quantity, PaperOrderType.Market, null,
            PaperTimeInForce.Day, at, G("r" + key), G("d" + key), key, ExecutionMode.Paper, new OpportunityId(G("o" + key)));
        var admission = account.Admit(intent, M(reservation), false, at);
        Assert.True(admission.Admitted, admission.Refusal.ToString());
        account.Submit(admission.Order!, at);

        return admission.Order!;
    }

    private static void Fill(PaperAccount account, PaperOrder order, decimal reference, decimal available, DateTime at) =>
        account.ApplyAttempt(order, Policy.Attempt(order, new PaperMarketSnapshot(order.Intent.SecurityId, M(reference), at, available), at), at);

    /// <summary>A deterministic history with buys, repeating partial sells, a full close, reconciliations and a state change.</summary>
    private static PaperAccount History(string id, int cycles, Func<int, DateTime>? time = null, bool sameInstant = false)
    {
        time ??= i => T0.AddMinutes(10 * i);
        var step = sameInstant ? 0 : 1;
        var account = new PaperAccount(id, Usd);
        account.Fund(M(10_000_000m), T0);

        for (var i = 0; i < cycles; i++)
        {
            var at = time(i);
            var buy = Admit(account, i % 2 == 0 ? A : B, RiskSide.Buy, 70m, "buy-" + i, 101m, at);
            Fill(account, buy, 100m + (i % 7), 70m, at.AddSeconds(1 * step));

            // 10 of 70, then the repeating 1-of-6 shape, on the same security.
            var sell = Admit(account, i % 2 == 0 ? A : B, RiskSide.Sell, 10m, "sell-" + i, 99m, at.AddSeconds(2 * step));
            Fill(account, sell, 100m + (i % 5), 10m, at.AddSeconds(3 * step));

            if (i % 10 == 9)
            {
                account.Reconcile(Statement(account), at.AddSeconds(4 * step));
            }
        }

        return account;
    }

    private static ExternalStatement Statement(PaperAccount account) => new(
        [.. account.ReconciliationRelevantOrders(account.ReconciliationWatermark).Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
        [.. account.Positions.Positions.Where(p => p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
        account.Cash);

    /// <summary>The tail after a running state <paramref name="at"/>, taken from a full account's records.</summary>
    private static PaperAccountTail TailAfter(PaperAccount full, PaperRunningState at)
    {
        var r = full.Records();
        var tailFills = r.Audit.Where(a => a.Sequence > at.Sequence && a.Kind == PaperAuditKind.FillApplied).Select(a => a.Subject).ToHashSet();

        return new PaperAccountTail(
            r.Sequence, r.LedgerEntryCount, r.State, r.ReconciliationRequired,
            [.. r.Ledger.Skip((int)at.LedgerEntryCount)],
            [.. r.PositionEvents.Where(e => e.Sequence > at.Sequence)],
            [.. r.Orders.Where(o => o.Transitions.Max(t => t.Sequence) > at.Sequence || !Settled(o.Transitions[^1].To))],
            [.. r.Audit.Where(a => a.Sequence > at.Sequence)],
            [.. r.Reconciliations.Where(x => x.Sequence > at.Sequence)]);
    }

    private static bool Settled(PaperOrderState s) => s is PaperOrderState.Filled or PaperOrderState.Cancelled or PaperOrderState.Rejected or PaperOrderState.Expired or PaperOrderState.Resolved;

    /// <summary>An in-memory IPaperHistoryLookup over a full account's records (the database's indexes, in a dictionary).</summary>
    private sealed class Lookup(PaperAccount full) : IPaperHistoryLookup
    {
        private readonly List<PaperOrderSnapshot> _orders = [.. full.Records().Orders];

        public int Calls { get; private set; }

        public PaperOrderSnapshot? OrderByIdempotencyKey(string accountId, string idempotencyKey) { Calls++; return _orders.SingleOrDefault(o => o.IdempotencyKey == idempotencyKey); }

        public PaperOrderSnapshot? Order(string accountId, Guid orderIntentId) { Calls++; return _orders.SingleOrDefault(o => o.OrderIntentId == orderIntentId); }

        public PaperOrderSnapshot? OrderByFillId(string accountId, string fillId) { Calls++; return _orders.SingleOrDefault(o => o.Fills.Any(f => f.FillId == fillId)); }

        public IReadOnlyList<PaperOrderSnapshot> OrdersChangedAfter(string accountId, long sequence, int limit) { Calls++; return [.. _orders.Where(o => o.Transitions.Max(t => t.Sequence) > sequence).Take(limit + 1)]; }
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    // ---- §2 canonical encoding: golden bytes, built by hand from the specification ------------------------------------

    [Fact]
    public void Canonical_bytes_are_exactly_the_specified_encoding()
    {
        var bytes = new PaperCanonicalWriter()
            .Text("ab")
            .Whole(-2)
            .Number(100.0500m)
            .Time(new DateTime(2026, 11, 22, 1, 2, 3, DateTimeKind.Utc).AddTicks(1_234_560))
            .Bool(true)
            .Null()
            .Enum(PaperOrderState.Filled)
            .Bytes([0xAB])
            .ToArray();

        var expected = new List<byte>();
        void Prefixed(byte tag, string text) { var t = Encoding.UTF8.GetBytes(text); expected.Add(tag); expected.AddRange([0, 0, 0, (byte)t.Length]); expected.AddRange(t); }

        Prefixed(0x01, "ab");
        expected.Add(0x02); expected.AddRange([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFE]);
        Prefixed(0x03, "100.05");
        Prefixed(0x04, "2026-11-22T01:02:03.123456Z");
        expected.AddRange([0x05, 0x01]);
        expected.Add(0x06);
        Prefixed(0x08, "Filled");
        expected.AddRange([0x07, 0, 0, 0, 1, 0xAB]);

        Assert.Equal(Hex([.. expected]), Hex(bytes));
    }

    [Fact]
    public void Canonical_encoding_is_independent_of_culture_scale_and_kind_and_refuses_what_it_cannot_represent()
    {
        static byte[] Encode() => new PaperCanonicalWriter().Number(1234.5000m).Number(-0.10m).Time(T0).Money(M(12.300m)).ToArray();

        var invariant = Encode();
        var previous = CultureInfo.CurrentCulture;

        try
        {
            // A hostile culture (the test host runs globalization-invariant, so it is built by hand): comma decimals, odd signs.
            var hostile = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            hostile.NumberFormat.NumberDecimalSeparator = ",";
            hostile.NumberFormat.NumberGroupSeparator = ".";
            hostile.NumberFormat.NegativeSign = "~";
            CultureInfo.CurrentCulture = hostile;
            Assert.Equal(invariant, Encode());
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Equal(new PaperCanonicalWriter().Number(100m).ToArray(), new PaperCanonicalWriter().Number(100.0000m).ToArray());
        Assert.Throws<DomainValidationException>(() => new PaperCanonicalWriter().Time(DateTime.SpecifyKind(T0, DateTimeKind.Local)));
        Assert.Throws<DomainValidationException>(() => new PaperCanonicalWriter().Time(DateTime.SpecifyKind(T0, DateTimeKind.Unspecified)));
        Assert.Throws<DomainValidationException>(() => new PaperCanonicalWriter().Time(T0.AddTicks(1)));
        Assert.Throws<DomainValidationException>(() => new PaperCanonicalWriter().Enum((PaperOrderState)99));
    }

    [Fact]
    public void The_reader_round_trips_and_refuses_malformed_bytes()
    {
        var bytes = new PaperCanonicalWriter().Text("x").Whole(7).Number(1.5m).Time(T0).Bool(false).OptionalText(null).Enum(LedgerAccountKind.Asset).Identifier(A.Value).Money(M(2m)).ToArray();
        var r = new PaperCanonicalReader(bytes);

        Assert.Equal("x", r.Text());
        Assert.Equal(7, r.Whole());
        Assert.Equal(1.5m, r.Number());
        Assert.Equal(T0, r.Time());
        Assert.False(r.Bool());
        Assert.Null(r.OptionalText());
        Assert.Equal(LedgerAccountKind.Asset, r.Enum<LedgerAccountKind>());
        Assert.Equal(A.Value, r.Identifier());
        Assert.Equal(M(2m), r.Money());
        r.End();

        Assert.Equal(0, ReadAll(bytes));
        Assert.Throws<DomainRuleViolationException>(() => ReadAll([.. bytes, 0x00]));
        Assert.Throws<DomainRuleViolationException>(() => ReadAll(bytes[..^2]));
        Assert.Throws<DomainRuleViolationException>(() => new PaperCanonicalReader(bytes).Whole());

        static int ReadAll(byte[] b)
        {
            var x = new PaperCanonicalReader(b);
            x.Text(); x.Whole(); x.Number(); x.Time(); x.Bool(); x.OptionalText(); x.Enum<LedgerAccountKind>(); x.Identifier(); x.Money(); x.End();

            return 0;
        }
    }

    // ---- §1 / §32 domain separation and pinned digests ----------------------------------------------------------------

    [Fact]
    public void Every_hash_class_is_domain_separated()
    {
        Assert.Equal(PaperDigestV2.Domains.Count, PaperDigestV2.Domains.Distinct(StringComparer.Ordinal).Count());

        var head = PaperDigestV2.HistoryGenesis("acct");
        var record = Encoding.UTF8.GetBytes("record");
        var payload = record;

        var values = new[]
        {
            Hex(PaperDigestV2.HistoryGenesis("acct")),
            Hex(PaperDigestV2.LedgerGenesis("acct")),
            Hex(PaperDigestV2.HistoryLink(head, 1, record)),
            Hex(PaperDigestV2.LedgerLink(head, 1, record)),
            Hex(PaperDigestV2.RecordHash(record)),
            Hex(SHA256.HashData(record)),
            PaperDigestV2.StateDigest(payload),
            PaperDigestV2.Commitment(Hex(head), 1, Hex(head), 1),
            PaperDigestV2.SnapshotDigest("acct", 1, 1, Hex(head), "accounting-precision@1", payload),
            PaperDigestV2.TransitionId("acct", 1, Hex(head), Hex(head), Hex(head)),
        };

        Assert.Equal(values.Length, values.Distinct(StringComparer.Ordinal).Count());
        Assert.NotEqual(Hex(PaperDigestV2.HistoryGenesis("acct")), Hex(PaperDigestV2.HistoryGenesis("acct2")));
    }

    /// <summary>Golden values: a change to any encoding or domain separator breaks these on purpose.</summary>
    [Fact]
    public void The_genesis_heads_and_a_canonical_record_are_pinned()
    {
        // Independently built: SHA-256 over the hand-encoded (domain, account) fields.
        static byte[] Field(string text) { var t = Encoding.UTF8.GetBytes(text); return [0x01, 0, 0, 0, (byte)t.Length, .. t]; }
        Assert.Equal(Hex(SHA256.HashData([.. Field(PaperDigestV2.HistoryGenesisDomain), .. Field("controlled-paper-synthetic-1")])),
            PaperDigestV2.Hex(PaperDigestV2.HistoryGenesis("controlled-paper-synthetic-1")));

        var entry = new PaperAuditEntry(3, T0, PaperAuditKind.AccountStateChanged, "acct", "Normal->CloseOnly: test");
        var record = PaperHistoryEncoding.Audit("acct", entry, null, null, null);
        var ledger = PaperHistoryEncoding.Ledger("acct", 0, LedgerEntry.Post(LedgerAccount.Cash, LedgerAccount.ContributedCapital, M(100m), T0, "funding"));

        Assert.Equal(GoldenHistoryGenesis, PaperDigestV2.Hex(PaperDigestV2.HistoryGenesis("controlled-paper-synthetic-1")));
        Assert.Equal(GoldenLedgerGenesis, PaperDigestV2.Hex(PaperDigestV2.LedgerGenesis("controlled-paper-synthetic-1")));
        Assert.Equal(GoldenAuditRecord, PaperDigestV2.Hex(PaperDigestV2.RecordHash(record)));
        Assert.Equal(GoldenLedgerRecord, PaperDigestV2.Hex(PaperDigestV2.RecordHash(ledger)));
    }

    internal const string GoldenHistoryGenesis = "7265d8614e6a4ca183f7dd80e13a4c96397ee88bd6283251bf08b53ffd5150f0";
    internal const string GoldenLedgerGenesis = "62068ef9c69e04ea2b8cae9966427ce64a224d3d1e7c69066ea490b8d58bd818";
    internal const string GoldenAuditRecord = "2df91f28d521c128f6161eb5a3088db3a2c4ca1c6eb3271a2bc08b812e055dcf";
    internal const string GoldenLedgerRecord = "f390f60c2e9ffbc2b825f971f7a7a4871780e85d5079b38ed5c42566ce73b7cc";

    // ---- §3 / §4 / §5 chains, ownership and ordering -----------------------------------------------------------------

    [Fact]
    public void The_history_and_ledger_chains_resume_from_any_stored_head()
    {
        var account = History("chain", 30);
        var n = account.Sequence;
        var l = account.LedgerEntryCount;

        foreach (var k in new[] { 0L, 1L, n / 3, n / 2, n - 1 })
        {
            var records = account.Records();
            var resumedHead = PaperDigestV2.FromHex(account.HistoryHeadAt(k));
            var chain = new PaperHistoryChain(resumedHead, k);

            // Re-derive the remainder from a fresh full account (the cache can't help it): equal to the one-pass head.
            var fresh = PaperAccount.Resume(PaperRunningState.Genesis("chain", Usd), new PaperAccountTail(records.Sequence, records.LedgerEntryCount, records.State,
                records.ReconciliationRequired, records.Ledger, records.PositionEvents, records.Orders, records.Audit, records.Reconciliations), null);
            Assert.Equal(account.HistoryHeadAt(n), fresh.HistoryHeadAt(n));
            Assert.Equal(account.HistoryHeadAt(k), fresh.HistoryHeadAt(k));
            Assert.Equal(account.LedgerHeadAt(l), fresh.LedgerHeadAt(l));

            // And the explicit resumption: the head at k, extended by records k+1..n alone, is the head at n.
            for (var sequence = k + 1; sequence <= n; sequence++)
            {
                chain.Append(sequence, Record(fresh, sequence));
            }

            Assert.Equal(account.HistoryHeadAt(n), chain.HeadHex);
        }

        var c = new PaperHistoryChain("x");
        c.Append(1, [1]);
        Assert.Equal("PaperAccount.TailInconsistent", Assert.Throws<DomainRuleViolationException>(() => c.Append(3, [1])).Rule);
        Assert.Equal("PaperAccount.TailInconsistent", Assert.Throws<DomainRuleViolationException>(() => c.Append(1, [1])).Rule);
        var ledger = new PaperLedgerChain("x");
        ledger.Append(0, [1]);
        Assert.Equal("PaperAccount.TailInconsistent", Assert.Throws<DomainRuleViolationException>(() => ledger.Append(2, [1])).Rule);
    }

    /// <summary>The canonical record owning one sequence, re-encoded from a full account's records.</summary>
    private static byte[] Record(PaperAccount account, long sequence)
    {
        var r = account.Records();

        if (r.Audit.SingleOrDefault(a => a.Sequence == sequence) is { } a)
        {
            var intent = a.Kind == PaperAuditKind.IntentAdmitted ? r.Orders.Single(o => o.OrderIntentId.ToString("D") == a.Subject) : null;
            var fill = a.Kind == PaperAuditKind.FillApplied ? r.Orders.SelectMany(o => o.Fills).Single(f => f.FillId == a.Subject) : null;
            var reconciliation = a.Kind == PaperAuditKind.Reconciled ? r.Reconciliations.Single(x => x.Sequence == sequence) : null;

            return PaperHistoryEncoding.Audit(r.AccountId, a, intent, fill, reconciliation);
        }

        if (r.Orders.SelectMany(o => o.Transitions.Select(t => (o.OrderIntentId, t))).SingleOrDefault(x => x.t.Sequence == sequence) is { t: not null } owned)
        {
            return PaperHistoryEncoding.Transition(r.AccountId, owned.OrderIntentId, owned.t);
        }

        return PaperHistoryEncoding.Position(r.AccountId, r.PositionEvents.Single(e => e.Sequence == sequence));
    }

    [Fact]
    public void Each_sequence_has_exactly_one_owner_and_query_order_cannot_change_the_chain()
    {
        var account = History("owners", 12);
        var r = account.Records();
        var expected = account.HistoryHeadAt(account.Sequence);
        var random = new Random(20261123);

        // Every list shuffled - the order rows come back from a database in is never semantic.
        var shuffled = PaperAccount.Resume(PaperRunningState.Genesis("owners", Usd), new PaperAccountTail(r.Sequence, r.LedgerEntryCount, r.State, r.ReconciliationRequired,
            r.Ledger, [.. r.PositionEvents.OrderBy(_ => random.Next())], [.. r.Orders.OrderBy(_ => random.Next()).Select(o => o with { Transitions = [.. o.Transitions.OrderBy(_ => random.Next())], Fills = [.. o.Fills.OrderBy(_ => random.Next())] })],
            [.. r.Audit.OrderBy(_ => random.Next())], [.. r.Reconciliations.OrderBy(_ => random.Next())]), null);
        Assert.Equal(expected, shuffled.HistoryHeadAt(shuffled.Sequence));

    }

    [Fact]
    public void A_lost_or_duplicated_owner_is_an_inconsistent_history()
    {
        var account = History("owners2", 6);
        var r = account.Records();

        PaperAccount Resume(IReadOnlyList<PaperAuditEntry> audit) => PaperAccount.Resume(PaperRunningState.Genesis("owners2", Usd),
            new PaperAccountTail(r.Sequence, r.LedgerEntryCount, r.State, r.ReconciliationRequired, r.Ledger, r.PositionEvents, r.Orders, audit, r.Reconciliations), null);

        var lost = r.Audit.First(a => a.Kind == PaperAuditKind.CashEffect);
        Assert.Equal("PaperAccount.TailInconsistent", Assert.Throws<DomainRuleViolationException>(() => Resume([.. r.Audit.Where(a => a != lost)])).Rule);

        var duplicate = r.Audit.First(a => a.Kind == PaperAuditKind.CashEffect) with { Sequence = r.PositionEvents[0].Sequence!.Value };
        Assert.Equal("PaperAccount.TailInconsistent", Assert.Throws<DomainRuleViolationException>(() => Resume([.. r.Audit.Where(a => a != lost), duplicate])).Rule);
    }

    [Fact]
    public void Changing_any_attachment_or_record_changes_the_chain()
    {
        var account = History("attach", 6);
        var r = account.Records();
        var expected = account.HistoryHeadAt(account.Sequence);

        string Head(PaperAccountTail tail) => PaperAccount.Resume(PaperRunningState.Genesis("attach", Usd), tail, null).HistoryHeadAt(r.Sequence);
        PaperAccountTail Tail(IReadOnlyList<PaperOrderSnapshot> orders, IReadOnlyList<PaperAuditEntry>? audit = null) =>
            new(r.Sequence, r.LedgerEntryCount, r.State, r.ReconciliationRequired, r.Ledger, r.PositionEvents, orders, audit ?? r.Audit, r.Reconciliations);

        Assert.Equal(expected, Head(Tail(r.Orders)));

        // An intent field (embedded in IntentAdmitted), a fill field (embedded in FillApplied), an audit detail.
        var o = r.Orders[0];
        Assert.NotEqual(expected, Head(Tail([o with { ReservationPrice = M(o.ReservationPrice.Amount + 1m) }, .. r.Orders.Skip(1)])));
        var f = o.Fills[0];
        Assert.NotEqual(expected, Head(Tail([o with { Fills = [f with { MarketSnapshotDigest = new string('0', 64) }, .. o.Fills.Skip(1)] }, .. r.Orders.Skip(1)])));
        var a = r.Audit.First(x => x.Kind == PaperAuditKind.CashEffect);
        Assert.NotEqual(expected, Head(Tail(r.Orders, [.. r.Audit.Select(x => x == a ? x with { Detail = x.Detail + " " } : x)])));
    }

    // ---- §6 running state; §7 Position.Restore -------------------------------------------------------------------------

    [Fact]
    public void The_running_state_round_trips_canonically_and_refuses_what_a_fold_cannot_produce()
    {
        var state = History("state", 20).RunningState();
        var payload = state.Encode();
        var decoded = PaperRunningState.Decode(payload);

        Assert.Equal(payload, decoded.Encode());
        Assert.Equal(state.StateDigest(), decoded.StateDigest());
        Assert.Equal(state.Commitment, decoded.Commitment);
        Assert.Equal(PaperDigestV2.StateDigest(payload), state.StateDigest());

        Assert.Throws<DomainRuleViolationException>(() => PaperRunningState.Decode([.. payload, 0x00]));
        Assert.Throws<DomainRuleViolationException>(() => (state with { AccountingPolicyVersion = "accounting-precision@2" }).Encode());
        Assert.Throws<DomainRuleViolationException>(() => (state with { Balances = [.. state.Balances.Reverse()] }).Encode());
        Assert.Throws<DomainRuleViolationException>(() => (state with { ReconciliationWatermark = state.Sequence + 1 }).Encode());
        Assert.Throws<DomainRuleViolationException>(() => (state with { Positions = [state.Positions[0] with { Quantity = -1m }] }).Encode());
        Assert.Throws<DomainRuleViolationException>(() => (state with { Positions = [state.Positions[0] with { Quantity = 0m, CostBasis = 1m }] }).Encode());
    }

    [Fact]
    public void Position_restore_refuses_impossible_positions_and_continues_exactly()
    {
        Assert.Throws<DomainRuleViolationException>(() => Position.Restore(A, "AAA", -1m, M(1m), M(0m)));
        Assert.Throws<DomainRuleViolationException>(() => Position.Restore(A, "AAA", 1m, M(-1m), M(0m)));
        Assert.Throws<DomainRuleViolationException>(() => Position.Restore(A, "AAA", 0m, M(0.0001m), M(0m)));
        Assert.Throws<DomainRuleViolationException>(() => Position.Restore(A, "AAA", 1m, M(1m), Money.Create(0m, Currency.Create("EUR"))));
        Assert.Throws<DomainRuleViolationException>(() => Position.Restore(A, "AAA", 1m, M(0.00001m), M(0m)));
        Assert.Throws<DomainValidationException>(() => Position.Restore(new SecurityId(Guid.Empty), "AAA", 1m, M(1m), M(0m)));

        // accounting-precision@1: 70 bought at 7,007.0000; sell 10, then 1 of 6 repeatedly, then the residual - folded straight
        // through, and restored after every step: identical.
        var straight = Position.Flat(A, "AAA", Usd).Acquire(70m, M(7_007m));
        var restored = straight;
        decimal[] sells = [10m, 1m, 1m, 1m, 1m, 1m, 1m];

        foreach (var q in sells)
        {
            straight = straight.Dispose(q, M(q * 101m));
            restored = Position.Restore(A, "AAA", restored.Quantity, restored.CostBasis, restored.RealisedPnL).Dispose(q, M(q * 101m));
            Assert.Equal(straight.CostBasis, restored.CostBasis);
            Assert.Equal(straight.RealisedPnL, restored.RealisedPnL);
        }

        var close = straight.Dispose(straight.Quantity, M(straight.Quantity * 99m));
        var restoredClose = Position.Restore(A, "AAA", restored.Quantity, restored.CostBasis, restored.RealisedPnL).Dispose(restored.Quantity, M(restored.Quantity * 99m));
        Assert.Equal(0m, close.CostBasis.Amount);
        Assert.Equal(close.RealisedPnL, restoredClose.RealisedPnL);
        Assert.Equal(0m, restoredClose.CostBasis.Amount);
    }

    // ---- §24 / §35 resuming equals the full replay ---------------------------------------------------------------------

    [Fact]
    public void Resuming_from_any_running_state_reproduces_the_full_replay_exactly()
    {
        var full = History("resume", 40);
        var finalState = full.RunningState();

        foreach (var cut in new[] { 7, 13, 25, 39 })
        {
            var prefix = History("resume", cut);
            var at = prefix.RunningState();
            var resumed = PaperAccount.Resume(at, TailAfter(full, at), new Lookup(full), finalState.Commitment, finalState.StateDigest());

            Assert.True(resumed.IsResumed);
            Assert.Equal(finalState.Encode(), resumed.RunningState().Encode());
            Assert.Equal(full.Cash, resumed.Cash);
            Assert.Equal(full.PositionsAtCost, resumed.PositionsAtCost);
            Assert.Equal(full.Fees, resumed.Fees);
            Assert.Equal(full.RealisedPnL, resumed.RealisedPnL);
            Assert.Equal(full.Positions.Positions.Select(p => (p.SecurityId, p.Quantity, p.CostBasis, p.RealisedPnL)), resumed.Positions.Positions.Select(p => (p.SecurityId, p.Quantity, p.CostBasis, p.RealisedPnL)));
            Assert.Equal(full.ReconciliationWatermark, resumed.ReconciliationWatermark);
            Assert.Equal(full.RiskSnapshot(T0.AddMinutes(10 * 39)).Digest(), resumed.RiskSnapshot(T0.AddMinutes(10 * 39)).Digest());
            Assert.Throws<InvalidOperationException>(() => resumed.StateDigest());
        }
    }

    [Fact]
    public void A_resumed_account_continues_exactly_as_the_full_one_through_more_operations()
    {
        var full = History("continue", 25);
        var at = History("continue", 18).RunningState();
        var resumed = PaperAccount.Resume(at, TailAfter(full, at), new Lookup(full));

        foreach (var account in new[] { full, resumed })
        {
            var t = T0.AddDays(1);
            var sell = Admit(account, A, RiskSide.Sell, account.Held(A) - 1m, "more-sell", 99m, t);
            Fill(account, sell, 103m, 1_000m, t.AddSeconds(1));
            var close = Admit(account, A, RiskSide.Sell, 1m, "more-close", 99m, t.AddSeconds(2));
            Fill(account, close, 104m, 1_000m, t.AddSeconds(3));
            account.Reconcile(Statement(account), t.AddSeconds(4));
        }

        Assert.Equal(full.RunningState().Encode(), resumed.RunningState().Encode());
        Assert.Equal(0m, resumed.Held(A));
        Assert.Equal(0m, resumed.Positions.For(A, Usd).CostBasis.Amount);
        Assert.Equal(full.Audit[^1].Detail, resumed.Audit[^1].Detail);
    }

    // ---- §25 / §26 the position-order boundary --------------------------------------------------------------------------

    [Fact]
    public void Monotonic_and_equal_time_tails_resume_but_a_later_sequence_with_an_earlier_time_refuses()
    {
        // Equal timestamps across the boundary - every event at one instant: the sequence tie-break keeps the tail after the prefix.
        var equal = History("equal-time", 12, _ => T0, sameInstant: true);
        var at = History("equal-time", 6, _ => T0, sameInstant: true).RunningState();
        Assert.Equal(T0, at.PositionOrderBoundary!.OccurredAtUtc);
        var resumed = PaperAccount.Resume(at, TailAfter(equal, at), new Lookup(equal));
        Assert.Equal(equal.RunningState().Encode(), resumed.RunningState().Encode());

        // A later sequence with an earlier time: a full replay would interleave it into the prefix - refused, never folded.
        var backdated = History("backdated", 12, i => i < 6 ? T0.AddHours(i) : T0.AddHours(i - 10));
        var atB = History("backdated", 6, i => T0.AddHours(i)).RunningState();
        var refused = Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Resume(atB, TailAfter(backdated, atB), new Lookup(backdated)));
        Assert.Equal(PositionOrderBoundary.ViolationCode, refused.Rule);

        // From genesis (no boundary) the same history replays in full - the full replay is the authority.
        var r = backdated.Records();
        var rebuilt = PaperAccount.Resume(PaperRunningState.Genesis("backdated", Usd), new PaperAccountTail(r.Sequence, r.LedgerEntryCount, r.State, r.ReconciliationRequired,
            r.Ledger, r.PositionEvents, r.Orders, r.Audit, r.Reconciliations), null);
        Assert.Equal(backdated.RunningState().Encode(), rebuilt.RunningState().Encode());
    }

    [Fact]
    public void A_resumed_account_refuses_a_backdated_fill_before_recording_anything()
    {
        var full = History("live-backdate", 10);
        var at = full.RunningState();
        var resumed = PaperAccount.Resume(at, TailAfter(full, at), new Lookup(full));
        var before = resumed.RunningState().Encode();
        var sequence = resumed.Sequence;

        var order = Admit(resumed, A, RiskSide.Buy, 1m, "late", 101m, T0.AddDays(1));
        var afterAdmit = resumed.Sequence;
        var attempt = Policy.Attempt(order, new PaperMarketSnapshot(A, M(100m), T0, 1m), T0);

        Assert.NotNull(attempt.Fill);
        Assert.Equal(PositionOrderBoundary.ViolationCode, Assert.Throws<DomainRuleViolationException>(() => resumed.ApplyAttempt(order, attempt, T0)).Rule);

        // Refused before anything was recorded: no venue outcome, no fill, no ledger or position change.
        Assert.Equal(afterAdmit, resumed.Sequence);
        Assert.True(sequence < afterAdmit);
        Assert.Equal(full.Cash, resumed.Cash);
        Assert.Equal(full.Held(A), resumed.Held(A));
        Assert.Empty(order.Fills);
        _ = before;
    }

    // ---- §9 / §10 historical idempotency and duplicate fills -----------------------------------------------------------

    [Fact]
    public void Historical_keys_and_fills_are_answered_from_history_with_unchanged_semantics()
    {
        var full = History("lookup", 20);
        var at = full.RunningState();
        var lookup = new Lookup(full);
        var resumed = PaperAccount.Resume(at, TailAfter(full, at), lookup);
        Assert.Empty(resumed.Orders);

        // Same key, same request: the order already placed (Duplicate / NoChange).
        var original = full.FindByIdempotencyKey("buy-0")!;
        var same = OrderIntent.Create("lookup", G("pbuy-0"), A, "AAA", RiskSide.Buy, 70m, PaperOrderType.Market, null, PaperTimeInForce.Day, T0,
            G("rbuy-0"), G("dbuy-0"), "buy-0", ExecutionMode.Paper, new OpportunityId(G("obuy-0")));
        var duplicate = resumed.Admit(same, M(101m), false, T0.AddDays(1));
        Assert.True(duplicate.Duplicate);
        Assert.Equal(original.Intent.OrderIntentId, duplicate.Order!.Intent.OrderIntentId);

        // Same key, a different request: IdempotencyConflict.
        var different = OrderIntent.Create("lookup", G("x"), A, "AAA", RiskSide.Buy, 71m, PaperOrderType.Market, null, PaperTimeInForce.Day, T0,
            G("rx"), G("dx"), "buy-0", ExecutionMode.Paper, new OpportunityId(G("ox")));
        Assert.Equal(PaperRefusalCode.IdempotencyConflict, resumed.Admit(different, M(101m), false, T0.AddDays(1)).Refusal);

        // A fill from the snapshotted prefix, redelivered: recognised, zero economic effect.
        var economics = (resumed.Cash, resumed.Held(A), resumed.PositionsAtCost);
        Assert.False(resumed.ApplyFill(original.Fills[0]));
        Assert.Equal(economics, (resumed.Cash, resumed.Held(A), resumed.PositionsAtCost));
        Assert.Equal(PaperAuditKind.FillDuplicateIgnored, resumed.Audit[^1].Kind);
        Assert.True(lookup.Calls > 0);
    }

    [Fact]
    public void The_risk_view_needs_no_prefix_scan_and_refuses_a_day_before_the_snapshot()
    {
        var full = History("risk-day", 30);
        var at = full.RunningState();
        var resumed = PaperAccount.Resume(at, TailAfter(full, at), new Lookup(full));
        var lastDay = at.RiskDay!.Day;

        Assert.Equal(full.RiskSnapshot(lastDay).Digest(), resumed.RiskSnapshot(lastDay).Digest());
        Assert.Equal(full.RiskSnapshot(lastDay.AddDays(3)).Digest(), resumed.RiskSnapshot(lastDay.AddDays(3)).Digest());
        Assert.Equal("PaperAccount.RiskDayBeforeSnapshot", Assert.Throws<DomainRuleViolationException>(() => resumed.RiskSnapshot(lastDay.AddDays(-1))).Rule);
    }

    [Fact]
    public void Safety_states_survive_a_snapshot_and_the_kill_switch_is_never_in_it()
    {
        var full = History("safety", 8);
        full.ChangeState(AccountExecutionState.CloseOnly, T0.AddDays(1), "operator");
        var at = full.RunningState();
        var resumed = PaperAccount.Resume(at, new PaperAccountTail(at.Sequence, at.LedgerEntryCount, AccountExecutionState.CloseOnly, false, [], [], [], [], []), new Lookup(full));

        Assert.Equal(AccountExecutionState.CloseOnly, PaperRunningState.Decode(at.Encode()).ExecutionState);
        var intent = OrderIntent.Create("safety", G("k"), A, "AAA", RiskSide.Buy, 1m, PaperOrderType.Market, null, PaperTimeInForce.Day, T0.AddDays(2),
            G("rk"), G("dk"), "k-closeonly", ExecutionMode.Paper, new OpportunityId(G("ok")));
        Assert.Equal(PaperRefusalCode.CloseOnlyViolation, resumed.Admit(intent, M(101m), killSwitchEngaged: false, T0.AddDays(2)).Refusal);
        Assert.Equal(PaperRefusalCode.KillSwitchEngaged, resumed.Admit(intent with { }, M(101m), killSwitchEngaged: true, T0.AddDays(2)).Refusal);
        Assert.DoesNotContain("kill", Encoding.UTF8.GetString(at.Encode()), StringComparison.OrdinalIgnoreCase);
    }
}
