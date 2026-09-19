using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Domain.UnitTests.Research.Features;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Ranking;

/// <summary>
/// The ranking engine: what it orders, what it refuses, and what its digests bind.
/// </summary>
/// <remarks>
/// Every run below is built from candidate observations through the real selector and the real
/// feature engine, so these are tests of the path production uses rather than of a stand-in.
/// </remarks>
public sealed class ResearchRankingEngineTests
{
    private const string Alpha = "0000000001";
    private const string Beta = "0000000002";
    private const string Gamma = "0000000003";
    private const string Delta = "0000000004";
    private const string Epsilon = "0000000005";

    /// <summary>
    /// Four companies whose growth and margin orderings deliberately disagree, so a defect that
    /// collapsed the two components into one would show as an ordering nobody expected.
    /// </summary>
    private static ResearchRanking FourCompanies() => RankingEvidence.Rank(
        RankingEvidence.Run(
            [
                // growth 0.50, margin 0.10
                .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                // growth 0.20, margin 0.30
                .. RankingEvidence.Company(Beta, 100m, 120m, 36m),
                // growth 0.10, margin 0.05
                .. RankingEvidence.Company(Gamma, 100m, 110m, 5.5m),
                // growth 0.40, margin 0.25
                .. RankingEvidence.Company(Delta, 100m, 140m, 35m),
            ],
            [Alpha, Beta, Gamma, Delta]));

