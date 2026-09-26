using System.Reflection;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Clause 3/4/4: the numerator fails closed, no accounting label becomes a Shariah class, no model
/// can be an authority, and absence is never zero.
/// </summary>
/// <remarks>
/// Most tests run the evaluator against a hypothetical executable definition built here, so that
/// the machinery is proven even though the sealed sources supply no category today. That definition
/// is a fixture, not a policy: its authority reference names this test file.
/// </remarks>
public sealed class NonPermissibleIncomeTests
{
    private static readonly DateTime Cutoff = new(2025, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ClassificationAuthority FixtureAuthority =
        new(ClassificationAuthorityKind.ExternalQualifiedShariahRuling, "test-fixture:NonPermissibleIncomeTests", "fixture-digest");

    private static readonly string[] ExpectedAuthorityKinds =
        ["ExternalQualifiedShariahRuling", "None", "SealedMethodologyLanguage", "SealedOwnerResearchInterpretation"];

    // ---- the sealed state ------------------------------------------------------------------------

    /// <summary>The definition the sealed sources support accepts nothing and cannot execute.</summary>
    [Fact]
    public void The_sealed_definition_is_not_executable_and_refuses_everything()
    {
        var sealedToday = NonPermissibleIncomeDefinition.SealedToday;

        Assert.Empty(sealedToday.Categories);
        Assert.False(sealedToday.CategoryUniverseClosed);
        Assert.False(sealedToday.IsExecutable);

        // Even an amount someone labelled prohibited, with an admissible authority, cannot complete it.
        var numerator = NonPermissibleIncomeNumerator.Evaluate(sealedToday,
            [Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority)], Cutoff);

        Assert.Equal(NpiNumeratorStatus.SemanticReviewRequired, numerator.Status);
        Assert.Null(numerator.Amount);
    }

    /// <summary>The sealed rule is loaded from the methodology, not restated from memory.</summary>
    [Fact]
    public void The_rule_lines_are_the_sealed_methodology()
    {
        using var methodology = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-methodology-aaoifi-ss21.json")));

        var rule = methodology.RootElement.GetProperty("FinancialScreenRules").EnumerateArray()
            .Single(r => r.GetProperty("Clause").GetString() == "3/4/4");

        Assert.Equal("NonPermissibleIncome", rule.GetProperty("Numerator")[0].GetProperty("Concept").GetString());
        Assert.Equal("Revenue", rule.GetProperty("Denominator")[0].GetProperty("Concept").GetString());
        Assert.Equal("LatestKnowablePeriod", rule.GetProperty("Numerator")[0].GetProperty("Aggregation").GetString());
        Assert.Contains("provisionally", rule.GetProperty("DenominatorNote").GetString(), StringComparison.Ordinal);
        Assert.Contains("threshold=" + rule.GetProperty("Threshold").GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
            NonPermissibleIncomeDefinitions.RuleLines);
        Assert.Contains("comparison=" + rule.GetProperty("Comparison").GetString(), NonPermissibleIncomeDefinitions.RuleLines);
        Assert.Contains("scale=" + rule.GetProperty("ResultScale").GetInt32(), NonPermissibleIncomeDefinitions.RuleLines);
    }

    // ---- A, B: no accounting shortcut ---------------------------------------------------------------

    /// <summary>
    /// A and B: interest income and other income are accounting candidates only. Even under an
    /// executable definition that names "interest" as prohibited, a reader fact carries no authority
    /// and is never counted.
    /// </summary>
    [Theory]
    [InlineData("InvestmentIncomeInterest")]
    [InlineData("OtherNonoperatingIncome")]
    [InlineData("InterestIncomeExpenseNet")]
    [InlineData("InvestmentIncomeDividend")]
    public void Injection_A_B_accounting_concepts_are_never_automatic_npi(string concept)
    {
        var fact = new IncomeCandidateFact("a", Cutoff.AddDays(-60), new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            concept, 1_000m, "USD", -3, IncomeCandidateComposition.SingleKindGross);

        Assert.Equal(IncomeEvidenceClass.AccountingCandidateOnly, fact.Class);
        Assert.Contains(IncomeCandidateEvidenceReader.Candidates, c => c.Concept == concept);
        Assert.Contains("interest-income-shortcut=forbidden", NonPermissibleIncomeDefinitions.NumeratorLines);
        Assert.Contains("accepted-categories=none", NonPermissibleIncomeDefinitions.NumeratorLines);

        var candidate = new NonPermissibleIncomeEvidence("c", fact.PeriodStart, fact.PeriodEnd, fact.PublishedAtUtc, "interest",
            fact.Amount, fact.Currency, "digest", fact.Class, null, NpiProvenance.DirectReported, false);

        var numerator = NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [candidate], Cutoff);

