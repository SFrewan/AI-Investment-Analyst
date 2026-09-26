using System.Text.Json;
using System.Text.Json.Nodes;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-A: the residual prohibited-revenue authority review, the three-family numerator
/// closure model, Q5-D2 denominator integrity, the V2 successor result, and failure injections A-T.
/// </summary>
public sealed class NpiResidualAuthorityTests
{
    internal const string ReviewDigest = "fe032f8af3124ee93f3953169c044649eeae630924c8e4936ff8eff88c11eeca";

    internal const string OptionMatrixDigest = "a773a645746a4ec6841c710d5f232d7db55ac8f889bfde13092b51a41b634e7d";

    internal const string CompletenessDefinitionDigest = "8185850e3093063273e33ff2cb69da03154acef21e4bf0c75711d5c4731c482a";

    internal const string DenominatorIntegrityDefinitionDigest = "362d0115de0016d8364eca4e66076ecf29cf0f5a2c14a646d0565dcb6ef66ba4";

    private static readonly string[] RankingWords = ["recommended", "preferred", "best", "safer", "most correct", "more coverage"];

    private static readonly DateTime Cutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Filed = new(2024, 2, 20, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly PeriodEnd = new(2023, 12, 31);

    private static JsonElement Declaration(string name) => JsonDocument.Parse(File.ReadAllText(
        Universe.RepositoryPath("declarations", "shariah-review", name))).RootElement;

    private static JsonNode Node(string name) => JsonNode.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-review", name)))!;

    private static NpiResearchProfileEvaluator Evaluator()
    {
        var seal = NpiResearchInterpretationSeal.Validate(
            Declaration("npi-arabic-human-verification-template.json"), Declaration("npi-arabic-human-verification.json"),
            Declaration("npi-official-source-review.json"), Declaration("npi-official-source-review-v2.json"),
            Declaration("owner-npi-research-interpretation.json"),
            Declaration("owner-research-interpretation.json").GetProperty("BaseMethodologyDigest").GetString()!);

        return new NpiResearchProfileEvaluator(seal.Interpretation!, 0.05m, ThresholdComparison.AtOrBelow, 6);
    }

    private static IncomeCandidateFact Candidate(string concept, decimal amount) =>
        new("0000000000-24-000001", Filed, PeriodEnd.AddDays(-364), PeriodEnd, concept, amount, "USD", -3,
            IncomeCandidateEvidenceReader.Candidates.Single(c => c.Concept == concept).Composition);

    private static Rule344ResearchTransition Run(decimal revenue, params IncomeCandidateFact[] facts)
    {
        var v1 = Evaluator().Evaluate([new IncomePeriodPoint(PeriodEnd, Filed, revenue, "USD", "0000000000-24-000001")], facts, Cutoff);

        return NpiResidualCompleteness.Transition(v1, facts, Cutoff);
    }

    private static RevenueDisaggregationFact Revenue(string? axis, string? member, decimal amount, int? decimals = 0) =>
        new("0000000000-24-000001", Filed, PeriodEnd.AddDays(-364), PeriodEnd, "Revenues", axis, member, amount, "USD", decimals);

    // ---- the review declaration ---------------------------------------------------------------------

    /// <summary>The review and definition digests are the pinned ones, and V1 is bound unchanged.</summary>
    [Fact]
    public void Digests_are_pinned_and_v1_is_bound_unchanged()
    {
        var review = Declaration("npi-residual-authority-review.json");

        Assert.Equal(ReviewDigest, NpiResidualAuthorityReview.ReviewDigest(review));
        Assert.Equal(OptionMatrixDigest, NpiResidualAuthorityReview.OptionMatrixDigest(review));
        Assert.Equal(CompletenessDefinitionDigest, NpiResidualCompleteness.CompletenessDefinitionDigest);
        Assert.Equal(DenominatorIntegrityDefinitionDigest, NpiResidualCompleteness.DenominatorIntegrityDefinitionDigest);

        var inherited = review.GetProperty("Inherited");
        Assert.Equal(NpiResearchInterpretationTests.InterpretationDigest, inherited.GetProperty("OwnerNpiResearchInterpretationDigest").GetString());
        Assert.Equal(NpiResearchInterpretationTests.VerificationDigest, inherited.GetProperty("ArabicHumanVerificationDigest").GetString());
        Assert.Equal(NpiResidualAuthorityBulkTests.ResultV1Digest, inherited.GetProperty("Rule344ResearchResultV1Digest").GetString());
        Assert.False(inherited.GetProperty("Modified").GetBoolean());
    }

    /// <summary>The digests ignore declaration order.</summary>
    [Fact]
    public void Review_digests_are_order_invariant()
    {
        var node = Node("npi-residual-authority-review.json");

        foreach (var key in new[] { "Families", "Findings", "Questions", "Options" })
        {
            node[key] = new JsonArray([.. node[key]!.AsArray().Select(n => n!.DeepClone()).Reverse()]);
        }

        var review = JsonDocument.Parse(node.ToJsonString()).RootElement;

        Assert.Equal(ReviewDigest, NpiResidualAuthorityReview.ReviewDigest(review));
        Assert.Equal(OptionMatrixDigest, NpiResidualAuthorityReview.OptionMatrixDigest(review));
    }

    /// <summary>Every question has an UNRESOLVED option; RA-Q3 has no owner option; nothing is selected or ranked.</summary>
    [Fact]
    public void Option_matrix_is_bounded_unselected_and_unranked()
    {
        var review = Declaration("npi-residual-authority-review.json");
        var options = review.GetProperty("Options").EnumerateArray().ToList();

        foreach (var q in NpiResidualAuthorityReview.QuestionIds)
        {
            Assert.Contains(options, o => o.GetProperty("Id").GetString() == q + "-UNRESOLVED");
        }

        Assert.DoesNotContain(options, o => o.GetProperty("Question").GetString() == "RA-Q3"
            && o.GetProperty("Resolution").GetString() == "OwnerResearchChoice");
        Assert.False(review.TryGetProperty("Selections", out _));
        Assert.False(review.GetProperty("RevenueSourceClassificationAuthority").GetProperty("Created").GetBoolean());
        Assert.True(review.GetProperty("Flags").GetProperty("OwnerDecisionRequired").GetBoolean());

        var text = review.GetRawText();
        Assert.All(RankingWords, w => Assert.DoesNotContain(w, text, StringComparison.OrdinalIgnoreCase));

        // No default: a missing answer is a problem, never filled.
        using var empty = JsonDocument.Parse("{}");
        Assert.Equal(4, NpiResidualAuthorityReview.SelectionProblems(review, empty.RootElement).Count);
    }

    /// <summary>The owner selection template is bound to this review and neutral: every selection null, unsealed.</summary>
    [Fact]
    public void Owner_selection_template_is_neutral_and_bound()
    {
        var template = Declaration("owner-residual-npi-selection-template.json");

        Assert.Equal(ReviewDigest, template.GetProperty("ReviewDigest").GetString());
        Assert.Equal(OptionMatrixDigest, template.GetProperty("OptionMatrixDigest").GetString());
        Assert.False(template.GetProperty("Sealed").GetBoolean());
        Assert.False(template.GetProperty("ExecutionAuthorized").GetBoolean());
        Assert.Equal(4, NpiResidualAuthorityReview.SelectionProblems(
            Declaration("npi-residual-authority-review.json"), template.GetProperty("Selections")).Count);
    }

    // ---- failure injections ---------------------------------------------------------------------------

    /// <summary>
    /// A and B: neither R8-C readiness nor a member's name classifies segment revenue; with no sealed
    /// revenue-source authority no member is ever classifiable, whatever it is called.
    /// </summary>
    [Theory]
    [InlineData("abc:AlcoholicBeveragesMember")]
    [InlineData("abc:InterestIncomeMember")]
    [InlineData("abc:HalalFoodMember")]
    public void A_B_no_segment_is_classifiable_by_readiness_or_name(string member)
    {
        Assert.Null(NpiResidualCompleteness.ActivityRevenueSourceAuthority);

        var assessment = RevenueDisaggregationReader.Assess(
            [Revenue(null, null, 1000m), Revenue("StatementBusinessSegmentsAxis", member, 400m), Revenue("StatementBusinessSegmentsAxis", "abc:OtherMember", 600m)],
            PeriodEnd, Cutoff);

        Assert.True(assessment.ExhaustiveActivityDisaggregation);
        Assert.False(assessment.ActivityClassifiable);
        Assert.False(assessment.PotentialExplicitZeroActivityResidual);

        // The residual layer takes no business-activity readiness input at all.
        foreach (var type in new[] { typeof(NpiResidualCompleteness), typeof(RevenueDisaggregationReader) })
        {
            Assert.DoesNotContain(type.GetMethods().SelectMany(m => m.GetParameters()),
                p => p.ParameterType == typeof(ResearchBusinessActivityOutcome) || p.ParameterType == typeof(BusinessActivityEvidence));
        }
    }

    /// <summary>C and D: segment revenue never enters the numerator, and no segment disclosure is never zero.</summary>
    [Fact]
    public void C_D_segments_never_enter_the_numerator_and_absence_is_not_zero()
    {
        var none = RevenueDisaggregationReader.Assess([], PeriodEnd, Cutoff);
        Assert.False(none.HasActivityAxisRevenue);
        Assert.False(none.PotentialExplicitZeroActivityResidual);

        var t = Run(1000m, Candidate("InvestmentIncomeDividend", 10m));
        Assert.Equal(NpiFamilyStatus.NoAuthority, t.Numerator.Activity);
        Assert.Equal(NpiFamilyStatus.Absent, t.Numerator.Interest);
        Assert.NotEqual(NpiNumeratorAggregate.Complete, t.Numerator.Aggregate);
        Assert.Null(t.V2.InterestLowerBound);
    }

    /// <summary>E: members that do not reconcile at source precision are not exhaustive; unknown precision never reconciles.</summary>
    [Fact]
    public void E_unreconciled_or_imprecise_segments_are_not_exhaustive()
    {
        var off = RevenueDisaggregationReader.Assess(
            [Revenue(null, null, 1000m), Revenue("ProductOrServiceAxis", "a:AMember", 400m), Revenue("ProductOrServiceAxis", "a:BMember", 590m)], PeriodEnd, Cutoff);
        Assert.True(off.HasActivityAxisRevenue);
        Assert.False(off.ExhaustiveActivityDisaggregation);

        // Within stated precision: decimals -1 gives a half-unit of 5 per fact.
        var rounded = RevenueDisaggregationReader.Assess(
            [Revenue(null, null, 1000m, -1), Revenue("ProductOrServiceAxis", "a:AMember", 400m, -1), Revenue("ProductOrServiceAxis", "a:BMember", 590m, -1)], PeriodEnd, Cutoff);
        Assert.True(rounded.ExhaustiveActivityDisaggregation);

        var imprecise = RevenueDisaggregationReader.Assess(
            [Revenue(null, null, 1000m, null), Revenue("ProductOrServiceAxis", "a:AMember", 400m), Revenue("ProductOrServiceAxis", "a:BMember", 600m)], PeriodEnd, Cutoff);
        Assert.False(imprecise.ExhaustiveActivityDisaggregation);

        var geographic = RevenueDisaggregationReader.Assess(
            [Revenue(null, null, 1000m), Revenue("StatementGeographicalAxis", "a:UsMember", 400m), Revenue("StatementGeographicalAxis", "a:EuMember", 600m)], PeriodEnd, Cutoff);
        Assert.False(geographic.HasActivityAxisRevenue);
    }

    /// <summary>F: nothing - a permissible primary activity included - makes incidental prohibited revenue zero.</summary>
    [Fact]
    public void F_no_state_short_of_all_families_complete_is_complete()
    {
        Assert.Equal(NpiNumeratorAggregate.LowerBoundOnly,
            new NpiNumeratorCompleteness(NpiFamilyStatus.LowerBound, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.IncompleteOwnership,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.Complete).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.IncompleteInterest,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Absent, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.IncompleteResidual,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.NoAuthority).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.IncompleteMixed,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Mixed, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.Complete,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.Conflict,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Conflict, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.IncompleteActivity,
            new NpiNumeratorCompleteness(NpiFamilyStatus.Absent, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority, NpiFamilyStatus.NoAuthority).Aggregate);
        Assert.Equal(NpiNumeratorAggregate.NotEvaluated,
            new NpiNumeratorCompleteness(NpiFamilyStatus.NotEvaluated, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete, NpiFamilyStatus.Complete).Aggregate);
    }

