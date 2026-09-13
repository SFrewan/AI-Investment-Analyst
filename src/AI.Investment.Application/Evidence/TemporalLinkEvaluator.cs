namespace AI.Investment.Application.Evidence;

/// <summary>What a temporal comparison is for. F6v §5.2 admits different dates for different purposes.</summary>
public enum TemporalLinkPurpose
{
    /// <summary>Unset. Refused.</summary>
    Unknown = 0,

    /// <summary>Filing selection (S1): the index report date, and only that.</summary>
    Selection = 1,

    /// <summary>Breach correspondence (S4): a date the document itself states for an event or an effect.</summary>
    BreachCorrespondence = 2,
}

/// <summary>The outcome of a temporal comparison. Never "resolved".</summary>
public enum TemporalCorrespondence
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>Every admissible date lies inside the closed interval.</summary>
    InsideInterval = 1,

    /// <summary>Every admissible date lies outside the closed interval.</summary>
    OutsideInterval = 2,

    /// <summary>No date admissible for the purpose was supplied.</summary>
    NoAdmissibleDate = 3,

    /// <summary>Admissible dates fall both inside and outside. Not resolved in either direction.</summary>
    Ambiguous = 4,
}

/// <summary>Which date a comparison used.</summary>
public enum TemporalDateRole
{
    /// <summary>Unset.</summary>
    None = 0,

    /// <summary>The index report date - the earliest event an 8-K reports.</summary>
    ReportDate = 1,

    /// <summary>The single "On <em>date</em>" an item states.</summary>
    EventDate = 2,

    /// <summary>A date an item states something takes effect on.</summary>
    EffectiveDate = 3,
}

/// <summary>A closed date interval <c>[From, To]</c>, both ends inclusive.</summary>
public sealed record BreachInterval
{
    public BreachInterval(DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            throw new ArgumentException($"A breach interval cannot end ({to:O}) before it begins ({from:O}).", nameof(to));
        }

        From = from;
        To = to;
    }

    public DateOnly From { get; }

    public DateOnly To { get; }

    /// <summary>Inclusive at both ends. A date equal to either boundary is inside.</summary>
    public bool Contains(DateOnly date) => date >= From && date <= To;
}

/// <summary>
/// Every date an item of filing evidence carries, each in its own field.
/// </summary>
/// <remarks>
/// Filing date, acceptance instant and stated dates are carried so a caller cannot lose them - and so
/// the evaluator can visibly refuse them. None of the three is admissible for any purpose here.
/// </remarks>
public sealed record TemporalEvidence(
    DateOnly? FilingDate,
    DateTime? AcceptedAtUtc,
    DateOnly? ReportDate,
    DateOnly? EventDate,
    IReadOnlyList<DateOnly> EffectiveDates,
    IReadOnlyList<DateOnly> StatedDates)
{
    /// <summary>The dates of one parsed item, with its filing's metadata.</summary>
    public static TemporalEvidence Of(FilingPointer filing, ItemEvidence item)
    {
        ArgumentNullException.ThrowIfNull(filing);
        ArgumentNullException.ThrowIfNull(item);

        return new TemporalEvidence(
            filing.FilingDate,
            filing.AcceptedAtUtc,
            filing.ReportDate,
            item.EventDate,
            item.EffectiveDates.Select(e => e.Date).Distinct().Order().ToList().AsReadOnly(),
            item.StatedDates);
    }

    /// <summary>The dates of a filing alone, before any document is read.</summary>
    public static TemporalEvidence Of(FilingPointer filing)
    {
        ArgumentNullException.ThrowIfNull(filing);

        return new TemporalEvidence(filing.FilingDate, filing.AcceptedAtUtc, filing.ReportDate, null, [], []);
    }
}

/// <summary>A temporal verdict and the exact dates it rested on.</summary>
public sealed record TemporalLinkResult(
    TemporalLinkPurpose Purpose,
    TemporalCorrespondence Correspondence,
    IReadOnlyList<(TemporalDateRole Role, DateOnly Date)> DatesUsed);

/// <summary>
/// Compares filing evidence dates with a breach interval, admitting only the dates F6v admits.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The admissibility table, applied literally.</strong> For selection, only the index report
/// date. For breach correspondence, only a date the document states - the item's single event date and
/// any effective dates. The filing date, the acceptance instant and a list of several stated dates are
/// admissible for neither: a filing date is when EDGAR assigned the filing, an acceptance instant is when
/// it became public, and neither is when anything happened.
/// </para>
/// <para>
/// <strong>No substitution.</strong> When the admissible date is missing, the answer is
/// <see cref="TemporalCorrespondence.NoAdmissibleDate"/>. Nothing falls back to the report date for a
/// correspondence, and nothing falls back to the filing date for anything.
/// </para>
/// <para>
/// <strong>It resolves nothing.</strong> Inside the interval is a correspondence of dates - necessary
/// for a later state, never sufficient for resolution.
/// </para>
/// </remarks>
public static class TemporalLinkEvaluator
{
    public static TemporalLinkResult Evaluate(TemporalLinkPurpose purpose, BreachInterval interval, TemporalEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(interval);
        ArgumentNullException.ThrowIfNull(evidence);

        var admissible = purpose switch
        {
            TemporalLinkPurpose.Selection => evidence.ReportDate is { } report
                ? [(TemporalDateRole.ReportDate, report)]
                : new List<(TemporalDateRole Role, DateOnly Date)>(),

            TemporalLinkPurpose.BreachCorrespondence => CorrespondenceDates(evidence),

            _ => throw new ArgumentOutOfRangeException(nameof(purpose), purpose, "A temporal comparison must state its purpose."),
        };

        if (admissible.Count == 0)
        {
            return new TemporalLinkResult(purpose, TemporalCorrespondence.NoAdmissibleDate, []);
        }

        var inside = admissible.Count(d => interval.Contains(d.Date));

        var correspondence = inside == admissible.Count
            ? TemporalCorrespondence.InsideInterval
            : inside == 0
                ? TemporalCorrespondence.OutsideInterval
                : TemporalCorrespondence.Ambiguous;

        return new TemporalLinkResult(purpose, correspondence, admissible.AsReadOnly());
    }

    private static List<(TemporalDateRole Role, DateOnly Date)> CorrespondenceDates(TemporalEvidence evidence)
    {
        var dates = new List<(TemporalDateRole Role, DateOnly Date)>();

        if (evidence.EventDate is { } eventDate)
        {
            dates.Add((TemporalDateRole.EventDate, eventDate));
        }

        dates.AddRange(evidence.EffectiveDates.Distinct().Order().Select(d => (TemporalDateRole.EffectiveDate, d)));

        return dates;
    }
}
