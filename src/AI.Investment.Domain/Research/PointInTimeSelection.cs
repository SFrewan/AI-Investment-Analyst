using System.Globalization;
using AI.Investment.Domain.Analytics;

namespace AI.Investment.Domain.Research;

/// <summary>
/// Why a candidate datum was included in, or kept out of, a historical snapshot.
/// </summary>
/// <remarks>
/// Every candidate gets exactly one of these and every one is reported. A snapshot that quietly
/// dropped what it could not justify would look better and mean less: the count of things refused,
/// and why, is the part a researcher needs in order to know whether an answer is worth having.
/// </remarks>
public enum PointInTimeDecision
{
    /// <summary>
    /// Not judged. The default, and never produced by the selector.
    /// </summary>
    /// <remarks>
    /// Named so that <c>default(PointInTimeDecision)</c> is a case rather than a number outside the
    /// enum - and named <em>this</em> case rather than <see cref="Included"/>, so an uninitialised
    /// decision reads as "nobody decided" instead of silently admitting a datum. Every other enum in
    /// this domain that has a zero member uses it the same way, for the same reason: a default that
    /// means permission is a control that fails open.
    /// </remarks>
    Unjudged = 0,

    /// <summary>Provably knowable by the cutoff, from an admissible family.</summary>
    Included = 1,

    /// <summary>Published after the cutoff. The ordinary look-ahead refusal.</summary>
    ExcludedAfterCutoff = 2,

    /// <summary>
    /// From a family whose publication instant proves nothing about historical availability.
    /// </summary>
    ExcludedNoHistoricalAvailabilityProof = 3,

    /// <summary>The subject was not in the requested universe at the cutoff.</summary>
    ExcludedOutOfUniverseAtCutoff = 4,

    /// <summary>
    /// A later version of the same logical fact exists and is also knowable; this one is superseded.
    /// </summary>
    SupersededByEarlierKnowableRevision = 5,

    /// <summary>
    /// Semantically identical to another candidate already selected - the same fact twice.
    /// </summary>
    DuplicateEquivalent = 6,

    /// <summary>
    /// Two knowable versions of one logical fact published at the same instant, disagreeing.
    /// Refused rather than resolved.
    /// </summary>
    ExcludedAmbiguous = 7,
}

/// <summary>
/// One datum offered to a research run, in terms the selector can judge without a database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Deliberately not an Observation.</strong> The selector is a pure rule and the Domain
/// carries no persistence, so a candidate is the handful of facts the rule actually needs. That also
/// keeps the rule testable against hand-built cases that no ingestion path can currently produce -
/// which is exactly where look-ahead bugs hide.
/// </para>
/// <para>
/// <strong><see cref="SemanticIdentity"/> is what makes a digest portable.</strong> It is the
/// business identity of the datum - subject, attribute, period, source, source record - and never a
/// database surrogate. Two environments that hold the same fact produce the same identity for it.
/// </para>
/// <para>
/// <strong><see cref="LogicalFactKey"/> is coarser</strong>: it names the fact independently of which
/// version of it this is, so revisions of one figure group together and the selector can decide which
/// version was knowable.
/// </para>
/// </remarks>
/// <param name="SemanticIdentity">The datum's portable business identity.</param>
/// <param name="LogicalFactKey">What fact this is a version of, ignoring which version.</param>
/// <param name="SubjectKey">Whose fact it is, for universe membership.</param>
/// <param name="SourceId">The registered source.</param>
/// <param name="Attribute">The attribute, for the family ruling.</param>
/// <param name="PeriodUtc">The period or instant the value describes. Never a filter.</param>
/// <param name="PublishedAtUtc">When it became knowable. The only legitimate filter.</param>
/// <param name="ValueCanonical">The value in canonical text, for equivalence and the digest.</param>
public sealed record ResearchCandidate(
    string SemanticIdentity,
    string LogicalFactKey,
    string SubjectKey,
    string SourceId,
    string Attribute,
    DateTime PeriodUtc,
    DateTime PublishedAtUtc,
    string ValueCanonical);

