using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Risk;

/// <summary>
/// PAPER-REAL-READINESS-1: one strategy's holding of one SecurityId, from the strategy's own fills and open orders. All
/// amounts are in the strategy's currency. Cost basis is the strategy's average buy price times its net quantity.
/// </summary>
public sealed record StrategyPositionExposure(SecurityId SecurityId, decimal NetQuantity, decimal CostBasis, decimal OpenBuyNotional, decimal OpenSellQuantity);

/// <summary>The summed facts a strategy's exposure is derived from, for one SecurityId. Both exposure sources produce these.</summary>
public sealed record StrategyFillTotals(SecurityId SecurityId, decimal BuyQuantity, decimal BuyNotional, decimal SellQuantity, decimal OpenBuyNotional, decimal OpenSellQuantity);

/// <summary>
/// A strategy's exposure inside one account on one UTC day. It is derived only from orders that carry this StrategyId:
/// legacy orders without a strategy and other strategies' orders never enter it.
/// </summary>
public sealed record StrategyExposure(StrategyId StrategyId, Currency Currency, DateTime DayUtc, IReadOnlyList<StrategyPositionExposure> Positions, decimal DailyNewNotional)
{
    /// <summary>
    /// The one derivation of exposure from summed facts, shared by the database and in-memory sources so both give
    /// the same result. Positions are ordered by SecurityId; a security with no net quantity and no open order is omitted.
    /// </summary>
    public static StrategyExposure From(StrategyId strategyId, Currency currency, DateTime dayUtc, IEnumerable<StrategyFillTotals> totals, decimal dailyNewNotional)
    {
        ArgumentNullException.ThrowIfNull(totals);
        DateRange.EnsureUtc(dayUtc, nameof(dayUtc));

        var positions = totals
            .Select(t =>
            {
                var net = t.BuyQuantity - t.SellQuantity;
                var cost = net > 0m && t.BuyQuantity > 0m ? t.BuyNotional / t.BuyQuantity * net : 0m;

                return new StrategyPositionExposure(t.SecurityId, Canonical(net), Canonical(cost), Canonical(t.OpenBuyNotional), Canonical(t.OpenSellQuantity));
            })
            .Where(p => p.NetQuantity != 0m || p.OpenBuyNotional != 0m || p.OpenSellQuantity != 0m)
            .OrderBy(p => p.SecurityId.Value)
            .ToList();

        return new StrategyExposure(strategyId, currency, dayUtc.Date, positions, Canonical(dailyNewNotional));
    }

    /// <summary>
    /// The value at minimal scale (never rounded): a database numeric sum and an in-memory decimal product of the same facts
    /// can differ only in trailing zeros, and the exposure - and its digest - must not.
    /// </summary>
    private static decimal Canonical(decimal value) => value / 1.0000000000000000000000000000m;

    public StrategyPositionExposure For(SecurityId securityId) =>
        Positions.FirstOrDefault(p => p.SecurityId == securityId) ?? new StrategyPositionExposure(securityId, 0m, 0m, 0m, 0m);

    public decimal GrossNotional => Positions.Sum(p => Math.Abs(p.CostBasis) + p.OpenBuyNotional);

    public decimal NetNotional => Positions.Sum(p => p.CostBasis);

    public int OpenPositions => Positions.Count(p => p.NetQuantity > 0m || p.OpenBuyNotional > 0m);

    public string Digest() => SemanticDigest.Of("strategy-exposure@1",
    [
        "strategy=" + StrategyId,
        "currency=" + Currency.Code,
        "day=" + DayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "dailyNew=" + DailyNewNotional.ToString(CultureInfo.InvariantCulture),
        .. Positions.Select(p => string.Join('|', "position", p.SecurityId, p.NetQuantity.ToString(CultureInfo.InvariantCulture),
            p.CostBasis.ToString(CultureInfo.InvariantCulture), p.OpenBuyNotional.ToString(CultureInfo.InvariantCulture),
            p.OpenSellQuantity.ToString(CultureInfo.InvariantCulture))),
    ]);
}

