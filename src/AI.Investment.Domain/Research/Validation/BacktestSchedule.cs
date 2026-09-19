using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Validation;

/// <summary>Which chronological slice of the schedule a ranking date belongs to.</summary>
/// <remarks>
/// <para>
/// <strong>Chronological, never random.</strong> A random split would put a subject's June ranking
/// in the training set and its July ranking in the holdout, and the two overlap in evidence and in
/// forward window - so the holdout would be scored on information the development set had already
/// shown. Time order is the only split that makes a holdout mean anything for a time series.
/// </para>
/// <para>
/// <strong>All three are evaluation-only in this build</strong>, because tuning is forbidden and
/// Score V1 is frozen. The partitions exist so the discipline is in place before there is anything
/// to gain by breaking it - which is the only time it can be established honestly.
/// </para>
/// </remarks>
public enum BacktestPartition
{
    /// <summary>Not assigned. Never produced.</summary>
    Unjudged = 0,

    /// <summary>The earliest slice. Where a future stage would be allowed to look while iterating.</summary>
    Development = 1,

    /// <summary>The middle slice. Where a future stage would check what it learned.</summary>
    Validation = 2,

    /// <summary>The final slice. Evaluated once, under a frozen definition, and never tuned against.</summary>
    Holdout = 3,
}

/// <summary>One pre-registered ranking date and the partition it falls in.</summary>
public sealed record ScheduledRanking(DateTime CutoffUtc, BacktestPartition Partition)
{
    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture,
        $"{CutoffUtc:yyyy-MM-dd}={Partition}");
}

/// <summary>
/// The fixed set of historical ranking dates, and the chronological partitions over them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Sealed before any outcome was computed.</strong> The date range is derived
/// mechanically from what the data can support simultaneously - financial evidence, universe
/// membership, and enough forward sessions for the longest horizon - and the calendar rule is
/// fixed: the last calendar day of each month, at midnight UTC. No "best market day" logic, no
/// skipping a month whose coverage or returns look inconvenient.
/// </para>
/// <para>
/// <strong>The last calendar day rather than the last trading day</strong> on purpose. A trading
/// calendar would be a second source of truth about which days are sessions, and this platform
/// holds none; a calendar month-end is a rule that needs no data to evaluate and lands the same
/// way in every environment. The window then opens on the first session published after it,
/// whichever day that turns out to be.
/// </para>
/// </remarks>
public sealed record BacktestSchedule
{
    private readonly List<ScheduledRanking> _rankings;

    private BacktestSchedule(
        DateTime firstCutoffUtc,
        DateTime lastCutoffUtc,
        List<ScheduledRanking> rankings,
        int developmentCount,
        int validationCount,
        int holdoutCount)
    {
        FirstCutoffUtc = firstCutoffUtc;
        LastCutoffUtc = lastCutoffUtc;
        _rankings = rankings;
        DevelopmentCount = developmentCount;
        ValidationCount = validationCount;
        HoldoutCount = holdoutCount;
    }

    /// <summary>The share of ranking dates in the earliest slice.</summary>
    public const decimal DevelopmentShare = 0.60m;

    /// <summary>The share in the middle slice.</summary>
    public const decimal ValidationShare = 0.20m;

    /// <summary>The calendar rule, stated so it can be checked rather than inferred.</summary>
    public const string CalendarRule =
        "The last calendar day of each month, at 00:00:00 UTC, from the first month-end at or "
        + "after the earliest supported cutoff to the last at or before the latest. No trading "
        + "calendar is consulted and no month is skipped.";

    public DateTime FirstCutoffUtc { get; }

    public DateTime LastCutoffUtc { get; }

    public IReadOnlyList<ScheduledRanking> Rankings => _rankings;

    public int DevelopmentCount { get; }

    public int ValidationCount { get; }

    public int HoldoutCount { get; }

    public IReadOnlyList<DateTime> Cutoffs => _rankings.Select(entry => entry.CutoffUtc).ToList();

