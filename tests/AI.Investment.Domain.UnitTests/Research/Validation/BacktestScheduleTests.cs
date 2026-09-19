using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Validation;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Validation;

/// <summary>
/// The schedule and its partitions, which have to be right before any outcome is looked at.
/// </summary>
/// <remarks>
/// <strong>A schedule that could be adjusted after seeing results is not a schedule.</strong>
/// Every property below exists so the set of evaluation dates and the boundaries between
/// development, validation and holdout are a function of the data's extent and nothing else -
/// not of which months happened to look good.
/// </remarks>
public sealed class BacktestScheduleTests
{
    private static DateTime Utc(int year, int month, int day) =>
        new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Every_cutoff_is_the_last_calendar_day_of_its_month()
    {
        var schedule = BacktestSchedule.Between(Utc(2022, 1, 15), Utc(2023, 6, 15));

        Assert.All(
            schedule.Cutoffs,
            cutoff => Assert.Equal(
                DateTime.DaysInMonth(cutoff.Year, cutoff.Month), cutoff.Day));

        Assert.All(schedule.Cutoffs, cutoff => Assert.Equal(DateTimeKind.Utc, cutoff.Kind));
        Assert.All(schedule.Cutoffs, cutoff => Assert.Equal(TimeSpan.Zero, cutoff.TimeOfDay));
    }

    [Fact]
    public void No_month_inside_the_supported_range_is_skipped()
    {
        // Including February and the month-length changes around it, which is where a naive
        // "add one month to the month-end" walk loses a month without saying so.
        var schedule = BacktestSchedule.Between(Utc(2023, 1, 1), Utc(2023, 12, 31));

        Assert.Equal(12, schedule.Rankings.Count);

        Assert.Equal<int>(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
            schedule.Cutoffs.Select(cutoff => cutoff.Month).ToList());

        Assert.Equal(Utc(2023, 1, 31), schedule.FirstCutoffUtc);
        Assert.Equal(Utc(2023, 2, 28), schedule.Cutoffs[1]);
        Assert.Equal(Utc(2023, 12, 31), schedule.LastCutoffUtc);
    }

    [Fact]
    public void A_leap_February_lands_on_the_twenty_ninth()
    {
        var schedule = BacktestSchedule.Between(Utc(2024, 1, 1), Utc(2024, 4, 30));

        Assert.Contains(Utc(2024, 2, 29), schedule.Cutoffs);
    }

    [Fact]
    public void A_month_end_before_the_earliest_supported_cutoff_is_excluded()
    {
        // The range opens mid-January, so January's month-end is inside the range and included;
        // a range opening after a month-end excludes it.
        var schedule = BacktestSchedule.Between(Utc(2023, 2, 1), Utc(2023, 12, 31));

        Assert.Equal(Utc(2023, 2, 28), schedule.FirstCutoffUtc);
        Assert.DoesNotContain(Utc(2023, 1, 31), schedule.Cutoffs);
    }

    [Fact]
    public void The_partitions_are_chronological_and_contiguous()
    {
        var schedule = BacktestSchedule.Between(Utc(2022, 1, 1), Utc(2024, 12, 31));

        Assert.Equal(36, schedule.Rankings.Count);
        Assert.Equal(21, schedule.DevelopmentCount);
        Assert.Equal(7, schedule.ValidationCount);
        Assert.Equal(8, schedule.HoldoutCount);

        var development = schedule.Partition(BacktestPartition.Development);
        var validation = schedule.Partition(BacktestPartition.Validation);
        var holdout = schedule.Partition(BacktestPartition.Holdout);

        // Every development date precedes every validation date, and every validation date
        // precedes every holdout date. A single overlap would let the holdout be scored on a
        // window the development set had already seen.
        Assert.True(development.Max() < validation.Min());
        Assert.True(validation.Max() < holdout.Min());

        Assert.Equal(schedule.Rankings.Count, development.Count + validation.Count + holdout.Count);
    }

    [Fact]
    public void Every_scheduled_date_is_assigned_to_exactly_one_partition()
    {
        var schedule = BacktestSchedule.Between(Utc(2022, 1, 1), Utc(2025, 6, 30));

        Assert.DoesNotContain(schedule.Rankings, entry => entry.Partition == BacktestPartition.Unjudged);

        Assert.Equal(
            schedule.Rankings.Count,
            schedule.Rankings.Select(entry => entry.CutoffUtc).Distinct().Count());
    }

    [Fact]
    public void The_holdout_takes_the_remainder_so_it_is_never_short_changed()
    {
        // Floor-based development and validation counts mean rounding always falls to the
        // holdout, which is the conservative direction: a larger holdout is a harder test.
        foreach (var months in new[] { 12, 17, 23, 31, 47 })
        {
            // The range must end on a month-end, or that month's cutoff falls outside it.
            var lastMonth = Utc(2020, 1, 1).AddMonths(months - 1);

            var schedule = BacktestSchedule.Between(
                Utc(2020, 1, 1),
                Utc(lastMonth.Year, lastMonth.Month, DateTime.DaysInMonth(lastMonth.Year, lastMonth.Month)));

            Assert.Equal(months, schedule.Rankings.Count);

            Assert.Equal(
                months - schedule.DevelopmentCount - schedule.ValidationCount,
                schedule.HoldoutCount);

            Assert.True(schedule.HoldoutCount > 0);
        }
    }

    [Fact]
    public void A_range_too_short_for_three_partitions_is_refused()
    {
        Assert.Throws<DomainRuleViolationException>(
            () => BacktestSchedule.Between(Utc(2024, 1, 1), Utc(2024, 2, 28)));
    }

    [Fact]
    public void An_inverted_range_is_refused_rather_than_silently_empty()
    {
        Assert.Throws<DomainRuleViolationException>(
            () => BacktestSchedule.Between(Utc(2024, 6, 30), Utc(2023, 6, 30)));
    }

    [Fact]
    public void A_local_bound_is_refused()
    {
        Assert.Throws<DomainValidationException>(
            () => BacktestSchedule.Between(
                new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Local), Utc(2024, 12, 31)));
    }

    [Fact]
    public void The_digest_binds_the_dates_the_partitions_and_the_shares()
    {
        var schedule = BacktestSchedule.Between(Utc(2022, 1, 1), Utc(2024, 12, 31));

        Assert.Equal(schedule.Digest(), BacktestSchedule.Between(Utc(2022, 1, 1), Utc(2024, 12, 31)).Digest());

        // A different range is a different schedule, and so is a different partitioning of the
        // same range - which is what makes it impossible to quietly move a boundary.
        Assert.NotEqual(
            schedule.Digest(),
            BacktestSchedule.Between(Utc(2022, 2, 1), Utc(2024, 12, 31)).Digest());

        Assert.Contains(schedule.Canonical(), line => line.StartsWith("calendar-rule=", StringComparison.Ordinal));
        Assert.Contains(schedule.Canonical(), line => line == "development-share=0.6");
        Assert.Contains(schedule.Canonical(), line => line == "cutoff=2022-01-31=Development");
        Assert.Contains(schedule.Canonical(), line => line == "cutoff=2024-12-31=Holdout");
    }
}