    /// <summary>G and H: ownership has no authority - not the business taxonomy, and not unresolved 3/4/3.</summary>
    [Fact]
    public void G_H_ownership_has_no_authority_and_three_four_three_is_not_used()
    {
        Assert.Null(NpiResidualCompleteness.OwnershipAssetAuthority);
        Assert.Equal(NpiFamilyStatus.NoAuthority, Run(1000m, Candidate("InvestmentIncomeInterest", 60m)).Numerator.Ownership);

        var rule343 = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-methodology-aaoifi-ss21.json")))
            .RootElement.GetProperty("FinancialScreenRules").EnumerateArray().Single(r => r.GetProperty("Clause").GetString() == "3/4/3");
        Assert.NotEqual("MechanicallyTranscribed", rule343.GetProperty("Interpretation").GetString());

        Assert.Contains(Declaration("npi-residual-authority-review.json").GetProperty("Questions").EnumerateArray(),
            q => q.GetProperty("Id").GetString() == "RA-Q3" && q.GetProperty("Status").GetString()!.StartsWith("MechanicallyResolved:NoExisting", StringComparison.Ordinal));
    }

    /// <summary>I: an interest amount can never be re-counted as ownership income.</summary>
    [Fact]
    public void I_interest_is_not_double_counted_under_ownership()
    {
        Assert.Empty(NpiResidualCompleteness.OwnershipIncome.Intersect(NpiResearchProfileEvaluator.GrossInterest, StringComparer.Ordinal));
    }