        Assert.Equal(NpiNumeratorStatus.NoNonPermissibleIncomeEvidence, numerator.Status);
        Assert.Null(numerator.Amount);
    }

    // ---- C, T: no model authority -------------------------------------------------------------------

    /// <summary>C and T: no authority kind can name a model; an unauthorised classification is ignored.</summary>
    [Fact]
    public void Injection_C_T_no_model_output_can_be_a_classification_authority()
    {
        // Exactly these kinds exist. Adding any other - a model, an inference, an automatic rule - fails here.
        Assert.Equal(ExpectedAuthorityKinds, Enum.GetNames<ClassificationAuthorityKind>().Order(StringComparer.Ordinal));
        Assert.Equal(4, Enum.GetValues<ClassificationAuthorityKind>().Length);
        Assert.False(new ClassificationAuthority(ClassificationAuthorityKind.None, "model output", "x").IsAdmissible);
        Assert.False(new ClassificationAuthority((ClassificationAuthorityKind)99, "llm", "x").IsAdmissible);
        Assert.False(new ClassificationAuthority(ClassificationAuthorityKind.ExternalQualifiedShariahRuling, "", "x").IsAdmissible);

        // A "model said so" classification carries no admissible authority and is not counted.
        var modelSaid = Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome,
            new ClassificationAuthority(ClassificationAuthorityKind.None, "model:it-is-haram", "x"));

        Assert.Equal(NpiNumeratorStatus.NoNonPermissibleIncomeEvidence,
            NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [modelSaid], Cutoff).Status);
    }

    // ---- D, E: absence is not zero ----------------------------------------------------------------------

    /// <summary>D: no disclosure is not zero.</summary>
    [Fact]
    public void Injection_D_absence_is_never_zero()
    {
        var numerator = NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [], Cutoff);

        Assert.Equal(NpiNumeratorStatus.NoNonPermissibleIncomeEvidence, numerator.Status);
        Assert.Null(numerator.Amount);
        Assert.False(numerator.IsEstablished);
        Assert.Equal(RuleThreeFourFourOutcome.NumeratorNotEstablished,
            RuleThreeFourFourResult.Evaluate(numerator, 1_000m, "USD", 0.05m, ThresholdComparison.AtOrBelow, 6).Outcome);
    }

    /// <summary>E: an authoritative explicit zero of the whole numerator is zero, and distinct from absence.</summary>
    [Fact]
    public void Injection_E_explicit_authoritative_zero_is_distinct_from_absence()
    {
        var zero = new NonPermissibleIncomeEvidence("c", new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), Cutoff.AddDays(-90),
            "whole", 0m, "USD", "d", IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority,
            NpiProvenance.DirectReported, IsAggregateOfWholeNumerator: true);

        var numerator = NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [zero], Cutoff);

        Assert.Equal(NpiNumeratorStatus.ExplicitZeroNonPermissibleIncome, numerator.Status);
        Assert.Equal(0m, numerator.Amount);
        Assert.Equal(RuleThreeFourFourOutcome.Pass,
            RuleThreeFourFourResult.Evaluate(numerator, 1_000m, "USD", 0.05m, ThresholdComparison.AtOrBelow, 6).Outcome);
    }

    // ---- F, G: completeness and mixed lines --------------------------------------------------------------

    /// <summary>F: one known category of two is incomplete, not a total.</summary>
    [Fact]
    public void Injection_F_one_category_of_a_larger_universe_is_incomplete()
    {
        var numerator = NonPermissibleIncomeNumerator.Evaluate(Executable("interest", "alcohol"),
            [Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority)], Cutoff);

        Assert.Equal(NpiNumeratorStatus.IncompleteCategoryUniverse, numerator.Status);
        Assert.Null(numerator.Amount);

        var complete = NonPermissibleIncomeNumerator.Evaluate(Executable("interest", "alcohol"),
        [
            Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority),
            Evidence("alcohol", 5m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority),
        ], Cutoff);

        Assert.Equal(NpiNumeratorStatus.Complete, complete.Status);
        Assert.Equal(15m, complete.Amount);
    }

    /// <summary>G: a mixed line refuses; it is not taken whole.</summary>
    [Fact]
    public void Injection_G_a_mixed_line_refuses_and_is_never_taken_whole()
    {
        var numerator = NonPermissibleIncomeNumerator.Evaluate(Executable("interest"),
        [
            Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority),
            Evidence("interest-and-other", 40m, IncomeEvidenceClass.MixedIncome, FixtureAuthority),
        ], Cutoff);

        Assert.Equal(NpiNumeratorStatus.MixedIncomeUnresolved, numerator.Status);
        Assert.Null(numerator.Amount);
        Assert.Contains("mixed=refuse,never-taken-whole", NonPermissibleIncomeDefinitions.NumeratorLines);
    }

    // ---- H, I: time -------------------------------------------------------------------------------------

    /// <summary>H: an annual result filed after the cutoff is not yet knowable.</summary>
    [Fact]
    public void Injection_H_a_future_filing_is_not_knowable()
    {
        var late = Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority,
            published: Cutoff.AddDays(30));

        Assert.Equal(NpiNumeratorStatus.NotYetPublished,
            NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [late], Cutoff).Status);
    }

    /// <summary>I: an amendment applies from its own publication and never backward.</summary>
    [Fact]
    public void Injection_I_an_amendment_is_not_projected_backward()
    {
        var original = Evidence("interest", 10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority,
            published: Cutoff.AddDays(-100));
        var amended = Evidence("interest", 12m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority,
            published: Cutoff.AddDays(20));

        Assert.Equal(10m, NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [original, amended], Cutoff).Amount);
        Assert.Equal(12m, NonPermissibleIncomeNumerator.Evaluate(Executable("interest"), [original, amended], Cutoff.AddDays(30)).Amount);
    }

    // ---- J, K, L, M: denominator, currency, netting ---------------------------------------------------------

    /// <summary>J: the denominator is the sealed concept, and its provisional mapping is bound, not hidden.</summary>
    [Fact]
    public void Injection_J_the_denominator_mapping_is_provisional_and_bound()
    {
        Assert.Contains("concept=Revenue", NonPermissibleIncomeDefinitions.DenominatorLines);
        Assert.Contains(NonPermissibleIncomeDefinitions.DenominatorLines, l => l.StartsWith("mapping=provisional:REVIEW-5-open", StringComparison.Ordinal));
        Assert.Contains(NonPermissibleIncomeDefinitions.DenominatorLines, l => l.Contains("REVIEW-6-open", StringComparison.Ordinal));
    }

    /// <summary>K: a zero denominator refuses.</summary>
    [Fact]
    public void Injection_K_a_zero_denominator_refuses()
    {
        Assert.Equal(RuleThreeFourFourOutcome.DenominatorNotPositive,
            RuleThreeFourFourResult.Evaluate(Established(10m), 0m, "USD", 0.05m, ThresholdComparison.AtOrBelow, 6).Outcome);
        Assert.Equal(IncomeDenominatorStatus.NotPositive,
            LatestKnowableIncomePeriod.Select([new IncomePeriodPoint(new DateOnly(2024, 12, 31), Cutoff.AddDays(-60), 0m, "USD", "a")], Cutoff).Status);
    }

    /// <summary>L: unlike currencies are never compared.</summary>
    [Fact]
    public void Injection_L_a_currency_mismatch_requires_fx_and_refuses()
    {
        Assert.Equal(RuleThreeFourFourOutcome.FxRequired,
            RuleThreeFourFourResult.Evaluate(Established(10m), 1_000m, "EUR", 0.05m, ThresholdComparison.AtOrBelow, 6).Outcome);
    }

    /// <summary>M: a negative amount is not netted and not absolute-valued without a sealed netting rule.</summary>
    [Fact]
    public void Injection_M_negative_income_is_not_netted_without_a_rule()
    {
        var numerator = NonPermissibleIncomeNumerator.Evaluate(Executable("interest"),
            [Evidence("interest", -10m, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority)], Cutoff);

        Assert.Equal(NpiNumeratorStatus.NettingUndefined, numerator.Status);
        Assert.Null(numerator.Amount);
    }

    // ---- N: population independence ------------------------------------------------------------------------

    /// <summary>N: the clause 3/4/4 types take no debt, market-cap or clause 3/4/2 input.</summary>
    [Fact]
    public void Injection_N_nothing_in_clause_3_4_4_can_see_debt_or_market_cap()
    {
        var forbidden = new[]
        {
            typeof(KnowableDebtPoint), typeof(CanonicalDebtFact), typeof(DebtEvidenceSelection),
            typeof(KnownShareCountMarketCapitalisation), typeof(RuleThreeFourTwoResult),
        };

        foreach (var type in new[] { typeof(NonPermissibleIncomeNumerator), typeof(RuleThreeFourFourResult), typeof(LatestKnowableIncomePeriod) })
        {
            var used = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)).ToList();

            Assert.DoesNotContain(used, t => forbidden.Contains(t) || (t.IsGenericType && t.GetGenericArguments().Any(forbidden.Contains)));
        }
    }

    // ---- O, P: sealed digests stay sealed ------------------------------------------------------------------

    /// <summary>O, P: debt and market-cap definitions this stage must not touch are unchanged.</summary>
    [Fact]
    public void Injection_O_P_debt_definitions_are_unchanged()
    {
        Assert.Equal("3d33651d121359e08ae6b43856ce113b170f91be90f74e72869f44a51b66d791", TotalDebtDefinition.V1Digest);
        Assert.Equal("a9e2182a39c62310388e4d55555a9578c9a24952e16ebab8136527ff3c946162", TotalDebtDefinition.V2Digest);
        Assert.Equal("bbc4c3427263fa6e975fb2b67354e70f9f78edd3d89bf361fccc785f5fc1df8a", TotalDebtEvidencePolicy.V3Digest);
    }

    // ---- Q, R, S, U: no side effects ---------------------------------------------------------------------------

    /// <summary>Q, R, S, U: the clause 3/4/4 code has no network, database or write path.</summary>
    [Fact]
    public void Injection_Q_R_S_U_the_npi_code_has_no_acquisition_or_write_path()
    {
        foreach (var type in new[]
        {
            typeof(NonPermissibleIncomeNumerator), typeof(RuleThreeFourFourResult), typeof(LatestKnowableIncomePeriod),
            typeof(IncomeCandidateEvidenceReader), typeof(NonPermissibleIncomeDefinitions),
        })
        {
            var used = type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .SelectMany(m => m switch
                {
                    MethodInfo method => method.GetParameters().Select(p => p.ParameterType).Append(method.ReturnType),
                    FieldInfo field => [field.FieldType],
                    PropertyInfo property => (IEnumerable<Type>)[property.PropertyType],
                    _ => [],
                }).ToList();

            Assert.DoesNotContain(used, t => t.Namespace is { } ns
                && (ns.StartsWith("System.Net", StringComparison.Ordinal) || ns.StartsWith("Npgsql", StringComparison.Ordinal)
                    || ns.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)));
        }
    }

    // ---- the comparison and the denominator selector -------------------------------------------------------

    /// <summary>The sealed comparison decides; an unstated one is refused at the call.</summary>
    [Fact]
    public void The_sealed_comparison_decides_and_an_unstated_one_is_refused()
    {
        Assert.Equal(RuleThreeFourFourOutcome.Pass,
            RuleThreeFourFourResult.Evaluate(Established(50m), 1_000m, "USD", 0.05m, ThresholdComparison.AtOrBelow, 6).Outcome);
        Assert.Equal(RuleThreeFourFourOutcome.Fail,
            RuleThreeFourFourResult.Evaluate(Established(50m), 1_000m, "USD", 0.05m, ThresholdComparison.StrictlyBelow, 6).Outcome);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuleThreeFourFourResult.Evaluate(Established(50m), 1_000m, "USD", 0.05m, ThresholdComparison.Unjudged, 6));
    }

    /// <summary>The denominator is the latest knowable fiscal period; a restatement applies forward only.</summary>
    [Fact]
    public void The_denominator_is_latest_knowable_and_restatements_apply_forward()
    {
        var points = new List<IncomePeriodPoint>
        {
            new(new DateOnly(2023, 12, 31), new DateTime(2024, 2, 20, 0, 0, 0, DateTimeKind.Utc), 900m, "USD", "k23"),
            new(new DateOnly(2024, 12, 31), new DateTime(2025, 2, 20, 0, 0, 0, DateTimeKind.Utc), 1_000m, "USD", "k24"),
            new(new DateOnly(2024, 12, 31), new DateTime(2025, 5, 20, 0, 0, 0, DateTimeKind.Utc), 1_050m, "USD", "k24a"),
        };

        Assert.Equal(900m, LatestKnowableIncomePeriod.Select(points, new DateTime(2025, 1, 31, 0, 0, 0, DateTimeKind.Utc)).Point!.Amount);
        Assert.Equal(1_000m, LatestKnowableIncomePeriod.Select(points, new DateTime(2025, 3, 31, 0, 0, 0, DateTimeKind.Utc)).Point!.Amount);
        Assert.Equal(1_050m, LatestKnowableIncomePeriod.Select(points, new DateTime(2025, 6, 30, 0, 0, 0, DateTimeKind.Utc)).Point!.Amount);
        Assert.Equal(IncomeDenominatorStatus.NoEvidence, LatestKnowableIncomePeriod.Select([], Cutoff).Status);
        Assert.Equal(IncomeDenominatorStatus.ConflictingFacts, LatestKnowableIncomePeriod.Select(
        [
            new(new DateOnly(2024, 12, 31), Cutoff.AddDays(-10), 1m, "USD", "a"),
            new(new DateOnly(2024, 12, 31), Cutoff.AddDays(-10), 2m, "USD", "b"),
        ], Cutoff).Status);
    }

    /// <summary>The defaults are unusable values.</summary>
    [Fact]
    public void The_defaults_refuse()
    {
        Assert.Equal(IncomeEvidenceClass.NotClassified, default(IncomeEvidenceClass));
        Assert.Equal(ClassificationAuthorityKind.None, default(ClassificationAuthorityKind));
        Assert.Equal(NpiNumeratorStatus.NotEvaluated, default(NpiNumeratorStatus));
        Assert.Equal(RuleThreeFourFourOutcome.NotEvaluated, default(RuleThreeFourFourOutcome));
        Assert.Equal(IncomeDenominatorStatus.NotEvaluated, default(IncomeDenominatorStatus));
    }

    /// <summary>The declaration on disk states exactly the digests the code computes, and answers no question.</summary>
    [Fact]
    public void The_declaration_matches_the_code()
    {
        using var declaration = JsonDocument.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-non-permissible-income-1d.json")));

        var definitions = declaration.RootElement.GetProperty("Definitions");

        Assert.Equal(NonPermissibleIncomeDefinitions.NumeratorDigest, definitions.GetProperty("NonPermissibleIncomeDefinitionDigest").GetString());
        Assert.Equal(NonPermissibleIncomeDefinitions.DenominatorDigest, definitions.GetProperty("TotalIncomeDefinitionDigest").GetString());
        Assert.Equal(NonPermissibleIncomeDefinitions.RuleDigest, definitions.GetProperty("Rule344DefinitionDigest").GetString());
        Assert.Empty(definitions.GetProperty("ClassificationAuthoritiesSupplied").EnumerateArray());
        Assert.Empty(declaration.RootElement.GetProperty("QuestionsAnsweredHere").EnumerateArray());
        Assert.False(declaration.RootElement.GetProperty("Flags").GetProperty("AIUsedAsReligiousClassifier").GetBoolean());
    }

    /// <summary>The definition digests are stable functions of their lines.</summary>
    [Fact]
    public void The_definition_digests_are_stable()
    {
        Assert.Equal(64, NonPermissibleIncomeDefinitions.NumeratorDigest.Length);
        Assert.Equal(NonPermissibleIncomeDefinitions.NumeratorDigest, NonPermissibleIncomeDefinitions.NumeratorDigest);
        Assert.Contains("numerator=" + NonPermissibleIncomeDefinitions.NumeratorDigest, NonPermissibleIncomeDefinitions.RuleLines);
        Assert.Contains("denominator=" + NonPermissibleIncomeDefinitions.DenominatorDigest, NonPermissibleIncomeDefinitions.RuleLines);
    }

    // ---- fixtures ----------------------------------------------------------------------------------------------

    private static NonPermissibleIncomeDefinition Executable(params string[] categories) => new(
        categories.Select(c => new NpiCategoryRule(c, IncomeEvidenceClass.ExplicitlyIdentifiedNonPermissibleIncome, FixtureAuthority)).ToList(),
        CategoryUniverseClosed: true, FixtureAuthority, NettingRuleAuthority: null, "test-fixture");

    private static NonPermissibleIncomeEvidence Evidence(
        string category, decimal amount, IncomeEvidenceClass cls, ClassificationAuthority? authority, DateTime? published = null) =>
        new("c", new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), published ?? Cutoff.AddDays(-90), category, amount, "USD", "d",
            cls, authority, NpiProvenance.DirectReported, false);

    private static NpiNumerator Established(decimal amount) =>
        new(NpiNumeratorStatus.Complete, amount, "USD", new DateOnly(2024, 12, 31), "fixture");
}
