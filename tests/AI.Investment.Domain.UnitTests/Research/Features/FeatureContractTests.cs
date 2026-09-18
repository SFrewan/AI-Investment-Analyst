using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.ValueObjects;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Domain.UnitTests.Research.Features;

/// <summary>
/// The contract a feature signs, and the ways it is not allowed to leave a question open.
/// </summary>
/// <remarks>
/// Every enum in the feature contract has a zero member meaning "nobody decided", and every one of
/// them is refused at construction. That pattern is the whole design: each of these questions has
/// a wrong answer that produces plausible numbers - substitute zero for missing, carry a period
/// forward, leave the corporate-action dependency unstated - so none of them may be reached by a
/// default.
/// </remarks>
public sealed class FeatureContractTests
{
    private readonly ITestOutputHelper _output;

    public FeatureContractTests(ITestOutputHelper output) => _output = output;

    private static FeatureDefinition Build(
        MissingDataPolicy missingData = MissingDataPolicy.RefuseAndReport,
        RevisionPolicy revisions = RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency corporateActions = CorporateActionsDependency.None,
        FeatureOrdinality ordinality = FeatureOrdinality.NoSemanticOrdering,
        FeatureSubjectScope scope = FeatureSubjectScope.Company,
        UnitOfMeasure unit = UnitOfMeasure.Ratio,
        string description = "a description",
        string denominator = "none",
        IEnumerable<FeatureInputRequirement>? inputs = null,
        int? window = null) =>
        FeatureDefinition.Create(
            MetricId.Create("test.feature"),
            CalculationVersion.Create(1, 0),
            description,
            inputs ?? [new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1)],
            scope,
            unit,
            missingData,
            revisions,
            corporateActions,
            ordinality,
            denominator,
            window);

    // ---- nothing may be left to a default ------------------------------------------------------

    [Fact]
    public void An_unclassified_corporate_action_dependency_is_refused()
    {
        var error = Assert.Throws<DomainRuleViolationException>(() =>
            Build(corporateActions: CorporateActionsDependency.Unclassified));

        Assert.Contains("corporateActions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unjudged_scope_ordinality_revision_policy_or_missing_data_policy_is_refused()
    {
        Assert.Throws<DomainRuleViolationException>(() => Build(scope: FeatureSubjectScope.Unjudged));
        Assert.Throws<DomainRuleViolationException>(() => Build(ordinality: FeatureOrdinality.Unjudged));
        Assert.Throws<DomainRuleViolationException>(() => Build(revisions: RevisionPolicy.Unjudged));
        Assert.Throws<DomainRuleViolationException>(() => Build(missingData: MissingDataPolicy.Unjudged));
    }

    /// <summary>
    /// A feature may not substitute a neutral value or carry a period forward.
    /// </summary>
    /// <remarks>
    /// The two policies are nameable so their absence is visible, and refused so their absence is
    /// enforced. A feature that filled a gap with zero would produce a number indistinguishable
    /// from a measurement of zero.
    /// </remarks>
    [Fact]
    public void A_missing_data_policy_other_than_refusal_is_not_permitted()
    {
        foreach (var policy in new[] { MissingDataPolicy.SubstituteNeutral, MissingDataPolicy.CarryForward })
        {
            var error = Assert.Throws<DomainRuleViolationException>(() => Build(missingData: policy));

            Assert.Contains("reads exactly like a measurement", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_definition_with_no_unit_no_description_or_no_denominator_semantics_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => Build(unit: UnitOfMeasure.Unknown));
        Assert.Throws<DomainValidationException>(() => Build(description: "   "));
        Assert.Throws<DomainValidationException>(() => Build(denominator: ""));
    }

    [Fact]
    public void A_definition_with_no_required_input_or_a_duplicated_one_is_refused()
    {
        Assert.Throws<DomainRuleViolationException>(() => Build(inputs: []));

        Assert.Throws<DomainRuleViolationException>(() => Build(inputs:
        [
            new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1),
            new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 2),
        ]));

        Assert.Throws<DomainRuleViolationException>(() => Build(inputs:
            [new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 0)]));
    }

    [Fact]
    public void A_non_positive_temporal_window_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => Build(window: 0));
        Assert.Throws<DomainValidationException>(() => Build(window: -30));
    }

    // ---- the digest is over the meaning, and the ordering of inputs is not meaning -------------

    [Fact]
    public void The_order_the_required_inputs_were_declared_in_does_not_move_the_digest()
    {
        var forward = Build(inputs:
        [
            new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.NetIncome, 1),
            new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1),
        ]);

        var backward = Build(inputs:
        [
            new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1),
            new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.NetIncome, 1),
        ]);

        Assert.Equal(forward.Digest(), backward.Digest());
    }

    /// <summary>
    /// The shipped catalogue's digests are all different, so no two features share one.
    /// </summary>
    /// <remarks>
    /// The digests are written to the test output as well as compared, so the catalogue's identity
    /// can be read out of a run rather than recomputed by hand for a report. A failure here is
    /// almost always two features that were copied from each other and differ only in a field the
    /// canonical form does not carry.
    /// </remarks>
    [Fact]
    public void Every_shipped_feature_has_its_own_definition_digest()
    {
        var digests = new List<string>();

        foreach (var feature in ResearchFeatureCatalogue.All)
        {
            var digest = feature.Definition.Digest();

            digests.Add(digest);

            _output.WriteLine(
                $"| `{feature.Definition.Key}` | {feature.Definition.AlgorithmVersion} | "
                + $"{feature.Definition.CorporateActions} | {feature.Definition.Unit} | "
                + $"{feature.Definition.Ordinality} | `{digest[..16]}` |");
        }

        Assert.Equal(digests.Count, digests.Distinct(StringComparer.Ordinal).Count());
    }

}

