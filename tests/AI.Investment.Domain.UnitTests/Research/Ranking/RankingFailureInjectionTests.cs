using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Domain.UnitTests.Research.Features;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Ranking;

/// <summary>
/// The ranking layer, attacked rather than demonstrated.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every failure a ranking can have is silent.</strong> A missing component scored as zero
/// still produces a position. A subject ranked before it joined the universe still produces a
/// position. A restatement leaking backwards still produces a position - a better one, which is
/// why look-ahead makes every strategy look profitable. None of these throw, and none of them are
/// visible in the output, so each one is provoked here and checked.
/// </para>
/// <para>
/// The evidence is hand-built and routed through the real selector and the real feature engine, so
/// what is under test is the production path rather than a convenient stand-in.
/// </para>
/// </remarks>
public sealed class RankingFailureInjectionTests
{
    private const string Alpha = "0000000001";
    private const string Beta = "0000000002";
    private const string Gamma = "0000000003";

    // ---- A and B: a missing component is never a low one ----------------------------------------

    [Fact]
    public void A_subject_missing_revenue_growth_is_refused_rather_than_scored_low()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 12m),
                    .. RankingEvidence.WithoutPriorRevenue(Gamma, 110m, 11m),
                ],
                [Alpha, Beta, Gamma]));

        var gamma = RankingEvidence.Outcome(ranking, Gamma);

        Assert.False(gamma.IsRanked);
        Assert.Null(gamma.ResearchOpportunityScore);

        // The decisive property: Gamma is absent from the ranked list entirely, rather than
        // sitting at the bottom of it where it would be read as "measured, and worst".
        Assert.DoesNotContain(ranking.Ranked, outcome => outcome.SubjectKey == Gamma);
        Assert.Equal(2, ranking.Denominators.Ranked);
    }

    [Fact]
    public void A_subject_missing_net_margin_is_refused_rather_than_scored_low()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 12m),
                    .. RankingEvidence.WithoutNetIncome(Gamma, 100m, 190m),
                ],
                [Alpha, Beta, Gamma]));

        var gamma = RankingEvidence.Outcome(ranking, Gamma);

        Assert.Equal(RankingEligibility.MissingRequiredFeature, gamma.Eligibility.Eligibility);
        Assert.Equal(ResearchFeatureKeys.NetMargin.Value, gamma.Eligibility.DecidedByFeature);

        // Gamma has by far the strongest revenue growth of the three. Renormalising over the
        // present component would have made the missing margin an advantage and put it first.
        Assert.Null(gamma.ResearchOpportunityScore);
    }

    [Fact]
    public void A_missing_component_never_reaches_the_comparison_population()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 36m),
                    .. RankingEvidence.WithoutNetIncome(Gamma, 100m, 190m),
                ],
                [Alpha, Beta, Gamma]));

        // Two eligible subjects, so each component's percentile is 0.25 or 0.75 - the values a
        // population of two produces. A phantom third value would have moved both.
        var positions = ranking.Ranked
            .SelectMany(outcome => outcome.Components)
            .Select(component => component.Normalised)
            .Distinct()
            .OrderBy(position => position)
            .ToList();

        Assert.Equal<decimal>([0.25m, 0.75m], positions);
    }

    // ---- C: ambiguity is refused, never resolved -------------------------------------------------

    [Fact]
    public void A_subject_resting_on_an_ambiguous_fact_is_refused_and_reported_separately()
    {
        // Two publications of the same logical fact at the same instant with different values.
        // Nothing in the evidence chooses between them, and the selector refuses rather than
        // picking one.
        var ambiguous = new[]
        {
            FeatureEvidence.Datum(
                Gamma, FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 110m, record: "a"),
            FeatureEvidence.Datum(
                Gamma, FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 999m, record: "b"),
        };

        var run = RankingEvidence.Run(
            [
                .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                .. RankingEvidence.Company(Beta, 100m, 120m, 12m),
                FeatureEvidence.AnnualRevenue(Gamma, 2022, 100m),
                .. ambiguous,
                FeatureEvidence.Datum(
                    Gamma, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                    FeatureEvidence.Day(2024, 3, 1), 11m),
            ],
            [Alpha, Beta, Gamma]);

        // The selector refused both versions, so by the time a feature looks the fact is simply
        // absent. Since INT-1D the snapshot carries the refusal itself, so the feature layer can
        // name the contradiction without the ranking layer reconstructing it.
        var growth = run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.RevenueGrowthYoY.Value)
            .Results
            .Single(result => result.SubjectKey == Gamma);

        Assert.Equal(FeatureStatus.AmbiguousInput, growth.Status);

        var ranking = RankingEvidence.Rank(run);

        var gamma = RankingEvidence.Outcome(ranking, Gamma);

        Assert.Equal(RankingEligibility.AmbiguousRequiredFeature, gamma.Eligibility.Eligibility);
        Assert.Null(gamma.ResearchOpportunityScore);

        // Reported as its own category rather than folded into "missing", and the confidence tier
        // says the same thing from the other side: the problem is disagreement, not narrowness.
        Assert.Equal(EvidenceConfidence.Ambiguous, gamma.Confidence.Confidence);
        Assert.Equal(1, ranking.ByEligibility[RankingEligibility.AmbiguousRequiredFeature]);
        Assert.Equal(1, ranking.ByConfidence[EvidenceConfidence.Ambiguous]);

        // Neither of the two disagreeing values was used anywhere.
        Assert.DoesNotContain(
            ranking.Ranked.SelectMany(outcome => outcome.Components),
            component => component.Raw.Amount is 999m or 110m);
    }

    // ---- D and E: the past does not move ---------------------------------------------------------

    [Fact]
    public void A_filing_published_after_the_cutoff_does_not_change_the_ranking_at_that_cutoff()
    {
        var early = new DateTime(2023, 6, 30, 0, 0, 0, DateTimeKind.Utc);

        var known = new List<ResearchCandidate>
        {
            FeatureEvidence.AnnualRevenue(Alpha, 2021, 100m),
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 150m),
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.NetIncome, FeatureEvidence.Day(2022, 12, 31),
                FeatureEvidence.Day(2023, 3, 1), 15m),
            FeatureEvidence.AnnualRevenue(Beta, 2021, 100m),
            FeatureEvidence.AnnualRevenue(Beta, 2022, 120m),
            FeatureEvidence.Datum(
                Beta, FinancialFigures.NetIncome, FeatureEvidence.Day(2022, 12, 31),
                FeatureEvidence.Day(2023, 3, 1), 36m),
        };

        var before = RankingEvidence.Rank(RankingEvidence.Run(known, [Alpha, Beta], early));

        // A spectacular 2023 for Beta, published in 2024. A reader standing in mid-2023 cannot see
        // it, and if the ranking moves then every backtest built on this layer is measuring the
        // future.
        var later = known.Concat(
        [
            FeatureEvidence.AnnualRevenue(Beta, 2023, 400m),
            FeatureEvidence.Datum(
                Beta, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 200m),
        ]).ToList();

        var after = RankingEvidence.Rank(RankingEvidence.Run(later, [Alpha, Beta], early));

        Assert.True(before.ReproducedBy(after));
        Assert.Equal(before.ResultDigest(), after.ResultDigest());
        Assert.Equal(before.InputDigest, after.InputDigest);
    }

    [Fact]
    public void A_restatement_published_after_the_cutoff_is_not_the_version_the_rank_uses()
    {
        List<ResearchCandidate> known =
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 100m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 150m),
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 15m),
            .. RankingEvidence.Company(Beta, 100m, 120m, 12m),
        ];

        var before = RankingEvidence.Rank(RankingEvidence.Run(known, [Alpha, Beta]));

        // The same 2023 period, restated far higher, published two months after the cutoff.
        var restated = known.Concat(
        [
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 8, 15), 900m, record: "restated"),
        ]).ToList();

        var after = RankingEvidence.Rank(RankingEvidence.Run(restated, [Alpha, Beta]));

        Assert.Equal(before.ResultDigest(), after.ResultDigest());

        Assert.Equal(
            150m / 100m - 1m,
            RankingEvidence.Outcome(after, Alpha).Components
                .Single(component => component.FeatureKey == ResearchFeatureKeys.RevenueGrowthYoY.Value)
                .Raw.Amount);
    }

    // ---- F: membership is a window, not a flag ----------------------------------------------------

    [Fact]
    public void A_subject_that_joins_the_universe_after_the_cutoff_is_not_ranked_at_it()
    {
        var windows = new List<UniverseWindow>
        {
            new(Alpha, FeatureEvidence.Day(2020, 1, 1), FeatureEvidence.Day(2026, 1, 1)),
            // Beta joins a year after the cutoff.
            new(Beta, FeatureEvidence.Day(2025, 6, 30), FeatureEvidence.Day(2026, 1, 1)),
        };

        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 900m, 400m),
                ],
                [Alpha, Beta],
                windows: windows));

        // Beta's figures would have ranked it first. It is refused instead, because at this cutoff
        // it was not a member and its filings were not this run's business.
        var beta = RankingEvidence.Outcome(ranking, Beta);

        Assert.False(beta.IsRanked);
        Assert.Null(beta.ResearchOpportunityScore);
        Assert.Equal(1, ranking.Denominators.Ranked);
        Assert.Equal(1, RankingEvidence.Outcome(ranking, Alpha).ResearchRank);
    }

    // ---- G and H: nothing incidental reaches the answer --------------------------------------------

    [Fact]
    public void Shuffling_the_evidence_and_the_universe_changes_nothing()
    {
        List<ResearchCandidate> candidates =
        [
            .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
            .. RankingEvidence.Company(Beta, 100m, 120m, 36m),
            .. RankingEvidence.Company(Gamma, 100m, 110m, 5.5m),
        ];

        var forward = RankingEvidence.Rank(RankingEvidence.Run(candidates, [Alpha, Beta, Gamma]));

        var backward = RankingEvidence.Rank(
            RankingEvidence.Run(Enumerable.Reverse(candidates).ToList(), [Gamma, Beta, Alpha]));

        Assert.True(forward.ReproducedBy(backward));

        Assert.Equal(
            forward.Ranked.Select(outcome => (outcome.SubjectKey, outcome.ResearchRank)),
            backward.Ranked.Select(outcome => (outcome.SubjectKey, outcome.ResearchRank)));
    }

    [Fact]
    public void Nothing_in_the_ranking_is_keyed_by_anything_a_database_assigned()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [.. RankingEvidence.Company(Alpha, 100m, 150m, 15m)],
                [Alpha]));

        // The canonical form is what the digests hash. A surrogate key, an execution instant or a
        // machine name reaching it would make the digest a statement about this process rather
        // than about the evidence, and the cross-environment comparison would prove nothing.
        foreach (var line in ranking.Canonical())
        {
            Assert.DoesNotContain("00000000-0000", line, StringComparison.Ordinal);
            Assert.DoesNotContain(Environment.MachineName, line, StringComparison.OrdinalIgnoreCase);
            Assert.False(Guid.TryParse(line.Split('=').Last(), out _));
        }
    }

    // ---- J and K: the scale holds at both extremes --------------------------------------------------

    [Fact]
    public void A_population_identical_on_one_component_still_ranks_deterministically()
    {
        // Same margin for all three, different growth. The margin component contributes 0.5 x 0.5
        // to everyone and the growth component alone decides the order - which is correct, and is
        // not the same as the margin component being ignored.
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 12m),
                    .. RankingEvidence.Company(Gamma, 100m, 110m, 11m),
                ],
                [Alpha, Beta, Gamma]));

        var margins = ranking.Ranked
            .Select(outcome => outcome.Components
                .Single(component => component.FeatureKey == ResearchFeatureKeys.NetMargin.Value))
            .ToList();

        Assert.All(margins, component => Assert.Equal(0.1m, component.Raw.Amount));
        Assert.All(margins, component => Assert.Equal(0.5m, component.Normalised));

        Assert.Equal<int>([1, 2, 3], ranking.Ranked.Select(outcome => outcome.ResearchRank!.Value).ToList());
        Assert.Equal(Alpha, ranking.Ranked[0].SubjectKey);
    }

    [Fact]
    public void An_extreme_outlier_does_not_overflow_or_collapse_the_ranking()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 0.0001m, 1_000_000_000_000m, 500_000_000_000m),
                    .. RankingEvidence.Company(Beta, 100m, 120m, 12m),
                    .. RankingEvidence.Company(Gamma, 100m, 110m, 11m),
                ],
                [Alpha, Beta, Gamma]));

        Assert.Equal(3, ranking.Denominators.Ranked);
        Assert.Equal(Alpha, ranking.Ranked[0].SubjectKey);

        // Every score stays strictly inside the unit interval however large the raw figure was,
        // and the other two are still ordered relative to each other rather than crushed together.
        Assert.All(
            ranking.Ranked,
            outcome => Assert.True(
                outcome.ResearchOpportunityScore > 0m && outcome.ResearchOpportunityScore < 1m));

        Assert.Equal(3, ranking.Ranked.Select(outcome => outcome.ResearchRank).Distinct().Count());
    }

    // ---- N: the inadmissible family stays inadmissible -----------------------------------------------

    [Fact]
    public void Company_profile_evidence_cannot_reach_a_rank_or_its_confidence()
    {
        var ranking = RankingEvidence.Rank(
            RankingEvidence.Run(
                [
                    .. RankingEvidence.Company(Alpha, 100m, 150m, 15m),
                    // sec-edgar company.* cannot prove when it became public, so INT-1A refuses it
                    // for every historical question. If it were admitted it would be a second
                    // family and would turn a single-source subject into a corroborated one.
                    FeatureEvidence.Text(
                        Alpha, "company.sic", FeatureEvidence.Day(2024, 1, 1), "7372"),
                ],
                [Alpha]));

        var alpha = RankingEvidence.Outcome(ranking, Alpha);

        Assert.True(alpha.IsRanked);
        Assert.Equal(EvidenceConfidence.SingleAuthoritativeFamily, alpha.Confidence.Confidence);
        Assert.Equal(1, alpha.Confidence.AdmissibleFamilies);
        Assert.False(alpha.Confidence.CorroborationPrimitivePasses);
    }

    // ---- the confidence classifier's own edges --------------------------------------------------------

    [Fact]
    public void Confidence_is_refused_rather_than_guessed_when_the_feature_it_reads_was_refused()
    {
        var refused = EvidenceConfidenceRules.Classify(
            Alpha,
            FeatureResult.Refused(
                EvidenceConfidenceRules.Feature,
                Alpha,
                KnowledgeCutoff.At(RankingEvidence.Cutoff),
                FeatureStatus.MissingRequiredInput,
                "no admitted evidence"),
            anyRequiredInputAmbiguous: false);

        // "We could not tell how broadly corroborated this is" is not "it is narrowly
        // corroborated", and a tier that collapsed the two would report an unknown as a finding.
        Assert.Equal(EvidenceConfidence.Refused, refused.Confidence);
        Assert.Null(refused.AdmissibleFamilies);
        Assert.False(refused.CorroborationPrimitivePasses);
    }

    [Fact]
    public void Ambiguity_outranks_the_family_count_when_both_apply()
    {
        var corroborated = FeatureResult.Computed(
            EvidenceConfidenceRules.Feature,
            Alpha,
            KnowledgeCutoff.At(RankingEvidence.Cutoff),
            MetricValue.Count(4m),
            "four families",
            ["sec-edgar|0000000001|financials.revenue|2023|r1"],
            FeatureEvidence.Day(2024, 3, 1));

        var classified = EvidenceConfidenceRules.Classify(Alpha, corroborated, anyRequiredInputAmbiguous: true);

        // Four sources that contradict each other is not high confidence. Counting families first
        // would have reported it as the best-evidenced subject in the universe.
        Assert.Equal(EvidenceConfidence.Ambiguous, classified.Confidence);
        Assert.False(classified.CorroborationPrimitivePasses);
    }

    [Fact]
    public void The_corroboration_threshold_is_the_primitive_s_own_rather_than_a_copy()
    {
        Assert.Equal(
            ResearchSignalPrimitives.InputQualityPass.Threshold,
            EvidenceConfidenceRules.CorroborationThreshold);

        // And it is unchanged at two families, which is what makes "multi-family" a truthful name
        // for the tier above it. This stage carries the primitive's failure as information and
        // does not move its threshold to make ranking possible.
        Assert.Equal(2m, EvidenceConfidenceRules.CorroborationThreshold);

        Assert.Equal(
            ResearchFeatureKeys.EvidenceFamilyCount.Value,
            ResearchSignalPrimitives.InputQualityPass.Feature.Value);

        Assert.Equal(SignalComparison.AtLeast, ResearchSignalPrimitives.InputQualityPass.Comparison);
    }
}
