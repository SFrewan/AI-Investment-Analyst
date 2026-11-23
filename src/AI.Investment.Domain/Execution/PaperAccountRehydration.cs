using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Domain.Execution;

/// <summary>Which operation recorded a reconciliation.</summary>
public enum PaperReconciliationKind
{
    Reconcile = 0,
    Resolve = 1,
}

/// <summary>
/// One reconciliation, as it happened: the audit sequence it was recorded under (which is also the sequence it compared
/// through), the time, and its comparisons.
/// </summary>
/// <remarks>
/// <para>
/// <strong>reconciliation-persistence@1</strong> (<see cref="PersistenceVersion"/> 1, every record before PAPER-HARDENING-1A):
/// <see cref="Result"/> holds every comparison, matched or not, and nothing else is bound.
/// </para>
/// <para>
/// <strong>reconciliation-persistence@2</strong> (PAPER-HARDENING-1A): <see cref="Result"/> holds only the comparisons that
/// did NOT match; the matched ones are counted. The record binds the watermark it compared after, the statement's and the
/// books' digests, and the counts. The account's Reconciled audit entry at the same sequence still lists every compared
/// subject with its status, and a reload cross-checks the record against it.
/// </para>
/// </remarks>
public sealed record PaperReconciliationRecord(long Sequence, DateTime AtUtc, ReconciliationResult Result)
{
    /// <summary>1 or 2; see the remarks.</summary>
    public int PersistenceVersion { get; init; } = 1;

    /// <summary>The successful watermark this reconciliation compared after (null: none - every order was compared). V2 only.</summary>
    public long? PreviousSuccessfulWatermark { get; init; }

    /// <summary>The SHA-256 of the external statement as compared (<c>paper-external-statement@1</c>). V2 only.</summary>
    public string? StatementDigest { get; init; }

    /// <summary>The account's state digest at the comparison. V2 only.</summary>
    public string? InternalStateDigest { get; init; }

    /// <summary>The internal orders compared. V2 only.</summary>
    public int RelevantOrderCount { get; init; }

    /// <summary>Comparisons that matched. V2 only (V1 holds them in <see cref="Result"/>).</summary>
    public int MatchedCount { get; init; }

    /// <summary>Comparisons that did not match. V2 only (V1 holds them in <see cref="Result"/>).</summary>
    public int MismatchCount { get; init; }

    public PaperReconciliationKind Kind { get; init; }

    /// <summary>The sequence the comparison covered: the account's issued sequence at its Reconciled audit entry.</summary>
    public long ComparedThroughSequence => Sequence;

    /// <summary>
    /// A clean comparison: nothing failed to match. Only a successful reconciliation is a watermark; a mismatch, an
    /// ambiguity or a missing record never is.
    /// </summary>
    public bool Successful => Result.Clean;
}

/// <summary>Everything persisted about one paper order: the intent's fields, its reservation price, its transitions and its fills.</summary>
public sealed record PaperOrderSnapshot(
    Guid OrderIntentId,
    Guid ProposalId,
    SecurityId SecurityId,
    string DisplayInstrument,
    RiskSide Side,
    decimal Quantity,
    PaperOrderType OrderType,
    Money? LimitPrice,
    PaperTimeInForce TimeInForce,
    DateTime CreatedAtUtc,
    Guid RiskAssessmentId,
    Guid PolicyDecisionId,
    string IdempotencyKey,
    ExecutionMode ExecutionMode,
    OpportunityId OpportunityId,
    Money ReservationPrice,
    IReadOnlyList<PaperOrderTransition> Transitions,
    IReadOnlyList<PaperFill> Fills,
    StrategyId? StrategyId = null);

/// <summary>
/// PAPER-PERSISTENCE-1: the complete persisted record of a paper account, with the digests it had when it was saved.
/// </summary>
/// <remarks>
/// Every member is a recorded fact - ledger entries, position events, order intents and transitions, fills, audit
/// records, reconciliations - in its recorded order. Balances and positions are not in it: they are folded and replayed
/// from these, exactly as for a live account.
/// </remarks>
public sealed record PaperAccountSnapshot(
    string AccountId,
    Currency Currency,
    AccountExecutionState State,
    bool ReconciliationRequired,
    long Sequence,
    IReadOnlyList<LedgerEntry> Ledger,
    IReadOnlyList<PositionEvent> PositionEvents,
    IReadOnlyList<PaperOrderSnapshot> Orders,
    IReadOnlyList<PaperAuditEntry> Audit,
    IReadOnlyList<PaperReconciliationRecord> Reconciliations,
    string StateDigest,
    string AuditDigest);

