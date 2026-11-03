using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution;

/// <summary>What one fill attempt produced.</summary>
public enum PaperFillAttemptKind
{
    Unknown = 0,

    /// <summary>A fill of some or all of the remaining quantity.</summary>
    Filled = 1,

    /// <summary>No fill this time; the order stays as it is.</summary>
    NoFill = 2,

    /// <summary>The attempt was refused as invalid (wrong security, impossible chronology).</summary>
    Rejected = 3,
}

/// <summary>The outcome of one fill attempt, with its reason when nothing filled.</summary>
public sealed record PaperFillAttempt(PaperFillAttemptKind Kind, PaperFill? Fill, string Reason);

/// <summary>FixedBasisPointsSlippageV1: a buy pays the reference price plus the basis points, a sell receives it less them.</summary>
public sealed record FixedBasisPointsSlippageV1(decimal BasisPoints)
{
    public const string Version = "FixedBasisPointsSlippageV1";

    public string Describe() => Version + "(" + BasisPoints.ToString(CultureInfo.InvariantCulture) + "bp)";

    public decimal Apply(decimal referencePrice, RiskSide side) =>
        side == RiskSide.Buy
            ? referencePrice * (1m + (BasisPoints / 10_000m))
            : referencePrice * (1m - (BasisPoints / 10_000m));
}

/// <summary>ZeroFeeSimulationV1: simulation charges nothing. No broker fee schedule is invented.</summary>
public sealed record ZeroFeeSimulationV1
{
    public const string Version = "ZeroFeeSimulationV1";

    public static Money Fee(Money notional) => Money.Zero(notional.Currency);
}

/// <summary>
/// PaperFillPolicyV1: deterministic engineering simulation, not a model of market microstructure.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Execution price = reference price adjusted by <see cref="FixedBasisPointsSlippageV1"/> for the side, rounded to
/// <see cref="PriceDecimals"/> places, midpoint to even.</item>
/// <item>A market order fills at the execution price. A limit buy fills only when the execution price is at or below
/// the limit; a limit sell only when it is at or above. Both fill at the execution price.</item>
/// <item>Quantity filled = min(remaining, the snapshot's available quantity). Zero available fills nothing.</item>
/// <item>A snapshot for another security, or observed after the attempt, is rejected. One older than
/// <see cref="MaxSnapshotAge"/> fills nothing - an execution-side guard; the decision-side stale check is RK-1's
/// MaxMarketDataAge.</item>
/// <item>Fees: <see cref="ZeroFeeSimulationV1"/>. No randomness anywhere.</item>
/// </list>
/// </remarks>
public sealed record PaperFillPolicyV1(FixedBasisPointsSlippageV1 Slippage, int PriceDecimals, TimeSpan MaxSnapshotAge)
{
    public const string Version = "PaperFillPolicyV1";


    public static PaperFillPolicyV1 Create(decimal slippageBasisPoints, int priceDecimals, TimeSpan maxSnapshotAge)
    {
        if (slippageBasisPoints < 0m || priceDecimals is < 0 or > 8 || maxSnapshotAge <= TimeSpan.Zero)
        {
            throw new DomainValidationException(
                nameof(slippageBasisPoints),
                "Slippage is non-negative, price precision is 0 to 8 places, and the maximum snapshot age is positive.");
        }

        return new PaperFillPolicyV1(new FixedBasisPointsSlippageV1(slippageBasisPoints), priceDecimals, maxSnapshotAge);
    }

    /// <summary>The bound description of every assumption, recorded on each fill and in the audit.</summary>
    public string Describe() => string.Join(';',
        Version,
        Slippage.Describe(),
        ZeroFeeSimulationV1.Version,
        "priceDecimals=" + PriceDecimals.ToString(CultureInfo.InvariantCulture),
        "maxSnapshotAgeSeconds=" + ((decimal)MaxSnapshotAge.TotalSeconds).ToString(CultureInfo.InvariantCulture));

    /// <summary>The deterministic execution price for a side.</summary>
    public Money ExecutionPrice(Money reference, RiskSide side) =>
        Money.Create(Math.Round(Slippage.Apply(reference.Amount, side), PriceDecimals, MidpointRounding.ToEven), reference.Currency);

    /// <summary>One fill attempt for an open order against one snapshot.</summary>
    public PaperFillAttempt Attempt(PaperOrder order, PaperMarketSnapshot snapshot, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(snapshot);
        DateRange.EnsureUtc(nowUtc, nameof(nowUtc));

        if (snapshot.SecurityId != order.Intent.SecurityId)
        {
            return new PaperFillAttempt(PaperFillAttemptKind.Rejected, null, "the snapshot is for another security");
        }

        if (snapshot.ObservedAtUtc > nowUtc)
        {
            return new PaperFillAttempt(PaperFillAttemptKind.Rejected, null, "the snapshot claims a time after the attempt");
        }

        if (nowUtc - snapshot.ObservedAtUtc > MaxSnapshotAge)
        {
            return new PaperFillAttempt(PaperFillAttemptKind.NoFill, null, "the snapshot is older than the maximum age; nothing fills on stale data");
        }

        if (!order.IsOpen || order.RemainingQuantity <= 0m)
        {
            return new PaperFillAttempt(PaperFillAttemptKind.NoFill, null, "the order is not open");
        }

        var price = ExecutionPrice(snapshot.ReferencePrice, order.Intent.Side);

        if (order.Intent.LimitPrice is { } limit
            && ((order.Intent.Side == RiskSide.Buy && price.IsGreaterThan(limit)) || (order.Intent.Side == RiskSide.Sell && limit.IsGreaterThan(price))))
        {
            return new PaperFillAttempt(PaperFillAttemptKind.NoFill, null, "the limit is not reached");
        }

        var quantity = Math.Min(order.RemainingQuantity, Math.Max(snapshot.AvailableQuantity, 0m));

        if (quantity <= 0m)
        {
            return new PaperFillAttempt(PaperFillAttemptKind.NoFill, null, "no simulated liquidity");
        }

        var number = order.Fills.Count + 1;
        var notional = price.MultiplyBy(quantity);

        return new PaperFillAttempt(
            PaperFillAttemptKind.Filled,
            new PaperFill(
                FillId(order.Intent.OrderIntentId, number),
                order.Intent.OrderIntentId,
                order.Intent.SecurityId,
                order.Intent.Side,
                quantity,
                price,
                ZeroFeeSimulationV1.Fee(notional),
                nowUtc,
                number,
                Version,
                Slippage.Describe(),
                ZeroFeeSimulationV1.Version,
                snapshot.Digest(),
                snapshot.ReferencePrice),
            string.Empty);
    }

    /// <summary>A stable fill id: the order and the fill's ordinal within it.</summary>
    public static string FillId(Guid orderIntentId, int fillNumber) =>
        "paper-fill-" + OrderIntent.DeterministicId("paper-fill|" + orderIntentId.ToString("D", CultureInfo.InvariantCulture) + "|"
            + fillNumber.ToString(CultureInfo.InvariantCulture)).ToString("N", CultureInfo.InvariantCulture);
}
