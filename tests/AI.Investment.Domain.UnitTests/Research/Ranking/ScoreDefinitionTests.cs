using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Ranking;

/// <summary>
/// The score contract: what it refuses to be built from, and what its identity binds.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A score definition is the only place an investment judgement is allowed to live in this
/// build</strong>, so the rules about what may enter one are the rules that keep those judgements
/// reviewable. Each refusal below closes a way for an unreviewed opinion to arrive as
/// configuration - a direction nobody stated, a weight that quietly rescales the whole score, a
/// feature whose ordering is about the platform rather than about the company.
/// </para>
/// <para>
/// The digest tests are the other half. A definition whose meaning changed while its identity did
/// not would let two incomparable rankings claim to answer the same question.
/// </para>
/// </remarks>
public sealed class ScoreDefinitionTests
{
    private static readonly CalculationVersion V1 = CalculationVersion.Create(1, 0);

    private static ResearchScoreComponent Growth(decimal weight = 0.5m) => ResearchScoreComponent.Create(
        RevenueGrowthYearOverYearFeature.Contract, ScoreDirection.HigherPreferred, weight, "test");

    private static ResearchScoreComponent Margin(decimal weight = 0.5m) => ResearchScoreComponent.Create(
        AnnualRatioFeature.NetMargin.Definition, ScoreDirection.HigherPreferred, weight, "test");

    private static ResearchScoreDefinition Define(
        IEnumerable<ResearchScoreComponent> components,
        string key = "test.score") =>
        ResearchScoreDefinition.Create(
            key,
            V1,
            "a test score that claims nothing",
            FeatureSubjectScope.Company,
            components,
            CrossSectionalMethod.MidRankFractionalPercentile,
            ComparisonPopulation.GlobalEligibleAtCutoff,
            MissingComponentPolicy.RequireAllComponents,
            AmbiguousInputPolicy.RefuseSubject,
            RankTiePolicy.Competition);

    // ---- what a component refuses to be ------------------------------------------------------

    [Fact]
    public void A_component_must_state_a_direction()
    {
        Assert.Throws<DomainValidationException>(() => ResearchScoreComponent.Create(
            RevenueGrowthYearOverYearFeature.Contract, ScoreDirection.Unjudged, 1m, "test"));
    }