    /// <summary>J: a balance (instant) is never read as income - both readers require a duration.</summary>
    [Fact]
    public void J_asset_balance_is_not_income()
    {
        const string document = """
            <html xmlns:us-gaap="http://fasb.org/us-gaap/2023" xmlns:xbrli="http://www.xbrl.org/2003/instance">
            <xbrli:context id="i1"><xbrli:entity/><xbrli:period><xbrli:instant>2023-12-31</xbrli:instant></xbrli:period></xbrli:context>
            <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            <ix:nonFraction name="us-gaap:Revenues" contextRef="i1" unitRef="usd" decimals="0">500</ix:nonFraction>
            <ix:nonFraction name="us-gaap:InvestmentIncomeInterest" contextRef="i1" unitRef="usd" decimals="0">70</ix:nonFraction>
            </html>
            """;

        Assert.Empty(RevenueDisaggregationReader.ReadFiling(document, "a", Filed));
        Assert.Empty(IncomeCandidateEvidenceReader.ReadFiling(document, "a", Filed));
    }

    /// <summary>K: a netted line is never gross: it is not in the D2 denominator, and its presence marks the denominator netted.</summary>
    [Fact]
    public void K_netted_other_income_is_never_gross()
    {
        Assert.Empty(NpiResidualCompleteness.NettedD2Kind.Intersect(NpiResearchProfileEvaluator.GrossOtherIncome, StringComparer.Ordinal));

        var integrity = NpiResidualCompleteness.ClassifyDenominator([Candidate("InvestmentIncomeInterest", 60m), Candidate("OtherNonoperatingIncomeExpense", 5m)]);
        Assert.Equal(DenominatorIntegrity.NettedOtherIncome, integrity.Integrity);
        Assert.False(integrity.ProvenUnderstated);

        Assert.Equal(DenominatorIntegrity.PartialOtherIncome,
            NpiResidualCompleteness.ClassifyDenominator([Candidate("InvestmentIncomeInterest", 60m), Candidate("InterestAndOtherIncome", 90m)]).Integrity);
        Assert.Equal(DenominatorIntegrity.MissingOtherIncome, NpiResidualCompleteness.ClassifyDenominator([]).Integrity);
        Assert.Equal(DenominatorIntegrity.ConflictingOtherIncome, NpiResidualCompleteness.ClassifyDenominator(null).Integrity);
    }

