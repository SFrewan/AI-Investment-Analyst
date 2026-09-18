using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// The arithmetic every feature does, and the one way a number is written down.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Decimal, never double.</strong> Financial arithmetic on binary floating point is
/// non-associative and machine-visible: <c>0.1 + 0.2</c> is not <c>0.3</c>, and a sum over a
/// different enumeration order is a different number in the last bits. That is fatal here, because
/// a digest over the result would then depend on the order a database happened to return rows in -
/// which is exactly the property this layer promises it does not have. <see cref="decimal"/> is
/// base-10, exact for the magnitudes filings use, and deterministic across runtimes.
/// </para>
/// <para>
/// <strong>No NaN and no infinity, because decimal has neither.</strong> The cases that would
/// produce them elsewhere - a zero denominator above all - are refusals here, named and counted.
/// A ratio that came back as infinity would sort, aggregate and average like a number.
/// </para>
/// <para>
/// <strong>Intermediates are not rounded.</strong> Rounding before the last step makes the answer
/// depend on how the formula was factored. Rounding happens once, at the boundary where a number
/// becomes a canonical string, and even there it is a normalisation of scale rather than a loss:
/// <see cref="Canonical"/> writes <c>1.1</c> and <c>1.10</c> identically because they are one
/// number, and writing them differently would make one value two digests.
/// </para>
/// </remarks>
public static class FeatureNumericPolicy
{
    /// <summary>
    /// Where a quotient is cut. Twenty-eight is <see cref="decimal"/>'s own limit, so this rounds
    /// only what the type could not have represented anyway.
    /// </summary>
    /// <remarks>
    /// Stated rather than left implicit: <see cref="decimal"/> division already rounds at the
    /// type's precision, and a policy that did not name the point where that happens would be
    /// describing an arithmetic nobody had checked.
    /// </remarks>
    public const int MaximumScale = 28;

    /// <summary>
    /// Divides, or states that the quotient does not exist.
    /// </summary>
    /// <remarks>
    /// A zero denominator is not an error and not an infinity: it is the ordinary condition of a
    /// company that reported no revenue in a period, and the honest answer to "what fraction of no
    /// revenue was profit" is that there is no such fraction.
    /// </remarks>
    public static bool TryDivide(decimal numerator, decimal denominator, out decimal quotient)
    {
        if (denominator == 0m)
        {
            quotient = 0m;
            return false;
        }

        try
        {
            quotient = numerator / denominator;
            return true;
        }
        catch (OverflowException)
        {
            // Reachable: decimal.MaxValue divided by a sufficiently small denominator. Reported as
            // "no quotient" rather than thrown, because it is a property of these two figures
            // rather than a defect in the caller.
            quotient = 0m;
            return false;
        }
    }

    /// <summary>
    /// Subtracts, or states that the difference does not fit.
    /// </summary>
    public static bool TrySubtract(decimal left, decimal right, out decimal difference)
    {
        try
        {
            difference = left - right;
            return true;
        }
        catch (OverflowException)
        {
            difference = 0m;
            return false;
        }
    }

    /// <summary>
    /// Reads a stored canonical value as a number, or refuses it.
    /// </summary>
    /// <remarks>
    /// <see cref="NumberStyles.Float"/> under <see cref="CultureInfo.InvariantCulture"/>, so a
    /// machine whose thread culture writes decimals with a comma reads the stored value identically
    /// to one that writes a point. Every stored observation was written by
    /// <c>ObservationValue.Number</c> under the same convention.
    /// </remarks>
    public static bool TryRead(string canonical, out decimal value) =>
        decimal.TryParse(canonical, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>
    /// The one textual form of a number, for digests and for anything that compares them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scale is normalised, so <c>1.10</c>, <c>1.1</c> and <c>1.100</c> are one string. Decimal
    /// keeps trailing zeros as part of its representation and they survive <c>ToString</c>, so two
    /// runs that reached the same number by different arithmetic would otherwise hash differently.
    /// </para>
    /// <para>
    /// Negative zero is normalised to zero for the same reason: <c>-0m</c> and <c>0m</c> compare
    /// equal and must not be two digests.
    /// </para>
    /// </remarks>
    public static string Canonical(decimal value)
    {
        var normalised = value / 1.000000000000000000000000000000000m;

        if (normalised == 0m)
        {
            normalised = 0m;
        }

        return normalised.ToString("G", CultureInfo.InvariantCulture);
    }

    /// <summary>The canonical form of a measured value, unit and currency included.</summary>
    public static string Canonical(MetricValue value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return value.Currency is null
            ? $"{Canonical(value.Amount)}|{value.Unit}"
            : $"{Canonical(value.Amount)}|{value.Unit}|{value.Currency.Code}";
    }

    /// <summary>
    /// The number of whole days between two instants, as a feature reports an age.
    /// </summary>
    /// <remarks>
    /// Whole days rather than fractional, and truncated rather than rounded, so an age is the
    /// number of complete days that have passed - a statement that does not change depending on the
    /// time of day a run happened to execute. The caller supplies both instants; there is no clock
    /// in here.
    /// </remarks>
    public static decimal WholeDaysBetween(DateTime earlierUtc, DateTime laterUtc)
    {
        if (earlierUtc.Kind != DateTimeKind.Utc || laterUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(
                nameof(earlierUtc),
                "An age is measured between two UTC instants. A local instant would make the answer "
                + "depend on where the machine was.");
        }

        return Math.Truncate((decimal)(laterUtc - earlierUtc).TotalDays);
    }
}