/// <summary>The selector's verdict on one candidate.</summary>
/// <param name="Candidate">What was judged.</param>
/// <param name="Decision">The single outcome.</param>
/// <param name="Detail">Why, in terms a researcher can act on.</param>
public sealed record ResearchSelection(
    ResearchCandidate Candidate,
    PointInTimeDecision Decision,
    string Detail)
{
    public bool IsIncluded => Decision == PointInTimeDecision.Included;
}

/// <summary>
/// Whether a subject was in the universe at a given instant, and for how long.
/// </summary>
/// <param name="SubjectKey">Whose membership this is.</param>
/// <param name="FromUtc">When membership began. Inclusive.</param>
/// <param name="ToUtc">When it ended. Inclusive; use <see cref="DateTime.MaxValue"/> for open.</param>
public sealed record UniverseWindow(string SubjectKey, DateTime FromUtc, DateTime ToUtc)
{
    /// <summary>Whether the subject was a member at this instant.</summary>
    public bool Covers(DateTime instantUtc) => FromUtc <= instantUtc && instantUtc <= ToUtc;
}

/// <summary>
/// The deterministic rule that decides what a research run standing at a cutoff may see.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Four questions, in a fixed order, and the order is part of the rule.</strong> Universe
/// membership first, because a fact about a non-member is not this run's business whatever its
/// timestamps say; then family admissibility, because a family whose availability cannot be
/// established is refused before its individual timestamps are consulted and thereby trusted; then
/// the cutoff itself; then, among what survives, which version of each logical fact was the one
/// knowable at the time.
/// </para>
/// <para>
/// <strong>Every input is a parameter.</strong> No clock, no database, no configuration, no ordering
/// dependency: the result is a function of the arguments, and the same arguments in a different
/// enumeration order produce the same answer because the output is sorted canonically.
/// </para>
/// </remarks>
public static class PointInTimeSelector
{
    /// <summary>
    /// Judges every candidate, and returns one verdict per candidate in canonical order.
    /// </summary>
    /// <param name="cutoff">The knowledge cutoff. Compared against publication only.</param>
    /// <param name="admissibility">Which families may answer a historical question.</param>
    /// <param name="universe">
    /// The membership windows. An empty set means "no universe restriction"; a non-empty one means a
    /// subject with no window is outside it.
    /// </param>
    /// <param name="candidates">Everything offered, in any order.</param>
    public static IReadOnlyList<ResearchSelection> Select(
        KnowledgeCutoff cutoff,
        EvidenceAdmissibility admissibility,
        IReadOnlyList<UniverseWindow> universe,
        IEnumerable<ResearchCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(cutoff);
        ArgumentNullException.ThrowIfNull(admissibility);
        ArgumentNullException.ThrowIfNull(universe);
        ArgumentNullException.ThrowIfNull(candidates);

        var windows = universe
            .GroupBy(window => window.SubjectKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var restrictToUniverse = universe.Count > 0;

        // Pass one: the three questions that can be answered about a candidate on its own.
        var judged = new List<ResearchSelection>();
        var survivors = new List<ResearchCandidate>();

        foreach (var candidate in candidates)
        {
            if (restrictToUniverse
                && !(windows.TryGetValue(candidate.SubjectKey, out var subjectWindows)
                    && subjectWindows.Any(window => window.Covers(cutoff.AsOfUtc))))
            {
                judged.Add(new ResearchSelection(
                    candidate,
                    PointInTimeDecision.ExcludedOutOfUniverseAtCutoff,
                    $"'{candidate.SubjectKey}' was not a universe member at {cutoff.ToString()}."));

                continue;
            }

            var ruling = admissibility.For(candidate.SourceId, candidate.Attribute);

            if (ruling is null || !ruling.IsAdmissible)
            {
                judged.Add(new ResearchSelection(
                    candidate,
                    PointInTimeDecision.ExcludedNoHistoricalAvailabilityProof,
                    ruling is null
                        ? $"No admissibility ruling covers '{candidate.SourceId}' / '{candidate.Attribute}', "
                          + "and an unruled family is refused rather than assumed."
                        : $"'{candidate.SourceId}' / '{candidate.Attribute}' is {ruling.Semantics}: "
                          + "its publication instant does not establish when the fact became knowable."));

                continue;
            }

            if (!cutoff.Admits(candidate.PublishedAtUtc))
            {
                judged.Add(new ResearchSelection(
                    candidate,
                    PointInTimeDecision.ExcludedAfterCutoff,
                    $"Published {Instant(candidate.PublishedAtUtc)}, after the cutoff {cutoff.ToString()}. "
                      + $"The period it describes ({Instant(candidate.PeriodUtc)}) is not a reason to include it."));

                continue;
            }

            survivors.Add(candidate);
        }

        // Pass two: among what was knowable, which version of each logical fact was the one in force.
        foreach (var group in survivors.GroupBy(candidate => candidate.LogicalFactKey, StringComparer.Ordinal))
        {
            judged.AddRange(Resolve(group.ToList()));
        }

        return judged
            .OrderBy(selection => selection.Candidate.SemanticIdentity, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Picks the version of one logical fact that was in force at the cutoff.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The latest publication at or before the cutoff wins, which is what a reader standing at the
    /// cutoff would have seen. Earlier versions are recorded as superseded rather than dropped: that
    /// a figure was later revised is itself a fact about the evidence, and a snapshot that hid it
    /// would make a restatement invisible.
    /// </para>
    /// <para>
    /// <strong>A tie is refused, not broken.</strong> Two disagreeing versions published at the same
    /// instant have no answer to "which one did the reader see", and inventing one - by row order, by
    /// surrogate id, by source name - would make the snapshot depend on something with no meaning.
    /// Identical values at the same instant are not a tie; they are the same fact twice.
    /// </para>
    /// </remarks>
    private static IEnumerable<ResearchSelection> Resolve(List<ResearchCandidate> versions)
    {
        if (versions.Count == 1)
        {
            return [Include(versions[0])];
        }

        var latest = versions.Max(candidate => candidate.PublishedAtUtc);
        var contenders = versions.Where(candidate => candidate.PublishedAtUtc == latest).ToList();

        var distinctValues = contenders
            .Select(candidate => candidate.ValueCanonical)
            .Distinct(StringComparer.Ordinal)
            .Count();

        if (distinctValues > 1)
        {
            return versions.Select(candidate => new ResearchSelection(
                candidate,
                PointInTimeDecision.ExcludedAmbiguous,
                $"{contenders.Count} versions of '{candidate.LogicalFactKey}' were published at "
                + $"{Instant(latest)} with {distinctValues} different values. Refused rather than resolved: "
                + "nothing in the evidence says which one a reader would have seen."));
        }

        // One value at the latest instant. The first by semantic identity is selected so the choice
        // is canonical rather than incidental; any other copy of it is a duplicate, not a rival.
        var selected = contenders.OrderBy(c => c.SemanticIdentity, StringComparer.Ordinal).First();

        return versions.Select(candidate =>
            ReferenceEquals(candidate, selected)
                ? Include(candidate)
                : candidate.PublishedAtUtc == latest
                    ? new ResearchSelection(
                        candidate,
                        PointInTimeDecision.DuplicateEquivalent,
                        $"The same value for '{candidate.LogicalFactKey}' at {Instant(latest)}, already selected.")
                    : new ResearchSelection(
                        candidate,
                        PointInTimeDecision.SupersededByEarlierKnowableRevision,
                        $"Published {Instant(candidate.PublishedAtUtc)}; a later version knowable by the cutoff "
                        + $"was published {Instant(latest)}."));
    }

    private static ResearchSelection Include(ResearchCandidate candidate) =>
        new(candidate,
            PointInTimeDecision.Included,
            $"Published {Instant(candidate.PublishedAtUtc)}, at or before the cutoff.");

    private static string Instant(DateTime instant) => instant.ToString("O", CultureInfo.InvariantCulture);
}