    /// <summary>
    /// Builds the schedule between two instants the caller derived from the data.
    /// </summary>
    /// <param name="earliestSupportedUtc">
    /// The earliest cutoff the evidence supports - financial history deep enough to compute the
    /// score's components, and universe membership in force.
    /// </param>
    /// <param name="latestSupportedUtc">
    /// The latest cutoff for which the longest horizon still completes inside the price coverage.
    /// </param>
    public static BacktestSchedule Between(DateTime earliestSupportedUtc, DateTime latestSupportedUtc)
    {
        if (earliestSupportedUtc.Kind != DateTimeKind.Utc || latestSupportedUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(
                nameof(earliestSupportedUtc), "Both bounds must be UTC.");
        }

        if (latestSupportedUtc < earliestSupportedUtc)
        {
            throw new DomainRuleViolationException(
                "BacktestSchedule.EmptyRange",
                $"The latest supported cutoff {latestSupportedUtc:O} is before the earliest "
                + $"{earliestSupportedUtc:O}. There is no period the data supports, and a schedule "
                + "over none of it would be a backtest of nothing reported as a backtest.");
        }

        var cutoffs = new List<DateTime>();

        // Walk months from the first of the earliest month, taking each month's last day. Walking
        // by month-start rather than by adding a month to a month-end avoids the case where
        // 31 January plus one month is 28 February and the walk silently loses a month.
        var cursor = new DateTime(
            earliestSupportedUtc.Year, earliestSupportedUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        while (true)
        {
            var end = MonthEnd(cursor);

            if (end > latestSupportedUtc)
            {
                break;
            }

            if (end >= earliestSupportedUtc)
            {
                cutoffs.Add(end);
            }

            cursor = cursor.AddMonths(1);
        }

        if (cutoffs.Count < 3)
        {
            throw new DomainRuleViolationException(
                "BacktestSchedule.TooFewDates",
                $"{cutoffs.Count} monthly cutoffs fall in the supported range, and three "
                + "chronological partitions cannot be formed from fewer than three. A schedule "
                + "that reported a partition with no dates would report a holdout nobody had run.");
        }

        // Counts are floor-based so Development and Validation never borrow from the holdout, and
        // the holdout takes the remainder. Fixed before any outcome was seen.
        var development = (int)decimal.Floor(cutoffs.Count * DevelopmentShare);
        var validation = (int)decimal.Floor(cutoffs.Count * ValidationShare);
        var holdout = cutoffs.Count - development - validation;

        var rankings = cutoffs
            .Select((cutoff, index) => new ScheduledRanking(
                cutoff,
                index < development
                    ? BacktestPartition.Development
                    : index < development + validation
                        ? BacktestPartition.Validation
                        : BacktestPartition.Holdout))
            .ToList();

        return new BacktestSchedule(
            cutoffs[0], cutoffs[^1], rankings, development, validation, holdout);
    }

    /// <summary>The ranking dates in one partition, in chronological order.</summary>
    public IReadOnlyList<DateTime> Partition(BacktestPartition partition) => _rankings
        .Where(entry => entry.Partition == partition)
        .Select(entry => entry.CutoffUtc)
        .ToList();

    public IReadOnlyList<string> Canonical() =>
    [
        $"calendar-rule={CalendarRule}",
        $"development-share={FeatureNumericPolicy.Canonical(DevelopmentShare)}",
        $"validation-share={FeatureNumericPolicy.Canonical(ValidationShare)}",
        $"count={_rankings.Count.ToString(CultureInfo.InvariantCulture)}",
        .. _rankings.Select(entry => $"cutoff={entry.Canonical()}"),
    ];

    /// <summary>The semantic identity of the schedule and its partition boundaries.</summary>
    public string Digest() => ResearchDigest.Of("int1d-backtest-schedule@1", Canonical());

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{_rankings.Count} monthly cutoffs {FirstCutoffUtc:yyyy-MM} to {LastCutoffUtc:yyyy-MM}: "
            + $"{DevelopmentCount} development, {ValidationCount} validation, {HoldoutCount} holdout");

    /// <summary>The last calendar day of the month containing an instant, at midnight UTC.</summary>
    private static DateTime MonthEnd(DateTime instant) => new(
        instant.Year,
        instant.Month,
        DateTime.DaysInMonth(instant.Year, instant.Month),
        0, 0, 0,
        DateTimeKind.Utc);
}