/// <summary>
/// What a result may and may not be, and why a nullable decimal would not have done.
/// </summary>
public sealed class FeatureResultTests
{
    private static readonly FeatureDefinition Ratio = AnnualRatioFeature.NetMargin.Definition;

    [Fact]
    public void A_result_whose_unit_disagrees_with_its_contract_is_refused()
    {
        var error = Assert.Throws<DomainRuleViolationException>(() =>
            FeatureResult.Computed(
                Ratio, "0000000001", FeatureEvidence.Cutoff,
                MetricValue.Money(1m, Currency.Usd), "detail", ["e"],
                FeatureEvidence.Day(2024, 1, 1)));

        Assert.Contains("wearing the same name", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A computed value must name what it stood on.</summary>
    [Fact]
    public void A_computed_result_with_no_evidence_is_refused()
    {
        Assert.Throws<DomainRuleViolationException>(() =>
            FeatureResult.Computed(
                Ratio, "0000000001", FeatureEvidence.Cutoff, MetricValue.Ratio(1m), "detail", [],
                FeatureEvidence.Day(2024, 1, 1)));
    }

    /// <summary>A value resting on evidence from after the cutoff cannot be constructed at all.</summary>
    [Fact]
    public void A_result_resting_on_evidence_published_after_the_cutoff_is_refused()
    {
        var error = Assert.Throws<DomainRuleViolationException>(() =>
            FeatureResult.Computed(
                Ratio, "0000000001", FeatureEvidence.Cutoff, MetricValue.Ratio(1m), "detail", ["e"],
                FeatureEvidence.Day(2025, 1, 1)));

        Assert.Contains("unrepresentable", error.Message, StringComparison.Ordinal);
    }

    /// <summary><see cref="FeatureStatus.Computed"/> is not a refusal, and neither is Unjudged.</summary>
    [Fact]
    public void A_refusal_must_name_a_refusal_category()
    {
        Assert.Throws<DomainValidationException>(() => FeatureResult.Refused(
            Ratio, "0000000001", FeatureEvidence.Cutoff, FeatureStatus.Computed, "detail"));

        Assert.Throws<DomainValidationException>(() => FeatureResult.Refused(
            Ratio, "0000000001", FeatureEvidence.Cutoff, FeatureStatus.Unjudged, "detail"));
    }

    /// <summary>Every result explains itself, including the ones that succeeded.</summary>
    [Fact]
    public void A_result_with_no_detail_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => FeatureResult.Refused(
            Ratio, "0000000001", FeatureEvidence.Cutoff, FeatureStatus.MissingRequiredInput, "  "));
    }

    /// <summary>
    /// The canonical lines carry nothing incidental - no claim id, no execution instant.
    /// </summary>
    /// <remarks>
    /// A <c>ClaimId</c> is a fresh <c>Guid</c> on every construction, so a result that bound one
    /// would have a different identity in every process that computed it. The evidence chain is
    /// named by INT-1A's portable semantic identities instead, and this asserts the canonical form
    /// contains only those.
    /// </remarks>
    [Fact]
    public void The_canonical_form_of_a_result_binds_only_semantic_facts()
    {
        var result = FeatureResult.Computed(
            Ratio, "0000000001", FeatureEvidence.Cutoff, MetricValue.Ratio(0.25m), "detail",
            ["sec-edgar|1|financials.revenue|2023|r"], FeatureEvidence.Day(2024, 3, 1));

        var canonical = string.Join('\n', result.Canonical());

        Assert.Contains("value=0.25|Ratio", canonical, StringComparison.Ordinal);
        Assert.Contains("sec-edgar|1|financials.revenue|2023|r", canonical, StringComparison.Ordinal);
        Assert.DoesNotContain("Guid", canonical, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(DateTime.UtcNow.Year + 1 + "-", canonical, StringComparison.Ordinal);
    }
}

/// <summary>A proportion that will not be written down without its base.</summary>
public sealed class CoverageRatioTests
{
    [Fact]
    public void A_ratio_with_no_denominator_name_cannot_be_constructed()
    {
        Assert.Throws<DomainValidationException>(() => CoverageRatio.Of(37, 400, " "));
    }

    [Fact]
    public void A_numerator_larger_than_its_base_is_refused()
    {
        var error = Assert.Throws<DomainRuleViolationException>(() =>
            CoverageRatio.Of(401, 400, "UniverseAtCutoff"));

        Assert.Contains("counting different populations", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Nothing out of nothing is not nought per cent.</summary>
    [Fact]
    public void A_zero_denominator_yields_no_percentage_rather_than_zero()
    {
        var ratio = CoverageRatio.Of(0, 0, "EligibleForFeature");

        Assert.Null(ratio.Percent);
        Assert.Equal("0/0 EligibleForFeature", ratio.ToString());
    }

    /// <summary>The rendered form always says what the base was.</summary>
    [Fact]
    public void The_rendered_form_always_carries_the_denominator()
    {
        Assert.Equal("37/400 UniverseAtCutoff (9.3%)", CoverageRatio.Of(37, 400, "UniverseAtCutoff").ToString());
        Assert.Equal("37/37 EligibleForFeature (100.0%)", CoverageRatio.Of(37, 37, "EligibleForFeature").ToString());
    }
}
