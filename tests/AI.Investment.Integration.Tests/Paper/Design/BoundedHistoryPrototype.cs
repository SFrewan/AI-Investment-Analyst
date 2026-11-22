using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Integration.Tests.Paper.Design;

/// <summary>
/// PAPER-HARDENING-1B-DESIGN - NON-SHIPPING PROTOTYPE. Nothing in src references this; it exists only to prove the design's
/// determinism, resumability and payload sufficiency, and to measure candidate snapshot thresholds. The 1B implementation
/// re-implements these rules in the domain/infrastructure under review; this file is not promoted.
/// </summary>
internal static class BoundedHistoryPrototype
{
    // ---- domain separators (design §9) --------------------------------------------------------------------------
    public const string HistoryGenesis = "AIINV:PAPER:HISTORY:V2:GENESIS";
    public const string HistoryLink = "AIINV:PAPER:HISTORY:V2:LINK";
    public const string LedgerGenesis = "AIINV:PAPER:LEDGER:V2:GENESIS";
    public const string LedgerLink = "AIINV:PAPER:LEDGER:V2:LINK";
    public const string AccountCommitment = "AIINV:PAPER:ACCOUNT:V2";
    public const string StateDomain = "AIINV:PAPER:STATE:V2";
    public const string SnapshotDomain = "AIINV:PAPER:SNAPSHOT:V1";

    /// <summary>Record-type discriminators: exactly one owner per sequence (audit, transition, position event).</summary>
    public enum Owner : byte { Audit = 1, Transition = 2, PositionEvent = 3 }

    // ---- canonical framing (design §7, §17) ---------------------------------------------------------------------

    /// <summary>Length-prefixed fields: a u32 big-endian byte length, then the bytes. Integers are u64/i64 big-endian.</summary>
    public sealed class Canonical
    {
        private readonly List<byte> _bytes = [];

        public Canonical Text(string value)
        {
            var b = Encoding.UTF8.GetBytes(value);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)b.Length);
            _bytes.AddRange(len);
            _bytes.AddRange(b);

