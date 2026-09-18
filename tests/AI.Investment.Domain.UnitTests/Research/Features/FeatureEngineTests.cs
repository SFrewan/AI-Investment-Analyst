using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Features;

/// <summary>
/// The engine's three gate questions, its determinism, and the catalogue it enforces them over.
/// </summary>
public sealed class FeatureEngineTests
{
    private const string Alpha = "0000000001";
    private const string Beta = "0000000002";

    // ---- what the engine refuses to be asked ---------------------------------------------------

    [Fact]
    public void A_catalogue_with_a_duplicated_feature_is_refused()
    {
        var error = Assert.Throws<DomainRuleViolationException>(() =>
            new FeatureEngine([new LatestRevenueFeature(), new LatestRevenueFeature()]));

        Assert.Contains("catalogued twice", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_catalogue_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => new FeatureEngine([]));
    }

    /// <summary>A run and its snapshot must stand at the same instant.</summary>
    [Fact]
    public void A_run_whose_cutoff_differs_from_its_snapshot_is_refused()
    {
        var snapshot = FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]);

        var error = Assert.Throws<DomainRuleViolationException>(() =>
            new FeatureEngine(ResearchFeatureCatalogue.Company).Run(
                new FeatureRunRequest(
                    KnowledgeCutoff.At(FeatureEvidence.Day(2025, 1, 1)),
                    "test", FeatureSubjectScope.Company, [Alpha]),
                snapshot));

        Assert.Contains("look-ahead or hindsight", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_with_no_declared_subject_scope_is_refused()
    {
        var snapshot = FeatureEvidence.Snapshot([]);

        Assert.Throws<DomainValidationException>(() =>
            new FeatureEngine(ResearchFeatureCatalogue.Company).Run(
                new FeatureRunRequest(snapshot.Cutoff, "test", FeatureSubjectScope.Unjudged, [Alpha]),
                snapshot));
    }

    // ---- the gate questions, in order ------------------------------------------------------------

    /// <summary>
    /// A subject outside the universe is refused for that reason, before anything else is asked.
    /// </summary>
    /// <remarks>
    /// It has evidence and it is eligible, so if the order were different it would compute. The
    /// membership question is first because a fact about a non-member is not the run's business
    /// whatever its evidence looks like.
    /// </remarks>
    [Fact]
    public void A_subject_outside_the_universe_is_refused_before_its_evidence_is_read()
    {
        var snapshot = FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Beta, 2023, 1_000m)]);

        var (result, eligible) = FeatureEngine.Evaluate(
            new LatestRevenueFeature(), snapshot, Beta, new HashSet<string>(StringComparer.Ordinal) { Alpha });

        Assert.Equal(FeatureStatus.OutsideUniverseAtCutoff, result.Status);
        Assert.False(eligible);
        Assert.Null(result.Value);
    }

    /// <summary>
    /// A split-sensitive feature is refused before its evidence is read, too.
    /// </summary>
    [Fact]
    public void A_corporate_action_dependent_feature_is_refused_before_its_evidence_is_read()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.Datum(
                "AAPL.US", ResearchSources.SecurityClose, FeatureEvidence.Day(2024, 6, 28),
                FeatureEvidence.Day(2024, 6, 28), 210m, source: ResearchSources.EodhdEod, record: "c1"),
        ]);

        var (result, eligible) = FeatureEngine.Evaluate(
            new PriceChangeOneYearFeature(), snapshot, "AAPL.US",
            new HashSet<string>(StringComparer.Ordinal) { "AAPL.US" });

        Assert.Equal(FeatureStatus.CorporateActionCoverageRequired, result.Status);
        Assert.False(eligible);
    }

    // ---- determinism ------------------------------------------------------------------------------

    /// <summary>The catalogue digest does not depend on the order the features were handed over.</summary>
    [Fact]
    public void The_catalogue_digest_is_independent_of_declaration_order()
    {
        var forward = new FeatureEngine(ResearchFeatureCatalogue.Company);
        var backward = new FeatureEngine(ResearchFeatureCatalogue.Company.Reverse());

        Assert.Equal(forward.CatalogueDigest(), backward.CatalogueDigest());
    }

    /// <summary>Adding a feature to the catalogue changes its digest.</summary>
    [Fact]
    public void A_catalogue_with_a_different_membership_has_a_different_digest()
    {
        var full = new FeatureEngine(ResearchFeatureCatalogue.Company).CatalogueDigest();

        var fewer = new FeatureEngine(
            ResearchFeatureCatalogue.Company.Take(ResearchFeatureCatalogue.Company.Count - 1)).CatalogueDigest();

        Assert.NotEqual(full, fewer);
    }

    /// <summary>Two runs of one question over one body of evidence reproduce each other exactly.</summary>
    [Fact]
    public void Two_runs_of_the_same_question_reproduce_each_other()
    {
        var candidates = new[]
        {
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 900m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 150m),
        };

        var first = FeatureEvidence.Run(FeatureEvidence.Snapshot(candidates), [Alpha, Beta]);
        var second = FeatureEvidence.Run(FeatureEvidence.Snapshot(candidates), [Beta, Alpha]);

        Assert.True(first.ReproducedBy(second));
        Assert.Equal(first.ResultDigest(), second.ResultDigest());
    }

    /// <summary>Different evidence produces a different result digest. The control.</summary>
    [Fact]
    public void Different_evidence_moves_the_result_digest()
    {
        var baseline = FeatureEvidence.Run(
            FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]), [Alpha]);

        var changed = FeatureEvidence.Run(
            FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_001m)]), [Alpha]);

        Assert.Equal(baseline.CatalogueDigest, changed.CatalogueDigest);
        Assert.NotEqual(baseline.InputDigest, changed.InputDigest);
        Assert.NotEqual(baseline.ResultDigest(), changed.ResultDigest());
    }

    // ---- the coverage report accounts for everyone -------------------------------------------------

    /// <summary>Every subject in scope gets exactly one verdict from every feature.</summary>
    [Fact]
    public void Every_subject_gets_one_verdict_from_every_feature()
    {
        var universe = new[] { Alpha, Beta, "0000000003", "0000000004" };

        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]), universe);

        Assert.Equal(ResearchFeatureCatalogue.Company.Count, run.Outcomes.Count);

        foreach (var outcome in run.Outcomes)
        {
            Assert.Equal(universe.Length, outcome.Results.Count);
            Assert.Equal(universe.Length, outcome.Coverage.ByStatus.Values.Sum());
            Assert.Equal(universe.Length, outcome.Coverage.Computed + outcome.Coverage.Refused);
            Assert.Equal(0, outcome.Coverage.ByStatus[FeatureStatus.Unjudged]);
        }
    }

    /// <summary>Every refusal category is reported, including the ones at zero.</summary>
    /// <remarks>
    /// Adding a status without reporting it would otherwise shrink a denominator quietly. The
    /// canonical lines carry every status too, so such an addition moves the result digest.
    /// </remarks>
    [Fact]
    public void Every_refusal_category_appears_in_the_coverage_report_and_its_digest()
    {
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]), [Alpha]);

        var coverage = run.Outcomes[0].Coverage;
        var canonical = string.Join('\n', coverage.Canonical());

        Assert.Equal(Enum.GetValues<FeatureStatus>().Length, coverage.ByStatus.Count);

        foreach (var status in Enum.GetValues<FeatureStatus>())
        {
            Assert.True(coverage.ByStatus.ContainsKey(status), $"{status} is not reported.");
            Assert.Contains($"status={status}=", canonical, StringComparison.Ordinal);
        }

        // And both denominators reach the digest, so a report that dropped one would not reproduce.
        Assert.Contains("coverage=UniverseAtCutoff|", canonical, StringComparison.Ordinal);
        Assert.Contains("coverage=EligibleForFeature|", canonical, StringComparison.Ordinal);
    }

    /// <summary>
    /// Evidence for subjects outside the universe is counted and reported, never silently dropped.
    /// </summary>
    /// <remarks>
    /// The other half of the sparse-coverage story. Production holds financial evidence for
    /// hundreds of companies that are not sealed universe members, and a report that mentioned only
    /// the members would leave a reader believing the evidence base was that small.
    /// </remarks>
    [Fact]
    public void Evidence_for_subjects_outside_the_universe_is_counted_and_reported()
    {
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
                FeatureEvidence.AnnualRevenue(Beta, 2023, 2_000m),
                FeatureEvidence.AnnualRevenue("0000000009", 2023, 3_000m),
            ]),
            [Alpha]);

        Assert.Equal(2, run.SubjectsWithEvidenceOutsideUniverse);
        Assert.Contains("evidence-outside-universe=2", run.Canonical());
    }

    // ---- the catalogue itself -----------------------------------------------------------------------

    /// <summary>Everything computable in this build declares no corporate-action dependency.</summary>
    [Fact]
    public void Every_computable_feature_declares_no_corporate_action_dependency()
    {
        Assert.NotEmpty(ResearchFeatureCatalogue.Computable);

        Assert.All(
            ResearchFeatureCatalogue.Computable,
            feature => Assert.Equal(CorporateActionsDependency.None, feature.Definition.CorporateActions));

        // And at least one feature is carried that is not computable, so the refusal path is real.
        Assert.Contains(
            ResearchFeatureCatalogue.All,
            feature => feature.Definition.CorporateActions == CorporateActionsDependency.Required);
    }

    /// <summary>The catalogue is between five and ten computable features, as the stage asked.</summary>
    [Fact]
    public void The_catalogue_is_small_and_spans_more_than_one_category()
    {
        Assert.InRange(ResearchFeatureCatalogue.Computable.Count, 5, 10);

        var families = ResearchFeatureCatalogue.Computable
            .Select(feature => feature.Definition.Key.Value.Split('.')[1])
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(3, families.Count);
        Assert.Contains("evidence", families);
        Assert.Contains("financial", families);
        Assert.Contains("market", families);
    }
}