    /// <summary>L: a lower-bound ratio above 5% over an unestablished denominator is not a proven Fail.</summary>
    [Fact]
    public void L_unestablished_denominator_cannot_prove_a_lower_bound_fail()
    {
        var t = Run(1000m, Candidate("InvestmentIncomeInterest", 60m), Candidate("NonoperatingIncomeExpense", 200m));

        Assert.Equal(Rule344ResearchOutcome.ResearchFail, t.V1.Outcome);
        Assert.Equal(Rule344ResearchOutcome.ResearchRefused, t.V2.Outcome);
        Assert.Equal(Rule344ResearchRefusal.DenominatorIncompleteForLowerBoundFail, t.V2.Refusal);
        Assert.True(t.Integrity.ProvenUnderstated);
        Assert.Equal("Fail->Refused", t.Kind);
    }

    /// <summary>M: a complete D2 denominator with interest alone above 5% remains a proven lower-bound Fail.</summary>
    [Fact]
    public void M_complete_denominator_keeps_a_proven_lower_bound_fail()
    {
        var t = Run(1000m, Candidate("InvestmentIncomeInterest", 60m), Candidate("InvestmentIncomeDividend", 5m));

        Assert.Equal(DenominatorIntegrity.CompleteUnderD2, t.Integrity.Integrity);
        Assert.Equal(Rule344ResearchOutcome.ResearchFail, t.V2.Outcome);
        Assert.Equal("Fail->Fail", t.Kind);
    }

