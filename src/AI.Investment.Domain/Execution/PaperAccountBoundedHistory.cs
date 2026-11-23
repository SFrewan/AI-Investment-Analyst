using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Domain.Execution;

/// <summary>
/// PAPER-HARDENING-1B: read-only access to a paper account's persisted, authoritative history - what a resumed account no
/// longer holds in memory. Every question is answered from an index over the authoritative rows, never from a snapshot.
/// </summary>
/// <remarks>Synchronous by design: the aggregate's rules are synchronous, and each answer is one indexed row lookup.</remarks>
public interface IPaperHistoryLookup
{
    /// <summary>The order bound to an idempotency key: <c>paper_orders (account_id, idempotency_key)</c>, unique.</summary>
    PaperOrderSnapshot? OrderByIdempotencyKey(string accountId, string idempotencyKey);

    /// <summary>An order by id (primary key), when it belongs to this account.</summary>
    PaperOrderSnapshot? Order(string accountId, Guid orderIntentId);

    /// <summary>The order that holds a fill (fill id primary key), when it belongs to this account.</summary>
    PaperOrderSnapshot? OrderByFillId(string accountId, string fillId);

    /// <summary>Every order whose last transition is after <paramref name="sequence"/>, at most <paramref name="limit"/> + 1 of them.</summary>
    IReadOnlyList<PaperOrderSnapshot> OrdersChangedAfter(string accountId, long sequence, int limit);
}

/// <summary>
/// PAPER-HARDENING-1B: the authoritative records after a snapshot - everything with a sequence above it, the ledger from its
/// ordinal on, and every order that is active or changed after it (with all of its own transitions and fills).
/// </summary>
public sealed record PaperAccountTail(
    long Sequence,
    long LedgerEntryCount,
    AccountExecutionState State,
    bool ReconciliationRequired,
    IReadOnlyList<LedgerEntry> Ledger,
    IReadOnlyList<PositionEvent> PositionEvents,
    IReadOnlyList<PaperOrderSnapshot> Orders,
    IReadOnlyList<PaperAuditEntry> Audit,
    IReadOnlyList<PaperReconciliationRecord> Reconciliations);

/// <summary>
/// The records a paper account holds in memory: everything for a full account, the tail after its snapshot for a resumed one.
/// <see cref="LedgerOffset"/> is the paper ordinal of <see cref="Ledger"/>[0].
/// </summary>
public sealed record PaperAccountRecords(
    string AccountId,
    Currency Currency,
    AccountExecutionState State,
    bool ReconciliationRequired,
    long Sequence,
    long BaseSequence,
    long LedgerOffset,
    IReadOnlyList<LedgerEntry> Ledger,
    IReadOnlyList<PositionEvent> PositionEvents,
    IReadOnlyList<PaperOrderSnapshot> Orders,
    IReadOnlyList<PaperAuditEntry> Audit,
    IReadOnlyList<PaperReconciliationRecord> Reconciliations)
{
    public long LedgerEntryCount => LedgerOffset + Ledger.Count;
}

/// <summary>One order transition, in the account's sequence order.</summary>
internal readonly record struct PaperTransitionLogEntry(long Sequence, Guid OrderIntentId, PaperOrderTransition Transition);

public sealed partial class PaperAccount
{
    /// <summary>
    /// The most settled orders a resumed account brings in from history for one question (a reconciliation's relevant set).
    /// More is refused, never truncated.
    /// </summary>
    public const int MaxHistoricalAttach = 20_000;

    public const string RequiresDigestTransitionCode = "PaperAccountRequiresDigestTransition";

    private readonly List<PaperTransitionLogEntry> _transitionLog = [];
    private readonly Dictionary<LedgerAccount, Money> _baseBalances = [];
    private readonly List<Position> _basePositions = [];
    private PaperRunningState? _base;
    private IPaperHistoryLookup? _history;
    private byte[]? _baseHistoryHead;
    private byte[]? _baseLedgerHead;
    private long _coveredAfter;
    private long _historyCacheSequence = -1;
    private byte[]? _historyCacheHead;
    private long _ledgerCacheCount = -1;
    private byte[]? _ledgerCacheHead;

