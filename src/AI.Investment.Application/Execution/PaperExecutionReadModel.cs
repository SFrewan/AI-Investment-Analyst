using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Application.Execution;

public sealed record PaperAccountSummary(
    string AccountId, string Currency, decimal Cash, decimal ReservedCash, decimal PositionsAtCost, decimal Equity,
    decimal RealisedPnLBeforeFees, decimal Fees, decimal RealisedPnLNetOfFees, AccountExecutionState State, bool ReconciliationRequired);

public sealed record OpenPaperOrder(
    Guid OrderIntentId, Guid SecurityId, string DisplayInstrument, string Side, decimal Quantity, decimal FilledQuantity,
    decimal RemainingQuantity, string OrderType, decimal? LimitPrice, string TimeInForce, PaperOrderState State, DateTime CreatedAtUtc);

public sealed record PaperPosition(
    Guid SecurityId, string DisplayInstrument, decimal Quantity, decimal? AverageCost, decimal CostBasis, decimal RealisedPnL, decimal? UnrealisedPnL);

public sealed record RecentPaperFill(string FillId, Guid OrderIntentId, Guid SecurityId, string Side, decimal Quantity, decimal Price, decimal Fees, DateTime FilledAtUtc, string FillPolicy);

public sealed record PaperReconciliationStatus(bool ReconciliationRequired, int OrdersAwaitingReconciliation, IReadOnlyList<Guid> OrderIntentIds);

/// <summary>Everything a dashboard may show about paper execution, with the moment it was projected.</summary>
public sealed record PaperExecutionView(
    DateTime ProjectedAtUtc,
    ExecutionMode ExecutionMode,
    AccountExecutionState ExecutionAccountState,
    KillSwitchState KillSwitchState,
    PaperAccountSummary Account,
    IReadOnlyList<OpenPaperOrder> OpenOrders,
    IReadOnlyList<PaperPosition> Positions,
    IReadOnlyList<RecentPaperFill> RecentFills,
    PaperReconciliationStatus Reconciliation);

/// <summary>
/// The read-only paper execution read model for a future dashboard. A pure projection: it exposes no
/// command, holds no reference to a venue or service, and cannot submit, cancel, modify or approve anything.
/// Unrealised P&amp;L appears only when a valuation mark is supplied.
/// </summary>
public static class PaperExecutionReadModel
{
    public static PaperExecutionView Project(
        PaperAccount account,
        ExecutionMode mode,
        KillSwitchState killSwitch,
        DateTime projectedAtUtc,
        IReadOnlyDictionary<SecurityId, Money>? marks = null,
        int recentFills = 50)
    {
        ArgumentNullException.ThrowIfNull(account);

        var cash = account.Cash.Amount;
        var cost = account.PositionsAtCost.Amount;
        var realised = account.RealisedPnL.Amount;
        var fees = account.Fees.Amount;
        var orders = account.Orders;

        return new PaperExecutionView(
            projectedAtUtc,
            mode,
            account.State,
            killSwitch,
            new PaperAccountSummary(account.AccountId, account.Currency.ToString(), cash, account.ReservedCash.Amount, cost, cash + cost,
                realised, fees, realised - fees, account.State, account.ReconciliationRequired),
            [.. orders.Where(o => o.IsOpen).Select(o => new OpenPaperOrder(
                o.Intent.OrderIntentId, o.Intent.SecurityId.Value, o.Intent.DisplayInstrument, o.Intent.Side.ToString(), o.Intent.Quantity,
                o.FilledQuantity, o.RemainingQuantity, o.Intent.OrderType.ToString(), o.Intent.LimitPrice?.Amount, o.Intent.TimeInForce.ToString(),
                o.State, o.Intent.CreatedAtUtc))],
            [.. account.Positions.Positions.Where(p => p.SecurityId is not null && p.Quantity > 0m).Select(p => new PaperPosition(
                p.SecurityId!.Value.Value, p.Instrument, p.Quantity, p.AverageCost?.Amount, p.CostBasis.Amount, p.RealisedPnL.Amount,
                marks is not null && marks.TryGetValue(p.SecurityId.Value, out var mark) && mark.Currency == p.CostBasis.Currency
                    ? (mark.Amount * p.Quantity) - p.CostBasis.Amount
                    : null))],
            [.. orders.SelectMany(o => o.Fills).OrderByDescending(f => f.FilledAtUtc).ThenByDescending(f => f.FillId, StringComparer.Ordinal)
                .Take(recentFills).Select(f => new RecentPaperFill(f.FillId, f.OrderIntentId, f.SecurityId.Value, f.Side.ToString(), f.Quantity,
                    f.Price.Amount, f.Fees.Amount, f.FilledAtUtc, f.FillPolicyVersion))],
            new PaperReconciliationStatus(account.ReconciliationRequired, orders.Count(o => o.NeedsReconciliation),
                [.. orders.Where(o => o.NeedsReconciliation).Select(o => o.Intent.OrderIntentId)]));
    }
}
