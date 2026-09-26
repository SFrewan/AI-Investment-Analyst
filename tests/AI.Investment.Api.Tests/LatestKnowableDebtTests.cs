using AI.Investment.Domain.Compliance.Shariah;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The point-in-time debt selector: what was knowable, what supersedes what, and what refuses.
/// </summary>
/// <remarks>
/// These are the rules that decide whether a historical ratio means anything. A selector that
/// reaches for a figure published after the cutoff produces a study that could never have been run,
/// and one that silently picks between disagreeing figures produces a number no filer reported.
/// </remarks>
public sealed class LatestKnowableDebtTests
{
    private static readonly DateTime Cutoff = new(2022, 4, 30, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The ordinary case.</summary>
    [Fact]
    public void The_latest_published_balance_is_selected()
    {
        var selection = LatestKnowableDebt.Select(
            [Point("2021-12-31", "2022-02-23", 748_511_000m)], Cutoff);

        Assert.Equal(DebtSelectionStatus.Selected, selection.Status);
        Assert.True(selection.IsSelected);
        Assert.Equal(748_511_000m, selection.Point!.Amount);
    }

    /// <summary>The sealed aggregation takes the latest balance-sheet date, not the latest filing.</summary>
    [Fact]
    public void The_latest_balance_sheet_date_wins()
    {
        var selection = LatestKnowableDebt.Select(
            [
                Point("2021-12-31", "2022-02-23", 748_511_000m),
                Point("2021-09-30", "2022-03-01", 700_000_000m),
            ],
            Cutoff);

        Assert.Equal(new DateOnly(2021, 12, 31), selection.Point!.AsOf);
    }

    /// <summary>
    /// D: a period that ended before the cutoff but was published after it is not knowable.
    /// </summary>
    [Fact]
    public void A_balance_published_after_the_cutoff_is_refused()
    {
        var selection = LatestKnowableDebt.Select(
            [Point("2022-03-31", "2022-05-10", 900_000_000m)], Cutoff);

        Assert.Equal(DebtSelectionStatus.NotYetKnowable, selection.Status);
        Assert.Null(selection.Point);
    }

    /// <summary>C: a later figure never displaces an earlier one at a cutoff that precedes it.</summary>
    [Fact]
    public void A_current_figure_is_not_projected_backward()
    {
        var points = new[]
        {
            Point("2021-12-31", "2022-02-23", 748_511_000m),
            Point("2022-12-31", "2023-02-22", 1_500_000_000m),
        };

        var early = LatestKnowableDebt.Select(points, Cutoff);
        var late = LatestKnowableDebt.Select(points, new DateTime(2023, 4, 30, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(748_511_000m, early.Point!.Amount);
        Assert.Equal(1_500_000_000m, late.Point!.Amount);
    }

    /// <summary>E: an amendment supersedes from its acceptance, and not one day earlier.</summary>
    [Fact]
    public void An_amendment_supersedes_only_from_its_own_publication()
    {
        var points = new[]
        {
            Point("2021-12-31", "2022-02-23", 748_511_000m, accession: "0000860731-22-000011"),
            Point("2021-12-31", "2022-06-15", 760_000_000m, accession: "0000860731-22-000044"),
        };

        var before = LatestKnowableDebt.Select(points, Cutoff);
        var after = LatestKnowableDebt.Select(points, new DateTime(2022, 6, 30, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(748_511_000m, before.Point!.Amount);
        Assert.Equal(760_000_000m, after.Point!.Amount);
    }

    /// <summary>G: equally authoritative figures that disagree refuse rather than let one win.</summary>
    [Fact]
    public void Conflicting_same_day_figures_refuse()
    {
        var selection = LatestKnowableDebt.Select(
            [
                Point("2021-12-31", "2022-02-23", 748_511_000m, source: "Raw"),
                Point("2021-12-31", "2022-02-23", 748_512_000m, source: "Normalized"),
            ],
            Cutoff);

        Assert.Equal(DebtSelectionStatus.ConflictingFacts, selection.Status);
        Assert.Null(selection.Point);
        Assert.False(selection.IsSelected);
    }

    /// <summary>A disagreement in currency alone is still a disagreement.</summary>
    [Fact]
    public void The_same_amount_in_two_currencies_refuses()
    {
        var selection = LatestKnowableDebt.Select(
            [
                Point("2021-12-31", "2022-02-23", 500_000_000m),
                Point("2021-12-31", "2022-02-23", 500_000_000m, currency: "EUR"),
            ],
            Cutoff);

        Assert.Equal(DebtSelectionStatus.ConflictingFacts, selection.Status);
    }

    /// <summary>H: one fact reported by two sources collapses, and never refuses.</summary>
    [Fact]
    public void An_equivalent_duplicate_collapses()
    {
        var selection = LatestKnowableDebt.Select(
            [
                Point("2021-12-31", "2022-02-23", 748_511_000m, source: "Raw"),
                Point("2021-12-31", "2022-02-23", 748_511_000m, source: "Normalized"),
            ],
            Cutoff);

        Assert.Equal(DebtSelectionStatus.Selected, selection.Status);
        Assert.Equal(748_511_000m, selection.Point!.Amount);
    }

    /// <summary>The answer does not depend on the order the evidence arrived in.</summary>
    [Fact]
    public void The_selection_is_order_invariant()
    {
        var points = new[]
        {
            Point("2021-12-31", "2022-02-23", 748_511_000m, accession: "b"),
            Point("2021-12-31", "2022-02-23", 748_511_000m, accession: "a"),
            Point("2020-12-31", "2021-02-20", 600_000_000m, accession: "c"),
            Point("2022-12-31", "2023-02-22", 900_000_000m, accession: "d"),
        };

        var forward = LatestKnowableDebt.Select(points, Cutoff);
        var reversed = LatestKnowableDebt.Select(points.Reverse().ToList(), Cutoff);

        Assert.Equal(forward.Status, reversed.Status);
        Assert.Equal(forward.Point!.Amount, reversed.Point!.Amount);
        Assert.Equal(forward.Point.Accession, reversed.Point.Accession);
    }

    /// <summary>An empty history is distinguished from one that is merely not yet knowable.</summary>
    [Fact]
    public void No_evidence_and_not_yet_knowable_are_different_answers()
    {
        Assert.Equal(
            DebtSelectionStatus.NoEvidence,
            LatestKnowableDebt.Select(Array.Empty<KnowableDebtPoint>(), Cutoff).Status);

        Assert.Equal(
            DebtSelectionStatus.NotYetKnowable,
            LatestKnowableDebt.Select([Point("2022-03-31", "2022-05-10", 1m)], Cutoff).Status);
    }

    /// <summary>The defaults refuse, and a refusal never carries a figure.</summary>
    [Fact]
    public void The_defaults_refuse()
    {
        Assert.Equal(DebtSelectionStatus.NotEvaluated, default);
        Assert.Equal("research.shariah.latest-knowable-debt@1", LatestKnowableDebt.SelectorId);
        Assert.Throws<ArgumentNullException>(() => LatestKnowableDebt.Select(null!, Cutoff));

        foreach (var selection in new[]
        {
            LatestKnowableDebt.Select(Array.Empty<KnowableDebtPoint>(), Cutoff),
            LatestKnowableDebt.Select([Point("2022-03-31", "2022-05-10", 1m)], Cutoff),
        })
        {
            Assert.Null(selection.Point);
            Assert.False(selection.IsSelected);
        }
    }

    private static KnowableDebtPoint Point(
        string asOf, string published, decimal amount,
        string currency = "USD", string source = "Raw", string accession = "acc")
        => new(
            DateOnly.Parse(asOf, System.Globalization.CultureInfo.InvariantCulture),
            DateTime.Parse(published, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal
                | System.Globalization.DateTimeStyles.AssumeUniversal),
            amount,
            currency,
            source,
            accession);
}
