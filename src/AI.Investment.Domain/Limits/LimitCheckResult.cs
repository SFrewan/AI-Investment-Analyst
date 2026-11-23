using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Limits;

/// <summary>What one configured limit concluded about one proposal.</summary>
public enum LimitCheckStatus
{
    /// <summary>Never valid on a completed check.</summary>
    Unknown = 0,

    /// <summary>Within the ceiling.</summary>
    Pass = 1,

    /// <summary>Over the ceiling. A refusal.</summary>
    Fail = 2,

    /// <summary>
    /// The check could not be measured - an input is missing, invalid or in another currency. A refusal
    /// too: what cannot be measured is not assumed to be within the ceiling.
    /// </summary>
    NotEvaluable = 3,
}

/// <summary>A stable, typed reason for a limit check that did not pass.</summary>
/// <remarks>Appended only. The values are part of the audit record and must never be renumbered.</remarks>
public enum RiskReasonCode
{
    /// <summary>No reason: the check passed.</summary>
    None = 0,

    /// <summary>The limit set itself could not be read.</summary>
    LimitConfigurationUnreadable = 1,

    /// <summary>A limit the policy requires is not configured.</summary>
    LimitConfigurationMissing = 2,

    /// <summary>The limit and the measured value are in different currencies, and no sealed rate exists.</summary>
    CurrencyMismatch = 3,

    /// <summary>The instrument is not on the allow-list.</summary>
    InstrumentNotAllowed = 4,

    /// <summary>A single action would create more exposure than allowed.</summary>
    OrderNotionalLimitExceeded = 5,

    /// <summary>Total exposure would exceed its ceiling.</summary>
    TotalExposureLimitExceeded = 6,

    /// <summary>Today's realised loss has reached its ceiling.</summary>
    DailyLossLimitReached = 7,

    /// <summary>Drawdown has reached its ceiling.</summary>
    DrawdownLimitReached = 8,

    /// <summary>The capability's daily action count has reached its ceiling.</summary>
    ActionCountLimitReached = 9,

    /// <summary>The cycle would spend more than allowed.</summary>
    CycleCostLimitExceeded = 10,

    /// <summary>The single-name share of equity would exceed its ceiling.</summary>
    ConcentrationLimitExceeded = 11,

    /// <summary>The book holds no positive equity, so a share of it cannot be measured.</summary>
    MissingPortfolioNav = 12,

    /// <summary>The cooldown after a realised loss has not elapsed.</summary>
    CooldownActive = 13,

    /// <summary>Today's gross notional would exceed its ceiling.</summary>
    DailyGrossNotionalLimitExceeded = 14,

    /// <summary>Today's prior activity is not supplied, so the daily total cannot be measured.</summary>
    DailyActivityUnavailable = 15,

    /// <summary>The sector's share of equity would exceed its ceiling.</summary>
    SectorExposureLimitExceeded = 16,

    /// <summary>The target's sector is not supplied.</summary>
    MissingSector = 17,

    /// <summary>The order would be too large a share of average daily volume.</summary>
    LiquidityLimitExceeded = 18,

    /// <summary>Average daily volume, or the order quantity, is not supplied or not positive.</summary>
    MissingLiquidityInput = 19,

    /// <summary>The market data is older than allowed.</summary>
    MarketDataStale = 20,

    /// <summary>The market data claims to be observed after the assessment time.</summary>
    MarketDataFromFuture = 21,

    /// <summary>The market data's observation time is not supplied.</summary>
    MissingMarketDataTime = 22,

    /// <summary>The quantity is zero or negative. Direction is the side, never the sign.</summary>
    InvalidQuantity = 23,

    /// <summary>No evaluation price is supplied.</summary>
    MissingPrice = 24,

    /// <summary>The evaluation price is zero or negative.</summary>
    InvalidPrice = 25,

    /// <summary>The proposal targets a different identity from the SecurityId being assessed.</summary>
    SecurityIdentityMismatch = 26,

    /// <summary>The proposal's estimated exposure is not quantity times evaluation price.</summary>
    ExposureInconsistent = 27,

    /// <summary>The side is not Buy or Sell.</summary>
    InvalidSide = 28,

    /// <summary>No configured limit bounds quantity, so no size can be derived. Never "unbounded".</summary>
    NoQuantityConstraint = 29,

    // PAPER-REAL-READINESS-1: strategy risk. Appended only.

    StrategyGrossNotionalExceeded = 30,

    StrategyNetNotionalExceeded = 31,

    StrategyOpenPositionsExceeded = 32,

    StrategySingleSecurityExposureExceeded = 33,

    StrategyDailyNewNotionalExceeded = 34,

    StrategyLiquidityParticipationExceeded = 35,

    /// <summary>A strategy may only sell what it holds: it never consumes another strategy's or a legacy position.</summary>
    StrategySellExceedsStrategyHolding = 36,

    /// <summary>The strategy's exposure could not be read; nothing is assumed.</summary>
    StrategyExposureUnavailable = 37,

    /// <summary>The strategy's currency differs from the order's; no exchange rate is assumed.</summary>
    StrategyCurrencyMismatch = 38,
}

/// <summary>
/// The structured result of one limit check: what was measured, against what, in which unit, and why it
/// did not pass. Every non-passing result is also a <see cref="LimitBreach"/> with the same explanation.
/// </summary>
public sealed record LimitCheckResult(
    LimitKind Kind,
    LimitCheckStatus Status,
    decimal? ObservedValue,
    decimal? LimitValue,
    string Unit,
    RiskReasonCode Reason,
    string Explanation);

/// <summary>
/// The extra facts the newer limit kinds measure - quantity, the evaluation price, the market data's
/// observation time, average daily volume and the target's sector. Every one is optional here; a limit
/// that needs one which is absent is NotEvaluable, never skipped.
/// </summary>
public sealed record LimitOrderContext(
    decimal? Quantity,
    Money? EvaluationPrice,
    DateTime? MarketDataObservedAtUtc,
    decimal? AverageDailyVolume,
    string? Sector);

/// <summary>Every check's structured result, and the verdict they make.</summary>
public sealed record LimitEvaluation(IReadOnlyList<LimitCheckResult> Results, LimitVerdict Verdict);

/// <summary>Collects one structured result per check and the breach each non-passing result implies.</summary>
internal sealed class LimitChecks
{
    private readonly List<LimitCheckResult> _results = [];

    public IReadOnlyList<LimitCheckResult> Results => _results;

    public IEnumerable<LimitBreach> Breaches =>
        _results.Where(r => r.Status != LimitCheckStatus.Pass)
            .Select(r => LimitBreach.Create(r.Kind, r.Explanation, r.Reason, r.Status == LimitCheckStatus.NotEvaluable));

    public void Pass(LimitKind kind, decimal? observed, decimal? limit, string unit) =>
        _results.Add(new LimitCheckResult(kind, LimitCheckStatus.Pass, observed, limit, unit, RiskReasonCode.None, "within the ceiling."));

    public void Fail(LimitKind kind, decimal? observed, decimal? limit, string unit, RiskReasonCode reason, string explanation) =>
        _results.Add(new LimitCheckResult(kind, LimitCheckStatus.Fail, observed, limit, unit, reason, explanation));

    public void NotEvaluable(LimitKind kind, string unit, RiskReasonCode reason, string explanation) =>
        _results.Add(new LimitCheckResult(kind, LimitCheckStatus.NotEvaluable, null, null, unit, reason, explanation));
}
