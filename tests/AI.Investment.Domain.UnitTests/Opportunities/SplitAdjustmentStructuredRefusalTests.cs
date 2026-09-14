using System.Globalization;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Opportunities;

/// <summary>
/// That an unexplained-discontinuity refusal carries the step it was decided on, as data, and that exposing it
/// changed no decision and no message.
/// </summary>
/// <remarks>
/// <para>
/// Gate 6's sealed rule records every refusal with "both session dates, the move, and the reason" and must never
/// be silent. Before this, the dates and the move existed only inside the explanation's prose, and the harnesses
/// that needed them recovered them with a regular expression. These tests pin that the structured values are the
/// adjuster's own and that nothing else moved.
/// </para>
/// <para>
/// <strong>The golden cases were captured from the unchanged Domain assembly</strong> (F8.7, before the edit):
/// refusal kind, usability, restated closes and the explanation, byte for byte.
/// </para>
/// </remarks>
public sealed class SplitAdjustmentStructuredRefusalTests
{
    private static readonly DateTime Start = new(2026, 1, 5, 21, 0, 0, DateTimeKind.Utc);

    private const string Tail =
        ", which no known split explains. A step that size is a corporate action the platform has not been told "
        + "about, or a bad row; either way the series cannot be screened as it stands.";

    // Rows, in order: unexplained step; a split too small for the step; a split-explained step; a zero split ratio;
    // exactly half; just above half; a non-positive close skipped; two steps (the first decides); a fall just over
    // half; the empty series.
    public static TheoryData<decimal[], int, decimal, SeriesRefusal, bool, string, string> Golden => new()
    {
        { [400m, 404m, 101m, 102m], -1, 0m, SeriesRefusal.UnexplainedDiscontinuity, false, "", "the close moved 75% between 2026-01-06 and 2026-01-07" + Tail },
        { [400m, 404m, 40m, 41m], 2, 2m, SeriesRefusal.UnexplainedDiscontinuity, false, "", "the close moved 80.2% between 2026-01-06 and 2026-01-07" + Tail },
        { [400m, 404m, 101m, 102m], 2, 4m, SeriesRefusal.None, true, "100,101,101,102", "" },
        { [100m, 101m], 1, 0m, SeriesRefusal.UnusableSplitRatio, false, "", "a split effective 2026-01-06 states a ratio of 0, which cannot restate a price." },
        { [10m, 15m], -1, 0m, SeriesRefusal.None, true, "10,15", "" },
        { [10m, 15.01m], -1, 0m, SeriesRefusal.UnexplainedDiscontinuity, false, "", "the close moved 50.1% between 2026-01-05 and 2026-01-06" + Tail },
        { [100m, 0m, 300m, 301m], -1, 0m, SeriesRefusal.None, true, "100,0,300,301", "" },
        { [100m, 100m, 20m, 20m, 100m], -1, 0m, SeriesRefusal.UnexplainedDiscontinuity, false, "", "the close moved 80% between 2026-01-06 and 2026-01-07" + Tail },
        { [100m, 49.9m], -1, 0m, SeriesRefusal.UnexplainedDiscontinuity, false, "", "the close moved 50.1% between 2026-01-05 and 2026-01-06" + Tail },
        { [], -1, 0m, SeriesRefusal.None, true, "", "" },
    };

    /// <summary>The same golden cases, carrying only what the presence rule needs.</summary>
    public static IEnumerable<object[]> Presence => Golden.Select(row => row[..4]);

    /// <summary>Every decision and every message is byte-identical to the pre-change assembly's.</summary>
    [Theory]
    [MemberData(nameof(Golden))]
    public void Decisions_and_messages_are_unchanged(
        decimal[] closes,
        int splitDay,
        decimal splitRatio,
        SeriesRefusal refusal,
        bool usable,
        string restated,
        string explanation)
    {
        var result = Apply(closes, splitDay, splitRatio);

        Assert.Equal(refusal, result.Refusal);
        Assert.Equal(usable, result.IsUsable);
        Assert.Equal(restated, string.Join(",", result.Prices.Select(p => p.Close.ToString(CultureInfo.InvariantCulture))));
        Assert.Equal(explanation, result.Explanation);
    }

    /// <summary>The structured step exists exactly for an unexplained-discontinuity refusal, and never otherwise.</summary>
    [Theory]
    [MemberData(nameof(Presence))]
    public void The_structured_step_is_present_exactly_for_an_unexplained_discontinuity(
        decimal[] closes,
        int splitDay,
        decimal splitRatio,
        SeriesRefusal refusal)
    {
        var result = Apply(closes, splitDay, splitRatio);

        Assert.Equal(refusal, result.Refusal);
        Assert.Equal(refusal == SeriesRefusal.UnexplainedDiscontinuity, result.Discontinuity is not null);
    }