/// <summary>
/// The signal primitives, and the fence that keeps them away from investment judgement.
/// </summary>
public sealed class SignalPrimitiveTests
{
    private const string Alpha = "0000000001";
    private const string Beta = "0000000002";

    /// <summary>
    /// A threshold on a feature this stage declined to order is refused outright.
    /// </summary>
    /// <remarks>
    /// The load-bearing rule. "Revenue growth of at least 10%" is a claim about desirability
    /// wearing a boolean, and the refusal is structural rather than a matter of review.
    /// </remarks>
    [Fact]
    public void A_threshold_on_a_feature_without_ordering_is_refused()
    {
        var error = Assert.Throws<DomainRuleViolationException>(() =>
            SignalPrimitiveDefinition.Create(
                "revenue-growth-positive",
                CalculationVersion.Create(1, 0),
                "Revenue grew.",
                RevenueGrowthYearOverYearFeature.Contract,
                SignalComparison.AtLeast,
                0m));

        Assert.Contains("investment judgement stated as configuration", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Every shipped primitive reads a feature whose ordering is about evidence.</summary>
    [Fact]
    public void Every_shipped_primitive_reads_an_evidence_ordered_feature()
    {
        Assert.NotEmpty(ResearchSignalPrimitives.All);

        foreach (var primitive in ResearchSignalPrimitives.All)
        {
            var feature = ResearchFeatureCatalogue.All
                .Single(candidate => candidate.Definition.Key.Value == primitive.Feature.Value);

            Assert.Contains(
                feature.Definition.Ordinality,
                new[] { FeatureOrdinality.HigherMeansMoreEvidence, FeatureOrdinality.HigherMeansStalerEvidence });
        }
    }

    /// <summary>A refused feature yields a refused primitive, not a failed one.</summary>
    /// <remarks>
    /// "This subject's evidence is insufficient" and "we could not tell" lead to different
    /// decisions, and a boolean would collapse them into the first.
    /// </remarks>
    [Fact]
    public void A_primitive_over_a_refused_feature_is_refused_rather_than_failed()
    {
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]), [Alpha, Beta]);

