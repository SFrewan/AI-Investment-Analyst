using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Portfolio;

/// <summary>
/// PAPER-PRECISION-1: the sealed accounting precision policy for cost-basis relief on a disposal. Version
/// <see cref="Version"/>. It governs the one shared <see cref="Position"/> model (paper and the earlier execution path
/// replay positions through the same <see cref="Position.Dispose"/>), so the replayed position and the ledger it posts
/// always agree.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Scales.</strong> Accounting amounts - ledger postings, cost basis, relieved cost, realised P&amp;L - are kept at
/// <see cref="AmountScale"/> = 4 decimal places, the scale of <c>ledger_entries.amount numeric(18,4)</c> and of
/// <c>position_events.price/fees numeric(18,4)</c>. Quantities are kept at <see cref="QuantityScale"/> = 8
/// (<c>position_events.quantity numeric(18,8)</c>). Execution prices are a separate concern, set by the fill policy
/// (<c>PaperFillPolicyV1.PriceDecimals</c>); this policy never re-rounds a price.
/// </para>
/// <para>
/// <strong>Allocation (residual-preserving).</strong> On a partial disposal of q of Q units carrying cost C:
/// relieved = round(C × q / Q, 4, ToEven) - multiplied before dividing, so an allocation that divides exactly is exact -
/// and remaining = C - relieved, by exact subtraction, never recomputed from a rounded average. relieved + remaining = C,
/// always. On a full close (q = Q) the relief is the entire remaining C, whatever earlier rounding left: the residual is
/// absorbed and a closed position carries exactly zero.
/// </para>
/// <para>
/// <strong>Rounding.</strong> <see cref="MidpointRounding.ToEven"/>, the repository's convention for every derived
/// figure (fill prices, average cost, ratios). It is unbiased over many allocations, so systematic midpoints do not drift
/// cost one way; AwayFromZero would. Culture never enters.
/// </para>
/// <para>
/// <strong>Fees</strong> are not cost basis: a buy's fee and a sell's fee are separate ledger expenses (Fees / Cash).
/// Position realised P&amp;L = proceeds - relieved; net of fees = position realised - ledger fees. Unchanged.
/// </para>
/// <para>
/// <strong>History.</strong> Every allocation that divided exactly is unchanged by this policy, so earlier persisted
/// histories replay identically - and a paper account's reload proves it, because rehydration refuses any history whose
/// replay does not reproduce its stored state digest.
/// </para>
/// </remarks>
public static class AccountingPrecisionPolicyV1
{
    public const string Version = "accounting-precision@1";

    public const int AmountScale = 4;

    public const int QuantityScale = 8;

    public const MidpointRounding Rounding = MidpointRounding.ToEven;

    /// <summary>Largest absolute amount numeric(18,4) holds: 14 integer digits.</summary>
    public const decimal MaxAmount = 99_999_999_999_999.9999m;

    /// <summary>Largest quantity numeric(18,8) holds: 10 integer digits.</summary>
    public const decimal MaxQuantity = 9_999_999_999.99999999m;

    /// <summary>The cost relieved by disposing of <paramref name="sold"/> of <paramref name="held"/> units carrying <paramref name="carryingCost"/>.</summary>
    public static Money RelievedCost(Money carryingCost, decimal held, decimal sold)
    {
        ArgumentNullException.ThrowIfNull(carryingCost);

        if (held <= 0m || sold <= 0m || sold > held)
        {
            throw new DomainValidationException(nameof(sold), string.Create(CultureInfo.InvariantCulture,
                $"A disposal relieves cost only for 0 < sold <= held (sold {sold}, held {held})."));
        }

        if (carryingCost.Amount < 0m)
        {
            throw new DomainRuleViolationException("AccountingPrecision.NegativeCost",
                "A long position cannot carry negative cost; nothing is relieved from it.");
        }

        if (sold == held)
        {
            return carryingCost;
        }

        var relieved = Math.Round(carryingCost.Amount * sold / held, AmountScale, Rounding);

        // Rounding a value below C up to the next 4-dp step can reach C only when C is itself a 4-dp amount, and then not
        // past it; the clamp states the bound for any carrying cost.
        return Money.Create(Math.Min(relieved, carryingCost.Amount), carryingCost.Currency);
    }

    /// <summary>True when the amount is exactly representable at the accounting scale and within numeric(18,4).</summary>
    public static bool IsRepresentableAmount(decimal amount) =>
        decimal.Round(amount, AmountScale) == amount && Math.Abs(amount) <= MaxAmount;

    /// <summary>True when the quantity is exactly representable at the quantity scale and within numeric(18,8).</summary>
    public static bool IsRepresentableQuantity(decimal quantity) =>
        decimal.Round(quantity, QuantityScale) == quantity && Math.Abs(quantity) <= MaxQuantity;
}