    /// <summary>
    /// 1: an @1 account rebuilt from a record carrying <c>paper-account-state@1</c>/<c>-audit@1</c> - read-only under the 1B
    /// runtime until its operator transition. 2: an account on the resumable @2 chain (a new account, or a resumed one).
    /// </summary>
    public int DigestVersion { get; private init; } = PaperDigestV2.DigestVersion;

    /// <summary>True when the account was resumed from a snapshot and holds only the tail after it.</summary>
    public bool IsResumed => _base is not null;

    /// <summary>The sequence of the snapshot this account resumed from (0: it holds its full history).</summary>
    public long BaseSequence => _base?.Sequence ?? 0L;

    /// <summary>The ledger entries folded into the snapshot (0: none).</summary>
    public long BaseLedgerEntryCount => _base?.LedgerEntryCount ?? 0L;

    /// <summary>Every ledger entry the account has, in memory or folded into its snapshot.</summary>
    public long LedgerEntryCount => BaseLedgerEntryCount + _ledger.Count;

    /// <summary>
    /// The digest the account is identified by in its own version: <c>paper-account-state@1</c> or <c>@2</c>. An in-memory
    /// account holding legacy position events (no SecurityId or sequence - it can never be persisted or chained) keeps @1.
    /// </summary>
    public string CurrentStateDigest() => UsesV1Digests ? StateDigest() : StateDigestV2();

    /// <summary>The audit digest in the account's own version: <c>paper-account-audit@1</c>, or the @2 account commitment.</summary>
    public string CurrentAuditDigest() => UsesV1Digests ? AuditDigest() : RunningState().Commitment;

    private bool UsesV1Digests => DigestVersion == 1 || (_base is null && _positionEvents.Any(e => e.SecurityId is null || e.Sequence is null));

    /// <summary><c>paper-account-state@2</c> over the running state at the current sequence.</summary>
    public string StateDigestV2() => RunningState().StateDigest();

