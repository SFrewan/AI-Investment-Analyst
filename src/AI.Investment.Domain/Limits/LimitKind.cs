namespace AI.Investment.Domain.Limits;

/// <summary>
/// The kinds of ceiling the limit engine enforces before anything executes.
/// </summary>
/// <remarks>
/// <see cref="Unknown"/> is zero and is never a configurable limit. A limit whose kind was never set
/// would otherwise be silently interpreted as whichever kind happened to be first, which is the sort
/// of defect that only shows up when the limit fails to stop something.
/// </remarks>
public enum LimitKind
{
    /// <summary>Never valid on a configured limit.</summary>
    Unknown = 0,

    /// <summary>The largest exposure a single action may create.</summary>
    MaxPositionSize = 1,

    /// <summary>The largest total exposure across everything currently open.</summary>
    MaxTotalExposure = 2,

    /// <summary>The most that may be lost in one day before everything stops.</summary>
    MaxDailyLoss = 3,

    /// <summary>The largest fall from peak equity that may be tolerated.</summary>
    MaxDrawdown = 4,

    /// <summary>How many actions one capability may take in a day.</summary>
    MaxActionsPerCapabilityPerDay = 5,

    /// <summary>How much one operating cycle may spend on providers and models.</summary>
    MaxCostPerCycle = 6,

    /// <summary>The share of total exposure any single instrument may represent.</summary>
    MaxConcentration = 7,

    /// <summary>How long to stand down after a realised loss.</summary>
    CooldownAfterLoss = 8,

    /// <summary>Only instruments on the list may be acted on.</summary>
    InstrumentAllowList = 9,

    // RK-1 (master architecture §9.3, §19, §23 gate 11). Appended only; the values above never move.

    /// <summary>The largest gross notional - buys and sells both counted, never netted - in one UTC day.</summary>
    MaxDailyGrossNotional = 10,

    /// <summary>The share of equity any single sector may represent.</summary>
    MaxSectorExposure = 11,

    /// <summary>The largest share of a security's average daily volume one action may trade.</summary>
    MaxLiquidityParticipation = 12,

    /// <summary>How old the market data an action is evaluated on may be.</summary>
    MaxMarketDataAge = 13,

    // PAPER-REAL-READINESS-1: per-strategy limits, evaluated by StrategyRiskEvaluator over the strategy's own exposure
    // (never by LimitEngine, never by a display name). Appended only.

    /// <summary>The strategy's gross notional at cost, open buy orders included, after the order.</summary>
    StrategyMaxGrossNotional = 14,

    /// <summary>The absolute net notional of the strategy at cost after the order.</summary>
    StrategyMaxNetNotional = 15,

    /// <summary>How many securities the strategy may hold a position in after the order.</summary>
    StrategyMaxOpenPositions = 16,

    /// <summary>The strategy's exposure to one SecurityId at cost, open buy orders included, after the order.</summary>
    StrategyMaxSingleSecurityExposure = 17,

    /// <summary>The buy notional the strategy may commit in one UTC day, this order included.</summary>
    StrategyMaxDailyNewNotional = 18,

    /// <summary>The share of a security's average daily volume one strategy order may trade.</summary>
    StrategyMaxLiquidityParticipation = 19,
}