/// <summary>What strategy risk is evaluated against: the registered definition and the strategy's measured exposure.</summary>
public sealed record StrategyRiskInput(StrategyDefinition Strategy, StrategyExposure Exposure)
{
    public string Digest() => SemanticDigest.Of("strategy-risk-input@1",
    [
        "strategy=" + Strategy.StrategyId,
        "key=" + Strategy.StrategyKey + "@" + Strategy.Version.ToString(CultureInfo.InvariantCulture),
        "policy=" + Strategy.RiskPolicyReference,
        "currency=" + Strategy.Currency.Code,
        .. Strategy.Limits.Lines(),
        "exposure=" + Exposure.Digest(),
    ]);
}

/// <summary>
/// PAPER-REAL-READINESS-1: the per-strategy limits (the RK-1 deferred per-strategy cap). Deterministic and pure. A
/// strategy limit is an addition to the account and global limits, never a replacement: the assessment combines both
/// under the one RK-1 rule (Fail &gt; NotEvaluable &gt; Accepted). An unconfigured core limit is NotEvaluable, never
/// unlimited.
/// </summary>
public static class StrategyRiskEvaluator
{
    /// <summary>The limits every strategy order is evaluated against. Net notional and liquidity participation are optional.</summary>
    public static IReadOnlyList<LimitKind> CoreKinds { get; } =
        [LimitKind.StrategyMaxGrossNotional, LimitKind.StrategyMaxOpenPositions, LimitKind.StrategyMaxSingleSecurityExposure, LimitKind.StrategyMaxDailyNewNotional];

    public static IReadOnlyList<LimitCheckResult> Evaluate(StrategyRiskInput input, SecurityId securityId, RiskSide side, decimal quantity, Money price, decimal? averageDailyVolume)
    {
        ArgumentNullException.ThrowIfNull(input);
        var strategy = input.Strategy;
        var exposure = input.Exposure;
        var money = "money:" + strategy.Currency;

        if (exposure.StrategyId != strategy.StrategyId)
        {
            return [Precondition(LimitCheckStatus.NotEvaluable, RiskReasonCode.StrategyExposureUnavailable, "the measured exposure belongs to another strategy.")];
        }

        if (price.Currency != strategy.Currency || exposure.Currency != strategy.Currency)
        {
            return [Precondition(LimitCheckStatus.NotEvaluable, RiskReasonCode.StrategyCurrencyMismatch,
                $"the order is priced in {price.Currency} and the strategy is in {strategy.Currency}; no exchange rate is assumed.")];
        }

        var results = new List<LimitCheckResult>();
        var notional = quantity * price.Amount;
        var held = exposure.For(securityId);
        var limits = strategy.Limits;

        if (side == RiskSide.Sell)
        {
            var sellable = held.NetQuantity - held.OpenSellQuantity;

            if (quantity > sellable)
            {
                results.Add(Precondition(LimitCheckStatus.Fail, RiskReasonCode.StrategySellExceedsStrategyHolding,
                    string.Create(CultureInfo.InvariantCulture,
                        $"the strategy holds {sellable} of this SecurityId free to sell; a strategy never sells another strategy's or a legacy position.")));
            }

            // A sell within the strategy's own holding reduces every exposure measure; it cannot breach them.
            foreach (var kind in CoreKinds.Append(LimitKind.StrategyMaxNetNotional).Where(k => Configured(limits, k)))
            {
                results.Add(new LimitCheckResult(kind, LimitCheckStatus.Pass, null, Ceiling(limits, kind), kind == LimitKind.StrategyMaxOpenPositions ? "positions" : money,
                    RiskReasonCode.None, "a sell within the strategy's own holding reduces this exposure."));
            }
        }
        else
        {
            var newSecurity = held.NetQuantity <= 0m && held.OpenBuyNotional <= 0m;
            Check(results, limits.MaxGrossNotional, LimitKind.StrategyMaxGrossNotional, exposure.GrossNotional + notional, money, RiskReasonCode.StrategyGrossNotionalExceeded, required: true);
            Check(results, limits.MaxNetNotional, LimitKind.StrategyMaxNetNotional, Math.Abs(exposure.NetNotional + notional), money, RiskReasonCode.StrategyNetNotionalExceeded, required: false);
            Check(results, limits.MaxOpenPositions, LimitKind.StrategyMaxOpenPositions, exposure.OpenPositions + (newSecurity ? 1 : 0), "positions", RiskReasonCode.StrategyOpenPositionsExceeded, required: true);
            Check(results, limits.MaxSingleSecurityExposure, LimitKind.StrategyMaxSingleSecurityExposure, held.CostBasis + held.OpenBuyNotional + notional, money,
                RiskReasonCode.StrategySingleSecurityExposureExceeded, required: true);
            Check(results, limits.MaxDailyNewNotional, LimitKind.StrategyMaxDailyNewNotional, exposure.DailyNewNotional + notional, money, RiskReasonCode.StrategyDailyNewNotionalExceeded, required: true);
        }

        if (limits.MaxLiquidityParticipation is { } cap)
        {
            if (averageDailyVolume is not > 0m)
            {
                results.Add(new LimitCheckResult(LimitKind.StrategyMaxLiquidityParticipation, LimitCheckStatus.NotEvaluable, null, cap, "fraction",
                    RiskReasonCode.MissingLiquidityInput, "no average daily volume was supplied; participation is not assumed."));
            }
            else
            {
                Check(results, cap, LimitKind.StrategyMaxLiquidityParticipation, quantity / averageDailyVolume.Value, "fraction", RiskReasonCode.StrategyLiquidityParticipationExceeded, required: false);
            }
        }

        return results;
    }