    [Fact]
    public void A_component_must_state_why_its_direction_is_defensible()
    {
        Assert.Throws<DomainValidationException>(() => ResearchScoreComponent.Create(
            RevenueGrowthYearOverYearFeature.Contract, ScoreDirection.HigherPreferred, 1m, "   "));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.5)]
    [InlineData(1.5)]
    public void A_component_weight_outside_zero_to_one_is_refused(decimal weight)
    {
        Assert.Throws<DomainValidationException>(() => ResearchScoreComponent.Create(
            RevenueGrowthYearOverYearFeature.Contract, ScoreDirection.HigherPreferred, weight, "test"));
    }

    [Fact]
    public void A_split_sensitive_feature_cannot_become_a_component()
    {
        // research.market.price-change-1y is the catalogue's refusal probe: it declares
        // CorporateActionsDependency.Required and this build has no corporate-action coverage, so
        // the number it would produce is wrong by whatever the split ratio was.
        var refused = Assert.Throws<DomainRuleViolationException>(() => ResearchScoreComponent.Create(
            PriceChangeOneYearFeature.Contract, ScoreDirection.HigherPreferred, 1m, "test"));

        Assert.Contains("CorporateActions", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_feature_whose_ordering_is_about_the_record_cannot_be_directed()
    {
        // The mirror of the signal primitive's rule. A primitive may only threshold a feature
        // ordered about the evidence; a score component may only direct one that is not. Between
        // them, no feature can be read as both a statement about the record and an investment
        // judgement.
        foreach (var feature in new[]
        {
            EvidenceFamilyCountFeature.Contract,
            FinancialAttributeCountFeature.Contract,
            FinancialPeriodCountFeature.Contract,
            LatestFinancialAgeFeature.Contract,
        })
        {
            Assert.Throws<DomainRuleViolationException>(() => ResearchScoreComponent.Create(
                feature, ScoreDirection.HigherPreferred, 1m, "test"));
        }
    }

    [Fact]
    public void A_dimensioned_feature_cannot_become_a_component()
    {
        // revenue-latest is Money. Ranked cross-sectionally it orders the universe by size.
        var refused = Assert.Throws<DomainRuleViolationException>(() => ResearchScoreComponent.Create(
            LatestRevenueFeature.Contract, ScoreDirection.HigherPreferred, 1m, "test"));

        Assert.Contains("Money", refused.Message, StringComparison.Ordinal);
    }

    // ---- what a definition refuses to be ------------------------------------------------------

    [Fact]
    public void Weights_that_do_not_sum_to_one_are_refused_rather_than_rescaled()
    {
        var refused = Assert.Throws<DomainRuleViolationException>(
            () => Define([Growth(0.5m), Margin(0.3m)]));

        Assert.Contains("sum to exactly 1", refused.Message, StringComparison.Ordinal);

        // And the near miss is refused too: silently accepting 0.999 would put the score on a
        // scale no other score shares while looking correct.
        Assert.Throws<DomainRuleViolationException>(() => Define([Growth(0.5m), Margin(0.499m)]));
    }

    [Fact]
    public void Weights_summing_to_one_by_a_different_split_are_accepted()
    {
        var definition = Define([Growth(0.75m), Margin(0.25m)]);

        Assert.Equal(1m, definition.Components.Sum(component => component.Weight));
    }

    [Fact]
    public void A_feature_may_count_once()
    {
        Assert.Throws<DomainRuleViolationException>(() => Define([Growth(0.5m), Growth(0.5m)]));
    }

    [Fact]
    public void A_definition_whose_scope_disagrees_with_its_components_is_refused()
    {
        var refused = Assert.Throws<DomainRuleViolationException>(() => ResearchScoreDefinition.Create(
            "test.score",
            V1,
            "a test score",
            FeatureSubjectScope.Security,
            [Growth(1m)],
            CrossSectionalMethod.MidRankFractionalPercentile,
            ComparisonPopulation.GlobalEligibleAtCutoff,
            MissingComponentPolicy.RequireAllComponents,
            AmbiguousInputPolicy.RefuseSubject,
            RankTiePolicy.Competition));

        Assert.Contains("SubjectScopeMismatch", refused.Rule, StringComparison.Ordinal);
    }

    [Fact]
    public void A_definition_with_no_components_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => Define([]));
    }

    [Theory]
    [InlineData(CrossSectionalMethod.ZScore)]
    [InlineData(CrossSectionalMethod.MinMax)]
    public void A_normalisation_method_this_build_does_not_permit_is_refused(CrossSectionalMethod method)
    {
        Assert.Throws<DomainRuleViolationException>(() => ResearchScoreDefinition.Create(
            "test.score", V1, "a test score", FeatureSubjectScope.Company, [Growth(1m)],
            method,
            ComparisonPopulation.GlobalEligibleAtCutoff,
            MissingComponentPolicy.RequireAllComponents,
            AmbiguousInputPolicy.RefuseSubject,
            RankTiePolicy.Competition));
    }

    [Fact]
    public void Historical_sector_peer_grouping_is_refused()
    {
        // Company sector is current-state descriptive data with no membership history. Projecting
        // it backwards would group a 2022 subject by a classification assigned in 2026.
        Assert.Throws<DomainRuleViolationException>(() => ResearchScoreDefinition.Create(
            "test.score", V1, "a test score", FeatureSubjectScope.Company, [Growth(1m)],
            CrossSectionalMethod.MidRankFractionalPercentile,
            ComparisonPopulation.SectorPeersAtCutoff,
            MissingComponentPolicy.RequireAllComponents,
            AmbiguousInputPolicy.RefuseSubject,
            RankTiePolicy.Competition));
    }

    [Theory]
    [InlineData(MissingComponentPolicy.RenormaliseOverPresent)]
    [InlineData(MissingComponentPolicy.SubstituteNeutral)]
    public void A_missing_data_policy_other_than_requiring_every_component_is_refused(
        MissingComponentPolicy policy)
    {
        Assert.Throws<DomainRuleViolationException>(() => ResearchScoreDefinition.Create(
            "test.score", V1, "a test score", FeatureSubjectScope.Company, [Growth(1m)],
            CrossSectionalMethod.MidRankFractionalPercentile,
            ComparisonPopulation.GlobalEligibleAtCutoff,
            policy,
            AmbiguousInputPolicy.RefuseSubject,
            RankTiePolicy.Competition));
    }

    [Theory]
    [InlineData(AmbiguousInputPolicy.ResolveByLatest)]
    [InlineData(AmbiguousInputPolicy.ResolveByMagnitude)]
    public void Any_automatic_resolution_of_an_ambiguous_fact_is_refused(AmbiguousInputPolicy policy)
    {
        Assert.Throws<DomainRuleViolationException>(() => ResearchScoreDefinition.Create(
            "test.score", V1, "a test score", FeatureSubjectScope.Company, [Growth(1m)],
            CrossSectionalMethod.MidRankFractionalPercentile,
            ComparisonPopulation.GlobalEligibleAtCutoff,
            MissingComponentPolicy.RequireAllComponents,
            policy,
            RankTiePolicy.Competition));
    }

    // ---- identity ------------------------------------------------------------------------------

    [Fact]
    public void The_digest_does_not_depend_on_the_order_components_were_written_in()
    {
        Assert.Equal(
            Define([Growth(), Margin()]).Digest(),
            Define([Margin(), Growth()]).Digest());
    }

    [Fact]
    public void Changing_a_weight_changes_the_definition_digest()
    {
        Assert.NotEqual(
            Define([Growth(0.5m), Margin(0.5m)]).Digest(),
            Define([Growth(0.75m), Margin(0.25m)]).Digest());
    }

    [Fact]
    public void Changing_a_direction_changes_the_definition_digest()
    {
        var inverted = ResearchScoreComponent.Create(
            AnnualRatioFeature.NetMargin.Definition, ScoreDirection.LowerPreferred, 0.5m, "test");

        Assert.NotEqual(
            Define([Growth(), Margin()]).Digest(),
            Define([Growth(), inverted]).Digest());
    }

    [Fact]
    public void Changing_the_score_version_changes_the_definition_digest()
    {
        var v2 = ResearchScoreDefinition.Create(
            "test.score", CalculationVersion.Create(2, 0), "a test score that claims nothing",
            FeatureSubjectScope.Company, [Growth(), Margin()],
            CrossSectionalMethod.MidRankFractionalPercentile,
            ComparisonPopulation.GlobalEligibleAtCutoff,
            MissingComponentPolicy.RequireAllComponents,
            AmbiguousInputPolicy.RefuseSubject,
            RankTiePolicy.Competition);

        Assert.NotEqual(Define([Growth(), Margin()]).Digest(), v2.Digest());
    }

    [Fact]
    public void The_digest_binds_the_feature_contract_and_not_only_its_name()
    {
        // The component's canonical form carries the feature's own digest, so a change to how the
        // feature is computed moves the score's identity too. Without it, two rankings computed
        // from differently-defined revenue growth would claim to be the same question.
        var canonical = Define([Growth(), Margin()]).Canonical();

        Assert.Contains(
            canonical,
            line => line == $"feature-digest={RevenueGrowthYearOverYearFeature.Contract.Digest()}");
    }

    // ---- the shipped definition ------------------------------------------------------------------

    [Fact]
    public void Score_v1_ships_exactly_the_two_defensible_ratio_components_equally_weighted()
    {
        var v1 = ResearchScoreCatalogue.V1;

        Assert.Equal<string>(
            [ResearchFeatureKeys.NetMargin.Value, ResearchFeatureKeys.RevenueGrowthYoY.Value],
            v1.Components.Select(component => component.Feature.Key.Value).ToList());

        Assert.All(v1.Components, component => Assert.Equal(0.5m, component.Weight));
        Assert.All(v1.Components, component => Assert.Equal(ScoreDirection.HigherPreferred, component.Direction));
        Assert.Equal(1m, v1.Components.Sum(component => component.Weight));
    }

    [Fact]
    public void Score_v1_accounts_for_every_company_feature_the_catalogue_ships()
    {
        // Either a feature is a component or it is on the excluded list with a stated reason. A
        // feature that were neither would be one nobody had decided about, and the decision would
        // be made by whoever noticed it next.
        var company = ResearchFeatureCatalogue.Company
            .Select(feature => feature.Definition.Key.Value)
            .ToHashSet(StringComparer.Ordinal);

        var accounted = ResearchScoreCatalogue.V1.Components
            .Select(component => component.Feature.Key.Value)
            .Concat(ResearchScoreCatalogue.ExcludedFromV1.Keys)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(company.OrderBy(key => key, StringComparer.Ordinal), accounted.OrderBy(key => key, StringComparer.Ordinal));
    }

    [Fact]
    public void Score_v1_says_in_words_that_it_is_not_a_recommendation()
    {
        var purpose = ResearchScoreCatalogue.V1.Purpose;

        Assert.Contains("not a recommendation", purpose, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unvalidated", purpose, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unvalidated", ResearchScoreCatalogue.WeightProvenance, StringComparison.OrdinalIgnoreCase);
    }
}
