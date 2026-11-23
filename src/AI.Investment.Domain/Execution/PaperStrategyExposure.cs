using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>
/// PAPER-REAL-READINESS-1: a strategy's exposure from the orders an account holds in memory. It sums exactly what the
/// database source sums (fill quantity and fill-price notional per side, open orders' remaining quantity, the day's buy
/// commitments at reservation price) and derives exposure through the one shared <see cref="StrategyExposure.From"/>.
/// Only correct for an account whose full order history is in memory; a bounded (resumed) account must use the database
/// source.
/// </summary>
public static class PaperStrategyExposure
{
    public static StrategyExposure FromOrders(IEnumerable<PaperOrder> orders, StrategyId strategyId, Currency currency, DateTime dayUtc)
    {
        ArgumentNullException.ThrowIfNull(orders);
        var day = dayUtc.Date;
        var mine = orders.Where(o => o.Intent.StrategyId == strategyId).ToList();

        var totals = mine
            .GroupBy(o => o.Intent.SecurityId)
            .Select(g => new StrategyFillTotals(
                g.Key,
                g.Where(o => o.Intent.Side == RiskSide.Buy).SelectMany(o => o.Fills).Sum(f => f.Quantity),
                g.Where(o => o.Intent.Side == RiskSide.Buy).SelectMany(o => o.Fills).Sum(f => f.Quantity * f.Price.Amount),
                g.Where(o => o.Intent.Side == RiskSide.Sell).SelectMany(o => o.Fills).Sum(f => f.Quantity),
                g.Where(o => o.Intent.Side == RiskSide.Buy && !o.IsSettled).Sum(o => o.RemainingQuantity * o.ReservationPrice.Amount),
                g.Where(o => o.Intent.Side == RiskSide.Sell && !o.IsSettled).Sum(o => o.RemainingQuantity)));

        var dailyNew = mine
            .Where(o => o.Intent.Side == RiskSide.Buy && o.Intent.CreatedAtUtc >= day && o.Intent.CreatedAtUtc < day.AddDays(1))
            .Sum(o => o.Intent.Quantity * o.ReservationPrice.Amount);

        return StrategyExposure.From(strategyId, currency, day, totals, dailyNew);
    }
}
