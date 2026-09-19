using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Features;

/// <summary>
/// A contradiction reaches the feature layer as a contradiction, not as an absence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The defect INT-1C found and INT-1D closes.</strong> When two knowable versions of one
/// logical fact disagree, the point-in-time selector includes neither - correctly, since nothing
/// in the evidence chooses between them. But what reached a feature afterwards was simply nothing,
/// so a subject whose revenue had been <em>contradicted</em> was reported exactly like a subject
/// that had never filed one. <see cref="FeatureStatus.AmbiguousInput"/> existed for this case and
/// was never produced by anything.
/// </para>
/// <para>
/// The two call for opposite responses. "Nobody told us" is a coverage gap that more acquisition
/// closes; "we were told two incompatible things" is a contradiction that acquiring more of the
/// same evidence cannot touch. Reporting them identically hides the second behind the first.
/// </para>
/// <para>
/// What follows checks the correction and, just as importantly, its limits: nothing here picks a
/// version, averages them, orders them by publication, or refuses a value that was computed from
/// evidence the contradiction never touched.
/// </para>
/// </remarks>
public sealed class FeatureAmbiguityPropagationTests
{
    private const string Alpha = "0000000001";

    /// <summary>Two publications of one logical fact, at one instant, disagreeing.</summary>
    private static IEnumerable<ResearchCandidate> Contradicted(
        string subject,
        string attribute,
        int year,
        decimal first,
        decimal second)
    {
        yield return FeatureEvidence.Datum(
            subject, attribute, FeatureEvidence.Day(year, 12, 31),
            FeatureEvidence.Day(year + 1, 3, 1), first, record: "a");

        yield return FeatureEvidence.Datum(
            subject, attribute, FeatureEvidence.Day(year, 12, 31),
            FeatureEvidence.Day(year + 1, 3, 1), second, record: "b");
    }

    // ---- the snapshot carries the refusal ---------------------------------------------------------

    [Fact]
    public void The_snapshot_records_the_contradicted_fact_and_neither_of_its_values()
    {
        var snapshot = FeatureEvidence.Snapshot(
            Contradicted(Alpha, FinancialFigures.Revenue, 2023, 110m, 999m));

        var fact = Assert.Single(snapshot.Ambiguities);

        Assert.Equal(Alpha, fact.SubjectKey);
        Assert.Equal(FinancialFigures.Revenue, fact.Attribute);
        Assert.Equal(ResearchSources.SecEdgar, fact.SourceId);
        Assert.Equal(2, fact.CompetingVersions);

        // Neither figure is anywhere in the snapshot: there is nothing downstream could choose
        // between even if some later rule wanted to.
        Assert.Empty(snapshot.For(Alpha, FinancialFigures.Revenue));
        Assert.DoesNotContain(snapshot.Canonical(), line => line.Contains("999", StringComparison.Ordinal));
    }

    [Fact]
    public void A_contradiction_is_matched_against_a_feature_s_declared_families()
    {
        // An ambiguous cash-flow line explains nothing about revenue growth, which does not read
        // it. Matching by declared requirement rather than by name is what keeps an unrelated
        // contradiction from being offered as a reason.
        var snapshot = FeatureEvidence.Snapshot(
        [
            .. Contradicted(Alpha, FinancialFigures.OperatingCashFlow, 2023, 5m, 9m),
        ]);

        Assert.Single(snapshot.AmbiguousFor(Alpha));

        Assert.Empty(snapshot.AmbiguousFor(Alpha, RevenueGrowthYearOverYearFeature.Contract));
        Assert.Empty(snapshot.AmbiguousFor(Alpha, AnnualRatioFeature.NetMargin.Definition));
    }

    // ---- the engine names it ------------------------------------------------------------------------

