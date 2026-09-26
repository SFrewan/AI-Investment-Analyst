namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>Why a point-in-time debt selection did or did not yield a figure.</summary>
public enum DebtSelectionStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>One figure was selected as the latest knowable balance.</summary>
    Selected = 1,

    /// <summary>No debt evidence of any date exists for this subject.</summary>
    NoEvidence = 2,

    /// <summary>Evidence exists, but none of it had been published by the cutoff.</summary>
    NotYetKnowable = 3,

    /// <summary>Two figures of equal authority disagree, and no precedence rule separates them.</summary>
    ConflictingFacts = 4,
}

/// <summary>One knowable debt figure.</summary>
/// <param name="AsOf">The balance-sheet date the figure speaks about.</param>
/// <param name="PublishedAtUtc">The instant it first became knowable to anyone.</param>
/// <param name="Currency">The currency as reported. Never converted here.</param>
/// <param name="Source">Which evidence family carried it, used only to break ties deterministically.</param>
/// <param name="Accession">The document it came from, used only to break ties deterministically.</param>
public sealed record KnowableDebtPoint(
    DateOnly AsOf,
    DateTime PublishedAtUtc,
    decimal Amount,
    string Currency,
    string Source,
    string Accession);

/// <summary>The outcome of a selection.</summary>
public sealed record DebtSelection(DebtSelectionStatus Status, KnowableDebtPoint? Point, string Reason)
{
    /// <summary>True only when a figure was selected.</summary>
    public bool IsSelected => Status == DebtSelectionStatus.Selected && Point is not null;
}

/// <summary>
/// The sealed <c>LatestKnowablePeriod</c> aggregation, applied to debt evidence at a cutoff.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Publication time gates admissibility, and period end never does.</strong> A balance sheet
/// dated 31 March and published on 10 May was not knowable on 30 April, however faithfully it
/// describes March. Selecting on the period alone is the single most common way a point-in-time
/// study is quietly wrong, so evidence published after the cutoff is discarded before anything else
/// is considered.
/// </para>
/// <para>
/// <strong>An amendment is resolved by chronology, a disagreement is refused.</strong> The same
/// balance-sheet date republished later carrying a new figure is a restatement, and the later
/// publication wins - but only from the moment it was accepted, never backwards. Two figures for one
/// balance-sheet date published on the same day disagree with equal authority; the sealed
/// methodology states no precedence rule to separate them, so this refuses rather than invent one.
/// Averaging them, or taking whichever arrived first, would each produce a number no filer reported.
/// </para>
/// <para>
/// <strong>Nothing is projected backwards and nothing is carried beyond what exists.</strong> A
/// figure is either knowable at the cutoff or it is not; there is no interpolation, no extrapolation
/// and no most-recent-value fallback that ignores publication.
/// </para>
/// </remarks>
public static class LatestKnowableDebt
{
    /// <summary>The selector identity, changed when the selection rules change meaning.</summary>
    public const string SelectorId = "research.shariah.latest-knowable-debt@1";

    /// <summary>Selects the latest debt figure knowable at <paramref name="cutoffUtc"/>.</summary>
    public static DebtSelection Select(IReadOnlyList<KnowableDebtPoint> points, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count == 0)
        {
            return new DebtSelection(
                DebtSelectionStatus.NoEvidence, null, "no debt evidence exists for this subject");
        }

        var admissible = points.Where(point => point.PublishedAtUtc <= cutoffUtc).ToList();

        if (admissible.Count == 0)
        {
            return new DebtSelection(
                DebtSelectionStatus.NotYetKnowable, null,
                "debt evidence exists but none of it had been published at this cutoff");
        }

        // The sealed aggregation asks for the latest period, among what was knowable.
        var latest = admissible.Max(point => point.AsOf);
        var atLatest = admissible.Where(point => point.AsOf == latest).ToList();

        // A restatement supersedes by publication date; same-day figures have equal authority.
        var newest = atLatest.Max(point => DateOnly.FromDateTime(point.PublishedAtUtc));
        var winners = atLatest
            .Where(point => DateOnly.FromDateTime(point.PublishedAtUtc) == newest)
            .ToList();

        if (winners.Select(point => (point.Amount, point.Currency)).Distinct().Count() > 1)
        {
            return new DebtSelection(
                DebtSelectionStatus.ConflictingFacts, null,
                "two equally authoritative figures for the same balance-sheet date disagree, and "
                + "the sealed methodology states no precedence rule to separate them");
        }

        // Equivalent duplicates are one fact indexed twice, and collapse on a deterministic key so
        // that input order cannot change the answer.
        return new DebtSelection(
            DebtSelectionStatus.Selected,
            winners
                .OrderBy(point => point.Source, StringComparer.Ordinal)
                .ThenBy(point => point.Accession, StringComparer.Ordinal)
                .First(),
            "the latest balance-sheet date among the evidence published at or before the cutoff");
    }
}