    [Fact]
    public void Every_eligible_subject_is_ranked_and_every_other_is_refused_by_name()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 36m),
                    .. RankingEvidence.WithoutNetIncome(Gamma, 100m, 110m),
                    // A prior revenue of zero: the growth feature has both periods it needs and
                    // refuses anyway, because the ratio is undefined. A different failure from
                    // Epsilon's, and it must be reported as a different one.
                    .. RankingEvidence.Company(Delta, 0m, 140m, 35m),
                    .. RankingEvidence.WithoutPriorRevenue(Epsilon, 140m, 35m),
                ],
                [Alpha, Beta, Gamma, Delta, Epsilon]));

        Assert.Equal(5, ranking.Outcomes.Count);
        Assert.Equal(2, ranking.Denominators.Ranked);

        // Nobody is dropped. Every member of the universe has an outcome and every outcome has a
        // stated verdict - there is no silent exclusion anywhere in the result.
        Assert.All(ranking.Outcomes, outcome =>
            Assert.NotEqual(RankingEligibility.Unjudged, outcome.Eligibility.Eligibility));

        Assert.Equal(
            RankingEligibility.MissingRequiredFeature,
            RankingEvidence.Outcome(ranking, Gamma).Eligibility.Eligibility);

        Assert.Equal(
            RankingEligibility.RefusedRequiredFeature,
            RankingEvidence.Outcome(ranking, Delta).Eligibility.Eligibility);

        Assert.Equal(
            ResearchFeatureKeys.RevenueGrowthYoY.Value,
            RankingEvidence.Outcome(ranking, Delta).Eligibility.DecidedByFeature);

        // One revenue year is a different failure from a zero prior year: the feature never
        // became eligible at all, so the refusal names the absent evidence rather than the
        // arithmetic that could not be performed on it.
        Assert.Equal(
            RankingEligibility.MissingRequiredFeature,
            RankingEvidence.Outcome(ranking, Epsilon).Eligibility.Eligibility);
    }

    [Fact]
    public void A_refused_subject_has_no_score_and_no_rank_rather_than_a_zero()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.WithoutNetIncome(Beta, 100m, 110m),
                ],
                [Alpha, Beta]));

        var refused = RankingEvidence.Outcome(ranking, Beta);

        // The single most consequential rule in the layer. A zero would sort below every measured
        // subject and be indistinguishable from one measured and found poor.
        Assert.Null(refused.ResearchOpportunityScore);
        Assert.Null(refused.ResearchRank);
        Assert.Empty(refused.Components);
        Assert.False(refused.IsRanked);
    }

    [Fact]
    public void The_score_is_the_weighted_sum_of_the_components_and_nothing_else()
    {
        var ranking = FourCompanies();

        foreach (var outcome in ranking.Ranked)
        {
            Assert.Equal(2, outcome.Components.Count);

            Assert.Equal(
                outcome.Components.Sum(component => component.Contribution),
                outcome.ResearchOpportunityScore);

            foreach (var component in outcome.Components)
            {
                Assert.Equal(component.Weight * component.Normalised, component.Contribution);
                Assert.True(component.Normalised > 0m && component.Normalised < 1m);
            }
        }
    }

    [Fact]
    public void The_ordering_reflects_both_components_rather_than_either_alone()
    {
        var ranking = FourCompanies();

        // growth positions: Gamma .125, Beta .375, Delta .625, Alpha .875
        // margin positions: Gamma .125, Alpha .375, Delta .625, Beta .875
        // equal weights:    Gamma .125, Beta .625, Delta .625, Alpha .625
        var byRank = ranking.Ranked.ToDictionary(
            outcome => outcome.SubjectKey, outcome => outcome.ResearchRank!.Value, StringComparer.Ordinal);

        Assert.Equal(4, byRank[Gamma]);

        // Alpha leads on growth and Beta on margin; under equal weights they tie with Delta, and
        // the tie is reported rather than broken by whichever was enumerated first.
        Assert.Equal(byRank[Alpha], byRank[Beta]);
        Assert.Equal(byRank[Alpha], byRank[Delta]);
        Assert.Equal(1, byRank[Alpha]);
    }

    [Fact]
    public void Ties_take_the_same_rank_and_the_next_distinct_score_skips_the_ranks_consumed()
    {
        var ranking = FourCompanies();

        var ranks = ranking.Ranked.Select(outcome => outcome.ResearchRank!.Value).ToList();

        // Competition rank: 1, 1, 1, 4. Dense rank would have said 1, 1, 1, 2 and ordinal would
        // have invented three different positions for three identical scores.
        Assert.Equal<int>([1, 1, 1, 4], ranks);
    }

    [Fact]
    public void Every_denominator_travels_with_the_ranking()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 36m),
                    .. RankingEvidence.WithoutNetIncome(Gamma, 100m, 110m),
                ],
                [Alpha, Beta, Gamma]),
            sealedMembers: 400);

        var denominators = ranking.Denominators;

        Assert.Equal(400, denominators.SealedUniverseMembers);
        Assert.Equal(3, denominators.UniverseAtCutoff);
        Assert.Equal(2, denominators.RankingEligible);
        Assert.Equal(2, denominators.Ranked);

        // And they are four different numbers with four different names, so "rank 1 of 2" cannot
        // be reported as "rank 1 of 400".
        Assert.Equal("UniverseAtCutoff", denominators.EligibleOfUniverse.DenominatorName);
        Assert.Equal("SealedUniverseMembers", denominators.UniverseOfSealed.DenominatorName);
    }

    [Fact]
    public void Denominators_that_cannot_describe_a_real_ranking_are_refused()
    {
        Assert.Throws<DomainRuleViolationException>(() => RankingDenominators.Of(400, 500, 0, 0));
        Assert.Throws<DomainRuleViolationException>(() => RankingDenominators.Of(400, 308, 400, 0));
        Assert.Throws<DomainRuleViolationException>(() => RankingDenominators.Of(400, 308, 10, 20));
    }

    [Fact]
    public void Evidence_confidence_is_reported_beside_the_score_and_never_inside_it()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    RankingEvidence.SecondFamily(Alpha),
                    .. RankingEvidence.Company(Beta, 100m, 150m, 15m),
                ],
                [Alpha, Beta]));

        var corroborated = RankingEvidence.Outcome(ranking, Alpha);
        var single = RankingEvidence.Outcome(ranking, Beta);

        Assert.Equal(EvidenceConfidence.CorroboratedMultiFamily, corroborated.Confidence.Confidence);
        Assert.Equal(EvidenceConfidence.SingleAuthoritativeFamily, single.Confidence.Confidence);

        // Identical figures, identical scores. Corroboration did not move the number - it is
        // carried, not multiplied in, which is the whole point of separating the two.
        Assert.Equal(corroborated.ResearchOpportunityScore, single.ResearchOpportunityScore);
        Assert.Equal(corroborated.ResearchRank, single.ResearchRank);
    }

    [Fact]
    public void Confidence_agrees_with_the_corroboration_primitive_by_construction()
    {
        var run = RankingEvidence.Run(
            [
                .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                RankingEvidence.SecondFamily(Alpha),
                .. RankingEvidence.Company(Beta, 100m, 150m, 15m),
            ],
            [Alpha, Beta]);

        var ranking = RankingEvidence.Rank(run);

        var primitive = SignalPrimitiveEvaluator
            .Evaluate(ResearchSignalPrimitives.InputQualityPass, run)
            .ToDictionary(result => result.SubjectKey, result => result.Verdict, StringComparer.Ordinal);

        // The confidence tiers read the same feature and the same threshold the primitive does, so
        // the two cannot come to disagree. If they ever did, one of them would be quietly
        // redefining corroboration.
        foreach (var outcome in ranking.Outcomes)
        {
            Assert.Equal(
                primitive[outcome.SubjectKey] == SignalVerdict.Pass,
                outcome.Confidence.CorroborationPrimitivePasses);
        }
    }

    [Fact]
    public void The_same_question_over_the_same_evidence_reproduces_exactly()
    {
        Assert.True(FourCompanies().ReproducedBy(FourCompanies()));
    }

    [Fact]
    public void A_ranking_over_a_universe_with_no_eligible_subject_refuses_everyone()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [.. RankingEvidence.WithoutNetIncome(Alpha, 100m, 110m)],
                [Alpha, Beta]));

        Assert.Equal(0, ranking.Denominators.RankingEligible);
        Assert.Equal(0, ranking.Denominators.Ranked);
        Assert.Empty(ranking.Ranked);
        Assert.All(ranking.Outcomes, outcome => Assert.Null(outcome.ResearchOpportunityScore));

        // And the input digest still exists, so a run that ranked nobody is still a reproducible
        // statement about what it stood on rather than an absence.
        Assert.NotEmpty(ranking.InputDigest);
    }

    [Fact]
    public void Ranking_a_run_that_did_not_compute_a_required_feature_is_refused()
    {
        var run = new FeatureEngine([new LatestRevenueFeature()]).Run(
            new FeatureRunRequest(
                KnowledgeCutoff.At(RankingEvidence.Cutoff),
                "test-universe",
                FeatureSubjectScope.Company,
                [Alpha]),
            FeatureEvidence.Snapshot(RankingEvidence.Company(Alpha, 100m, 150m, 15m)));

        var refused = Assert.Throws<DomainRuleViolationException>(
            () => new ResearchRankingEngine(ResearchScoreCatalogue.V1).Rank(run, 400));

        Assert.Equal("ResearchRankingEngine.FeatureNotInRun", refused.Rule);
    }

    [Fact]
    public void Ranking_a_run_over_a_different_kind_of_subject_is_refused()
    {
        var run = new FeatureEngine(ResearchFeatureCatalogue.Security).Run(
            new FeatureRunRequest(
                KnowledgeCutoff.At(RankingEvidence.Cutoff),
                "test-universe",
                FeatureSubjectScope.Security,
                ["AAPL.US"]),
            FeatureEvidence.Snapshot([]));

        var refused = Assert.Throws<DomainRuleViolationException>(
            () => new ResearchRankingEngine(ResearchScoreCatalogue.V1).Rank(run, 400));

        Assert.Equal("ResearchRankingEngine.SubjectScopeMismatch", refused.Rule);
    }
}
