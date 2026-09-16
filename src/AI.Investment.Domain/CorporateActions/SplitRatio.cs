using System.Globalization;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.CorporateActions;

/// <summary>
/// The exact ratio of a split, held as the two halves the source stated: new shares per old share.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two numbers, not one, and that is the entire point of this type.</strong> Today a split
/// reaches the platform as a single <c>decimal</c> - the normaliser divides the vendor's
/// <c>"4.000000/1.000000"</c> down to <c>4</c> and stores the quotient, and its own caveat says so:
/// <em>"the platform does not store the [halves]"</em>. For a four-for-one that is lossless. For a
/// one-for-three it is not: the quotient is 0.333... and no decimal holds it exactly, so what gets
/// stored is a rounded number that can never restate a price back to where it started.
/// </para>
/// <para>
/// Keeping both halves keeps the arithmetic exact and keeps the evidence faithful: the vendor said
/// "one for three", and "one for three" is what is stored. A consumer that needs a multiplier can
/// divide - and can decide for itself what to do about the remainder - but nothing is rounded on the
/// way in, where the rounding would be permanent and invisible.
/// </para>
/// <para>
/// <strong>Orientation is stated, not inferred.</strong> <see cref="NewShares"/> over
/// <see cref="OldShares"/>, always, matching the vendor's own "new/old" text and the existing
/// normaliser. A two-for-one is <c>New = 2, Old = 1</c>. A one-for-eight reverse split is
/// <c>New = 1, Old = 8</c>. There is no bare "Ratio = 2" that leaves a reader guessing which way it
/// points, and a reverse split is never a negative number.
/// </para>
/// <para>
/// <strong>Two notions of sameness, kept apart deliberately.</strong> Record equality compares the
/// halves as stated, so <c>2/1</c> and <c>4/2</c> are <em>not</em> equal - they are different
/// statements, and a fingerprint built from one must not collide with the other.
/// <see cref="HasSameProportionAs"/> answers the other question, by cross-multiplication, so the two
/// compare as the same proportion without either being reduced first: reducing decimals would
/// reintroduce exactly the rounding this type exists to avoid.
/// </para>
/// </remarks>
public sealed record SplitRatio
{
    private SplitRatio(decimal newShares, decimal oldShares)
    {
        NewShares = newShares;
        OldShares = oldShares;
    }

    /// <summary>Shares held after, per <see cref="OldShares"/> held before.</summary>
    public decimal NewShares { get; }

    /// <summary>Shares held before, that <see cref="NewShares"/> replaces.</summary>
    public decimal OldShares { get; }

    /// <summary>
    /// Whether the split reduces the share count. Derived from the ratio, so it can never
    /// contradict it.
    /// </summary>
    public bool IsReverse => NewShares < OldShares;

    /// <summary>
    /// Builds a ratio from the two halves a source stated.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both halves must be strictly positive: a zero or negative on either side cannot restate a
    /// price, and this is the same rule the splits normaliser already applies when reading the
    /// vendor's text.
    /// </para>
    /// <para>
    /// A ratio of one to one is refused. It is not a conservative reading of unusual evidence - it
    /// is self-contradictory evidence: a split that restates nothing did not happen, and recording
    /// one would put a no-op event in a table whose rows are supposed to explain price steps.
    /// </para>
    /// </remarks>
    public static SplitRatio Create(decimal newShares, decimal oldShares)
    {
        if (newShares <= 0m)
        {
            throw new DomainValidationException(
                nameof(newShares),
                "A split ratio's new-share count must be greater than zero. A reverse split is "
                + "expressed as the smaller numerator, never as a negative.");
        }

        if (oldShares <= 0m)
        {
            throw new DomainValidationException(
                nameof(oldShares),
                "A split ratio's old-share count must be greater than zero.");
        }

        if (newShares == oldShares)
        {
            throw new DomainRuleViolationException(
                "SplitRatio.IdentityRatio",
                $"A split of {newShares} for {oldShares} restates nothing, so it is not evidence of "
                + "a split. A ratio the platform cannot read is not a ratio of one.");
        }

        return new SplitRatio(newShares, oldShares);
    }

    /// <summary>
    /// Parses the <c>"new/old"</c> form a vendor writes, or returns false.
    /// </summary>
    /// <remarks>
    /// Returns false rather than throwing, because the caller reading a vendor document has to
    /// quarantine the document rather than fail - the same choice the splits normaliser makes.
    /// </remarks>
    public static bool TryParse(string? text, out SplitRatio? ratio)
    {
        ratio = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var separator = text.IndexOf('/', StringComparison.Ordinal);

        if (separator <= 0 || separator == text.Length - 1)
        {
            return false;
        }

        if (!decimal.TryParse(
                text[..separator],
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var newShares))
        {
            return false;
        }

        if (!decimal.TryParse(
                text[(separator + 1)..],
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var oldShares))
        {
            return false;
        }

        if (newShares <= 0m || oldShares <= 0m || newShares == oldShares)
        {
            return false;
        }

        ratio = new SplitRatio(newShares, oldShares);

        return true;
    }

    /// <summary>
    /// Whether this ratio and <paramref name="other"/> express the same proportion.
    /// </summary>
    /// <remarks>
    /// Cross-multiplied, so <c>2/1</c> equals <c>4/2</c> without either being divided or reduced.
    /// </remarks>
    public bool HasSameProportionAs(SplitRatio? other) =>
        other is not null && (NewShares * other.OldShares) == (other.NewShares * OldShares);

    /// <summary>
    /// The format that strips a decimal's trailing zeros without rounding a significant digit.
    /// </summary>
    /// <remarks>
    /// Twenty-eight placeholders, which is the most a <c>decimal</c> can carry, so nothing
    /// meaningful is ever truncated.
    /// </remarks>
    private const string ScaleInsensitiveFormat = "0.############################";

    /// <summary>
    /// The canonical <c>"new/old"</c> text, used in the deduplication fingerprint.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Invariant culture, because this string is hashed: a fingerprint that changed with the
    /// machine's decimal separator would make the same vendor row look like a new claim on a
    /// different host.
    /// </para>
    /// <para>
    /// <strong>And scale-insensitive, for the same reason but a less obvious one.</strong> A
    /// <c>decimal</c> remembers its scale, so <c>1m</c> and <c>1.0000000000m</c> are equal as
    /// numbers and differ as text. The database column is <c>numeric(28,10)</c> and hands back the
    /// padded form, so a claim fingerprinted as <c>1/3</c> before it was saved would fingerprint as
    /// <c>1.0000000000/3.0000000000</c> after being read back - and re-ingesting it would look like
    /// a new claim rather than a duplicate, which is precisely the failure the fingerprint exists to
    /// prevent. Formatting away the trailing zeros makes the text depend on the value alone.
    /// </para>
    /// </remarks>
    public string Canonical =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{NewShares.ToString(ScaleInsensitiveFormat, CultureInfo.InvariantCulture)}/{OldShares.ToString(ScaleInsensitiveFormat, CultureInfo.InvariantCulture)}");

    public override string ToString() => Canonical;
}
