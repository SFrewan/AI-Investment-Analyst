using AI.Investment.Domain.Limits;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Risk;

/// <summary>Whether sizing produced a size.</summary>
public enum RiskSizingStatus
{
    /// <summary>Never valid on a completed analysis.</summary>
    Unknown = 0,

    /// <summary>A maximum was derived from the active limits.</summary>
    Sized = 1,

    /// <summary>A required input or limit was missing or unmeasurable. No size is offered.</summary>
    NotEvaluable = 2,
}

/// <summary>
/// The largest quantity every applicable limit allows, and which limit binds. Analysis only: it creates
/// no order, mutates nothing and approves nothing.
/// </summary>
public sealed record RiskSizingResult(
    RiskSizingStatus Status,
    decimal? MaximumAllowedQuantity,
    Money? MaximumAllowedNotional,
    LimitKind? BindingConstraint,
    RiskReasonCode Reason);

/// <summary>
/// Position sizing as analysis (master architecture §9.4): the final size is the minimum over every
/// applicable limit, floored to the policy's quantity increment, with the binding constraint named. A
/// sizing model that could exceed a limit would be a model with policy authority, so this one can only
/// lower a size.
/// </summary>
public static class RiskSizing
{
    private static readonly LimitKind[] QuantityGates =
    [
        LimitKind.MaxPositionSize, LimitKind.MaxTotalExposure, LimitKind.MaxConcentration,
        LimitKind.MaxDailyGrossNotional, LimitKind.MaxSectorExposure, LimitKind.MaxLiquidityParticipation,
    ];

    /// <summary>Always false. Sizing cannot create an order or route execution.</summary>
    public static bool CanExecute => false;

    public static RiskSizingResult Analyse(RiskAssessmentRequest request, RiskPolicy policy, DateTime evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        DateRange.EnsureUtc(evaluatedAtUtc, nameof(evaluatedAtUtc));

        // The request's own quantity is not checked: sizing asks how much, not whether this much.
        if (RiskAssessor.Preconditions(request, policy, checkQuantity: false).FirstOrDefault() is { } invalid)
        {
            return NotEvaluable(invalid.Reason);
        }

        if (policy.Limits.RefusesEverything)
        {
            return NotEvaluable(RiskReasonCode.LimitConfigurationUnreadable);
        }

        var price = request.EvaluationPrice!;
        var snapshot = request.Portfolio.ToExposureSnapshot();
        var capability = request.Proposal.Capability;

        if (policy.RequiredKinds.FirstOrDefault(k => !Configured(policy.Limits, k, capability)) is var missing && missing != LimitKind.Unknown)
        {
            return NotEvaluable(RiskReasonCode.LimitConfigurationMissing);
        }

        // The gates that do not depend on quantity: a failure sizes to zero, an unmeasurable one is not evaluable.
        var gates = LimitEngine.EvaluateDetailed(
                request.Proposal, snapshot, policy.Limits, evaluatedAtUtc,
                new LimitOrderContext(request.Quantity, price, request.MarketDataObservedAtUtc, request.AverageDailyVolume, request.Sector))
            .Results.Where(r => !QuantityGates.Contains(r.Kind)).ToList();

        if (gates.FirstOrDefault(r => r.Status == LimitCheckStatus.Fail) is { } failed)
        {
            return new RiskSizingResult(RiskSizingStatus.Sized, 0m, Money.Zero(price.Currency), failed.Kind, failed.Reason);
        }

        if (gates.FirstOrDefault(r => r.Status != LimitCheckStatus.Pass) is { } unmeasured)
        {
            return NotEvaluable(unmeasured.Reason);
        }

        var caps = new List<(LimitKind Kind, decimal Quantity)>();

        foreach (var kind in QuantityGates.Where(k => Configured(policy.Limits, k, capability)))
        {
            var limit = policy.Limits.For(kind, capability)!;

            if (Cap(kind, limit, request, snapshot, price) is not { } cap)
            {
                return NotEvaluable(Reason(kind));
            }

            caps.Add((kind, cap));
        }

        if (caps.Count == 0)
        {
            return NotEvaluable(RiskReasonCode.NoQuantityConstraint);
        }

        var binding = caps.OrderBy(c => c.Quantity).ThenBy(c => c.Kind).First();
        var floored = Math.Floor(Math.Max(binding.Quantity, 0m) / policy.QuantityIncrement) * policy.QuantityIncrement;

        return new RiskSizingResult(RiskSizingStatus.Sized, floored, Money.Create(floored * price.Amount, price.Currency), binding.Kind, RiskReasonCode.None);
    }

    /// <summary>The largest quantity one limit allows, or null when it cannot be measured.</summary>
    private static decimal? Cap(LimitKind kind, Limit limit, RiskAssessmentRequest request, ExposureSnapshot snapshot, Money price)
    {
        var equity = snapshot.CurrentEquity;
        var key = RiskPortfolioSnapshot.Key(request.SecurityId);

        switch (kind)
        {
            case LimitKind.MaxPositionSize when limit.Amount is { } ceiling && ceiling.Currency == price.Currency:
                return ceiling.Amount / price.Amount;

            case LimitKind.MaxTotalExposure when limit.Amount is { } ceiling && ceiling.Currency == price.Currency:
                return (ceiling.Amount - snapshot.TotalExposure.Amount) / price.Amount;

            case LimitKind.MaxDailyGrossNotional when limit.Amount is { } ceiling && ceiling.Currency == price.Currency && snapshot.GrossNotionalToday is { } today:
                return (ceiling.Amount - today.Amount) / price.Amount;

            case LimitKind.MaxConcentration when limit.Ratio is { } ratio && equity.IsPositive:
                return ((ratio.Ratio * equity.Amount) - snapshot.ExposureTo(key).Amount) / price.Amount;

            case LimitKind.MaxSectorExposure when limit.Ratio is { } ratio && equity.IsPositive && request.Sector is { Length: > 0 } sector && snapshot.EverySectorKnown:
                return ((ratio.Ratio * equity.Amount) - snapshot.ExposureToSector(sector).Amount) / price.Amount;

            case LimitKind.MaxLiquidityParticipation when limit.Ratio is { } ratio && request.AverageDailyVolume is > 0m and var volume:
                return ratio.Ratio * volume;

            default:
                return null;
        }
    }

    private static RiskReasonCode Reason(LimitKind kind) => kind switch
    {
        LimitKind.MaxDailyGrossNotional => RiskReasonCode.DailyActivityUnavailable,
        LimitKind.MaxSectorExposure => RiskReasonCode.MissingSector,
        LimitKind.MaxLiquidityParticipation => RiskReasonCode.MissingLiquidityInput,
        LimitKind.MaxConcentration => RiskReasonCode.MissingPortfolioNav,
        _ => RiskReasonCode.CurrencyMismatch,
    };

    private static bool Configured(LimitSet limits, LimitKind kind, AI.Investment.Domain.Enums.Capability capability) =>
        kind == LimitKind.InstrumentAllowList ? limits.RestrictsInstruments : limits.For(kind, capability) is not null;

    private static RiskSizingResult NotEvaluable(RiskReasonCode reason) => new(RiskSizingStatus.NotEvaluable, null, null, null, reason);
}