        var verdicts = SignalPrimitiveEvaluator
            .Evaluate(ResearchSignalPrimitives.FinancialHistorySufficient, run)
            .ToDictionary(result => result.SubjectKey, StringComparer.Ordinal);

        // Alpha has one period against a threshold of three: a genuine failure.
        Assert.Equal(SignalVerdict.Fail, verdicts[Alpha].Verdict);

        // Beta has no evidence at all, so the condition could not be evaluated.
        Assert.Equal(SignalVerdict.Refused, verdicts[Beta].Verdict);
        Assert.Contains("not the same as failing it", verdicts[Beta].Detail, StringComparison.Ordinal);
    }

    /// <summary>A primitive passes when the condition holds.</summary>
    [Fact]
    public void A_primitive_passes_when_its_condition_holds()
    {
        var run = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2021, 700m),
                FeatureEvidence.AnnualRevenue(Alpha, 2022, 900m),
                FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
            ]),
            [Alpha]);

        Assert.Equal(
            SignalVerdict.Pass,
            SignalPrimitiveEvaluator.Evaluate(ResearchSignalPrimitives.FinancialHistorySufficient, run)[0].Verdict);
    }

    /// <summary>A primitive over a feature the run did not compute is a caller error, not a refusal.</summary>
    [Fact]
    public void A_primitive_over_an_absent_feature_is_refused_as_a_caller_error()
    {
        var run = new FeatureEngine([new LatestRevenueFeature()]).Run(
            new FeatureRunRequest(FeatureEvidence.Cutoff, "test", FeatureSubjectScope.Company, [Alpha]),
            FeatureEvidence.Snapshot([]));

        Assert.Throws<DomainRuleViolationException>(() =>
            SignalPrimitiveEvaluator.Evaluate(ResearchSignalPrimitives.FinancialHistorySufficient, run));
    }

    /// <summary>The threshold and the version are both bound into the primitive's digest.</summary>
    [Fact]
    public void The_threshold_and_the_version_both_move_the_primitive_digest()
    {
        var baseline = ResearchSignalPrimitives.FinancialHistorySufficient;

        var looser = SignalPrimitiveDefinition.Create(
            baseline.Key, baseline.Version, baseline.Statement,
            FinancialPeriodCountFeature.Contract, baseline.Comparison, 2m);

        var laterVersion = SignalPrimitiveDefinition.Create(
            baseline.Key, CalculationVersion.Create(2, 0), baseline.Statement,
            FinancialPeriodCountFeature.Contract, baseline.Comparison, baseline.Threshold);

        Assert.NotEqual(baseline.Digest(), looser.Digest());
        Assert.NotEqual(baseline.Digest(), laterVersion.Digest());
    }

    /// <summary>No shipped primitive names anything an investor would read as advice.</summary>
    /// <remarks>
    /// A text check, and a deliberately crude one. The structural guard above is what actually
    /// holds the line; this catches a primitive that satisfied the structure and still described
    /// itself as a recommendation.
    /// </remarks>
    [Fact]
    public void No_shipped_primitive_names_an_investment_judgement()
    {
        var banned = new[]
        {
            "buy", "sell", "hold", "bullish", "bearish", "undervalued", "overvalued",
            "attractive", "momentum", "alpha", "target", "recommend",
        };

        foreach (var primitive in ResearchSignalPrimitives.All)
        {
            var text = $"{primitive.Key} {primitive.Statement}";

            Assert.DoesNotContain(
                banned,
                word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
    }
}