    // ---- resuming -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Resumes an account from a running state (a validated snapshot, or genesis) and the authoritative tail after it,
    /// without the historical prefix.
    /// </summary>
    /// <remarks>
    /// <para>Refuses - never repairs - anything the full replay would not reproduce:</para>
    /// <list type="bullet">
    /// <item>a tail position event that sorts at or before the snapshot's position-order boundary
    /// (<c>PaperSnapshotPositionOrderViolated</c>: the caller tries an older snapshot);</item>
    /// <item>a gap, repeat or stray record in the tail, an order whose id does not derive or whose history does not replay,
    /// an active order the snapshot recorded but the tail lacks (or the reverse), a reconciliation record that disagrees
    /// with its audit entry, or a resulting commitment or state digest different from the header's
    /// (<c>PaperAccountTailInconsistent</c>: the history itself is suspect, so the caller fails closed).</item>
    /// </list>
    /// </remarks>
    public static PaperAccount Resume(PaperRunningState start, PaperAccountTail tail, IPaperHistoryLookup? history, string? expectedCommitment = null, string? expectedStateDigest = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(tail);
        start.Validate();

        if (tail.Sequence < start.Sequence || tail.LedgerEntryCount != start.LedgerEntryCount + tail.Ledger.Count)
        {
            throw TailInconsistent($"the tail (sequence {tail.Sequence}, ledger {tail.LedgerEntryCount}) does not continue the snapshot (sequence {start.Sequence}, ledger {start.LedgerEntryCount} + {tail.Ledger.Count})");
        }

        var account = new PaperAccount(start.AccountId, Currency.Create(start.Currency), tail.State)
        {
            ReconciliationRequired = tail.ReconciliationRequired,
            DigestVersion = PaperDigestV2.DigestVersion,
        };

        account._baseHistoryHead = PaperDigestV2.FromHex(start.HistoryHead);
        account._baseLedgerHead = PaperDigestV2.FromHex(start.LedgerHead);

        if (start.Sequence > 0 || start.LedgerEntryCount > 0)
        {
            account._base = start;
            account._history = history ?? throw new ArgumentNullException(nameof(history), "A resumed account answers for its prefix through the persisted history.");
            account._coveredAfter = start.Sequence;

            foreach (var b in start.Balances)
            {
                account._baseBalances[b.Account] = Money.Create(b.Amount, account.Currency);
            }

            account._basePositions.AddRange(start.Positions.Select(p => p.Restore()));
        }

        account._ledger.AddRange(tail.Ledger);

        foreach (var e in tail.PositionEvents.OrderBy(e => e.Sequence))
        {
            if (e.SecurityId is null || e.Sequence is not { } s || s <= start.Sequence || s > tail.Sequence)
            {
                throw TailInconsistent($"position event {e.VenueReference} is not a tail record");
            }

            account._positionEvents.Add(e);
        }

        // The position-order boundary: a tail event sorting before the folded prefix refuses here (PaperSnapshotPositionOrderViolated).
        _ = account.Positions;

        var tailFillIds = tail.Audit.Where(a => a.Kind == PaperAuditKind.FillApplied).Select(a => a.Subject).ToHashSet(StringComparer.Ordinal);
        var recordedActive = start.ActiveOrders.ToDictionary(o => o.OrderIntentId);

        foreach (var o in tail.Orders)
        {
            var order = RestoreOrder(start.AccountId, o);
            var last = order.Transitions.Count == 0 ? 0L : order.Transitions.Max(t => t.Sequence);

            if (order.IsSettled && last <= start.Sequence)
            {
                throw TailInconsistent($"order {o.OrderIntentId:D} is settled and unchanged since the snapshot; it is not part of the tail");
            }

            if (last > tail.Sequence)
            {
                throw TailInconsistent($"order {o.OrderIntentId:D} has a transition above the account's sequence");
            }

            // The order as it stood at the snapshot must be what the snapshot recorded.
            var atSnapshot = order.Transitions.Where(t => t.Sequence <= start.Sequence).ToList();

            if (atSnapshot.Count > 0)
            {
                var stateThen = atSnapshot[^1].To;
                var filledThen = order.Fills.Where(f => !tailFillIds.Contains(f.FillId)).Sum(f => f.Quantity);
                var settledThen = stateThen is PaperOrderState.Filled or PaperOrderState.Cancelled or PaperOrderState.Rejected or PaperOrderState.Expired or PaperOrderState.Resolved;

                if (!settledThen && (!recordedActive.Remove(o.OrderIntentId, out var recorded)
                    || recorded.State != stateThen || recorded.FilledQuantity != filledThen || recorded.LastTransitionSequence != atSnapshot[^1].Sequence))
                {
                    throw TailInconsistent($"order {o.OrderIntentId:D} was active at the snapshot but the snapshot does not record it as it was");
                }
            }

            account.AddRestored(order);
        }

        if (recordedActive.Count > 0)
        {
            throw TailInconsistent($"{recordedActive.Count} order(s) active at the snapshot are missing from the tail");
        }

        account._transitionLog.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));

        foreach (var a in tail.Audit.OrderBy(a => a.Sequence))
        {
            if (a.Sequence <= start.Sequence || a.Sequence > tail.Sequence)
            {
                throw TailInconsistent($"audit entry {a.Sequence} is not a tail record");
            }

            account._audit.Add(a);
        }

        foreach (var r in tail.Reconciliations.OrderBy(r => r.Sequence))
        {
            account._reconciliations.Add(r);
        }

        account._sequence = tail.Sequence;

        try
        {
            VerifyReconciliations(account._audit, account._reconciliations, start.ReconciliationWatermark);
        }
        catch (DomainRuleViolationException e) when (e.Rule == "PaperAccount.RehydrationMismatch")
        {
            throw TailInconsistent(e.Message);
        }

        // Contiguity and the chain: S+1..N exactly once each, extended from the snapshot's heads.
        var state = account.RunningState();

        if ((expectedCommitment is not null && !string.Equals(state.Commitment, expectedCommitment, StringComparison.Ordinal))
            || (expectedStateDigest is not null && !string.Equals(state.StateDigest(), expectedStateDigest, StringComparison.Ordinal)))
        {
            throw TailInconsistent("the snapshot extended by the tail does not reproduce the header's commitment and state digest");
        }

        return account;
    }

    /// <summary>The records held in memory - everything for a full account, the tail for a resumed one.</summary>
    public PaperAccountRecords Records() => new(
        AccountId, Currency, State, ReconciliationRequired, _sequence, BaseSequence, BaseLedgerEntryCount,
        [.. _ledger], [.. _positionEvents], [.. Orders.Select(SnapshotOf)], [.. _audit], [.. _reconciliations]);

    internal static PaperOrderSnapshot SnapshotOf(PaperOrder o) => new(
        o.Intent.OrderIntentId, o.Intent.ProposalId, o.Intent.SecurityId, o.Intent.DisplayInstrument, o.Intent.Side, o.Intent.Quantity,
        o.Intent.OrderType, o.Intent.LimitPrice, o.Intent.TimeInForce, o.Intent.CreatedAtUtc, o.Intent.RiskAssessmentId,
        o.Intent.PolicyDecisionId, o.Intent.IdempotencyKey, o.Intent.ExecutionMode, o.Intent.OpportunityId, o.ReservationPrice,
        [.. o.Transitions], [.. o.Fills], o.Intent.StrategyId);

    // ---- the @2 chain and running state --------------------------------------------------------------------------

    /// <summary>The history head after <paramref name="throughSequence"/> (at least the snapshot's sequence).</summary>
    public string HistoryHeadAt(long throughSequence) => PaperDigestV2.Hex(HistoryHead(throughSequence));

    /// <summary>The ledger head after the first <paramref name="count"/> entries (at least the snapshot's).</summary>
    public string LedgerHeadAt(long count) => PaperDigestV2.Hex(LedgerHead(count));

    /// <summary>
    /// The running state at the current sequence (ADR §3): balances, positions, boundary, active orders, watermark, risk day
    /// and both chain heads - what a snapshot taken now carries.
    /// </summary>
    public PaperRunningState RunningState()
    {
        var balances = new Dictionary<LedgerAccount, Money>(_baseBalances);

        foreach (var e in _ledger)
        {
            Accumulate(balances, e.Debit, e.EffectOn(e.Debit));
            Accumulate(balances, e.Credit, e.EffectOn(e.Credit));
        }

        var riskDay = RiskDayNow();

        return new PaperRunningState(
            AccountId,
            Currency.Code,
            State,
            ReconciliationRequired,
            _sequence,
            LedgerEntryCount,
            [.. balances.Select(b => new PaperRunningBalance(b.Key.Name, b.Key.Kind, b.Value.Amount)).OrderBy(b => b.Name + "\u0000" + b.Kind, StringComparer.Ordinal)],
            [.. Positions.Positions.Select(p => new PaperRunningPosition(p.SecurityId!.Value.Value, p.Instrument, p.Quantity, p.CostBasis.Amount, p.RealisedPnL.Amount, p.CostBasis.Currency.Code))
                .OrderBy(p => p.SecurityId.ToString("D"), StringComparer.Ordinal)],
            PositionCalculator.LastInReplayOrder(_positionEvents, _base?.PositionOrderBoundary),
            [.. _orders.Values.Where(o => !o.IsSettled)
                .Select(o => new PaperActiveOrderState(o.Intent.OrderIntentId, o.State, o.FilledQuantity, o.Transitions.Max(t => t.Sequence)))
                .OrderBy(o => o.OrderIntentId.ToString("D"), StringComparer.Ordinal)],
            ReconciliationWatermark,
            riskDay,
            LastRealisedLossAtUtc(),
            PaperDigestV2.Hex(HistoryHead(_sequence)),
            PaperDigestV2.Hex(LedgerHead(LedgerEntryCount)),
            AccountingPrecisionPolicyV1.Version);
    }

    private static void Accumulate(Dictionary<LedgerAccount, Money> balances, LedgerAccount account, Money effect) =>
        balances[account] = balances.TryGetValue(account, out var current) ? current.Add(effect) : effect;

    private Money BalanceOf(LedgerAccount account) =>
        Canonical(CapitalLedger.Balance(account, _ledger, Currency) is var tail && _baseBalances.TryGetValue(account, out var prefix) ? prefix.Add(tail) : tail);

    /// <summary>The value at its minimal scale - never rounded; only trailing zeros go.</summary>
    private static Money Canonical(Money m) => Money.Create(Position.Minimal(m.Amount), m.Currency);

    private byte[] HistoryHead(long through)
    {
        var baseSequence = BaseSequence;

        if (through < baseSequence || through > _sequence)
        {
            throw new DomainRuleViolationException("PaperAccount.HeadOutOfRange", $"The history head at {through} is outside this account's chain ({baseSequence}..{_sequence}).");
        }

        var (from, head) = _historyCacheHead is not null && _historyCacheSequence <= through
            ? (_historyCacheSequence, _historyCacheHead)
            : (baseSequence, _baseHistoryHead ?? PaperDigestV2.HistoryGenesis(AccountId));

        var chain = new PaperHistoryChain(head, from);

        foreach (var (sequence, record) in HistoryRecords(from, through))
        {
            chain.Append(sequence, record);
        }

        if (chain.Sequence != through)
        {
            throw TailInconsistent($"the history ends at {chain.Sequence}, not at {through}");
        }

        _historyCacheSequence = through;
        _historyCacheHead = chain.Head;

        return chain.Head;
    }

    private byte[] LedgerHead(long count)
    {
        var offset = BaseLedgerEntryCount;

        if (count < offset || count > LedgerEntryCount)
        {
            throw new DomainRuleViolationException("PaperAccount.HeadOutOfRange", $"The ledger head at {count} is outside this account's ledger ({offset}..{LedgerEntryCount}).");
        }

        var (from, head) = _ledgerCacheHead is not null && _ledgerCacheCount <= count
            ? (_ledgerCacheCount, _ledgerCacheHead)
            : (offset, _baseLedgerHead ?? PaperDigestV2.LedgerGenesis(AccountId));

        var chain = new PaperLedgerChain(head, from);

        for (var ordinal = from; ordinal < count; ordinal++)
        {
            chain.Append(ordinal, PaperHistoryEncoding.Ledger(AccountId, ordinal, _ledger[(int)(ordinal - offset)]));
        }

        _ledgerCacheCount = count;
        _ledgerCacheHead = chain.Head;

        return chain.Head;
    }

    /// <summary>
    /// The canonical records with a sequence in (<paramref name="after"/>, <paramref name="through"/>], in sequence order, each
    /// from its one owner. Two owners for one sequence, or none, is an inconsistent history.
    /// </summary>
    private IEnumerable<(long Sequence, byte[] Record)> HistoryRecords(long after, long through)
    {
        var audit = LowerBound(_audit, after, a => a.Sequence);
        var transitions = LowerBound(_transitionLog, after, t => t.Sequence);
        var positions = _positionEvents.Where(e => e.Sequence > after && e.Sequence <= through).OrderBy(e => e.Sequence).ToList();
        var reconciliations = _reconciliations.Where(r => r.Sequence > after && r.Sequence <= through).ToDictionary(r => r.Sequence);
        int p = 0;

        for (var sequence = after + 1; sequence <= through; sequence++)
        {
            var hasAudit = audit < _audit.Count && _audit[audit].Sequence == sequence;
            var hasTransition = transitions < _transitionLog.Count && _transitionLog[transitions].Sequence == sequence;
            var hasPosition = p < positions.Count && positions[p].Sequence == sequence;

            if ((hasAudit ? 1 : 0) + (hasTransition ? 1 : 0) + (hasPosition ? 1 : 0) != 1)
            {
                throw TailInconsistent($"sequence {sequence} has {(hasAudit ? 1 : 0) + (hasTransition ? 1 : 0) + (hasPosition ? 1 : 0)} owners; exactly one is required");
            }

            if (hasAudit)
            {
                var a = _audit[audit++];
                yield return (sequence, PaperHistoryEncoding.Audit(AccountId, a,
                    a.Kind == PaperAuditKind.IntentAdmitted && Guid.TryParse(a.Subject, out var orderId) && _orders.TryGetValue(orderId, out var order) ? SnapshotOf(order) : null,
                    a.Kind == PaperAuditKind.FillApplied ? _fills.GetValueOrDefault(a.Subject) : null,
                    a.Kind == PaperAuditKind.Reconciled ? reconciliations.GetValueOrDefault(sequence) : null));
            }
            else if (hasTransition)
            {
                var t = _transitionLog[transitions++];
                yield return (sequence, PaperHistoryEncoding.Transition(AccountId, t.OrderIntentId, t.Transition));
            }
            else
            {
                yield return (sequence, PaperHistoryEncoding.Position(AccountId, positions[p++]));
            }
        }
    }

    private static int LowerBound<T>(List<T> items, long after, Func<T, long> sequence)
    {
        int lo = 0, hi = items.Count;

        while (lo < hi)
        {
            var mid = (lo + hi) / 2;

            if (sequence(items[mid]) <= after)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    // ---- risk-day aggregates ----------------------------------------------------------------------------------------

    private (decimal Losses, decimal Notional) PrefixRiskDay(DateTime day)
    {
        if (_base?.RiskDay is not { } prefix || day > prefix.Day)
        {
            return (0m, 0m);
        }

        return day == prefix.Day
            ? (prefix.RealisedLosses, prefix.GrossFillNotional)
            : throw new DomainRuleViolationException("PaperAccount.RiskDayBeforeSnapshot",
                $"The risk view for {day:yyyy-MM-dd} precedes the snapshot's latest risk day {prefix.Day:yyyy-MM-dd}; the prefix's figures for that day are not carried, so none is assumed.");
    }

    private DateTime? LastRealisedLossAtUtc()
    {
        var tail = _ledger.Where(e => e.Debit == LedgerAccount.RealisedLosses).Select(e => (DateTime?)e.OccurredAtUtc).DefaultIfEmpty(null).Max();
        var prefix = _base?.LastRealisedLossAtUtc;

        return tail is null ? prefix : prefix is null || tail > prefix ? tail : prefix;
    }

    /// <summary>The latest UTC day with a realised loss or a fill, and that day's totals - prefix and tail together.</summary>
    private PaperRiskDay? RiskDayNow()
    {
        var losses = _ledger.Where(e => e.Debit == LedgerAccount.RealisedLosses).ToList();
        var days = losses.Select(e => e.OccurredAtUtc.Date).Concat(_positionEvents.Select(e => e.OccurredAtUtc.Date)).ToList();
        var prefix = _base?.RiskDay;

        if (days.Count == 0)
        {
            return prefix;
        }

        var day = days.Max();

        if (prefix is not null && prefix.Day > day)
        {
            return prefix;
        }

        var carried = prefix is not null && prefix.Day == day;

        return new PaperRiskDay(
            day,
            (carried ? prefix!.RealisedLosses : 0m) + losses.Where(e => e.OccurredAtUtc.Date == day).Sum(e => e.Amount.Amount),
            (carried ? prefix!.GrossFillNotional : 0m) + _positionEvents.Where(e => e.OccurredAtUtc.Date == day).Sum(e => e.Notional.Amount));
    }

    // ---- historical attachment ---------------------------------------------------------------------------------------

    /// <summary>
    /// Brings one settled order from the persisted history into memory, through the same restoration as any reload. Only a
    /// settled order unchanged since the snapshot can be absent from a resumed account; anything else means the tail was
    /// incomplete.
    /// </summary>
    private PaperOrder AttachHistorical(PaperOrderSnapshot stored)
    {
        if (_orders.TryGetValue(stored.OrderIntentId, out var existing))
        {
            return existing;
        }

        var order = RestoreOrder(AccountId, stored);

        if (!order.IsSettled || order.Transitions.Count == 0 || order.Transitions.Max(t => t.Sequence) > BaseSequence)
        {
            throw TailInconsistent($"order {stored.OrderIntentId:D} was found in history but is not a settled prefix order; the resumed tail is incomplete");
        }

        AddRestored(order);

        return order;
    }

    /// <summary>Attaches every order changed after <paramref name="watermark"/> that a resumed account does not hold.</summary>
    private void EnsureOrdersChangedAfter(long? watermark)
    {
        if (_history is null)
        {
            return;
        }

        var after = watermark ?? 0L;

        if (after >= _coveredAfter)
        {
            return;
        }

        var changed = _history.OrdersChangedAfter(AccountId, after, MaxHistoricalAttach);

        if (changed.Count > MaxHistoricalAttach)
        {
            throw new DomainRuleViolationException("PaperAccount.HistoricalSetTooLarge",
                $"More than {MaxHistoricalAttach} orders changed after sequence {after}; the reconciliation set is refused, never truncated.");
        }

        foreach (var o in changed.Where(o => !_orders.ContainsKey(o.OrderIntentId)))
        {
            AttachHistorical(o);
        }

        _coveredAfter = after;
    }

    /// <summary>A reconciliation compares the relevant set and every order the statement names, wherever it lives.</summary>
    private void EnsureReconciliationOrders(ExternalStatement statement)
    {
        if (_history is null)
        {
            return;
        }

        EnsureOrdersChangedAfter(ReconciliationWatermark);

        foreach (var named in statement.Orders.Select(o => o.OrderIntentId).Distinct())
        {
            _ = Find(named);
        }
    }

    /// <summary>A fill whose position event would sort before a resumed account's prefix is refused before anything changes.</summary>
    private void EnsureFoldable(PaperFill fill)
    {
        if (_base?.PositionOrderBoundary is not { } boundary)
        {
            return;
        }

        var candidate = new PositionOrderBoundary(fill.FilledAtUtc, _sequence + 1, fill.FillId);

        if (PositionCalculator.Compare(candidate, boundary) <= 0)
        {
            throw new DomainRuleViolationException(
                PositionOrderBoundary.ViolationCode,
                $"PaperSnapshotPositionOrderViolated: fill {fill.FillId} at {fill.FilledAtUtc:O} would sort before this resumed account's position prefix ({boundary}); " +
                "a full replay would interleave it and change every later disposal, so it is refused rather than folded out of order.");
        }
    }

    /// <summary>Null when the account holds its full history; otherwise the refusal (the @1 one-pass digests need the prefix).</summary>
    private string? RequireFullHistory(string what) =>
        _base is null ? null
            : throw new InvalidOperationException($"{what} needs the account's full history; this account was resumed from a snapshot at sequence {BaseSequence}. Use the @2 chain (paper-account-state@2, paper-history-chain@2).");

    private static DomainRuleViolationException TailInconsistent(string detail) =>
        new("PaperAccount.TailInconsistent", "PaperAccountTailInconsistent: " + detail + ".");
}
