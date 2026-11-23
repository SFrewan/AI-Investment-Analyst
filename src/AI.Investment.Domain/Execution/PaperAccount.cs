using System.Globalization;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Domain.Execution;

/// <summary>What one audit record is about.</summary>
public enum PaperAuditKind
{
    Unknown = 0,
    Funded = 1,
    AccountStateChanged = 2,
    PolicyChecked = 3,
    RiskAssessed = 4,
    IntentAdmitted = 5,
    IntentRefused = 6,
    OrderTransition = 7,
    VenueOutcome = 8,
    FillApplied = 9,
    FillDuplicateIgnored = 10,
    CashEffect = 11,
    PositionEffect = 12,
    Reconciled = 13,
    EligibilityChecked = 14,

    /// <summary>PAPER-ENABLEMENT-1: an outstanding reconciliation was resolved by a matching external statement.</summary>
    ReconciliationResolved = 15,
}

/// <summary>One append-only audit record. The sequence is explicit, so equal timestamps never reorder.</summary>
public sealed record PaperAuditEntry(long Sequence, DateTime AtUtc, PaperAuditKind Kind, string Subject, string Detail);

/// <summary>The outcome of admitting an intent.</summary>
public sealed record PaperAdmission(PaperRefusalCode Refusal, PaperOrder? Order, bool Duplicate)
{
    public bool Admitted => Refusal == PaperRefusalCode.None && Order is not null;
}

/// <summary>
/// A paper account: an event-sourced aggregate over the platform's existing books. Cash is the
/// <see cref="CapitalLedger"/> balance of <see cref="LedgerAccount.Cash"/> over append-only
/// <see cref="LedgerEntry"/> rows; positions are <see cref="PositionCalculator.ReplayBySecurity"/> over
/// append-only <see cref="PositionEvent"/> rows keyed by SecurityId. Nothing is stored as a balance, and
/// there is no second ledger.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Long-only, no margin.</strong> A sell never exceeds what is held less what open sells already
/// claim; a buy never exceeds cash less what open buys already reserve, at a conservative price.
/// </para>
/// <para>
/// <strong>Accounting.</strong> The existing convention: weighted average cost; a sale relieves cost pro rata
/// under <see cref="AccountingPrecisionPolicyV1"/> (4 dp, ToEven, residual-preserving, a full close relieves the rest), and each
/// disposal's PositionEffect audit names that policy version; position realised P&amp;L = proceeds - relieved cost; fees are a separate ledger expense,
/// so realised P&amp;L net of fees = position realised - ledger fees.
/// </para>
/// <para>
/// In memory and deterministic. Persisting it needs a migration under deployment governance.
/// </para>
/// </remarks>
public sealed partial class PaperAccount
{
    private readonly List<LedgerEntry> _ledger = [];
    private readonly List<PositionEvent> _positionEvents = [];
    private readonly Dictionary<Guid, PaperOrder> _orders = [];
    private readonly Dictionary<string, Guid> _byIdempotencyKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PaperFill> _fills = new(StringComparer.Ordinal);
    private readonly List<PaperAuditEntry> _audit = [];
    private readonly List<PaperReconciliationRecord> _reconciliations = [];
    private long _sequence;

