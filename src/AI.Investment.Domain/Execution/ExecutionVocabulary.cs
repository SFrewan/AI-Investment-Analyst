using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Domain.Execution;

/// <summary>
/// How the platform may act (master architecture §11.1). The runtime default is <see cref="Disabled"/>.
/// </summary>
public enum ExecutionMode
{
    /// <summary>No execution intent of any kind. The default, and the zero value.</summary>
    Disabled = 0,

    /// <summary>Decide and record only. The shadow path has no execution surface, by rule.</summary>
    Shadow = 1,

    /// <summary>Simulated orders and fills against a deterministic venue, for an eligible security only.</summary>
    Paper = 2,

    /// <summary>Reserved. No live venue exists; this mode is refused everywhere.</summary>
    Live = 3,
}

/// <summary>The account's execution posture. The kill switch outranks every state.</summary>
public enum AccountExecutionState
{
    /// <summary>Unknown, which is read as <see cref="Killed"/>.</summary>
    Unknown = 0,

    Normal = 1,

    /// <summary>Existing positions may be reduced or closed; nothing may be opened or increased.</summary>
    NoNewPositions = 2,

    /// <summary>Only quantity-reducing orders.</summary>
    CloseOnly = 3,

    /// <summary>No new execution; cancellation and reconciliation only.</summary>
    Killed = 4,
}

public enum PaperOrderType
{
    Unknown = 0,
    Market = 1,
    Limit = 2,
}

/// <summary>How long an order may wait for a fill.</summary>
public enum PaperTimeInForce
{
    Unknown = 0,

    /// <summary>Expires at the end of the UTC day it was created.</summary>
    Day = 1,

    /// <summary>One attempt; any unfilled remainder is cancelled.</summary>
    ImmediateOrCancel = 2,
}

/// <summary>A paper order's lifecycle. Filled, Cancelled, Rejected and Expired are terminal.</summary>
public enum PaperOrderState
{
    Unknown = 0,
    Created = 1,
    RiskAccepted = 2,
    PolicyAccepted = 3,
    Submitted = 4,
    PartiallyFilled = 5,
    Filled = 6,
    Cancelled = 7,
    Rejected = 8,
    Expired = 9,

    /// <summary>The venue's outcome is unknown. Never retried; never followed by a new order.</summary>
    Ambiguous = 10,

    /// <summary>Internal and external records disagree, or an ambiguity awaits resolution. Halts nothing silently.</summary>
    ReconciliationRequired = 11,

    /// <summary>PAPER-ENABLEMENT-1: closed by an explicit reconciliation whose external statement agreed with the books. Terminal.</summary>
    Resolved = 12,
}

/// <summary>Why a paper request was refused. Typed, stable and append-only.</summary>
public enum PaperRefusalCode
{
    None = 0,
    ExecutionDisabled = 1,
    ShadowHasNoExecutionSurface = 2,
    LiveModeUnavailable = 3,
    KillSwitchEngaged = 4,
    AccountKilled = 5,
    ShariahExecutionEligibilityUnresolved = 6,
    PolicyNotPermitted = 7,
    RiskRefused = 8,
    RiskNotEvaluable = 9,
    NoNewPositions = 10,
    CloseOnlyViolation = 11,
    InsufficientCash = 12,
    InsufficientHoldings = 13,
    IdempotencyConflict = 14,
    AmbiguousPriorOrder = 15,
    ReconciliationRequired = 16,
    LegacyIdentityUnresolved = 17,
    InvalidRequest = 18,

    /// <summary>PAPER-HARDENING-1B: an @1 account is read-only under the 1B runtime until its operator transition (PaperAccountRequiresDigestTransition).</summary>
    AccountRequiresDigestTransition = 19,

    /// <summary>
    /// PAPER-HARDENING-1B: the @2 account cannot be loaded safely - no snapshot validates (PaperSnapshotUnavailable: operator
    /// rebuild), the tail is inconsistent (PaperAccountTailInconsistent), or it exceeds the active tail guard. Writes are refused.
    /// </summary>
    AccountHistoryUnavailable = 20,