    [Fact]
    public void A_feature_whose_required_fact_was_contradicted_reports_AmbiguousInput()
    {
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
                .. Contradicted(Alpha, FinancialFigures.Revenue, 2023, 110m, 999m),
            ]),
            [Alpha]);

        var growth = FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.AmbiguousInput, growth.Status);
        Assert.Null(growth.Value);

        // And it says which fact, so the refusal can be acted on rather than merely counted.
        Assert.Contains("disagree", growth.Detail, StringComparison.Ordinal);
        Assert.Contains(FinancialFigures.Revenue, growth.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void The_contradiction_outranks_the_absence_it_would_otherwise_look_like()
    {
        // Without the correction this subject reports MissingRequiredInput - it has one revenue
        // period, and the feature needs two. That statement is true and it is the wrong answer:
        // the second period exists and was refused for disagreeing with itself.
        var contradicted = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
                .. Contradicted(Alpha, FinancialFigures.Revenue, 2023, 110m, 999m),
            ]),
            [Alpha]);

        var genuinelyAbsent = FeatureEvidence.Run(
            FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m)]),
            [Alpha]);

        Assert.Equal(
            FeatureStatus.AmbiguousInput,
            FeatureEvidence.Result(contradicted, ResearchFeatureKeys.RevenueGrowthYoY, Alpha).Status);

        Assert.Equal(
            FeatureStatus.MissingRequiredInput,
            FeatureEvidence.Result(genuinelyAbsent, ResearchFeatureKeys.RevenueGrowthYoY, Alpha).Status);
    }

    [Fact]
    public void Only_the_features_that_read_the_contradicted_family_are_affected()
    {
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
                .. Contradicted(Alpha, FinancialFigures.CurrentAssets, 2023, 5m, 9m),
            ]),
            [Alpha]);

        // The current ratio reads current-assets and is refused as ambiguous.
        Assert.Equal(
            FeatureStatus.AmbiguousInput,
            FeatureEvidence.Result(run, ResearchFeatureKeys.CurrentRatio, Alpha).Status);

        // Revenue growth does not read it, and keeps the refusal that is actually true of it.
        Assert.Equal(
            FeatureStatus.MissingRequiredInput,
            FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueGrowthYoY, Alpha).Status);
    }

    // ---- and it never refuses a real answer ----------------------------------------------------------

    [Fact]
    public void A_value_computed_from_untouched_evidence_is_not_refused()
    {
        // Three clean annual revenues and a contradicted fourth. Year-on-year growth over the two
        // clean periods is a real number computed from evidence the contradiction never touched,
        // and refusing it would discard a correct answer in the name of caution.
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2021, 80m),
                FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
                .. Contradicted(Alpha, FinancialFigures.CurrentLiabilities, 2022, 5m, 9m),
            ]),
            [Alpha]);

        var growth = FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.Computed, growth.Status);
        Assert.Equal(0.25m, growth.Value!.Amount);
    }

    [Fact]
    public void Nothing_in_the_refusal_path_can_reach_either_disagreeing_value()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
            .. Contradicted(Alpha, FinancialFigures.Revenue, 2023, 110m, 999m),
        ]);

        // The carried record has no value field at all, so there is no version to pick, no
        // ordering to break the tie with, and nothing to average. The count of competing versions
        // is the whole of what survives.
        var fact = Assert.Single(snapshot.Ambiguities);

        Assert.DoesNotContain(
            typeof(AmbiguousDatum).GetProperties(),
            property => property.Name.Contains("Value", StringComparison.Ordinal));

        Assert.Equal($"{ResearchSources.SecEdgar}|{fact.LogicalFactKey}|2", fact.Canonical());
    }

    // ---- identity --------------------------------------------------------------------------------------

    [Fact]
    public void The_contradiction_is_bound_into_the_input_digest()
    {
        var withContradiction = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
            .. Contradicted(Alpha, FinancialFigures.Revenue, 2023, 110m, 999m),
        ]);

        var without = FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m)]);

        // The two admit identical evidence - one revenue period each - and stand on different
        // states of the world. A digest that could not tell them apart would let two environments
        // disagreeing about what was contradicted claim to have answered the same question.
        Assert.Equal(without.Count, withContradiction.Count);
        Assert.NotEqual(without.Digest(), withContradiction.Digest());
    }

    [Fact]
    public void The_digest_does_not_depend_on_the_order_the_contradictions_arrived_in()
    {
        var candidates = new List<ResearchCandidate>
        {
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
        };

        candidates.AddRange(Contradicted(Alpha, FinancialFigures.Revenue, 2023, 110m, 999m));
        candidates.AddRange(Contradicted(Alpha, FinancialFigures.TotalAssets, 2023, 1m, 2m));

        Assert.Equal(
            FeatureEvidence.Snapshot(candidates).Digest(),
            FeatureEvidence.Snapshot(Enumerable.Reverse(candidates).ToList()).Digest());
    }
}
