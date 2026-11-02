using System.Globalization;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Limits;

/// <summary>
/// The pre-execution ceilings, evaluated in code before anything is allowed to happen.
/// </summary>
/// <remarks>
/// <para>
/// A pure function of the proposal, the current exposure and the configured limits. That shape is
/// the point: these checks are the ones standing between a defect and a loss, so they are held to
/// the highest test bar in the solution, and a function with no dependencies is one that can
/// actually be tested exhaustively rather than approximately.
/// </para>
/// <para>
/// <strong>It reports every breach, not the first.</strong> A proposal stopped by three ceilings at
/// once needs a different response from one that overshot a single limit marginally, and only the
/// full list distinguishes them.
/// </para>
/// <para>
/// <strong>A currency mismatch is a breach, not something to skip.</strong> A limit configured in a
/// currency the proposal does not use cannot be compared, and the safe reading of "cannot compare"
/// is "refuse" - the alternative is a ceiling that silently never binds.
/// </para>
/// <para>
/// <strong>RK-1: every check also leaves a structured result</strong> - Pass, Fail or NotEvaluable,
/// with the observed and limit values and a typed reason - through <see cref="EvaluateDetailed"/>. The
/// verdict is derived from those results and is exactly what it was before: every Fail and every
/// NotEvaluable is a breach. A limit nobody configured still produces no result, as it always has.
/// </para>
/// </remarks>
public static class LimitEngine
{
    private const string Ratio = "ratio";

    private const string Count = "count";

    private const string Duration = "duration-seconds";

    private const string AllowList = "allow-list";

    public static LimitVerdict Evaluate(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        DateTime nowUtc) =>
        EvaluateDetailed(proposal, snapshot, limits, nowUtc, order: null).Verdict;

    /// <summary>
    /// Every configured check's structured result and the verdict they make. <paramref name="order"/>
    /// supplies the facts the RK-1 kinds measure; a configured RK-1 limit without them is NotEvaluable.
    /// </summary>
    public static LimitEvaluation EvaluateDetailed(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        DateTime nowUtc,
        LimitOrderContext? order)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(limits);
        DateRange.EnsureUtc(nowUtc, nameof(nowUtc));

        var checks = new LimitChecks();

        if (limits.RefusesEverything)
        {
            checks.NotEvaluable(
                LimitKind.Unknown,
                string.Empty,
                RiskReasonCode.LimitConfigurationUnreadable,
                "the configured limits could not be read, so nothing is permitted. A system that " +
                "cannot determine its own ceilings must not act.");

            return new LimitEvaluation(checks.Results, LimitVerdict.Refused(checks.Breaches));
        }

        CheckInstrument(proposal, limits, checks);
        CheckPositionSize(proposal, limits, checks);
        CheckTotalExposure(proposal, snapshot, limits, checks);
        CheckDailyLoss(snapshot, limits, proposal, checks);
        CheckDrawdown(snapshot, limits, proposal, checks);
        CheckActionCount(proposal, snapshot, limits, checks);
        CheckCycleCost(proposal, snapshot, limits, checks);
        CheckConcentration(proposal, snapshot, limits, checks);
        CheckCooldown(snapshot, limits, proposal, nowUtc, checks);
        CheckDailyGrossNotional(proposal, snapshot, limits, checks);
        CheckSectorExposure(proposal, snapshot, limits, order, checks);
        CheckLiquidity(proposal, limits, order, checks);
        CheckMarketDataAge(proposal, limits, order, nowUtc, checks);