    public PaperAccount(string accountId, Currency currency, AccountExecutionState state = AccountExecutionState.Normal, IEnumerable<PositionEvent>? existingPositionEvents = null)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new DomainValidationException(nameof(accountId), "A paper account needs an id.");
        }

        ArgumentNullException.ThrowIfNull(currency);

        AccountId = accountId.Trim();
        Currency = currency;
        State = state;
        _positionEvents.AddRange(existingPositionEvents ?? []);
    }

    public string AccountId { get; }

    public Currency Currency { get; }

    public AccountExecutionState State { get; private set; }

    /// <summary>Set by any unmatched reconciliation. While set, no new execution is admitted.</summary>
    public bool ReconciliationRequired { get; private set; }

    public IReadOnlyList<LedgerEntry> Ledger => _ledger;

    public IReadOnlyList<PositionEvent> PositionEvents => _positionEvents;

    public IReadOnlyList<PaperAuditEntry> Audit => _audit;

    /// <summary>Orders, oldest first, ties by id.</summary>
    public IReadOnlyList<PaperOrder> Orders =>
        [.. _orders.Values.OrderBy(o => o.Intent.CreatedAtUtc).ThenBy(o => o.Intent.OrderIntentId)];

    public Money Cash => BalanceOf(LedgerAccount.Cash);

    public Money PositionsAtCost => BalanceOf(LedgerAccount.Positions);

    public Money Fees => BalanceOf(LedgerAccount.Fees);

    /// <summary>
    /// Every security ever held. A full account replays all its events; a resumed one (PAPER-HARDENING-1B) continues the
    /// snapshot's positions with the tail in the same replay order, and refuses a tail event that sorts before the prefix.
    /// </summary>
    /// <remarks>
    /// Every value is at its minimal scale (<see cref="Position.Canonical"/>): the same history renders the same whether its
    /// decimals came from database columns or a snapshot. Values are never rounded.
    /// </remarks>
    public SecurityPositions Positions => (_base is null
        ? PositionCalculator.ReplayBySecurity(_positionEvents)
        : PositionCalculator.ResumeBySecurity(_basePositions, _base.PositionOrderBoundary, _positionEvents)) is var p
            ? new SecurityPositions([.. p.Positions.Select(x => x.Canonical())], p.LegacyIdentityUnresolved)
            : throw new InvalidOperationException();

    /// <summary>Realised P&amp;L before fees, from the positions; subtract <see cref="Fees"/> for the net figure.</summary>
    public Money RealisedPnL => Canonical(Positions.Positions.Aggregate(Money.Zero(Currency), (sum, p) => sum.Add(p.RealisedPnL)));

    public decimal Held(SecurityId securityId) => Positions.For(securityId, Currency).Quantity;

    public decimal PendingSellQuantity(SecurityId securityId) =>
        _orders.Values.Where(o => o.IsOpen && o.Intent.Side == RiskSide.Sell && o.Intent.SecurityId == securityId).Sum(o => o.RemainingQuantity);

    public Money ReservedCash => _orders.Values
        .Where(o => o.IsOpen && o.Intent.Side == RiskSide.Buy)
        .Aggregate(Money.Zero(Currency), (sum, o) => sum.Add(o.ReservationPrice.MultiplyBy(o.RemainingQuantity)));

    /// <summary>True while any order on this security awaits reconciliation.</summary>
    public bool HasUnresolvedAmbiguity(SecurityId securityId) =>
        _orders.Values.Any(o => o.Intent.SecurityId == securityId && o.NeedsReconciliation);

    /// <summary>
    /// The order bound to an idempotency key. A resumed account holds its active orders only; a settled order from the
    /// snapshotted prefix is found through the persisted history (PAPER-HARDENING-1B), however old it is.
    /// </summary>
    public PaperOrder? FindByIdempotencyKey(string key) =>
        _byIdempotencyKey.TryGetValue(key.Trim(), out var id) ? _orders[id]
            : _history is null ? null
            : _history.OrderByIdempotencyKey(AccountId, key.Trim()) is { } stored ? AttachHistorical(stored) : null;

    public PaperOrder? Find(Guid orderIntentId) =>
        _orders.TryGetValue(orderIntentId, out var order) ? order
            : _history is null ? null
            : _history.Order(AccountId, orderIntentId) is { } stored ? AttachHistorical(stored) : null;

    /// <summary>A fill already applied to this account, wherever it is in its history; null when none has that id.</summary>
    public PaperFill? FindFill(string fillId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fillId);

        if (_fills.TryGetValue(fillId, out var fill))
        {
            return fill;
        }

        return _history?.OrderByFillId(AccountId, fillId) is { } stored ? AttachHistorical(stored).Fills.Single(f => f.FillId == fillId) : null;
    }

    // ---- funding and state ------------------------------------------------------------------------------

    /// <summary>InitialFunding: cash from contributed capital.</summary>
    public void Fund(Money amount, DateTime atUtc)
    {
        ArgumentNullException.ThrowIfNull(amount);
        EnsureCurrency(amount);
        _ledger.Add(LedgerEntry.Post(LedgerAccount.Cash, LedgerAccount.ContributedCapital, amount, atUtc, "Initial funding of paper account " + AccountId));
        Record(atUtc, PaperAuditKind.Funded, AccountId, Amount(amount));
        Record(atUtc, PaperAuditKind.CashEffect, AccountId, "cash=" + Amount(Cash));
    }

    public void ChangeState(AccountExecutionState state, DateTime atUtc, string reason)
    {
        Record(atUtc, PaperAuditKind.AccountStateChanged, AccountId, State + "->" + state + ": " + reason);
        State = state;
    }

    /// <summary>A decision record written by the orchestrating service: policy, risk, eligibility, or a refusal.</summary>
    public void RecordDecision(PaperAuditKind kind, DateTime atUtc, string subject, string detail)
    {
        if (kind is not (PaperAuditKind.PolicyChecked or PaperAuditKind.RiskAssessed or PaperAuditKind.IntentRefused or PaperAuditKind.EligibilityChecked or PaperAuditKind.VenueOutcome))
        {
            throw new DomainValidationException(nameof(kind), $"{kind} is recorded by the account itself.");
        }

        Record(atUtc, kind, subject, detail);
    }

    // ---- admission --------------------------------------------------------------------------------------

    /// <summary>The idempotency verdict for a request, before anything else is evaluated.</summary>
    public PaperAdmission CheckIdempotency(string idempotencyKey, string fingerprint) =>
        FindByIdempotencyKey(idempotencyKey) is not { } existing
            ? new PaperAdmission(PaperRefusalCode.None, null, false)
            : existing.Intent.Fingerprint() == fingerprint
                ? new PaperAdmission(PaperRefusalCode.None, existing, Duplicate: true)
                : new PaperAdmission(PaperRefusalCode.IdempotencyConflict, existing, Duplicate: false);

    /// <summary>
    /// Admits an intent that policy and risk have already accepted, or refuses it with a typed reason. The
    /// order is recorded through Created, RiskAccepted and PolicyAccepted, bound to the assessment and decision.
    /// </summary>
    public PaperAdmission Admit(OrderIntent intent, Money reservationPrice, bool killSwitchEngaged, DateTime atUtc)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(reservationPrice);

        var idempotency = CheckIdempotency(intent.IdempotencyKey, intent.Fingerprint());

        if (idempotency.Order is not null)
        {
            return idempotency;
        }

        var refusal = AdmissionRefusal(intent, reservationPrice, killSwitchEngaged);

        if (refusal != PaperRefusalCode.None)
        {
            Record(atUtc, PaperAuditKind.IntentRefused, intent.OrderIntentId.ToString("D"), refusal.ToString());

            return new PaperAdmission(refusal, null, false);
        }

        var order = new PaperOrder(intent, reservationPrice);
        _orders[intent.OrderIntentId] = order;
        _byIdempotencyKey[intent.IdempotencyKey] = intent.OrderIntentId;

        Record(atUtc, PaperAuditKind.IntentAdmitted, intent.OrderIntentId.ToString("D"), string.Join('|',
            "security=" + intent.SecurityId.Value.ToString("D"), intent.Side, intent.Quantity.ToString(CultureInfo.InvariantCulture),
            intent.OrderType, intent.LimitPrice is { } l ? Amount(l) : "-", intent.TimeInForce,
            "risk=" + intent.RiskAssessmentId.ToString("D"), "policy=" + intent.PolicyDecisionId.ToString("D"),
            "reservation=" + Amount(reservationPrice), "state=" + State)
            // PAPER-REAL-READINESS-1: present only for an order with a strategy, so every legacy audit record is unchanged.
            + (intent.StrategyId is { } strategy ? "|strategy=" + strategy : string.Empty));

        Transition(order, PaperOrderState.RiskAccepted, atUtc, "risk assessment " + intent.RiskAssessmentId.ToString("D"));
        Transition(order, PaperOrderState.PolicyAccepted, atUtc, "policy decision " + intent.PolicyDecisionId.ToString("D"));

        return new PaperAdmission(PaperRefusalCode.None, order, false);
    }

    private PaperRefusalCode AdmissionRefusal(OrderIntent intent, Money reservationPrice, bool killSwitchEngaged)
    {
        if (killSwitchEngaged)
        {
            return PaperRefusalCode.KillSwitchEngaged;
        }

        if (State is AccountExecutionState.Killed or AccountExecutionState.Unknown)
        {
            return PaperRefusalCode.AccountKilled;
        }

        if (ReconciliationRequired)
        {
            return PaperRefusalCode.ReconciliationRequired;
        }

        if (Positions.LegacyIdentityUnresolved.Count > 0)
        {
            return PaperRefusalCode.LegacyIdentityUnresolved;
        }

        if (reservationPrice.Currency != Currency || !reservationPrice.IsPositive)
        {
            return PaperRefusalCode.InvalidRequest;
        }

        if (intent.Side == RiskSide.Buy)
        {
            if (State == AccountExecutionState.NoNewPositions)
            {
                return PaperRefusalCode.NoNewPositions;
            }

            if (State == AccountExecutionState.CloseOnly)
            {
                return PaperRefusalCode.CloseOnlyViolation;
            }

            if (HasUnresolvedAmbiguity(intent.SecurityId))
            {
                return PaperRefusalCode.AmbiguousPriorOrder;
            }

            var cost = reservationPrice.MultiplyBy(intent.Quantity);

            return cost.IsGreaterThan(Cash.Subtract(ReservedCash)) ? PaperRefusalCode.InsufficientCash : PaperRefusalCode.None;
        }

        // A sell may only reduce: never below zero, and never past what open sells already claim.
        return intent.Quantity > Held(intent.SecurityId) - PendingSellQuantity(intent.SecurityId)
            ? PaperRefusalCode.InsufficientHoldings
            : PaperRefusalCode.None;
    }

    // ---- lifecycle --------------------------------------------------------------------------------------

    public void Submit(PaperOrder order, DateTime atUtc) => Transition(Own(order), PaperOrderState.Submitted, atUtc, "submitted to the simulated venue");

    /// <summary>Unknown venue outcome: never retried, never replaced; reconciliation required.</summary>
    public void MarkAmbiguous(PaperOrder order, DateTime atUtc, string reason)
    {
        Transition(Own(order), PaperOrderState.Ambiguous, atUtc, reason);
        Transition(order, PaperOrderState.ReconciliationRequired, atUtc, "an ambiguous outcome is resolved only by reconciliation");
    }

    public void Reject(PaperOrder order, DateTime atUtc, string reason) =>
        Transition(Own(order), order.FilledQuantity > 0m ? PaperOrderState.Cancelled : PaperOrderState.Rejected, atUtc, reason);

    public void Cancel(PaperOrder order, DateTime atUtc, string reason) => Transition(Own(order), PaperOrderState.Cancelled, atUtc, reason);

    /// <summary>Expires every open Day order created on an earlier UTC day.</summary>
    public void ExpireDue(DateTime nowUtc)
    {
        foreach (var order in Orders.Where(o => o.IsOpen && o.Intent.TimeInForce == PaperTimeInForce.Day && o.Intent.CreatedAtUtc.Date < nowUtc.Date))
        {
            Transition(order, PaperOrderState.Expired, nowUtc, "a Day order expires at the end of its UTC day");
        }
    }

    /// <summary>
    /// Applies one fill attempt. A fill that would take cash below zero or holdings below zero is not applied
    /// and the order is cancelled; an immediate-or-cancel remainder is cancelled after its single attempt.
    /// </summary>
    public void ApplyAttempt(PaperOrder order, PaperFillAttempt attempt, DateTime atUtc)
    {
        Own(order);
        ArgumentNullException.ThrowIfNull(attempt);

        if (attempt.Fill is { } candidate)
        {
            // PAPER-HARDENING-1B: refused before anything is recorded, so a refusal leaves the account unchanged.
            EnsureFoldable(candidate);
        }

        Record(atUtc, PaperAuditKind.VenueOutcome, order.Intent.OrderIntentId.ToString("D"),
            attempt.Kind + (attempt.Reason.Length > 0 ? ": " + attempt.Reason : string.Empty));

        if (attempt is { Kind: PaperFillAttemptKind.Filled, Fill: { } fill })
        {
            var cost = fill.Notional.Add(fill.Fees);

            if (fill.Side == RiskSide.Buy && cost.IsGreaterThan(Cash))
            {
                Reject(order, atUtc, "the fill would take cash below zero; no margin exists");
            }
            else if (fill.Side == RiskSide.Sell && fill.Quantity > Held(fill.SecurityId))
            {
                Reject(order, atUtc, "the fill would take the position below zero; no short selling exists");
            }
            else
            {
                ApplyFill(fill);
            }
        }

        if (order.IsOpen && order.Intent.TimeInForce == PaperTimeInForce.ImmediateOrCancel)
        {
            Cancel(order, atUtc, "immediate-or-cancel remainder");
        }
    }

    /// <summary>
    /// Applies a fill once. The same FillId again changes nothing - not cash, position, P&amp;L or the
    /// order's quantity - and returns false.
    /// </summary>
    public bool ApplyFill(PaperFill fill)
    {
        ArgumentNullException.ThrowIfNull(fill);

        // PAPER-PERSISTENCE-1: the reference price is part of the fill's record, stated by the policy that made it.
        // A fill without one, or with one in another currency, is malformed rather than reconstructable.
        if (fill.ReferencePrice is null || !fill.ReferencePrice.IsPositive || fill.ReferencePrice.Currency != fill.Price.Currency)
        {
            throw new DomainValidationException(nameof(fill),
                $"Fill {fill.FillId} must state the positive reference price it was priced from, in the fill's currency.");
        }

        // PAPER-HARDENING-1B: a fill from the snapshotted prefix is found in the persisted history, so a redelivery is still
        // recognised - with zero economic effect - however old the original is.
        if (FindFill(fill.FillId) is not null)
        {
            Record(fill.FilledAtUtc, PaperAuditKind.FillDuplicateIgnored, fill.FillId, "already applied; nothing changed");

            return false;
        }

        var order = _orders.TryGetValue(fill.OrderIntentId, out var o) && o.IsOpen
            ? o
            : throw new DomainRuleViolationException("PaperAccount.FillWithoutOpenOrder", $"Fill {fill.FillId} names no open order.");

        EnsureFoldable(fill);
        _fills.Add(fill.FillId, fill);

        var change = fill.Side == RiskSide.Buy ? PositionChange.Acquired : PositionChange.Disposed;
        Money? relieved = null;

        if (change == PositionChange.Disposed)
        {
            var position = Positions.For(fill.SecurityId, Currency);
            relieved = AccountingPrecisionPolicyV1.RelievedCost(position.CostBasis, position.Quantity, fill.Quantity);
        }

        order.RecordFill(fill);
        _ledger.AddRange(FillPostings.For(change, order.Intent.DisplayInstrument.Length > 0 ? order.Intent.DisplayInstrument : fill.SecurityId.Value.ToString("D"),
            fill.Notional, fill.Fees, relieved, fill.FilledAtUtc, order.Intent.OpportunityId));

        var sequence = NextSequence();
        _positionEvents.Add(PositionEvent.RecordForSecurity(
            fill.SecurityId, order.Intent.DisplayInstrument.Length > 0 ? order.Intent.DisplayInstrument : fill.SecurityId.Value.ToString("D"),
            change, fill.Quantity, fill.Price, fill.Fees, fill.FillId, order.Intent.OpportunityId, fill.FilledAtUtc, sequence));

        Record(fill.FilledAtUtc, PaperAuditKind.FillApplied, fill.FillId, string.Join('|',
            "order=" + fill.OrderIntentId.ToString("D"), fill.Side, fill.Quantity.ToString(CultureInfo.InvariantCulture), Amount(fill.Price),
            "fees=" + Amount(fill.Fees), "reference=" + Amount(fill.ReferencePrice), fill.FillPolicyVersion, fill.SlippageModel, fill.FeeModel, "snapshot=" + fill.MarketSnapshotDigest));
        Record(fill.FilledAtUtc, PaperAuditKind.CashEffect, fill.FillId, "cash=" + Amount(Cash));
        Record(fill.FilledAtUtc, PaperAuditKind.PositionEffect, fill.FillId,
            "held=" + Held(fill.SecurityId).ToString(CultureInfo.InvariantCulture) + "|relieved=" + (relieved is { } r ? Amount(r) + "|accounting=" + AccountingPrecisionPolicyV1.Version : "-"));

        Transition(order, order.RemainingQuantity == 0m ? PaperOrderState.Filled : PaperOrderState.PartiallyFilled, fill.FilledAtUtc,
            "filled " + order.FilledQuantity.ToString(CultureInfo.InvariantCulture) + " of " + order.Intent.Quantity.ToString(CultureInfo.InvariantCulture));

        return true;
    }

    // ---- reconciliation ---------------------------------------------------------------------------------

    /// <summary>
    /// Compares internal orders, positions and cash with an external statement. Anything unmatched sets
    /// <see cref="ReconciliationRequired"/> and moves the affected orders to ReconciliationRequired. Nothing is corrected.
    /// </summary>
    public ReconciliationResult Reconcile(ExternalStatement statement, DateTime atUtc)
    {
        ArgumentNullException.ThrowIfNull(statement);

        EnsureReconciliationOrders(statement);
        var basis = Basis(statement);
        var result = Compare(statement, resolving: false, basis.Relevant);

        if (!result.Clean)
        {
            ReconciliationRequired = true;

            foreach (var item in result.Items.Where(i => i.Status != ReconciliationStatus.Matched && i.Subject.StartsWith("order:", StringComparison.Ordinal)))
            {
                if (_orders.TryGetValue(Guid.Parse(item.Subject["order:".Length..]), out var order)
                    && order.State != PaperOrderState.ReconciliationRequired && PaperOrder.IsLegal(order.State, PaperOrderState.ReconciliationRequired))
                {
                    Transition(order, PaperOrderState.ReconciliationRequired, atUtc, "reconciliation: " + item.Status);
                }
            }
        }

        Record(atUtc, PaperAuditKind.Reconciled, AccountId,
            string.Join(';', result.Items.Select(i => i.Subject + "=" + i.Status)));
        _reconciliations.Add(V2Record(atUtc, result, basis, PaperReconciliationKind.Reconcile));

        return result;
    }

    // ---- reconciliation-persistence@2 ----------------------------------------------------------------------------

    /// <summary>The policy version of the watermark model and its record format.</summary>
    public const string ReconciliationPersistenceVersion = "reconciliation-persistence@2";

    /// <summary>
    /// PAPER-HARDENING-1A: the sequence through which the last SUCCESSFUL reconciliation compared - clean, nothing failing
    /// to match. Null when there has been none. A mismatch, an ambiguity or a failed reconciliation never advances it.
    /// </summary>
    public long? ReconciliationWatermark => _reconciliations.LastOrDefault(r => r.Successful)?.Sequence ?? _base?.ReconciliationWatermark;

    /// <summary>
    /// PAPER-HARDENING-1A: the orders a reconciliation compares. An order is relevant when it is not settled (any state but
    /// Filled, Cancelled, Rejected, Expired and Resolved - so open, partially filled, ambiguous, awaiting reconciliation, and
    /// any state not named here), or when anything about it was recorded after the watermark, or when there is no watermark.
    /// A settled order unchanged since a successful reconciliation was compared and agreed then; its history is immutable,
    /// so it need not be listed again. Relevance is by sequence, never by time or by id.
    /// </summary>
    public IReadOnlyList<PaperOrder> ReconciliationRelevantOrders(long? watermark)
    {
        // PAPER-HARDENING-1B: a resumed account first brings in, from the persisted history, every settled order changed
        // after the watermark - the relevant set is exactly 1A's, wherever its orders live.
        EnsureOrdersChangedAfter(watermark);

        return [.. Orders.Where(o => !o.IsSettled || watermark is null || o.Transitions.Count == 0 || o.Transitions.Max(t => t.Sequence) > watermark.Value)];
    }

    private sealed record ReconciliationBasis(long? Watermark, HashSet<Guid> Relevant, string StatementDigest, string InternalStateDigest);

    private ReconciliationBasis Basis(ExternalStatement statement)
    {
        var watermark = ReconciliationWatermark;

        // PAPER-HARDENING-1B: the books' digest in the account's own digest version - paper-account-state@1 for an @1 account
        // (its full history is in memory), paper-account-state@2 for an @2 account (its prefix is not).
        return new(watermark, [.. ReconciliationRelevantOrders(watermark).Select(o => o.Intent.OrderIntentId)], StatementDigest(statement), CurrentStateDigest());
    }

    private PaperReconciliationRecord V2Record(DateTime atUtc, ReconciliationResult result, ReconciliationBasis basis, PaperReconciliationKind kind)
    {
        var exceptions = result.Items.Where(i => i.Status != ReconciliationStatus.Matched).ToList();

        return new PaperReconciliationRecord(_sequence, atUtc, new ReconciliationResult(exceptions))
        {
            PersistenceVersion = 2,
            PreviousSuccessfulWatermark = basis.Watermark,
            StatementDigest = basis.StatementDigest,
            InternalStateDigest = basis.InternalStateDigest,
            RelevantOrderCount = result.Items.Count(i => i.Subject.StartsWith("order:", StringComparison.Ordinal) && i.Status != ReconciliationStatus.MissingInternal),
            MatchedCount = result.Items.Count - exceptions.Count,
            MismatchCount = exceptions.Count,
            Kind = kind,
        };
    }

    /// <summary>The statement as compared, order-independent: <c>paper-external-statement@1</c>.</summary>
    public static string StatementDigest(ExternalStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        return SemanticDigest.Of("paper-external-statement@1",
        [
            "cash=" + Amount(statement.Cash),
            .. statement.Orders.OrderBy(o => o.OrderIntentId).Select(o => "order|" + o.OrderIntentId.ToString("D") + "|" + Canonical(o.FilledQuantity)),
            .. statement.Positions.OrderBy(p => p.SecurityId.Value).Select(p => "position|" + p.SecurityId.Value.ToString("D") + "|" + Canonical(p.Quantity)),
        ]);
    }

    /// <summary>
    /// PAPER-ENABLEMENT-1: the explicit, operator-driven resolution of an outstanding reconciliation. The statement is
    /// compared with the books - for an order awaiting reconciliation, by its filled quantity, because only the external
    /// record can settle an unknown outcome. The comparison is recorded either way. Only a fully matched statement
    /// resolves: every order awaiting reconciliation moves to <see cref="PaperOrderState.Resolved"/> and the account flag
    /// clears. A mismatch changes nothing but the record. Nothing - no cash, position, fill or order quantity - is ever
    /// corrected to agree; the books stand, and the statement either agrees with them or does not.
    /// </summary>
    public ReconciliationResult ResolveReconciliation(ExternalStatement statement, DateTime atUtc, string reason)
    {
        ArgumentNullException.ThrowIfNull(statement);

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainValidationException(nameof(reason), "A reconciliation is resolved only with a stated reason.");
        }

        if (!ReconciliationRequired && !_orders.Values.Any(o => o.NeedsReconciliation))
        {
            throw new DomainRuleViolationException("PaperAccount.NothingToResolve", "No reconciliation is outstanding on account " + AccountId + ".");
        }

        EnsureReconciliationOrders(statement);
        var basis = Basis(statement);
        var result = Compare(statement, resolving: true, basis.Relevant);

        Record(atUtc, PaperAuditKind.Reconciled, AccountId,
            string.Join(';', result.Items.Select(i => i.Subject + "=" + i.Status)));
        _reconciliations.Add(V2Record(atUtc, result, basis, PaperReconciliationKind.Resolve));

        if (!result.Clean)
        {
            ReconciliationRequired = true;

            return result;
        }

        foreach (var order in Orders.Where(o => o.State == PaperOrderState.ReconciliationRequired))
        {
            Transition(order, PaperOrderState.Resolved, atUtc, "reconciled against the external statement: " + reason.Trim());
        }

        ReconciliationRequired = false;
        Record(atUtc, PaperAuditKind.ReconciliationResolved, AccountId, reason.Trim());

        return result;
    }

    /// <summary>
    /// Compares the relevant orders - and every order the statement itself reports, so an external claim about a settled
    /// order is still checked - plus every position on either side and cash.
    /// </summary>
    private ReconciliationResult Compare(ExternalStatement statement, bool resolving, HashSet<Guid> relevant)
    {
        var items = new List<ReconciliationItem>();
        var external = statement.Orders.ToDictionary(o => o.OrderIntentId);

        foreach (var order in Orders.Where(o => relevant.Contains(o.Intent.OrderIntentId) || external.ContainsKey(o.Intent.OrderIntentId)))
        {
            var subject = "order:" + order.Intent.OrderIntentId.ToString("D");

            items.Add(order.NeedsReconciliation && !resolving ? new ReconciliationItem(subject, ReconciliationStatus.Ambiguous, order.State.ToString())
                : !external.TryGetValue(order.Intent.OrderIntentId, out var e) ? new ReconciliationItem(subject, ReconciliationStatus.MissingExternal, "not reported externally")
                : e.FilledQuantity != order.FilledQuantity ? new ReconciliationItem(subject, ReconciliationStatus.QuantityMismatch,
                    "internal " + order.FilledQuantity.ToString(CultureInfo.InvariantCulture) + ", external " + e.FilledQuantity.ToString(CultureInfo.InvariantCulture))
                : new ReconciliationItem(subject, ReconciliationStatus.Matched, string.Empty));
        }

        items.AddRange(statement.Orders.Where(e => !_orders.ContainsKey(e.OrderIntentId))
            .Select(e => new ReconciliationItem("order:" + e.OrderIntentId.ToString("D"), ReconciliationStatus.MissingInternal, "reported only externally")));

        var internalPositions = Positions.Positions.Where(p => p.SecurityId is not null && p.Quantity > 0m).ToDictionary(p => p.SecurityId!.Value, p => p.Quantity);
        var externalPositions = statement.Positions.ToDictionary(p => p.SecurityId, p => p.Quantity);

        foreach (var security in internalPositions.Keys.Union(externalPositions.Keys).OrderBy(s => s.Value))
        {
            var subject = "position:" + security.Value.ToString("D");
            var i = internalPositions.GetValueOrDefault(security);
            var x = externalPositions.GetValueOrDefault(security);

            items.Add(i == x ? new ReconciliationItem(subject, ReconciliationStatus.Matched, string.Empty)
                : !externalPositions.ContainsKey(security) ? new ReconciliationItem(subject, ReconciliationStatus.MissingExternal, "held internally only")
                : !internalPositions.ContainsKey(security) ? new ReconciliationItem(subject, ReconciliationStatus.MissingInternal, "held externally only")
                : new ReconciliationItem(subject, ReconciliationStatus.QuantityMismatch, "internal " + i.ToString(CultureInfo.InvariantCulture) + ", external " + x.ToString(CultureInfo.InvariantCulture)));
        }

        items.Add(statement.Cash == Cash
            ? new ReconciliationItem("cash", ReconciliationStatus.Matched, string.Empty)
            : new ReconciliationItem("cash", ReconciliationStatus.CashMismatch, "internal " + Amount(Cash) + ", external " + Amount(statement.Cash)));

        return new ReconciliationResult([.. items.OrderBy(i => i.Subject, StringComparer.Ordinal)]);
    }

    // ---- risk view and digests --------------------------------------------------------------------------

    /// <summary>
    /// The RK-1 view of this book. Positions are valued at cost (no mark-to-market in V1); NAV = cash + cost;
    /// peak = current; today's gross notional and realised loss are the UTC day of <paramref name="nowUtc"/>.
    /// </summary>
    public RiskPortfolioSnapshot RiskSnapshot(DateTime nowUtc, IReadOnlyDictionary<SecurityId, string>? sectors = null)
    {
        var equity = Cash.Add(PositionsAtCost);
        var day = nowUtc.Date;
        var losses = _ledger.Where(e => e.Debit == LedgerAccount.RealisedLosses).ToList();

        // PAPER-HARDENING-1B: the prefix contributes through the snapshot's risk day (ADR §3). Every applied fill is exactly
        // one position event of the same notional and time, so the tail's gross notional is its position events'. A full
        // account has no prefix and folds everything, as before.
        var (prefixLosses, prefixNotional) = PrefixRiskDay(day);

        // PAPER-HARDENING-1B: every input at its minimal scale, so the portfolio digest renders the same values identically
        // whether the account was resumed from a snapshot or replayed from database rows.
        return RiskPortfolioSnapshot.Create(
            Currency,
            Canonical(equity),
            Canonical(equity),
            Canonical(losses.Where(e => e.OccurredAtUtc.Date == day).Aggregate(Money.Create(prefixLosses, Currency), (s, e) => s.Add(e.Amount))),
            Money.Zero(Currency),
            Canonical(_positionEvents.Where(e => e.OccurredAtUtc.Date == day).Aggregate(Money.Create(prefixNotional, Currency), (s, e) => s.Add(e.Notional))),
            null,
            LastRealisedLossAtUtc(),
            Positions.Positions.Where(p => p.SecurityId is not null && p.Quantity > 0m)
                .Select(p => new RiskPosition(p.SecurityId!.Value, p.CostBasis, sectors?.GetValueOrDefault(p.SecurityId.Value), p.Instrument, p.Quantity)));
    }

    /// <summary>
    /// The state digest (<c>paper-account-state@1</c>): cash, positions, orders and fills - semantic content only, no random
    /// ids. A one-pass digest over the WHOLE history: only an account holding its full history computes it. A resumed (@2)
    /// account refuses rather than present a digest of its tail as the account's; see <see cref="StateDigestV2"/>.
    /// </summary>
    public string StateDigest() => RequireFullHistory(PaperV1Digests.StateSchema) ?? SemanticDigest.Of(PaperV1Digests.StateSchema,
    [
        .. PaperV1Digests.HeaderLines(AccountId, State, ReconciliationRequired, Cash, PositionsAtCost, Fees, RealisedPnL),
        .. Positions.Positions.Select(PaperV1Digests.PositionLine),
        .. Orders.Select(o => PaperV1Digests.OrderLine(o.Intent.OrderIntentId, o.State, o.FilledQuantity)),
        .. Orders.SelectMany(o => o.Fills).Select(PaperV1Digests.FillLine),
        .. _ledger.Select(PaperV1Digests.LedgerLine),
    ]);

    /// <summary>The audit digest over every record, in sequence.</summary>
    public string AuditDigest() => AuditDigest(long.MaxValue);

    /// <summary>
    /// PAPER-PERSISTENCE-1: the audit digest over the records up to and including a sequence. A store uses it to prove an
    /// account continues the history it holds before appending to it.
    /// </summary>
    public string AuditDigest(long throughSequence) => RequireFullHistory(PaperV1Digests.AuditSchema) ?? SemanticDigest.Of(PaperV1Digests.AuditSchema,
        [.. _audit.Where(a => a.Sequence <= throughSequence).Select(PaperV1Digests.AuditLine)]);

    private void Transition(PaperOrder order, PaperOrderState to, DateTime atUtc, string reason)
    {
        var from = order.State;
        var sequence = NextSequence();
        order.TransitionTo(to, atUtc, reason, sequence);
        _transitionLog.Add(new(sequence, order.Intent.OrderIntentId, order.Transitions[^1]));
        Record(atUtc, PaperAuditKind.OrderTransition, order.Intent.OrderIntentId.ToString("D"), from + "->" + to + ": " + reason);
    }

    private PaperOrder Own(PaperOrder order) =>
        _orders.TryGetValue(order?.Intent.OrderIntentId ?? Guid.Empty, out var owned) && ReferenceEquals(owned, order)
            ? owned
            : throw new DomainRuleViolationException("PaperAccount.ForeignOrder", "The order does not belong to this account.");

    private void Record(DateTime atUtc, PaperAuditKind kind, string subject, string detail)
    {
        DateRange.EnsureUtc(atUtc, nameof(atUtc));
        _audit.Add(new PaperAuditEntry(NextSequence(), atUtc, kind, subject, detail));
    }

    private long NextSequence() => ++_sequence;

    private void EnsureCurrency(Money amount)
    {
        if (amount.Currency != Currency)
        {
            throw new DomainValidationException(nameof(amount), $"This paper account is in {Currency}; no conversion is assumed.");
        }
    }

    private static string Amount(Money m) => m.Currency + ":" + Canonical(m.Amount);

    /// <summary>
    /// PAPER-PERSISTENCE-1: a decimal without its trailing zeros. A digest is a statement about value, and 100 and 100.0000
    /// are the same amount - a database column with a fixed scale returns the second for the first.
    /// </summary>
    internal static string Canonical(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