public sealed partial class PaperAccount
{
    /// <summary>The last sequence issued. Every audit record, transition and position event carries one at most this.</summary>
    public long Sequence => _sequence;

    /// <summary>Every reconciliation, in order. Nothing in one is ever corrected.</summary>
    public IReadOnlyList<PaperReconciliationRecord> Reconciliations => _reconciliations;

    /// <summary>The account's complete record, with its current @1 digests. Only an account holding its full history has one.</summary>
    public PaperAccountSnapshot Snapshot() => RequireFullHistory("a complete record") is { } refused ? throw new InvalidOperationException(refused) : new(
        AccountId,
        Currency,
        State,
        ReconciliationRequired,
        _sequence,
        [.. _ledger],
        [.. _positionEvents],
        [.. Orders.Select(o => new PaperOrderSnapshot(
            o.Intent.OrderIntentId, o.Intent.ProposalId, o.Intent.SecurityId, o.Intent.DisplayInstrument, o.Intent.Side, o.Intent.Quantity,
            o.Intent.OrderType, o.Intent.LimitPrice, o.Intent.TimeInForce, o.Intent.CreatedAtUtc, o.Intent.RiskAssessmentId,
            o.Intent.PolicyDecisionId, o.Intent.IdempotencyKey, o.Intent.ExecutionMode, o.Intent.OpportunityId, o.ReservationPrice,
            [.. o.Transitions], [.. o.Fills], o.Intent.StrategyId))],
        [.. _audit],
        [.. _reconciliations],
        StateDigest(),
        AuditDigest());

    /// <summary>
    /// Rebuilds an account from its persisted record, and refuses one that does not reproduce exactly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every order intent is rebuilt through <see cref="OrderIntent.Create"/>, so its deterministic id must come out equal
    /// to the stored one. Every transition is replayed through the legal transition table, so a stored history that skips
    /// or reverses a state cannot load. Every fill is re-recorded against its own order, security and remaining quantity.
    /// </para>
    /// <para>
    /// <strong>The reload must change nothing.</strong> The rebuilt account's state digest and audit digest must equal the
    /// ones stored with the record; any difference - a lost row, a reordered entry, an edited amount - throws
    /// <c>PaperAccount.RehydrationMismatch</c> rather than presenting a different account under the same id.
    /// </para>
    /// <para>
    /// A position event without a SecurityId cannot be part of a persisted paper account. Legacy identity is never inferred
    /// from a label, so such a record is refused with <c>PaperAccount.LegacyPositionIdentity</c>.
    /// </para>
    /// </remarks>
    public static PaperAccount Rehydrate(PaperAccountSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.PositionEvents.Any(e => e.SecurityId is null || e.Sequence is null))
        {
            throw new DomainRuleViolationException(
                "PaperAccount.LegacyPositionIdentity",
                "A persisted paper account holds a position event without a SecurityId or sequence; identity is never inferred from a label.");
        }

        var account = new PaperAccount(snapshot.AccountId, snapshot.Currency, snapshot.State)
        {
            ReconciliationRequired = snapshot.ReconciliationRequired,

            // PAPER-HARDENING-1B: a record carrying @1 digests is an @1 account. Under the 1B runtime it is read-only until the
            // operator transition moves it to the @2 chain (PaperAccountRequiresDigestTransition).
            DigestVersion = 1,
        };

        account._ledger.AddRange(snapshot.Ledger);
        account._positionEvents.AddRange(snapshot.PositionEvents);

        foreach (var o in snapshot.Orders)
        {
            account.AddRestored(RestoreOrder(snapshot.AccountId, o));
        }

        account._transitionLog.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        account._audit.AddRange(snapshot.Audit);
        account._reconciliations.AddRange(snapshot.Reconciliations);
        account._sequence = snapshot.Sequence;

        var highest = snapshot.Audit.Select(a => a.Sequence)
            .Concat(snapshot.Orders.SelectMany(o => o.Transitions).Select(t => t.Sequence))
            .Concat(snapshot.PositionEvents.Select(e => e.Sequence!.Value))
            .DefaultIfEmpty(0L)
            .Max();

