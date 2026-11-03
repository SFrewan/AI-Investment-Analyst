using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>One reconciliation, as it happened: the audit sequence it was recorded under, the time, and every comparison.</summary>
public sealed record PaperReconciliationRecord(long Sequence, DateTime AtUtc, ReconciliationResult Result);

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
    IReadOnlyList<PaperFill> Fills);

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

    /// <summary>The account's complete record, with its current digests.</summary>
    public PaperAccountSnapshot Snapshot() => new(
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
            [.. o.Transitions], [.. o.Fills]))],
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
        };

        account._ledger.AddRange(snapshot.Ledger);
        account._positionEvents.AddRange(snapshot.PositionEvents);

        foreach (var o in snapshot.Orders)
        {
            var intent = OrderIntent.Create(
                snapshot.AccountId, o.ProposalId, o.SecurityId, o.DisplayInstrument, o.Side, o.Quantity, o.OrderType, o.LimitPrice, o.TimeInForce,
                o.CreatedAtUtc, o.RiskAssessmentId, o.PolicyDecisionId, o.IdempotencyKey, o.ExecutionMode, o.OpportunityId);

            if (intent.OrderIntentId != o.OrderIntentId)
            {
                throw Mismatch($"order {o.OrderIntentId:D} does not derive from its stored account and idempotency key");
            }

            var order = PaperOrder.Restore(intent, o.ReservationPrice, o.Transitions, o.Fills);

            account._orders.Add(intent.OrderIntentId, order);
            account._byIdempotencyKey.Add(intent.IdempotencyKey, intent.OrderIntentId);

            foreach (var fill in o.Fills)
            {
                if (!account._appliedFills.Add(fill.FillId))
                {
                    throw Mismatch($"fill {fill.FillId} is recorded twice");
                }
            }
        }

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

        return account;
    }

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