    private static void Check(List<LimitCheckResult> results, decimal? ceiling, LimitKind kind, decimal observed, string unit, RiskReasonCode reason, bool required)
    {
        if (ceiling is not { } limit)
        {
            if (required)
            {
                results.Add(new LimitCheckResult(kind, LimitCheckStatus.NotEvaluable, observed, null, unit, RiskReasonCode.LimitConfigurationMissing,
                    $"the strategy has no {kind} limit configured; it is not assumed to be unlimited."));
            }

            return;
        }

        results.Add(observed > limit
            ? new LimitCheckResult(kind, LimitCheckStatus.Fail, observed, limit, unit, reason,
                string.Create(CultureInfo.InvariantCulture, $"the strategy's {kind} would be {observed}, above its ceiling of {limit}."))
            : new LimitCheckResult(kind, LimitCheckStatus.Pass, observed, limit, unit, RiskReasonCode.None, "within the strategy's ceiling."));
    }

    private static void Check(List<LimitCheckResult> results, int? ceiling, LimitKind kind, int observed, string unit, RiskReasonCode reason, bool required) =>
        Check(results, ceiling is { } c ? c : null, kind, (decimal)observed, unit, reason, required);

    private static bool Configured(StrategyLimits limits, LimitKind kind) => Ceiling(limits, kind) is not null;

    private static decimal? Ceiling(StrategyLimits limits, LimitKind kind) => kind switch
    {
        LimitKind.StrategyMaxGrossNotional => limits.MaxGrossNotional,
        LimitKind.StrategyMaxNetNotional => limits.MaxNetNotional,
        LimitKind.StrategyMaxOpenPositions => limits.MaxOpenPositions,
        LimitKind.StrategyMaxSingleSecurityExposure => limits.MaxSingleSecurityExposure,
        LimitKind.StrategyMaxDailyNewNotional => limits.MaxDailyNewNotional,
        LimitKind.StrategyMaxLiquidityParticipation => limits.MaxLiquidityParticipation,
        _ => null,
    };

    private static LimitCheckResult Precondition(LimitCheckStatus status, RiskReasonCode reason, string explanation) =>
        new(LimitKind.Unknown, status, null, null, string.Empty, reason, explanation);
}