    // PAPER-REAL-READINESS-1: strategy identity. Appended only.

    /// <summary>A new order must name a registered strategy.</summary>
    StrategyRequired = 21,

    /// <summary>The StrategyId is not in the registry.</summary>
    StrategyUnknown = 22,

    StrategyDisabled = 23,

    StrategyNotPaperEligible = 24,

    /// <summary>The strategy's exposure could not be measured, so strategy risk is not evaluable.</summary>
    StrategyExposureUnavailable = 25,
}

/// <summary>The market facts one fill attempt is made against: a reference price, its time, and simulated liquidity.</summary>
public sealed record PaperMarketSnapshot(SecurityId SecurityId, Money ReferencePrice, DateTime ObservedAtUtc, decimal AvailableQuantity)
{
    /// <summary>The MarketSnapshotDigest.</summary>
    public string Digest() => SemanticDigest.Of("paper-market-snapshot@1",
    [
        "security=" + SecurityId.Value.ToString("D", CultureInfo.InvariantCulture),
        "price=" + ReferencePrice.Currency + ":" + ReferencePrice.Amount.ToString(CultureInfo.InvariantCulture),
        "observedAt=" + ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture),
        "available=" + AvailableQuantity.ToString(CultureInfo.InvariantCulture),
    ]);
}

/// <summary>
/// What was intended, before any venue (master architecture §4.1): immutable, keyed by SecurityId, bound
/// to the risk assessment and the policy decision that permitted it. Its id is derived from the account and
/// the idempotency key, so the same request can never mint a second order.
/// </summary>
public sealed record OrderIntent
{
    private OrderIntent(
        Guid orderIntentId, Guid proposalId, SecurityId securityId, string displayInstrument, RiskSide side, decimal quantity,
        PaperOrderType orderType, Money? limitPrice, PaperTimeInForce timeInForce, DateTime createdAtUtc, Guid riskAssessmentId,
        Guid policyDecisionId, string idempotencyKey, ExecutionMode executionMode, OpportunityId opportunityId, StrategyId? strategyId)
    {
        OrderIntentId = orderIntentId;
        ProposalId = proposalId;
        SecurityId = securityId;
        DisplayInstrument = displayInstrument;
        Side = side;
        Quantity = quantity;
        OrderType = orderType;
        LimitPrice = limitPrice;
        TimeInForce = timeInForce;
        CreatedAtUtc = createdAtUtc;
        RiskAssessmentId = riskAssessmentId;
        PolicyDecisionId = policyDecisionId;
        IdempotencyKey = idempotencyKey;
        ExecutionMode = executionMode;
        OpportunityId = opportunityId;
        StrategyId = strategyId;
    }

    public Guid OrderIntentId { get; }

    public Guid ProposalId { get; }

    /// <summary>The authoritative identity. Never a ticker.</summary>
    public SecurityId SecurityId { get; }

    /// <summary>A label for people. It decides nothing.</summary>
    public string DisplayInstrument { get; }

    public RiskSide Side { get; }

    /// <summary>Always positive. Direction is the side.</summary>
    public decimal Quantity { get; }

    public PaperOrderType OrderType { get; }

    public Money? LimitPrice { get; }

    public PaperTimeInForce TimeInForce { get; }

    public DateTime CreatedAtUtc { get; }

    public Guid RiskAssessmentId { get; }

    public Guid PolicyDecisionId { get; }

    public string IdempotencyKey { get; }

    /// <summary>Always <see cref="ExecutionMode.Paper"/>: no other mode can construct an intent.</summary>
    public ExecutionMode ExecutionMode { get; }

    /// <summary>The opportunity the proposal acts on - the traceable reason for the order.</summary>
    public OpportunityId OpportunityId { get; }