    /// <summary>V2 only adds a condition: a V1 refusal is carried unchanged and never becomes a Fail.</summary>
    [Fact]
    public void Refusals_carry_over_unchanged()
    {
        var t = Run(1000m, Candidate("InvestmentIncomeInterest", 10m), Candidate("InvestmentIncomeDividend", 5m));

        Assert.Equal("Refused->Refused", t.Kind);
        Assert.Equal(t.V1, t.V2);
    }

    /// <summary>Q: this stage's code performs no network access - the residual layer depends on no HTTP type.</summary>
    [Fact]
    public void Q_residual_layer_has_no_network_dependency()
    {
        foreach (var type in new[] { typeof(NpiResidualCompleteness), typeof(RevenueDisaggregationReader), typeof(NpiResidualAuthorityReview) })
        {
            Assert.DoesNotContain(type.GetMethods().SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)),
                t => t.Namespace?.StartsWith("System.Net", StringComparison.Ordinal) == true);
        }
    }

    /// <summary>Q-R execution and prior digest: nothing here can enable execution, and the V1 interpretation digest is unchanged.</summary>
    [Fact]
    public void Execution_stays_blocked_and_v1_digest_is_unchanged()
    {
        Assert.False(OwnerNpiResearchInterpretation.ExecutionAuthorized);
        Assert.False(OwnerNpiResearchInterpretation.Rule344ExecutionPolicyReady);
        Assert.False(Declaration("npi-residual-authority-review.json").GetProperty("Flags").GetProperty("ExecutionPolicyReady").GetBoolean());
        Assert.Equal(NpiResearchInterpretationTests.InterpretationDigest, Declaration("owner-npi-research-interpretation.json").GetProperty("OwnerNpiResearchInterpretationDigest").GetString());
    }
}
