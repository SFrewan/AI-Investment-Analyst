using System.Collections.Frozen;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>One recorded state transition. Append-only; history is never rewritten.</summary>
public sealed record PaperOrderTransition(long Sequence, PaperOrderState From, PaperOrderState To, DateTime AtUtc, string Reason);

/// <summary>One fill. Its id is deterministic, so applying it twice is detectable rather than merely unlikely.</summary>
/// <remarks>
/// PAPER-PERSISTENCE-1: <see cref="ReferencePrice"/> is the exact reference input <see cref="PaperFillPolicyV1"/> priced from,
/// before slippage. It is recorded when the fill is made and never reconstructed from <see cref="Price"/> afterwards.
/// </remarks>
public sealed record PaperFill(
    string FillId,
    Guid OrderIntentId,
    AI.Investment.Domain.Securities.SecurityId SecurityId,
    RiskSide Side,
    decimal Quantity,
    Money Price,
    Money Fees,
    DateTime FilledAtUtc,
    int FillNumber,
    string FillPolicyVersion,
    string SlippageModel,
    string FeeModel,
    string MarketSnapshotDigest,
    Money ReferencePrice)
{
    public Money Notional => Price.MultiplyBy(Quantity);
}

/// <summary>
/// A paper order and its explicit state machine. Every transition is checked against a fixed table and
/// recorded; an illegal one throws. Fills accumulate until the remaining quantity is zero.
/// </summary>
public sealed partial class PaperOrder
{
    private static readonly FrozenDictionary<PaperOrderState, PaperOrderState[]> Legal = new Dictionary<PaperOrderState, PaperOrderState[]>
    {
        [PaperOrderState.Created] = [PaperOrderState.RiskAccepted, PaperOrderState.Rejected],
        [PaperOrderState.RiskAccepted] = [PaperOrderState.PolicyAccepted, PaperOrderState.Rejected],
        [PaperOrderState.PolicyAccepted] = [PaperOrderState.Submitted, PaperOrderState.Rejected],
        [PaperOrderState.Submitted] =
        [
            PaperOrderState.PartiallyFilled, PaperOrderState.Filled, PaperOrderState.Cancelled, PaperOrderState.Rejected,
            PaperOrderState.Expired, PaperOrderState.Ambiguous, PaperOrderState.ReconciliationRequired,
        ],
        [PaperOrderState.PartiallyFilled] =
        [
            PaperOrderState.PartiallyFilled, PaperOrderState.Filled, PaperOrderState.Cancelled, PaperOrderState.Expired,
            PaperOrderState.Ambiguous, PaperOrderState.ReconciliationRequired,
        ],
        [PaperOrderState.Ambiguous] = [PaperOrderState.ReconciliationRequired],
        [PaperOrderState.ReconciliationRequired] = [PaperOrderState.Resolved],
        [PaperOrderState.Resolved] = [],
        [PaperOrderState.Filled] = [PaperOrderState.ReconciliationRequired],
        [PaperOrderState.Cancelled] = [PaperOrderState.ReconciliationRequired],
        [PaperOrderState.Rejected] = [],
        [PaperOrderState.Expired] = [PaperOrderState.ReconciliationRequired],
    }.ToFrozenDictionary();

    private readonly List<PaperOrderTransition> _transitions = [];
    private readonly List<PaperFill> _fills = [];

    internal PaperOrder(OrderIntent intent, Money reservationPrice)
    {
        Intent = intent;
        ReservationPrice = reservationPrice;
        State = PaperOrderState.Created;
    }

    public OrderIntent Intent { get; }

    /// <summary>The conservative unit price cash was reserved at for a buy.</summary>
    public Money ReservationPrice { get; }

    public PaperOrderState State { get; private set; }

    public IReadOnlyList<PaperOrderTransition> Transitions => _transitions;

    public IReadOnlyList<PaperFill> Fills => _fills;

    public decimal FilledQuantity => _fills.Sum(f => f.Quantity);

    public decimal RemainingQuantity => Intent.Quantity - FilledQuantity;

    /// <summary>True while the order can still fill.</summary>
    public bool IsOpen => State is PaperOrderState.Submitted or PaperOrderState.PartiallyFilled;

    /// <summary>True when the venue outcome is unknown or records disagree.</summary>
    public bool NeedsReconciliation => State is PaperOrderState.Ambiguous or PaperOrderState.ReconciliationRequired;

    /// <summary>
    /// PAPER-HARDENING-1A: settled - a terminal state from which nothing further happens (Filled, Cancelled, Rejected,
    /// Expired, Resolved). Every other state, including any not named here, is unsettled and always reconciled.
    /// </summary>
    public bool IsSettled => State is PaperOrderState.Filled or PaperOrderState.Cancelled or PaperOrderState.Rejected or PaperOrderState.Expired or PaperOrderState.Resolved;

    /// <summary>Whether a transition is in the legal table.</summary>
    public static bool IsLegal(PaperOrderState from, PaperOrderState to) =>
        Legal.TryGetValue(from, out var next) && next.Contains(to);

    internal void TransitionTo(PaperOrderState to, DateTime atUtc, string reason, long sequence)
    {
        if (!IsLegal(State, to))
        {
            throw new DomainRuleViolationException(
                "PaperOrder.IllegalTransition",
                $"{State} -> {to} is not a legal transition. A recorded history is corrected by a new event, never rewritten.");
        }

        _transitions.Add(new PaperOrderTransition(sequence, State, to, atUtc, reason));
        State = to;
    }

    internal void RecordFill(PaperFill fill)
    {
        if (fill.Quantity <= 0m || fill.Quantity > RemainingQuantity)
        {
            throw new DomainRuleViolationException(
                "PaperOrder.Overfill",
                $"A fill of {fill.Quantity} cannot apply to an order with {RemainingQuantity} remaining.");
        }

        _fills.Add(fill);
    }
}
