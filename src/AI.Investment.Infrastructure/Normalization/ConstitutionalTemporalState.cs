using System.Globalization;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// What one constitutional document is to the one before it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Proved from the instrument's own title and SEC's acceptance instant, never from filing
/// order.</strong> Filings arrive at EDGAR in the order they are transmitted, and an issuer can
/// file a restated certificate years after the amendment that produced it. A relationship inferred
/// from sequence would be a fact about a queue.
/// </para>
/// <para>
/// <see cref="UnknownRelationship"/> exists and is used. A document whose title proves nothing
/// about supersession is recorded as proving nothing, rather than assigned the relationship that
/// would make the chain tidy.
/// </para>
/// </remarks>
public enum ConstitutionalTemporalRelationship
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unknown = 0,

    /// <summary>An instrument that states itself, without reference to a predecessor.</summary>
    Original = 1,

    /// <summary>An instrument that changes part of a predecessor and leaves the rest standing.</summary>
    Amendment = 2,

    /// <summary>An instrument that restates a predecessor whole, superseding it.</summary>
    Restatement = 3,

    /// <summary>A restatement that supersedes an earlier restatement.</summary>
    SupersedingRestatement = 4,

    /// <summary>An instrument that adds to a predecessor without replacing any of it.</summary>
    Supplemental = 5,

    /// <summary>The document proves no relationship to any predecessor.</summary>
    UnknownRelationship = 6,
}

/// <summary>
/// What is provable about a company's constitutional state at one evaluation cutoff.
/// </summary>
/// <remarks>
/// <strong>Separate from AAOIFI eligibility, and deliberately.</strong> Knowing which instrument
/// was in force on a date is a question about public records. Whether that instrument satisfies a
/// methodology clause is a different question, asked later and by a different rule, and folding
/// the two together would let a documentary gap read as a compliance failure or the reverse.
/// </remarks>
public enum ConstitutionalStateAtCutoff
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unknown = 0,

    /// <summary>Exactly one instrument is provably in force, and it was read.</summary>
    ConstitutionalStateKnown = 1,

    /// <summary>Two or more instruments are equally in force and no rule separates them.</summary>
    ConstitutionalStateAmbiguous = 2,

    /// <summary>No instrument knowable at this cutoff was located or retained.</summary>
    ConstitutionalStateMissing = 3,

    /// <summary>
    /// An instrument is in force and something about it needs a human: an unreadable document,
    /// a language this path does not read, or a kind whose standing is an open review item.
    /// </summary>
    ConstitutionalStateReviewRequired = 4,
}

/// <summary>One interval over which a single constitutional instrument was in force.</summary>
/// <param name="Cik">The company, by CIK.</param>
/// <param name="FromUtc">When the instrument became knowable: SEC's acceptance instant.</param>
/// <param name="Locator">The instrument in force over the interval.</param>
/// <param name="Relationship">What that instrument is to its predecessor.</param>
public sealed record ConstitutionalInterval(
    string Cik,
    DateTime FromUtc,
    string Locator,
    ConstitutionalTemporalRelationship Relationship);

/// <summary>
/// Which constitutional instrument was in force at a cutoff, and whether that is provable.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One rule, stated once: the latest instrument already knowable at the cutoff.</strong>
/// Knowable means accepted by SEC at or before the cutoff instant, which is the same temporal rule
/// the rest of this platform's point-in-time evidence uses. A restatement accepted after a cutoff
/// cannot reach back and change what was in force at it, and an amendment accepted before one
/// always does.
/// </para>
/// <para>
/// <strong>A tie is ambiguous and is not broken.</strong> Two instruments accepted at the same
/// instant are two readings of the company's constitution on that date; picking the one that
/// sorts first would be choosing which charter to believe on the strength of a string comparison.
/// </para>
/// </remarks>
public static class ConstitutionalTemporalState
{
    /// <summary>The instrument in force at a cutoff, and what can be proved about it.</summary>
    /// <param name="intervals">Every instrument held for one company, in any order.</param>
    /// <param name="cutoffUtc">The evaluation instant.</param>
    /// <param name="needsReview">
    /// Whether the instrument in force is one a reviewer has to see - unreadable, unrecognised, or
    /// of a kind whose standing under the methodology is an open question.
    /// </param>
    public static (ConstitutionalStateAtCutoff State, ConstitutionalInterval? InForce) At(
        IReadOnlyList<ConstitutionalInterval> intervals,
        DateTime cutoffUtc,
        Func<ConstitutionalInterval, bool>? needsReview = null)
    {
        ArgumentNullException.ThrowIfNull(intervals);

        if (cutoffUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException(
                "A cutoff without a stated time zone is not an instant, and an evidence boundary "
                + "that depends on the reader's clock is not a boundary.",
                nameof(cutoffUtc));
        }

        var knowable = intervals
            .Where(interval => interval.FromUtc <= cutoffUtc)
            .ToList();

        if (knowable.Count == 0)
        {
            return (ConstitutionalStateAtCutoff.ConstitutionalStateMissing, null);
        }

        var latest = knowable.Max(interval => interval.FromUtc);

        var contenders = knowable
            .Where(interval => interval.FromUtc == latest)
            .OrderBy(interval => interval.Locator, StringComparer.Ordinal)
            .ToList();

        // Two distinct instruments accepted at the same instant. Distinct is by locator, so the
        // same instrument reported twice is one instrument rather than a conflict.
        if (contenders.Select(interval => interval.Locator).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return (ConstitutionalStateAtCutoff.ConstitutionalStateAmbiguous, null);
        }

        var inForce = contenders[0];

        return needsReview?.Invoke(inForce) == true
            ? (ConstitutionalStateAtCutoff.ConstitutionalStateReviewRequired, inForce)
            : (ConstitutionalStateAtCutoff.ConstitutionalStateKnown, inForce);
    }

    /// <summary>The canonical text one interval contributes to a digest.</summary>
    public static string Canonical(ConstitutionalInterval interval)
    {
        ArgumentNullException.ThrowIfNull(interval);

        return string.Join(
            "|",
            interval.Cik,
            interval.FromUtc.ToString("O", CultureInfo.InvariantCulture),
            interval.Locator,
            interval.Relationship.ToString());
    }
}