        return new LimitEvaluation(checks.Results, LimitVerdict.Refused(checks.Breaches));
    }

    private static void CheckInstrument(ActionProposal proposal, LimitSet limits, LimitChecks checks)
    {
        if (!limits.RestrictsInstruments)
        {
            return;
        }

        if (limits.Allows(proposal.Target.Identifier))
        {
            checks.Pass(LimitKind.InstrumentAllowList, null, null, AllowList);

            return;
        }

        checks.Fail(
            LimitKind.InstrumentAllowList, null, null, AllowList, RiskReasonCode.InstrumentNotAllowed,
            $"'{proposal.Target}' is not on the instrument allow-list.");
    }

    private static void CheckPositionSize(ActionProposal proposal, LimitSet limits, LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxPositionSize, proposal.Capability) is not { Amount: { } ceiling })
        {
            return;
        }

        var exposure = proposal.Economics.EstimatedExposure;

        if (Mismatched(ceiling, exposure, LimitKind.MaxPositionSize, checks))
        {
            return;
        }

        if (exposure.IsGreaterThan(ceiling))
        {
            checks.Fail(
                LimitKind.MaxPositionSize, exposure.Amount, ceiling.Amount, Unit(ceiling), RiskReasonCode.OrderNotionalLimitExceeded,
                $"exposure of {exposure} exceeds the {ceiling} ceiling for a single action.");

            return;
        }

        checks.Pass(LimitKind.MaxPositionSize, exposure.Amount, ceiling.Amount, Unit(ceiling));
    }

    private static void CheckTotalExposure(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxTotalExposure, proposal.Capability) is not { Amount: { } ceiling })
        {
            return;
        }

        var exposure = proposal.Economics.EstimatedExposure;

        if (Mismatched(ceiling, exposure, LimitKind.MaxTotalExposure, checks) ||
            Mismatched(ceiling, snapshot.TotalExposure, LimitKind.MaxTotalExposure, checks))
        {
            return;
        }

        var projected = snapshot.TotalExposure.Add(exposure);

        if (projected.IsGreaterThan(ceiling))
        {
            checks.Fail(
                LimitKind.MaxTotalExposure, projected.Amount, ceiling.Amount, Unit(ceiling), RiskReasonCode.TotalExposureLimitExceeded,
                $"total exposure would reach {projected}, above the {ceiling} ceiling.");

            return;
        }

        checks.Pass(LimitKind.MaxTotalExposure, projected.Amount, ceiling.Amount, Unit(ceiling));
    }

    private static void CheckDailyLoss(
        ExposureSnapshot snapshot,
        LimitSet limits,
        ActionProposal proposal,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxDailyLoss, proposal.Capability) is not { Amount: { } ceiling })
        {
            return;
        }

        if (Mismatched(ceiling, snapshot.RealisedLossToday, LimitKind.MaxDailyLoss, checks))
        {
            return;
        }

        // At or above, not merely above. A ceiling reached exactly has been reached.
        if (!ceiling.IsGreaterThan(snapshot.RealisedLossToday))
        {
            checks.Fail(
                LimitKind.MaxDailyLoss, snapshot.RealisedLossToday.Amount, ceiling.Amount, Unit(ceiling), RiskReasonCode.DailyLossLimitReached,
                $"{snapshot.RealisedLossToday} has already been lost today against a {ceiling} ceiling.");

            return;
        }

        checks.Pass(LimitKind.MaxDailyLoss, snapshot.RealisedLossToday.Amount, ceiling.Amount, Unit(ceiling));
    }

    private static void CheckDrawdown(
        ExposureSnapshot snapshot,
        LimitSet limits,
        ActionProposal proposal,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxDrawdown, proposal.Capability) is not { Amount: { } ceiling })
        {
            return;
        }

        var drawdown = snapshot.Drawdown;

        if (Mismatched(ceiling, drawdown, LimitKind.MaxDrawdown, checks))
        {
            return;
        }

        if (!ceiling.IsGreaterThan(drawdown))
        {
            checks.Fail(
                LimitKind.MaxDrawdown, drawdown.Amount, ceiling.Amount, Unit(ceiling), RiskReasonCode.DrawdownLimitReached,
                $"drawdown of {drawdown} has reached the {ceiling} ceiling.");

            return;
        }

        checks.Pass(LimitKind.MaxDrawdown, drawdown.Amount, ceiling.Amount, Unit(ceiling));
    }

    private static void CheckActionCount(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxActionsPerCapabilityPerDay, proposal.Capability) is not { Count: { } ceiling })
        {
            return;
        }

        var taken = snapshot.ActionsToday(proposal.Capability);

        if (taken >= ceiling)
        {
            checks.Fail(
                LimitKind.MaxActionsPerCapabilityPerDay, taken, ceiling, Count, RiskReasonCode.ActionCountLimitReached,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{taken} {proposal.Capability} actions have been taken today against a ceiling of {ceiling}."));

            return;
        }

        checks.Pass(LimitKind.MaxActionsPerCapabilityPerDay, taken, ceiling, Count);
    }

    private static void CheckCycleCost(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxCostPerCycle, proposal.Capability) is not { Amount: { } ceiling })
        {
            return;
        }

        var cost = proposal.Economics.EstimatedCost;

        if (Mismatched(ceiling, cost, LimitKind.MaxCostPerCycle, checks) ||
            Mismatched(ceiling, snapshot.CycleCost, LimitKind.MaxCostPerCycle, checks))
        {
            return;
        }

        var projected = snapshot.CycleCost.Add(cost);

        if (projected.IsGreaterThan(ceiling))
        {
            checks.Fail(
                LimitKind.MaxCostPerCycle, projected.Amount, ceiling.Amount, Unit(ceiling), RiskReasonCode.CycleCostLimitExceeded,
                $"this cycle would spend {projected}, above the {ceiling} ceiling.");

            return;
        }

        checks.Pass(LimitKind.MaxCostPerCycle, projected.Amount, ceiling.Amount, Unit(ceiling));
    }

    /// <summary>
    /// Refuses a position that would be too large a share of the book.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Measured against equity, not against total exposure.</strong> Against exposure the
    /// first position in a flat book is always a hundred per cent of it, so any concentration
    /// ceiling below one would refuse every opening trade forever - a limit that cannot be
    /// satisfied is an off switch wearing a ceiling's name, and the failure would look like a
    /// correctly working control.
    /// </para>
    /// <para>
    /// A book with no equity is refused rather than divided by: a share of nothing is not a
    /// number, and the fail-closed reading of "cannot be measured" is "not permitted".
    /// </para>
    /// </remarks>
    private static void CheckConcentration(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxConcentration, proposal.Capability) is not { Ratio: { } ceiling })
        {
            return;
        }

        var exposure = proposal.Economics.EstimatedExposure;

        if (exposure.IsZero)
        {
            checks.Pass(LimitKind.MaxConcentration, null, ceiling.Ratio, Ratio);

            return;
        }

        var equity = snapshot.CurrentEquity;

        if (Mismatched(equity, exposure, LimitKind.MaxConcentration, checks))
        {
            return;
        }

        if (!equity.IsPositive)
        {
            checks.NotEvaluable(
                LimitKind.MaxConcentration, Ratio, RiskReasonCode.MissingPortfolioNav,
                "concentration cannot be measured against a book holding no equity, and a share " +
                "that cannot be measured is refused rather than assumed to be within the ceiling.");

            return;
        }

        var instrument = snapshot.ExposureTo(proposal.Target.Identifier).Add(exposure);
        var share = instrument.Amount / equity.Amount;

        if (share > ceiling.Ratio)
        {
            checks.Fail(
                LimitKind.MaxConcentration, share, ceiling.Ratio, Ratio, RiskReasonCode.ConcentrationLimitExceeded,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"'{proposal.Target}' would hold {share:0.###} of equity, above {ceiling}."));

            return;
        }

        checks.Pass(LimitKind.MaxConcentration, share, ceiling.Ratio, Ratio);
    }

    private static void CheckCooldown(
        ExposureSnapshot snapshot,
        LimitSet limits,
        ActionProposal proposal,
        DateTime nowUtc,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.CooldownAfterLoss, proposal.Capability) is not { Duration: { } cooldown })
        {
            return;
        }

        if (snapshot.LastRealisedLossAtUtc is not { } lastLoss)
        {
            checks.Pass(LimitKind.CooldownAfterLoss, null, (decimal)cooldown.TotalSeconds, Duration);

            return;
        }

        var elapsed = nowUtc - lastLoss;

        if (elapsed < cooldown)
        {
            checks.Fail(
                LimitKind.CooldownAfterLoss, (decimal)elapsed.TotalSeconds, (decimal)cooldown.TotalSeconds, Duration, RiskReasonCode.CooldownActive,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"only {elapsed} has passed since the last realised loss, against a {cooldown} cooldown."));

            return;
        }

        checks.Pass(LimitKind.CooldownAfterLoss, (decimal)elapsed.TotalSeconds, (decimal)cooldown.TotalSeconds, Duration);
    }

    /// <summary>
    /// RK-1, §23 gate 11 "per-day": today's gross notional plus this action's exposure, against the
    /// ceiling. Gross means buys and sells both counted, never netted. The day is the UTC day of the
    /// snapshot that supplied the prior activity; without that activity the total cannot be measured.
    /// </summary>
    private static void CheckDailyGrossNotional(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxDailyGrossNotional, proposal.Capability) is not { Amount: { } ceiling })
        {
            return;
        }

        if (snapshot.GrossNotionalToday is not { } today)
        {
            checks.NotEvaluable(
                LimitKind.MaxDailyGrossNotional, Unit(ceiling), RiskReasonCode.DailyActivityUnavailable,
                "today's prior gross notional was not supplied, so the daily total cannot be measured and is refused.");

            return;
        }

        var exposure = proposal.Economics.EstimatedExposure;

        if (Mismatched(ceiling, exposure, LimitKind.MaxDailyGrossNotional, checks) ||
            Mismatched(ceiling, today, LimitKind.MaxDailyGrossNotional, checks))
        {
            return;
        }

        var projected = today.Add(exposure);

        if (projected.IsGreaterThan(ceiling))
        {
            checks.Fail(
                LimitKind.MaxDailyGrossNotional, projected.Amount, ceiling.Amount, Unit(ceiling), RiskReasonCode.DailyGrossNotionalLimitExceeded,
                $"today's gross notional would reach {projected}, above the {ceiling} ceiling.");

            return;
        }

        checks.Pass(LimitKind.MaxDailyGrossNotional, projected.Amount, ceiling.Amount, Unit(ceiling));
    }

    /// <summary>
    /// RK-1, §9.3 sector exposure: the target sector's exposure plus this action's, as a share of
    /// equity. Needs the target's sector and a sector for every held position.
    /// </summary>
    private static void CheckSectorExposure(
        ActionProposal proposal,
        ExposureSnapshot snapshot,
        LimitSet limits,
        LimitOrderContext? order,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxSectorExposure, proposal.Capability) is not { Ratio: { } ceiling })
        {
            return;
        }

        if (order?.Sector is not { Length: > 0 } sector || !snapshot.EverySectorKnown)
        {
            checks.NotEvaluable(
                LimitKind.MaxSectorExposure, Ratio, RiskReasonCode.MissingSector,
                "the target's sector, or a held position's sector, was not supplied, so sector exposure cannot be measured and is refused.");

            return;
        }

        var exposure = proposal.Economics.EstimatedExposure;
        var equity = snapshot.CurrentEquity;

        if (Mismatched(equity, exposure, LimitKind.MaxSectorExposure, checks))
        {
            return;
        }

        if (!equity.IsPositive)
        {
            checks.NotEvaluable(
                LimitKind.MaxSectorExposure, Ratio, RiskReasonCode.MissingPortfolioNav,
                "sector exposure cannot be measured against a book holding no equity, and is refused.");

            return;
        }

        var share = snapshot.ExposureToSector(sector).Add(exposure).Amount / equity.Amount;

        if (share > ceiling.Ratio)
        {
            checks.Fail(
                LimitKind.MaxSectorExposure, share, ceiling.Ratio, Ratio, RiskReasonCode.SectorExposureLimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"sector '{sector}' would hold {share:0.###} of equity, above {ceiling}."));

            return;
        }

        checks.Pass(LimitKind.MaxSectorExposure, share, ceiling.Ratio, Ratio);
    }

    /// <summary>RK-1, §9.3 liquidity: the action's quantity as a share of the security's average daily volume.</summary>
    private static void CheckLiquidity(
        ActionProposal proposal,
        LimitSet limits,
        LimitOrderContext? order,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxLiquidityParticipation, proposal.Capability) is not { Ratio: { } ceiling })
        {
            return;
        }

        if (order is not { Quantity: > 0m and var quantity, AverageDailyVolume: > 0m and var volume })
        {
            checks.NotEvaluable(
                LimitKind.MaxLiquidityParticipation, Ratio, RiskReasonCode.MissingLiquidityInput,
                "the quantity or a positive average daily volume was not supplied, so participation cannot be measured and is refused.");

            return;
        }

        var participation = quantity / volume;

        if (participation > ceiling.Ratio)
        {
            checks.Fail(
                LimitKind.MaxLiquidityParticipation, participation, ceiling.Ratio, Ratio, RiskReasonCode.LiquidityLimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"the action would trade {participation:0.####} of average daily volume, above {ceiling}."));

            return;
        }

        checks.Pass(LimitKind.MaxLiquidityParticipation, participation, ceiling.Ratio, Ratio);
    }

    /// <summary>
    /// RK-1, §19 stale data: the market data's age at the assessment instant. Exactly the maximum
    /// passes; older fails; data claiming to be from the future is an invalid chronology.
    /// </summary>
    private static void CheckMarketDataAge(
        ActionProposal proposal,
        LimitSet limits,
        LimitOrderContext? order,
        DateTime nowUtc,
        LimitChecks checks)
    {
        if (limits.For(LimitKind.MaxMarketDataAge, proposal.Capability) is not { Duration: { } maximum })
        {
            return;
        }

        if (order?.MarketDataObservedAtUtc is not { } observed)
        {
            checks.NotEvaluable(
                LimitKind.MaxMarketDataAge, Duration, RiskReasonCode.MissingMarketDataTime,
                "the market data's observation time was not supplied, so its age cannot be measured and it is refused.");

            return;
        }

        if (observed > nowUtc)
        {
            checks.NotEvaluable(
                LimitKind.MaxMarketDataAge, Duration, RiskReasonCode.MarketDataFromFuture,
                string.Create(CultureInfo.InvariantCulture, $"the market data claims to be observed at {observed:O}, after the assessment at {nowUtc:O}; an impossible chronology is refused."));

            return;
        }

        var age = nowUtc - observed;

        if (age > maximum)
        {
            checks.Fail(
                LimitKind.MaxMarketDataAge, (decimal)age.TotalSeconds, (decimal)maximum.TotalSeconds, Duration, RiskReasonCode.MarketDataStale,
                string.Create(CultureInfo.InvariantCulture, $"the market data is {age} old, older than the {maximum} maximum."));

            return;
        }

        checks.Pass(LimitKind.MaxMarketDataAge, (decimal)age.TotalSeconds, (decimal)maximum.TotalSeconds, Duration);
    }

    /// <summary>
    /// Reports a currency mismatch as a breach.
    /// </summary>
    /// <remarks>
    /// The fail-closed direction. A limit that cannot be compared against the thing it is meant to
    /// bound is a limit that would otherwise never bind, and its absence would be invisible - the
    /// configuration would look complete and stop nothing. RK-1 records it as NotEvaluable with
    /// <see cref="RiskReasonCode.CurrencyMismatch"/>: no rate is assumed.
    /// </remarks>
    private static bool Mismatched(Money ceiling, Money value, LimitKind kind, LimitChecks checks)
    {
        if (ceiling.Currency == value.Currency)
        {
            return false;
        }

        checks.NotEvaluable(
            kind,
            Unit(ceiling),
            RiskReasonCode.CurrencyMismatch,
            $"the limit is configured in {ceiling.Currency} but the action is in {value.Currency}; " +
            "a limit that cannot be compared is refused rather than skipped.");

        return true;
    }

    private static string Unit(Money amount) => "money:" + amount.Currency;
}