        if (highest > snapshot.Sequence)
        {
            throw Mismatch("a recorded sequence is above the account's issued sequence");
        }

        if (account.StateDigest() != snapshot.StateDigest || account.AuditDigest() != snapshot.AuditDigest)
        {
            throw Mismatch("the reloaded account does not reproduce the stored state and audit digests");
        }

        VerifyReconciliations(snapshot.Audit, snapshot.Reconciliations, null);

        return account;
    }

    /// <summary>Rebuilds one stored order: its id must derive from the account and key, and its history must replay legally.</summary>
    internal static PaperOrder RestoreOrder(string accountId, PaperOrderSnapshot o)
    {
        var intent = OrderIntent.Create(
            accountId, o.ProposalId, o.SecurityId, o.DisplayInstrument, o.Side, o.Quantity, o.OrderType, o.LimitPrice, o.TimeInForce,
            o.CreatedAtUtc, o.RiskAssessmentId, o.PolicyDecisionId, o.IdempotencyKey, o.ExecutionMode, o.OpportunityId, o.StrategyId);

        if (intent.OrderIntentId != o.OrderIntentId)
        {
            throw Mismatch($"order {o.OrderIntentId:D} does not derive from its stored account and idempotency key");
        }

        return PaperOrder.Restore(intent, o.ReservationPrice, o.Transitions, o.Fills);
    }

    /// <summary>Adds a restored order, indexing its key, its fills and its transitions.</summary>
    private void AddRestored(PaperOrder order)
    {
        if (!_orders.TryAdd(order.Intent.OrderIntentId, order) || !_byIdempotencyKey.TryAdd(order.Intent.IdempotencyKey, order.Intent.OrderIntentId))
        {
            throw Mismatch($"order {order.Intent.OrderIntentId:D} or its idempotency key is recorded twice");
        }

        foreach (var fill in order.Fills)
        {
            if (!_fills.TryAdd(fill.FillId, fill))
            {
                throw Mismatch($"fill {fill.FillId} is recorded twice");
            }
        }

        foreach (var t in order.Transitions.Where(t => t.Sequence > BaseSequence))
        {
            _transitionLog.Add(new(t.Sequence, order.Intent.OrderIntentId, t));
        }
    }

    /// <summary>
    /// PAPER-HARDENING-1A: every reconciliation-persistence@2 record must agree with the account's own audit. Its Reconciled
    /// entry at the same sequence lists every compared subject and status; the record's counts, exceptions and relevant-order
    /// count must be exactly those, and the watermark it compared after must be the one its predecessors establish. The
    /// audit is covered by the stored audit digest, so a summary row that was altered, or a matched row that was suppressed,
    /// cannot load.
    /// </summary>
    /// <remarks>
    /// PAPER-HARDENING-1B: also applied to a resumed account's tail, starting from the snapshot's watermark - the records
    /// and Reconciled entries after the snapshot correspond one-to-one, and each compares after the watermark its
    /// predecessors establish.
    /// </remarks>
    internal static void VerifyReconciliations(IReadOnlyList<PaperAuditEntry> audit, IReadOnlyList<PaperReconciliationRecord> reconciliations, long? startingWatermark)
    {
        long? watermark = startingWatermark;
        var reconciled = audit.Where(a => a.Kind == PaperAuditKind.Reconciled).ToDictionary(a => a.Sequence);

        // One record per Reconciled audit entry, at the same sequence - none lost, none invented. A V2 summary that went
        // missing cannot leave its exception items to pass as a complete V1 record: a V1 record must list exactly what its
        // audit entry lists.
        if (!reconciled.Keys.Order().SequenceEqual(reconciliations.Select(r => r.Sequence).Order()))
        {
            throw Mismatch("the reconciliation records do not correspond one-to-one with the Reconciled audit entries");
        }

        foreach (var record in reconciliations.OrderBy(r => r.Sequence))
        {
            watermark = VerifyReconciliationRecord(reconciled[record.Sequence], record, watermark);
        }
    }

    /// <summary>
    /// PAPER-HARDENING-1B: one reconciliation record against its own Reconciled audit entry and the watermark its predecessors
    /// establish; returns the watermark after it. Shared by every reload and by the chunked operator verifier.
    /// </summary>
    public static long? VerifyReconciliationRecord(PaperAuditEntry reconciledEntry, PaperReconciliationRecord record, long? watermark)
    {
        ArgumentNullException.ThrowIfNull(reconciledEntry);
        ArgumentNullException.ThrowIfNull(record);

        if (reconciledEntry.Kind != PaperAuditKind.Reconciled || reconciledEntry.Sequence != record.Sequence)
        {
            throw Mismatch($"reconciliation {record.Sequence} has no Reconciled audit entry");
        }

        {
            if (record.PersistenceVersion == 1
                && !ParseCompared(reconciledEntry.Detail).SequenceEqual(record.Result.Items.Select(i => (i.Subject, Status: i.Status.ToString()))))
            {
                throw Mismatch($"reconciliation {record.Sequence} does not list what its audit entry lists");
            }

            if (record.PersistenceVersion == 2)
            {
                var compared = ParseCompared(reconciledEntry.Detail);
                var exceptions = compared.Where(c => c.Status != nameof(ReconciliationStatus.Matched)).ToList();

                if (record.MatchedCount != compared.Count - exceptions.Count
                    || record.MismatchCount != exceptions.Count
                    || record.RelevantOrderCount != compared.Count(c => c.Subject.StartsWith("order:", StringComparison.Ordinal) && c.Status != nameof(ReconciliationStatus.MissingInternal))
                    || !exceptions.SequenceEqual(record.Result.Items.Select(i => (i.Subject, Status: i.Status.ToString())))
                    || record.PreviousSuccessfulWatermark != watermark
                    || record.StatementDigest is not { Length: 64 } || record.InternalStateDigest is not { Length: 64 })
                {
                    throw Mismatch($"reconciliation {record.Sequence} does not agree with its audit entry or watermark");
                }
            }
            else if (record.PersistenceVersion != 1)
            {
                throw Mismatch($"reconciliation {record.Sequence} has unsupported persistence version {record.PersistenceVersion}");
            }

            return record.Successful ? record.Sequence : watermark;
        }
    }

    /// <summary>
    /// PAPER-HARDENING-1B: one stored order, restored exactly as a reload restores it - its id must derive from the account and
    /// key, and its transitions and fills must replay legally. Refuses with <c>PaperAccount.RehydrationMismatch</c>.
    /// </summary>
    public static PaperOrder VerifyStoredOrder(string accountId, PaperOrderSnapshot stored)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(stored);

        return RestoreOrder(accountId.Trim(), stored);
    }

    /// <summary>The account's own Reconciled detail: <c>subject=Status;…</c>, in compared order.</summary>
    private static List<(string Subject, string Status)> ParseCompared(string detail) =>
    [
        .. detail.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var at = part.LastIndexOf('=');

            return at < 0 ? (part, string.Empty) : (part[..at], part[(at + 1)..]);
        }),
    ];

    private static DomainRuleViolationException Mismatch(string detail) =>
        new("PaperAccount.RehydrationMismatch", "The persisted paper account cannot be reloaded unchanged: " + detail + ".");
}