            return this;
        }

        public Canonical Int(long value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, value);
            _bytes.AddRange(b);

            return this;
        }

        public Canonical Raw(byte[] value)
        {
            _bytes.AddRange(value);

            return this;
        }

        /// <summary>Decimal: invariant, no exponent, no trailing zeros ("100" and "100.0000" are one value).</summary>
        public Canonical Number(decimal value) => Text(value.ToString("0.############################", CultureInfo.InvariantCulture));

        /// <summary>Time: UTC, microseconds (the database resolution), fixed width.</summary>
        public Canonical Time(DateTime value) => Text(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));

        public Canonical Money(Money value) => Text(value.Currency.Code).Number(value.Amount);

        public Canonical Optional(string? value) => value is null ? Int(0) : Int(1).Text(value);

        public byte[] Bytes() => [.. _bytes];
    }

    public static byte[] Sha(byte[] b) => SHA256.HashData(b);

    public static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    // ---- the canonical record per sequence, with its attachments (design §7-§8) ----------------------------------

    /// <summary>
    /// Every sequence 1..N has exactly one owner. Unsequenced records are attached deterministically to the owner that
    /// names them: an order intent to its IntentAdmitted entry (subject = OrderIntentId), a fill row to its FillApplied entry
    /// (subject = FillId), a reconciliation record to its Reconciled entry (same sequence). Ledger entries have their own
    /// ordinal chain. Risk rows are a read model: the RiskAssessed entry already carries the assessment digest.
    /// </summary>
    public static SortedDictionary<long, byte[]> Records(PaperAccountSnapshot s)
    {
        var records = new SortedDictionary<long, byte[]>();
        var orders = s.Orders.ToDictionary(o => o.OrderIntentId);
        var fills = s.Orders.SelectMany(o => o.Fills).ToDictionary(f => f.FillId, StringComparer.Ordinal);
        var reconciliations = s.Reconciliations.ToDictionary(r => r.Sequence);

        void Add(long sequence, byte[] bytes)
        {
            if (!records.TryAdd(sequence, bytes))
            {
                throw new InvalidOperationException($"sequence {sequence} has two owners");
            }
        }

        foreach (var a in s.Audit)
        {
            var c = new Canonical().Raw([(byte)Owner.Audit]).Text("audit@1").Text(s.AccountId).Int(a.Sequence).Time(a.AtUtc).Text(a.Kind.ToString()).Text(a.Subject).Text(a.Detail);

            if (a.Kind == PaperAuditKind.IntentAdmitted && orders.TryGetValue(Guid.Parse(a.Subject), out var o))
            {
                c.Text("intent@1").Text(o.OrderIntentId.ToString("D")).Text(o.ProposalId.ToString("D")).Text(o.SecurityId.Value.ToString("D")).Text(o.DisplayInstrument)
                    .Text(o.Side.ToString()).Number(o.Quantity).Text(o.OrderType.ToString()).Optional(o.LimitPrice is { } l ? l.Currency.Code + ":" + l.Amount.ToString(CultureInfo.InvariantCulture) : null)
                    .Text(o.TimeInForce.ToString()).Time(o.CreatedAtUtc).Text(o.RiskAssessmentId.ToString("D")).Text(o.PolicyDecisionId.ToString("D")).Text(o.IdempotencyKey)
                    .Text(o.ExecutionMode.ToString()).Text(o.OpportunityId.Value.ToString("D")).Money(o.ReservationPrice);
            }

            if (a.Kind == PaperAuditKind.FillApplied && fills.TryGetValue(a.Subject, out var f))
            {
                c.Text("fill@1").Text(f.FillId).Text(f.OrderIntentId.ToString("D")).Text(f.SecurityId.Value.ToString("D")).Text(f.Side.ToString()).Number(f.Quantity)
                    .Money(f.Price).Money(f.Fees).Money(f.ReferencePrice).Time(f.FilledAtUtc).Int(f.FillNumber).Text(f.FillPolicyVersion).Text(f.SlippageModel).Text(f.FeeModel).Text(f.MarketSnapshotDigest);
            }

            if (a.Kind == PaperAuditKind.Reconciled && reconciliations.TryGetValue(a.Sequence, out var r))
            {
                c.Text("reconciliation@" + r.PersistenceVersion.ToString(CultureInfo.InvariantCulture)).Int(r.PreviousSuccessfulWatermark ?? -1).Optional(r.StatementDigest).Optional(r.InternalStateDigest)
                    .Int(r.RelevantOrderCount).Int(r.MatchedCount).Int(r.MismatchCount).Text(r.Kind.ToString()).Int(r.Result.Items.Count);

                foreach (var i in r.Result.Items)
                {
                    c.Text(i.Subject).Text(i.Status.ToString()).Text(i.Detail);
                }
            }

            Add(a.Sequence, c.Bytes());
        }

        foreach (var o in s.Orders)
        {
            foreach (var t in o.Transitions)
            {
                Add(t.Sequence, new Canonical().Raw([(byte)Owner.Transition]).Text("transition@1").Text(s.AccountId).Int(t.Sequence).Text(o.OrderIntentId.ToString("D"))
                    .Text(t.From.ToString()).Text(t.To.ToString()).Time(t.AtUtc).Text(t.Reason).Bytes());
            }
        }

        foreach (var e in s.PositionEvents)
        {
            Add(e.Sequence!.Value, new Canonical().Raw([(byte)Owner.PositionEvent]).Text("position@1").Text(s.AccountId).Int(e.Sequence!.Value).Text(e.SecurityId!.Value.Value.ToString("D"))
                .Text(e.Instrument).Text(e.Change.ToString()).Number(e.Quantity).Money(e.Price).Money(e.Fees).Text(e.VenueReference).Text(e.OpportunityId.Value.ToString("D")).Time(e.OccurredAtUtc).Bytes());
        }

        return records;
    }

    public static byte[] LedgerRecord(string accountId, int ordinal, LedgerEntry e) => new Canonical().Text("ledger@1").Text(accountId).Int(ordinal)
        .Text(e.Debit.Name).Text(e.Debit.Kind.ToString()).Text(e.Credit.Name).Text(e.Credit.Kind.ToString()).Money(e.Amount).Time(e.OccurredAtUtc).Text(e.Description)
        .Optional(e.OpportunityId?.Value.ToString("D")).Optional(e.ExecutionId?.ToString("D")).Bytes();

    // ---- the resumable chains (design §6) -------------------------------------------------------------------------

    public static byte[] Genesis(string domain, string accountId) => Sha(new Canonical().Text(domain).Text(accountId).Bytes());

    /// <summary>head_n = SHA-256(LINK || head_(n-1) || n || SHA-256(record_n)): needs only the previous head, never the prefix.</summary>
    public static byte[] Link(string domain, byte[] previous, long position, byte[] record) =>
        Sha(new Canonical().Text(domain).Raw(previous).Int(position).Raw(Sha(record)).Bytes());

    public static byte[] Extend(byte[] head, IEnumerable<KeyValuePair<long, byte[]>> records, long expectedNext)
    {
        foreach (var (sequence, bytes) in records)
        {
            if (sequence != expectedNext)
            {
                throw new InvalidOperationException($"tail gap: expected sequence {expectedNext}, found {sequence}");
            }

            head = Link(HistoryLink, head, sequence, bytes);
            expectedNext++;
        }

        return head;
    }

    public static byte[] Commitment(byte[] historyHead, long sequence, byte[] ledgerHead, long ledgerCount) =>
        Sha(new Canonical().Text(AccountCommitment).Raw(historyHead).Int(sequence).Raw(ledgerHead).Int(ledgerCount).Bytes());

    // ---- running account state (design §3) and its canonical payload (§17) ------------------------------------------

    public sealed record RunningPosition(Guid SecurityId, string Instrument, decimal Quantity, decimal CostBasis, decimal RealisedPnL, string Currency);

    public sealed record RunningState(
        string AccountId, string Currency, string ExecutionState, bool ReconciliationRequired, long Sequence, int LedgerEntryCount,
        SortedDictionary<string, decimal> Balances, IReadOnlyList<RunningPosition> Positions, IReadOnlyList<Guid> ActiveOrderIds, long? ReconciliationWatermark,
        string PositionOrderBoundary, string HistoryHead, string LedgerHead, string AccountingPolicyVersion);

    /// <summary>The running state of an account at its current sequence - what a snapshot taken now would carry.</summary>
    public static RunningState Capture(PaperAccount account, byte[] historyHead, byte[] ledgerHead)
    {
        var balances = new SortedDictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var (ledgerAccount, money) in CapitalLedger.Balances(account.Ledger, account.Currency))
        {
            balances[ledgerAccount.Name + "|" + ledgerAccount.Kind] = money.Amount;
        }

        var last = account.PositionEvents.OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Sequence).ThenBy(e => e.VenueReference, StringComparer.Ordinal).LastOrDefault();

        return new RunningState(
            account.AccountId, account.Currency.Code, account.State.ToString(), account.ReconciliationRequired, account.Sequence, account.Ledger.Count, balances,
            [.. account.Positions.Positions.OrderBy(p => p.SecurityId!.Value.Value).Select(p => new RunningPosition(p.SecurityId!.Value.Value, p.Instrument, p.Quantity, p.CostBasis.Amount, p.RealisedPnL.Amount, p.CostBasis.Currency.Code))],
            [.. account.Orders.Where(o => !o.IsSettled).Select(o => o.Intent.OrderIntentId).Order()],
            account.ReconciliationWatermark,
            last is null ? "-" : OrderKey(last),
            Hex(historyHead), Hex(ledgerHead), AccountingPrecisionPolicyV1.Version);
    }

    public static string OrderKey(PositionEvent e) =>
        e.OccurredAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture) + "|" + e.Sequence!.Value.ToString("D20", CultureInfo.InvariantCulture) + "|" + e.VenueReference;

    /// <summary>
    /// Canonical payload: a fixed field order (no dictionary-order dependence: balances are an ordinal-sorted list), decimals
    /// as invariant strings, UTC microsecond times, explicit nulls, enum names, a version field. Built by hand, never by a
    /// serializer whose output could drift between versions.
    /// </summary>
    public static byte[] Payload(RunningState r)
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":1,\"account\":").Append(Q(r.AccountId)).Append(",\"currency\":").Append(Q(r.Currency)).Append(",\"state\":").Append(Q(r.ExecutionState))
            .Append(",\"reconciliationRequired\":").Append(r.ReconciliationRequired ? "true" : "false").Append(",\"sequence\":").Append(r.Sequence.ToString(CultureInfo.InvariantCulture))
            .Append(",\"ledgerEntryCount\":").Append(r.LedgerEntryCount.ToString(CultureInfo.InvariantCulture)).Append(",\"balances\":[");
        sb.AppendJoin(',', r.Balances.Select(b => "[" + Q(b.Key) + "," + Q(N(b.Value)) + "]"));
        sb.Append("],\"positions\":[");
        sb.AppendJoin(',', r.Positions.Select(p => "[" + Q(p.SecurityId.ToString("D")) + "," + Q(p.Instrument) + "," + Q(N(p.Quantity)) + "," + Q(N(p.CostBasis)) + "," + Q(N(p.RealisedPnL)) + "," + Q(p.Currency) + "]"));
        sb.Append("],\"activeOrders\":[");
        sb.AppendJoin(',', r.ActiveOrderIds.Select(id => Q(id.ToString("D"))));
        sb.Append("],\"watermark\":").Append(r.ReconciliationWatermark?.ToString(CultureInfo.InvariantCulture) ?? "null")
            .Append(",\"positionOrderBoundary\":").Append(Q(r.PositionOrderBoundary)).Append(",\"historyHead\":").Append(Q(r.HistoryHead))
            .Append(",\"ledgerHead\":").Append(Q(r.LedgerHead)).Append(",\"accountingPolicy\":").Append(Q(r.AccountingPolicyVersion)).Append('}');

        return Encoding.UTF8.GetBytes(sb.ToString());

        static string N(decimal d) => d.ToString("0.############################", CultureInfo.InvariantCulture);
        static string Q(string s) => System.Text.Json.JsonSerializer.Serialize(s);
    }

    /// <summary>The snapshot digest binds the account, sequence, schema version, chain commitment, policy and payload (design §18).</summary>
    public static string SnapshotDigest(string accountId, long sequence, int schemaVersion, string commitment, string policyVersion, byte[] payload) =>
        Hex(Sha(new Canonical().Text(SnapshotDomain).Text(accountId).Int(sequence).Int(schemaVersion).Text(commitment).Text(policyVersion).Text(Hex(Sha(payload))).Bytes()));

    // ---- resuming from a running state (design §26) ----------------------------------------------------------------

    private static readonly ConstructorInfo PositionCtor = typeof(Position).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
        [typeof(string), typeof(decimal), typeof(Money), typeof(Money), typeof(SecurityId?)])
        ?? throw new InvalidOperationException("Position's restoring constructor was not found (1B adds a public Position.Restore).");

    /// <summary>Rebuilds a Position from snapshot values alone - what 1B's Position.Restore will do.</summary>
    public static Position Restore(RunningPosition p) => (Position)PositionCtor.Invoke(
        [p.Instrument, p.Quantity, Money.Create(p.CostBasis, Currency.Create(p.Currency)), Money.Create(p.RealisedPnL, Currency.Create(p.Currency)), (SecurityId?)new SecurityId(p.SecurityId)]);

    /// <summary>
    /// Folds only the tail (ledger ordinals at or after the snapshot's count; position events after its sequence) onto the
    /// snapshot's balances and positions, with the domain's own arithmetic (Money.Add, Position.Acquire/Dispose, so
    /// accounting-precision@1). Refuses a tail event that sorts before the snapshot's position-order boundary: the full replay
    /// would interleave it into the prefix, so this snapshot cannot be resumed exactly (design §26, fallback §20).
    /// </summary>
    public static (SortedDictionary<string, decimal> Balances, Dictionary<Guid, Position> Positions) Resume(RunningState snapshot, PaperAccountSnapshot full)
    {
        var balances = new SortedDictionary<string, decimal>(snapshot.Balances, StringComparer.Ordinal);

        for (var ordinal = snapshot.LedgerEntryCount; ordinal < full.Ledger.Count; ordinal++)
        {
            var e = full.Ledger[ordinal];

            foreach (var side in new[] { e.Debit, e.Credit })
            {
                var key = side.Name + "|" + side.Kind;
                balances[key] = balances.GetValueOrDefault(key) + e.EffectOn(side).Amount;
            }
        }

        var positions = snapshot.Positions.ToDictionary(p => p.SecurityId, Restore);
        var tail = full.PositionEvents.Where(e => e.Sequence > snapshot.Sequence)
            .OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Sequence).ThenBy(e => e.VenueReference, StringComparer.Ordinal).ToList();

        if (tail.Count > 0 && string.CompareOrdinal(OrderKey(tail[0]), snapshot.PositionOrderBoundary) <= 0)
        {
            throw new InvalidOperationException("PaperSnapshotPositionOrderViolated: a tail position event sorts before the snapshot boundary");
        }

        foreach (var e in tail)
        {
            var id = e.SecurityId!.Value.Value;
            var current = positions.TryGetValue(id, out var p) ? p : Position.Flat(e.SecurityId!.Value, e.Instrument, e.Price.Currency);
            positions[id] = e.Change == PositionChange.Acquired ? current.Acquire(e.Quantity, e.Notional) : current.Dispose(e.Quantity, e.Notional);
        }

        return (balances, positions);
    }
}