    /// <summary>
    /// PAPER-REAL-READINESS-1: the strategy the order executes for, fixed when the intent is created. Null only for a legacy
    /// order that predates strategy identity; the shipping runtime refuses a new order without one.
    /// </summary>
    public StrategyId? StrategyId { get; }

    public static OrderIntent Create(
        string accountId, Guid proposalId, SecurityId securityId, string? displayInstrument, RiskSide side, decimal quantity,
        PaperOrderType orderType, Money? limitPrice, PaperTimeInForce timeInForce, DateTime createdAtUtc, Guid riskAssessmentId,
        Guid policyDecisionId, string idempotencyKey, ExecutionMode executionMode, OpportunityId opportunityId, StrategyId? strategyId = null)
    {
        if (executionMode != ExecutionMode.Paper)
        {
            throw new DomainRuleViolationException(
                "OrderIntent.PaperOnly",
                $"An order intent exists only in Paper mode; {executionMode} has no execution surface here.");
        }

        if (securityId.Value == Guid.Empty || side is not (RiskSide.Buy or RiskSide.Sell) || quantity <= 0m
            || orderType is not (PaperOrderType.Market or PaperOrderType.Limit)
            || timeInForce is not (PaperTimeInForce.Day or PaperTimeInForce.ImmediateOrCancel)
            || (orderType == PaperOrderType.Limit) != (limitPrice is not null)
            || (limitPrice is { } lp && !lp.IsPositive)
            || string.IsNullOrWhiteSpace(idempotencyKey) || string.IsNullOrWhiteSpace(accountId)
            || riskAssessmentId == Guid.Empty || policyDecisionId == Guid.Empty || strategyId is { Value: var s } && s == Guid.Empty)
        {
            throw new DomainValidationException(
                nameof(securityId),
                "An order intent needs a SecurityId, a Buy or Sell side, a positive quantity, a limit price exactly when it is a "
                + "limit order, a time in force, an idempotency key, and the risk assessment and policy decision behind it.");
        }

        DateRange.EnsureUtc(createdAtUtc, nameof(createdAtUtc));

        return new OrderIntent(
            DeterministicId("paper-order-intent|" + accountId.Trim() + "|" + idempotencyKey.Trim()),
            proposalId, securityId, displayInstrument?.Trim() ?? string.Empty, side, quantity, orderType, limitPrice, timeInForce,
            createdAtUtc, riskAssessmentId, policyDecisionId, idempotencyKey.Trim(), executionMode, opportunityId, strategyId);
    }

    /// <summary>
    /// What the request asked for, for idempotency: the same key with a different fingerprint is a conflict.
    /// The label, the timestamps and the ids of the decisions behind it are excluded.
    /// </summary>
    /// <remarks>PAPER-REAL-READINESS-1: the strategy is part of the request. It is appended only when present, so a legacy
    /// order's fingerprint is unchanged, and the same key under a different strategy is a conflict.</remarks>
    public static string Fingerprint(Guid proposalId, SecurityId securityId, RiskSide side, decimal quantity, PaperOrderType type, Money? limit, PaperTimeInForce tif, StrategyId? strategy = null) =>
        string.Join('|',
            proposalId.ToString("D", CultureInfo.InvariantCulture),
            securityId.Value.ToString("D", CultureInfo.InvariantCulture),
            side,
            quantity.ToString(CultureInfo.InvariantCulture),
            type,
            limit is { } l ? l.Currency + ":" + l.Amount.ToString(CultureInfo.InvariantCulture) : "-",
            tif) + (strategy is { } st ? "|strategy=" + st : string.Empty);

    /// <summary>This intent's own fingerprint.</summary>
    public string Fingerprint() => Fingerprint(ProposalId, SecurityId, Side, Quantity, OrderType, LimitPrice, TimeInForce, StrategyId);

    internal static Guid DeterministicId(string seed) => new(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).AsSpan(0, 16));
}
