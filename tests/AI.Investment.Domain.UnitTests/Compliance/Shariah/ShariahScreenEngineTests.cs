using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Compliance.Shariah;

/// <summary>
/// The screening arithmetic and its refusals, at every boundary a real screen would meet.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every threshold below is arbitrary and none is a ruling.</strong> What is being tested
/// is the mechanism: that a value exactly on a line is decided by the comparison the methodology
/// declared rather than by the arithmetic's accident, that a missing input refuses instead of
/// becoming zero, that a later restatement cannot reach an earlier cutoff, and that contradiction
/// is distinguished from absence.
/// </para>
/// <para>
/// The refusals matter more than the passes. A screen that computes correctly but treats an
/// absent debt figure as zero would clear almost every company that has never reported one.
/// </para>
/// </remarks>
public sealed class ShariahScreenEngineTests
{
    private const string Alpha = "0000000001";

    private static readonly DateTime Cutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static ShariahFinancialInput Input(
        ShariahFinancialConcept concept,
        decimal value,
        int year = 2023,
        int publishedYear = 2024,
        string currency = "USD",
        string record = "r1") =>
        new(concept,
            new DateTime(year, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(publishedYear, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            value,
            currency,
            $"sec-edgar|{Alpha}|{concept}|{year}|{record}");

    private static BusinessActivityEvidence Activity(
        string category,
        decimal? share = null,
        int publishedYear = 2024,
        string record = "a1") =>
        new(category,
            new DateTime(publishedYear, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            share,
            $"classification|{Alpha}|{category}|{publishedYear}|{record}");

    // ---- the boundary ---------------------------------------------------------------------------

    [Theory]
    [InlineData(0.3332, true)]
    [InlineData(0.3333, false)]
    [InlineData(0.3334, false)]
    public void A_strictly_below_comparison_decides_the_line_exactly(decimal ratio, bool passes)
    {
        // Denominator 1,000,000 so the numerator is the ratio in whole units and the arithmetic
        // is exact in decimal - no floating-point accident can decide the boundary case.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, ratio * 1_000_000m),
                Input(ShariahFinancialConcept.TotalAssets, 1_000_000m),
            ]);

        Assert.Equal(
            passes ? ShariahEligibility.Eligible : ShariahEligibility.ExcludedFinancialScreen,
            result.Outcome);

        Assert.Equal(ratio, result.Value);
    }

    [Fact]
    public void An_inclusive_comparison_decides_the_line_the_other_way()
    {
        // Exactly the same inputs, exactly the same threshold, opposite outcome. Which comparison
        // a methodology declares is a real difference between rulings, not a detail.
        var inputs = new[]
        {
            Input(ShariahFinancialConcept.TotalDebt, 333_300m),
            Input(ShariahFinancialConcept.TotalAssets, 1_000_000m),
        };

        Assert.Equal(
            ShariahEligibility.ExcludedFinancialScreen,
            ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, inputs).Outcome);

        Assert.Equal(
            ShariahEligibility.Eligible,
            ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssetsInclusive, Alpha, Cutoff, inputs).Outcome);
    }

    /// <summary>
    /// The declared result scale is applied before the comparison, and can decide the line.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A ratio of 0.333299999999 is below a threshold of 0.3333 as a number, and rounds onto it at
    /// six decimal places. Under a strictly-below comparison the two scales therefore disagree
    /// about the same company on the same evidence.
    /// </para>
    /// <para>
    /// <strong>That is a consequence of the methodology's own rounding choice, not an
    /// accident</strong>, and it is pinned here so nobody discovers it in a screening result.
    /// Both figures are exact in decimal; no floating-point error is involved at any point.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_declared_result_scale_is_applied_before_the_comparison()
    {
        var inputs = new[]
        {
            Input(ShariahFinancialConcept.TotalDebt, 333_299_999_999m),
            Input(ShariahFinancialConcept.TotalAssets, 1_000_000_000_000m),
        };

        var coarse = ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, inputs);
        var fine = ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssetsFineScale, Alpha, Cutoff, inputs);

        Assert.Equal(0.3333m, coarse.Value);
        Assert.Equal(ShariahEligibility.ExcludedFinancialScreen, coarse.Outcome);

        Assert.Equal(0.333299999999m, fine.Value);
        Assert.Equal(ShariahEligibility.Eligible, fine.Outcome);
    }

    // ---- missing, zero, negative ---------------------------------------------------------------------

    [Fact]
    public void A_missing_numerator_refuses_rather_than_becoming_zero()
    {
        // The single most consequential refusal in the subsystem: a zero numerator passes almost
        // any debt threshold, so treating an unreported figure as zero would clear the companies
        // the platform knows least about.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [Input(ShariahFinancialConcept.TotalAssets, 1_000_000m)]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, result.Outcome);
        Assert.Null(result.Value);
        Assert.Null(result.Numerator);
        Assert.Contains("Missing is not zero", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_denominator_refuses()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [Input(ShariahFinancialConcept.TotalDebt, 1_000m)]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, result.Outcome);
        Assert.Null(result.Denominator);
    }

    [Fact]
    public void A_zero_denominator_refuses_rather_than_dividing()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 1_000m),
                Input(ShariahFinancialConcept.TotalAssets, 0m),
            ]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, result.Outcome);
        Assert.Null(result.Value);
    }

    [Fact]
    public void A_negative_denominator_refuses_rather_than_inverting_the_comparison()
    {
        // A negative base silently flips which side of the threshold a ratio lands on, so a
        // company with negative net assets would pass a debt screen it should fail.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.LiquidityOverNetAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.CashAndEquivalents, 100m),
                Input(ShariahFinancialConcept.InterestBearingSecurities, 50m),
                Input(ShariahFinancialConcept.TotalAssets, 1_000m),
                Input(ShariahFinancialConcept.AccountsReceivable, 2_000m),
            ]);

        Assert.Equal(ShariahEligibility.AmbiguousEvidence, result.Outcome);
        Assert.Null(result.Value);
    }

    [Fact]
    public void A_summed_numerator_and_a_subtracted_denominator_term_are_applied_as_declared()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.LiquidityOverNetAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.CashAndEquivalents, 100m),
                Input(ShariahFinancialConcept.InterestBearingSecurities, 50m),
                Input(ShariahFinancialConcept.TotalAssets, 1_000m),
                Input(ShariahFinancialConcept.AccountsReceivable, 400m),
            ]);

        Assert.Equal(150m, result.Numerator);
        Assert.Equal(600m, result.Denominator);
        Assert.Equal(0.25m, result.Value);
        Assert.Equal(ShariahEligibility.Eligible, result.Outcome);
    }

    // ---- point-in-time -----------------------------------------------------------------------------------

    [Fact]
    public void A_fact_published_after_the_cutoff_is_not_visible_to_the_screen()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 100m),
                Input(ShariahFinancialConcept.TotalAssets, 1_000m, publishedYear: 2025),
            ]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, result.Outcome);
    }

    [Fact]
    public void A_later_restatement_cannot_reach_an_earlier_screen()
    {
        // The same period, restated far higher, published after the cutoff. A screen standing at
        // the cutoff must use what was knowable then, not the final value.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 100m, record: "original"),
                Input(ShariahFinancialConcept.TotalDebt, 900m, publishedYear: 2025, record: "restated"),
                Input(ShariahFinancialConcept.TotalAssets, 1_000m),
            ]);

        Assert.Equal(100m, result.Numerator);
        Assert.Equal(0.1m, result.Value);
        Assert.Equal(ShariahEligibility.Eligible, result.Outcome);
    }

    [Fact]
    public void The_latest_knowable_revision_of_a_period_is_the_one_used()
    {
        // Two publications before the cutoff. A reader standing at the cutoff had seen both, and
        // the later one is what they would have used.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 100m, publishedYear: 2024, record: "first"),
                Input(
                    ShariahFinancialConcept.TotalDebt,
                    200m,
                    year: 2023,
                    publishedYear: 2024,
                    record: "second") with
                {
                    PublishedAtUtc = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                },
                Input(ShariahFinancialConcept.TotalAssets, 1_000m),
            ]);

        Assert.Equal(200m, result.Numerator);
    }

    [Fact]
    public void A_local_cutoff_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha,
            new DateTime(2024, 6, 30, 0, 0, 0, DateTimeKind.Local),
            []));
    }

    // ---- currency and periods --------------------------------------------------------------------------------

    [Fact]
    public void Inputs_in_different_currencies_are_refused_rather_than_added()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 100m),
                Input(ShariahFinancialConcept.TotalAssets, 1_000m, currency: "EUR"),
            ]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, result.Outcome);
        Assert.Contains("currencies", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_trailing_window_with_too_few_periods_refuses_rather_than_averaging_what_exists()
    {
        // The rule declares a four-period mean. Averaging the two that happen to be there would
        // answer a different question under the same rule key.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAveragedCap, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 100m),
                Input(ShariahFinancialConcept.MarketCapitalisation, 1_000m, year: 2023),
                Input(ShariahFinancialConcept.MarketCapitalisation, 1_200m, year: 2022),
            ]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, result.Outcome);
        Assert.Contains("4 period", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_trailing_window_with_enough_periods_takes_the_declared_mean()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.DebtOverAveragedCap, Alpha, Cutoff,
            [
                Input(ShariahFinancialConcept.TotalDebt, 100m),
                Input(ShariahFinancialConcept.MarketCapitalisation, 1_000m, year: 2023),
                Input(ShariahFinancialConcept.MarketCapitalisation, 1_000m, year: 2022),
                Input(ShariahFinancialConcept.MarketCapitalisation, 1_000m, year: 2021),
                Input(ShariahFinancialConcept.MarketCapitalisation, 2_000m, year: 2020),
            ]);

        Assert.Equal(1_250m, result.Denominator);
        Assert.Equal(0.08m, result.Value);
    }

    // ---- activity screens ------------------------------------------------------------------------------------

    [Fact]
    public void Explicit_prohibited_activity_evidence_excludes()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff,
            [Activity("synthetic-prohibited-category")]);

        Assert.Equal(ShariahEligibility.ExcludedBusinessActivity, result.Outcome);
    }

    [Fact]
    public void Explicit_permissible_activity_evidence_passes()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff,
            [Activity("synthetic-some-other-category")]);

        Assert.Equal(ShariahEligibility.Eligible, result.Outcome);
        Assert.Equal<string>(["synthetic-some-other-category"], result.DetectedCategories);
    }

    [Fact]
    public void A_tolerated_activity_uses_the_measured_share_and_the_declared_comparison()
    {
        var below = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ToleratedActivity, Alpha, Cutoff,
            [Activity("synthetic-tolerated-category", share: 0.04m)]);

        var onTheLine = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ToleratedActivity, Alpha, Cutoff,
            [Activity("synthetic-tolerated-category", share: 0.05m)]);

        Assert.Equal(ShariahEligibility.Eligible, below.Outcome);
        Assert.Equal(0.04m, below.MeasuredShare);

        // StrictlyBelow, so exactly on the line fails.
        Assert.Equal(ShariahEligibility.ExcludedBusinessActivity, onTheLine.Outcome);
    }

    [Fact]
    public void A_tolerated_activity_with_no_measured_share_refuses()
    {
        // The methodology tolerates a share, so the share has to be measurable. Treating an
        // unquantified exposure as within tolerance would grant a permission on no evidence.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ToleratedActivity, Alpha, Cutoff,
            [Activity("synthetic-tolerated-category")]);

        Assert.Equal(ShariahEligibility.InsufficientBusinessEvidence, result.Outcome);
        Assert.Null(result.MeasuredShare);
    }

    [Fact]
    public void Conflicting_activity_shares_are_ambiguous_rather_than_resolved()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ToleratedActivity, Alpha, Cutoff,
            [
                Activity("synthetic-tolerated-category", share: 0.02m, record: "a"),
                Activity("synthetic-tolerated-category", share: 0.40m, record: "b"),
            ]);

        Assert.Equal(ShariahEligibility.AmbiguousEvidence, result.Outcome);
        Assert.Null(result.MeasuredShare);
    }

    [Fact]
    public void No_activity_evidence_refuses_rather_than_assuming_anything()
    {
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff, []);

        Assert.Equal(ShariahEligibility.InsufficientBusinessEvidence, result.Outcome);
        Assert.Contains("cannot be inferred from its name", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Activity_evidence_published_after_the_cutoff_is_not_visible()
    {
        // A classification published in 2025 says nothing about what the company did in 2024, and
        // treating it as if it did is the backward projection this stage exists to prevent.
        var result = ShariahScreenEngine.Evaluate(
            SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff,
            [Activity("synthetic-prohibited-category", publishedYear: 2025)]);

        Assert.Equal(ShariahEligibility.InsufficientBusinessEvidence, result.Outcome);
    }

    // ---- order invariance -----------------------------------------------------------------------------------

    [Fact]
    public void Neither_screen_depends_on_the_order_evidence_arrived_in()
    {
        var inputs = new[]
        {
            Input(ShariahFinancialConcept.TotalDebt, 100m),
            Input(ShariahFinancialConcept.TotalAssets, 1_000m),
            Input(ShariahFinancialConcept.CashAndEquivalents, 5m),
        };

        Assert.Equal(
            ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, inputs).Digest(),
            ShariahScreenEngine.Evaluate(
                SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, inputs.Reverse().ToArray()).Digest());

        var activity = new[]
        {
            Activity("synthetic-other", record: "a"),
            Activity("synthetic-another", record: "b"),
        };

        Assert.Equal(
            ShariahScreenEngine.Evaluate(SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff, activity).Digest(),
            ShariahScreenEngine.Evaluate(
                SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff, activity.Reverse().ToArray()).Digest());
    }

    [Fact]
    public void A_refused_result_carries_no_invented_numbers()
    {
        var result = ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, []);

        Assert.Null(result.Numerator);
        Assert.Null(result.Denominator);
        Assert.Null(result.Value);
        Assert.True(result.Refused);
        Assert.False(result.Passed);
    }
}