public sealed partial class PaperOrder
{
    /// <summary>Rebuilds an order from its intent, fills and transitions, replaying each through the same rules that made it.</summary>
    internal static PaperOrder Restore(OrderIntent intent, Money reservationPrice, IReadOnlyList<PaperOrderTransition> transitions, IReadOnlyList<PaperFill> fills)
    {
        var order = new PaperOrder(intent, reservationPrice);

        foreach (var fill in fills.OrderBy(f => f.FillNumber))
        {
            if (fill.OrderIntentId != intent.OrderIntentId || fill.SecurityId != intent.SecurityId || fill.Side != intent.Side)
            {
                throw new DomainRuleViolationException("PaperAccount.RehydrationMismatch", $"Fill {fill.FillId} does not belong to order {intent.OrderIntentId:D}.");
            }

            order.RecordFill(fill);
        }

        foreach (var transition in transitions.OrderBy(t => t.Sequence))
        {
            if (transition.From != order.State)
            {
                throw new DomainRuleViolationException(
                    "PaperAccount.RehydrationMismatch",
                    $"Order {intent.OrderIntentId:D}'s stored transition {transition.From} -> {transition.To} does not follow {order.State}.");
            }

            order.TransitionTo(transition.To, transition.AtUtc, transition.Reason, transition.Sequence);
        }

        return order;
    }
}