    [Fact]
    public void The_step_is_the_pair_the_decision_was_made_on_and_the_move_is_the_computed_one()
    {
        var result = Apply([400m, 404m, 101m, 102m], -1, 0m);

        var step = Assert.IsType<SeriesDiscontinuity>(result.Discontinuity);

        Assert.Equal(Start.AddDays(1), step.PreviousSessionCloseUtc);
        Assert.Equal(Start.AddDays(2), step.CurrentSessionCloseUtc);
        Assert.Equal(new DateOnly(2026, 1, 6), step.PreviousSessionDate);
        Assert.Equal(new DateOnly(2026, 1, 7), step.CurrentSessionDate);
        Assert.Equal(404m, step.PreviousClose);
        Assert.Equal(101m, step.CurrentClose);
        Assert.Equal(Math.Abs(101m - 404m) / 404m, step.Move);
        Assert.Equal(0.75m, step.Move);
        Assert.Equal(SplitAdjustment.DefaultMaxUnexplainedMove, step.MaxUnexplainedMove);
        Assert.True(step.Move > step.MaxUnexplainedMove);
    }

    [Fact]
    public void The_step_carries_the_closes_as_restated_by_the_known_splits()
    {
        // A ten-for-one step described as two-for-one: the pre-split closes are halved, and the refusal is judged
        // between the restated 202 and the raw 40.
        var result = Apply([400m, 404m, 40m, 41m], 2, 2m);

        var step = Assert.IsType<SeriesDiscontinuity>(result.Discontinuity);

        Assert.Equal(202m, step.PreviousClose);
        Assert.Equal(40m, step.CurrentClose);
        Assert.Equal(Math.Abs(40m - 202m) / 202m, step.Move);
    }

    [Fact]
    public void Only_the_first_refused_step_is_carried_as_the_decision_names_only_the_first()
    {
        var result = Apply([100m, 100m, 20m, 20m, 100m], -1, 0m);

        var step = Assert.IsType<SeriesDiscontinuity>(result.Discontinuity);

        Assert.Equal(new DateOnly(2026, 1, 6), step.PreviousSessionDate);
        Assert.Equal(new DateOnly(2026, 1, 7), step.CurrentSessionDate);
        Assert.Equal(0.8m, step.Move);
    }

    /// <summary>The explanation is written from the same values the structured step carries.</summary>
    [Theory]
    [InlineData(new[] { 400.0, 404.0, 101.0, 102.0 })]
    [InlineData(new[] { 10.0, 15.01 })]
    [InlineData(new[] { 100.0, 49.9 })]
    [InlineData(new[] { 100.0, 100.0, 20.0, 20.0, 100.0 })]
    public void The_explanation_agrees_with_the_structured_step(double[] closes)
    {
        var result = Apply([.. closes.Select(c => (decimal)c)], -1, 0m);

        var step = Assert.IsType<SeriesDiscontinuity>(result.Discontinuity);

        var percent = CanonicalNumber.Text(decimal.Round(step.Move * 100m, 1));
        var from = step.PreviousSessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = step.CurrentSessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        Assert.StartsWith($"the close moved {percent}% between {from} and {to}", result.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Ordinary_data_never_produces_a_structured_step()
    {
        Assert.Null(Apply([], -1, 0m).Discontinuity);
        Assert.Null(Apply([100m], -1, 0m).Discontinuity);
        Assert.Null(Apply([100m, 80m, 78m, 79m], -1, 0m).Discontinuity);
        Assert.Null(Apply([10m, 15m], -1, 0m).Discontinuity);
        Assert.Null(Apply([100m, 0m, 300m, 301m], -1, 0m).Discontinuity);
        Assert.Null(Apply([400m, 404m, 101m, 102m], 2, 4m).Discontinuity);
        Assert.Null(Apply([100m, 101m], 1, 0m).Discontinuity);
    }

    [Fact]
    public void The_public_refusal_factory_is_unchanged_and_carries_no_step() =>
        Assert.Null(AdjustedSeries.Refused(SeriesRefusal.UnexplainedDiscontinuity, "stated elsewhere").Discontinuity);

    private static AdjustedSeries Apply(decimal[] closes, int splitDay, decimal splitRatio)
    {
        var prices = closes.Select((close, index) => new ClosingPrice(Start.AddDays(index), close)).ToList();

        ShareSplit[] splits = splitDay < 0 ? [] : [new ShareSplit(Start.AddDays(splitDay), splitRatio)];

        return SplitAdjustment.Apply(prices, splits, SplitAdjustment.DefaultMaxUnexplainedMove);
    }
}
