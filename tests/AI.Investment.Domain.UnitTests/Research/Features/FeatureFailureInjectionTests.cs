using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Features;

/// <summary>
/// The ways a deterministic feature layer goes wrong, each one injected deliberately.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every case here produces a plausible number if it is not caught.</strong> A year-on-year
/// change across a two-year gap, a margin against last year's revenue, a quarter's figure beside an
/// annual one, a restatement that leaked backwards - none of them throws, and none of them looks
/// wrong in a table. That is why they are tested by injection rather than left to review.
/// </para>
/// <para>
/// The letters in the test names are INT-1B §19's, so the stage's list and this file can be read
/// against each other without anybody having to match them up by eye.
/// </para>
/// </remarks>
public sealed class FeatureFailureInjectionTests
{
    private const string Alpha = "0000000001";
    private const string Beta = "0000000002";
    private const string Gamma = "0000000003";

    // ---- A. sparse coverage is reported against the right denominator -------------------------

    /// <summary>
    /// A feature computable for one of three universe members reports 1/3, not 1/1.
    /// </summary>
    /// <remarks>
    /// The whole 37-of-400 problem in miniature. The run is handed a three-member universe and
    /// evidence for one of them, and the coverage report must keep the two apart: one computed out
    /// of three in scope, and one out of one eligible.
    /// </remarks>
    [Fact]
    public void A_a_feature_computable_for_a_minority_reports_the_universe_denominator()
    {
        var snapshot = FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]);

        var run = FeatureEvidence.Run(snapshot, [Alpha, Beta, Gamma]);

        var coverage = run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.RevenueLatest.Value)
            .Coverage;

        Assert.Equal(3, coverage.UniverseAtCutoff);
        Assert.Equal(1, coverage.EligibleForFeature);
        Assert.Equal(1, coverage.Computed);
        Assert.Equal(2, coverage.MissingRequiredEvidence);

        Assert.Equal("1/3 UniverseAtCutoff (33.3%)", coverage.OfUniverse.ToString());
        Assert.Equal("1/1 EligibleForFeature (100.0%)", coverage.OfEligible.ToString());

        // And the two are not interchangeable, which is the point of publishing both.
        Assert.NotEqual(coverage.OfUniverse.Percent, coverage.OfEligible.Percent);
    }

    /// <summary>A coverage report over a filtered subset is refused rather than published.</summary>
    [Fact]
    public void A_a_coverage_report_that_omits_subjects_is_refused()
    {
        var snapshot = FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]);
        var run = FeatureEvidence.Run(snapshot, [Alpha]);

        var outcome = run.Outcomes
            .Single(o => o.Definition.Key.Value == ResearchFeatureKeys.RevenueLatest.Value);

        var error = Assert.Throws<DomainRuleViolationException>(() =>
            FeatureCoverageReport.From(outcome.Definition, 400, 1, outcome.Results));

        Assert.Contains("1 results against a universe of 400", error.Message, StringComparison.Ordinal);
    }

    // ---- B. the future cannot be read ----------------------------------------------------------

    /// <summary>A statement published after the cutoff does not reach a feature at all.</summary>
    [Fact]
    public void B_a_financial_statement_published_after_the_cutoff_is_excluded()
    {
        var knowable = FeatureEvidence.AnnualRevenue(Alpha, 2022, 900m);

        // The 2023 figure was not published until 2025, which is a year after the cutoff.
        var future = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue,
            FeatureEvidence.Day(2023, 12, 31), FeatureEvidence.Day(2025, 3, 1), 5_000m);

        var snapshot = FeatureEvidence.Snapshot([knowable, future]);
        var run = FeatureEvidence.Run(snapshot, [Alpha]);

        var latest = FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueLatest, Alpha);

        Assert.Equal(FeatureStatus.Computed, latest.Status);
        Assert.Equal(900m, latest.Value!.Amount);
        Assert.DoesNotContain(future.SemanticIdentity, latest.Evidence);

        // And the growth feature sees one period, not two, so it refuses rather than comparing
        // against a figure nobody could have read.
        var growth = FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.MissingRequiredInput, growth.Status);
    }

    // ---- C. a restatement cannot leak backwards -------------------------------------------------

    /// <summary>
    /// The revision a reader would have seen at the cutoff is used; the later one is not.
    /// </summary>
    /// <remarks>
    /// Two versions of one figure for the same period: the original and a restatement published
    /// after the cutoff. Using the restatement would make a backtest of that period better or worse
    /// for a reason that had not happened yet.
    /// </remarks>
    [Fact]
    public void C_a_restatement_published_after_the_cutoff_does_not_reach_the_feature()
    {
        var original = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue,
            FeatureEvidence.Day(2023, 12, 31), FeatureEvidence.Day(2024, 3, 1), 1_000m, record: "original");

        var restated = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue,
            FeatureEvidence.Day(2023, 12, 31), FeatureEvidence.Day(2024, 11, 1), 1_400m, record: "restated");

        var snapshot = FeatureEvidence.Snapshot([original, restated]);
        var run = FeatureEvidence.Run(snapshot, [Alpha]);

        var latest = FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueLatest, Alpha);

        Assert.Equal(1_000m, latest.Value!.Amount);
        Assert.Contains(original.SemanticIdentity, latest.Evidence);
        Assert.DoesNotContain(restated.SemanticIdentity, latest.Evidence);
    }

    /// <summary>A revision published before the cutoff supersedes the original, as it should.</summary>
    [Fact]
    public void C_a_restatement_published_before_the_cutoff_does_reach_the_feature()
    {
        var original = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue,
            FeatureEvidence.Day(2023, 12, 31), FeatureEvidence.Day(2024, 3, 1), 1_000m, record: "original");

        var corrected = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue,
            FeatureEvidence.Day(2023, 12, 31), FeatureEvidence.Day(2024, 5, 1), 1_100m, record: "corrected");

        var snapshot = FeatureEvidence.Snapshot([original, corrected]);
        var run = FeatureEvidence.Run(snapshot, [Alpha]);

        Assert.Equal(1_100m, FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueLatest, Alpha).Value!.Amount);
    }

    // ---- D. a missing prior period refuses rather than reaching further back --------------------

    /// <summary>A two-year gap is refused, not silently treated as a year-on-year change.</summary>
    [Fact]
    public void D_a_missing_prior_period_refuses_the_year_on_year_feature()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2021, 800m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
        ]);

        var growth = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.PeriodIncompatible, growth.Status);
        Assert.Contains("730 days before", growth.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Two observations of one period refuse for insufficient history, not for a missing input.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The selector normally collapses two versions of one figure into a single admitted datum, so
    /// this builds the snapshot from selections directly, the way a caller with a coarser logical
    /// fact key would. The point is that the feature counts <em>periods</em> and not rows: a
    /// year-on-year change needs two years, and two filings of one year are not two years.
    /// </para>
    /// <para>
    /// It is deliberately not written against the selector's own output. A feature that relied on
    /// the upstream deduplication to guarantee one row per period would be correct only for as long
    /// as that remained true, and would produce a change of zero per cent the day it stopped.
    /// </para>
    /// </remarks>
    [Fact]
    public void D_two_observations_of_one_period_refuse_as_insufficient_history()
    {
        var first = FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m, record: "a");

        var second = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 31),
            FeatureEvidence.Day(2024, 4, 1), 1_000m, record: "b") with
        {
            LogicalFactKey = "a-key-the-selector-will-not-collapse",
        };

        var snapshot = ResearchInputSnapshot.From(
            FeatureEvidence.Cutoff,
            [
                new ResearchSelection(first, PointInTimeDecision.Included, "admitted"),
                new ResearchSelection(second, PointInTimeDecision.Included, "admitted"),
            ]);

        var growth = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.InsufficientHistory, growth.Status);
        Assert.Contains("needs two", growth.Detail, StringComparison.Ordinal);
    }

    /// <summary>Consecutive fiscal years a few days off 365 still compare.</summary>
    [Fact]
    public void D_consecutive_fiscal_years_that_are_not_exactly_365_days_apart_compare()
    {
        // A 52/53-week filer: period ends land on the Saturday nearest the year end.
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.Revenue, FeatureEvidence.Day(2022, 12, 31),
                FeatureEvidence.Day(2023, 3, 1), 1_000m, record: "a"),
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 30),
                FeatureEvidence.Day(2024, 3, 1), 1_100m, record: "b"),
        ]);

        var growth = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.Computed, growth.Status);
        Assert.Equal(0.1m, growth.Value!.Amount);
        Assert.Equal(UnitOfMeasure.Ratio, growth.Value.Unit);
    }

    // ---- E. a zero denominator has no quotient ---------------------------------------------------

    /// <summary>Zero revenue refuses the margin rather than producing an infinity.</summary>
    [Fact]
    public void E_a_zero_denominator_is_refused_and_not_infinite()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 0m),
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), -50m),
        ]);

        var margin = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.NetMargin, Alpha);

        Assert.Equal(FeatureStatus.UndefinedResult, margin.Status);
        Assert.Null(margin.Value);
        Assert.Contains("There is no quotient", margin.Detail, StringComparison.Ordinal);
    }

    /// <summary>A zero prior revenue refuses the growth feature for the same reason.</summary>
    [Fact]
    public void E_a_zero_prior_period_refuses_the_growth_feature()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 0m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
        ]);

        var growth = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.RevenueGrowthYoY, Alpha);

        Assert.Equal(FeatureStatus.UndefinedResult, growth.Status);
    }

    /// <summary>A negative base refuses too: the sign of the change would be meaningless.</summary>
    [Fact]
    public void E_a_negative_prior_period_refuses_the_growth_feature()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Alpha, 2022, -100m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
        ]);

        Assert.Equal(
            FeatureStatus.UndefinedResult,
            FeatureEvidence.Result(
                FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.RevenueGrowthYoY, Alpha).Status);
    }

    // ---- F. a currency the ingestion contract does not pin --------------------------------------

    /// <summary>
    /// A money figure from a source whose currency is not established is refused, not assumed USD.
    /// </summary>
    /// <remarks>
    /// The EDGAR normaliser reads only the <c>USD</c> unit series, so a <c>sec-edgar</c> money
    /// figure is dollars by contract. Nothing extends that to another source, and the feature says
    /// so rather than inheriting the assumption.
    /// </remarks>
    [Fact]
    public void F_a_money_figure_from_an_unpinned_currency_source_is_refused()
    {
        var foreign = new EvidenceFamilyRuling(
            "other-vendor", ResearchSources.FinancialsPrefix,
            PublicationSemantics.IndependentlyEstablished, "test");

        var admissibility = EvidenceAdmissibility.Of([.. FeatureEvidence.Admissibility.Rulings, foreign]);

        var candidate = FeatureEvidence.Datum(
            Alpha, FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 31),
            FeatureEvidence.Day(2024, 3, 1), 1_000m, source: "other-vendor");

        var selections = PointInTimeSelector.Select(
            FeatureEvidence.Cutoff, admissibility, [], [candidate]);

        var snapshot = ResearchInputSnapshot.From(FeatureEvidence.Cutoff, selections);

        // The feature declares it needs sec-edgar revenue, so a foreign-source figure does not even
        // make it eligible - which is the stricter and more honest of the two refusals.
        var result = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.RevenueLatest, Alpha);

        Assert.Equal(FeatureStatus.MissingRequiredInput, result.Status);
    }

    /// <summary>And the currency guard itself fires when a feature is handed such a figure directly.</summary>
    [Fact]
    public void F_the_currency_guard_refuses_a_datum_from_an_unpinned_source()
    {
        var datum = new ResearchDatum(
            "other-vendor|1|financials.revenue|2023|r", Alpha, "other-vendor",
            FinancialFigures.Revenue, FeatureEvidence.Day(2023, 12, 31),
            FeatureEvidence.Day(2024, 3, 1), 1_000m);

        Assert.False(FundamentalRules.IsUsdMoney(datum));
        Assert.True(FundamentalRules.IsUsdMoney(datum with { SourceId = ResearchSources.SecEdgar }));
    }

    // ---- G. a quarter is not a year ---------------------------------------------------------------

    /// <summary>Quarterly revenue never satisfies an annual feature.</summary>
    [Fact]
    public void G_quarterly_figures_do_not_feed_an_annual_feature()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.QuarterlyRevenue, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 2, 1), 250m),
            FeatureEvidence.Datum(
                Alpha, FinancialFigures.QuarterlyRevenue, FeatureEvidence.Day(2023, 9, 30),
                FeatureEvidence.Day(2023, 11, 1), 240m),
        ]);

        var run = FeatureEvidence.Run(snapshot, [Alpha]);

        // Revenue-latest names the exact annual attribute, so quarterly data leaves it ineligible.
        Assert.Equal(
            FeatureStatus.MissingRequiredInput,
            FeatureEvidence.Result(run, ResearchFeatureKeys.RevenueLatest, Alpha).Status);

        // The attribute count is eligible on the financials. prefix but refuses rather than
        // reporting zero annual attributes as though it had counted them.
        Assert.Equal(
            FeatureStatus.MissingRequiredInput,
            FeatureEvidence.Result(run, ResearchFeatureKeys.FinancialAttributeCount, Alpha).Status);
    }

    // ---- H. the company profile is not history ----------------------------------------------------

    /// <summary>
    /// <c>company.*</c> exists in the database and still cannot contaminate a historical feature.
    /// </summary>
    /// <remarks>
    /// The measured finding: for all 6,439 rows the period, the publication instant and the
    /// retrieval instant are identical, so the timestamp records when this system looked. The
    /// selector refuses the family and the feature layer never sees it.
    /// </remarks>
    [Fact]
    public void H_the_company_profile_cannot_contaminate_a_historical_feature()
    {
        var profile = FeatureEvidence.Text(
            Alpha, "company.sic", FeatureEvidence.Day(2026, 9, 3), "3674");

        var snapshot = FeatureEvidence.Snapshot([profile, FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]);

        Assert.DoesNotContain(
            snapshot.For(Alpha),
            datum => datum.Attribute.StartsWith(ResearchSources.CompanyProfilePrefix, StringComparison.Ordinal));

        Assert.Equal(
            1,
            snapshot.RefusedByReason[PointInTimeDecision.ExcludedNoHistoricalAvailabilityProof.ToString()]);

        // The family count therefore sees one family, not two.
        var families = FeatureEvidence.Result(
            FeatureEvidence.Run(snapshot, [Alpha]), ResearchFeatureKeys.EvidenceFamilyCount, Alpha);

        Assert.Equal(1m, families.Value!.Amount);
        Assert.DoesNotContain(profile.SemanticIdentity, families.Evidence);
    }

    // ---- I. a split-sensitive feature cannot compute ------------------------------------------------

    /// <summary>The price-change probe declares Required and is refused before any arithmetic.</summary>
    [Fact]
    public void I_a_split_sensitive_feature_declares_its_dependency_and_refuses()
    {
        var probe = new PriceChangeOneYearFeature();

        Assert.Equal(CorporateActionsDependency.Required, probe.Definition.CorporateActions);
        Assert.False(probe.Definition.IsComputableInThisBuild);

        var snapshot = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.Datum(
                "AAPL.US", ResearchSources.SecurityClose, FeatureEvidence.Day(2024, 6, 28),
                FeatureEvidence.Day(2024, 6, 28), 210m, source: ResearchSources.EodhdEod, record: "c1"),
            FeatureEvidence.Datum(
                "AAPL.US", ResearchSources.SecurityClose, FeatureEvidence.Day(2023, 6, 28),
                FeatureEvidence.Day(2023, 6, 28), 180m, source: ResearchSources.EodhdEod, record: "c2"),
        ]);

        var engine = new FeatureEngine(ResearchFeatureCatalogue.Security);

        var run = engine.Run(
            new FeatureRunRequest(
                snapshot.Cutoff, "test-securities", FeatureSubjectScope.Security, ["AAPL.US"]),
            snapshot);

        var refused = run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.PriceChangeOneYear.Value);

        Assert.Equal(1, refused.Coverage.ByStatus[FeatureStatus.CorporateActionCoverageRequired]);
        Assert.Equal(0, refused.Coverage.Computed);
        Assert.Equal(0, refused.Coverage.EligibleForFeature);

        // The safe market features, on the same evidence, do compute.
        Assert.Equal(
            FeatureStatus.Computed,
            run.Outcomes.Single(o => o.Definition.Key.Value == ResearchFeatureKeys.SessionsObserved.Value)
                .Results[0].Status);
    }

    /// <summary>Reaching the split-sensitive arithmetic at all is a defect, and says so.</summary>
    [Fact]
    public void I_the_split_sensitive_feature_throws_if_the_gate_is_bypassed()
    {
        var snapshot = FeatureEvidence.Snapshot([]);

        var error = Assert.Throws<DomainRuleViolationException>(() =>
            new PriceChangeOneYearFeature().Compute(snapshot, "AAPL.US"));

        Assert.Contains("wrong by whatever the split ratio was", error.Message, StringComparison.Ordinal);
    }

    // ---- J and K. identity is semantic, and order is not information ----------------------------------

    /// <summary>The same evidence under different source-record spellings is a different fact.</summary>
    /// <remarks>
    /// The complement of J: the semantic identity contains the source record, so two genuinely
    /// different filings of the same figure are two data. What J requires is that nothing
    /// <em>outside</em> the semantic identity - a row id, an enumeration order - can move a digest,
    /// and the snapshot carries no row id at all to move it with.
    /// </remarks>
    [Fact]
    public void J_a_digest_is_unmoved_by_anything_outside_the_semantic_identity()
    {
        var candidates = new[]
        {
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 900m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
            FeatureEvidence.AnnualRevenue(Beta, 2023, 2_000m),
        };

        var first = FeatureEvidence.Run(FeatureEvidence.Snapshot(candidates), [Alpha, Beta]);

        // Same facts, rebuilt from scratch in a second pass - different object identities entirely.
        var second = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(
            [
                FeatureEvidence.AnnualRevenue(Alpha, 2022, 900m),
                FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
                FeatureEvidence.AnnualRevenue(Beta, 2023, 2_000m),
            ]),
            [Alpha, Beta]);

        Assert.True(first.ReproducedBy(second));
    }

    /// <summary>Enumerating the evidence backwards produces the same three digests.</summary>
    [Fact]
    public void K_unordered_enumeration_does_not_move_any_digest()
    {
        var candidates = new[]
        {
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 900m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
            FeatureEvidence.AnnualRevenue(Beta, 2023, 2_000m),
            FeatureEvidence.Datum(
                Beta, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 300m),
        };

        var forward = FeatureEvidence.Run(FeatureEvidence.Snapshot(candidates), [Alpha, Beta]);

        var backward = FeatureEvidence.Run(
            FeatureEvidence.Snapshot(candidates.Reverse()), [Beta, Alpha]);

        Assert.Equal(forward.CatalogueDigest, backward.CatalogueDigest);
        Assert.Equal(forward.InputDigest, backward.InputDigest);
        Assert.Equal(forward.ResultDigest(), backward.ResultDigest());
    }

    // ---- L and M. missing, refused and zero are three things ------------------------------------------

    /// <summary>A subject with no evidence gets a refusal, not a zero.</summary>
    [Fact]
    public void L_a_missing_feature_is_not_zero()
    {
        var snapshot = FeatureEvidence.Snapshot([FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m)]);
        var run = FeatureEvidence.Run(snapshot, [Alpha, Beta]);

        var missing = FeatureEvidence.Result(run, ResearchFeatureKeys.FinancialPeriodCount, Beta);

        Assert.Equal(FeatureStatus.MissingRequiredInput, missing.Status);
        Assert.Null(missing.Value);
        Assert.False(missing.IsComputed);

        // And a genuine zero is a computed value, so the two cannot be confused.
        var zero = FeatureEvidence.Snapshot(
        [
            FeatureEvidence.AnnualRevenue(Gamma, 2023, 0m),
            FeatureEvidence.Datum(
                Gamma, FinancialFigures.NetIncome, FeatureEvidence.Day(2023, 12, 31),
                FeatureEvidence.Day(2024, 3, 1), 0m),
        ]);

        var computedZero = FeatureEvidence.Result(
            FeatureEvidence.Run(zero, [Gamma]), ResearchFeatureKeys.RevenueLatest, Gamma);

        Assert.Equal(FeatureStatus.Computed, computedZero.Status);
        Assert.Equal(0m, computedZero.Value!.Amount);
    }

    /// <summary>A refused feature is counted separately from a missing one.</summary>
    [Fact]
    public void M_a_refused_feature_is_not_a_missing_one()
    {
        var snapshot = FeatureEvidence.Snapshot(
        [
            // Alpha: two periods two years apart - eligible, then refused on period compatibility.
            FeatureEvidence.AnnualRevenue(Alpha, 2021, 800m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 1_000m),
        ]);

        var coverage = FeatureEvidence.Run(snapshot, [Alpha, Beta]).Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.RevenueGrowthYoY.Value)
            .Coverage;

        Assert.Equal(1, coverage.EligibleForFeature);
        Assert.Equal(0, coverage.Computed);
        Assert.Equal(1, coverage.ByStatus[FeatureStatus.PeriodIncompatible]);
        Assert.Equal(1, coverage.MissingRequiredEvidence);

        // Two subjects, two different reasons, and the report keeps them apart.
        Assert.Equal(2, coverage.Refused);
        Assert.NotEqual(coverage.MissingRequiredEvidence, coverage.Refused);
    }

    // ---- N. a version change is a different question ----------------------------------------------------

    /// <summary>The same key at a different algorithm version has a different definition digest.</summary>
    [Fact]
    public void N_a_feature_version_change_moves_the_definition_digest()
    {
        var version1 = LatestRevenueFeature.Contract;

        var version2 = FeatureDefinition.Create(
            version1.Key,
            CalculationVersion.Create(2, 0),
            version1.Description,
            version1.RequiredInputs,
            version1.SubjectScope,
            version1.Unit,
            version1.MissingData,
            version1.Revisions,
            version1.CorporateActions,
            version1.Ordinality,
            version1.DenominatorSemantics,
            version1.TemporalWindowDays);

        Assert.Equal(version1.Key.Value, version2.Key.Value);
        Assert.NotEqual(version1.Digest(), version2.Digest());
    }

    /// <summary>So does any other semantic part of the contract.</summary>
    [Fact]
    public void N_every_semantic_part_of_a_definition_moves_its_digest()
    {
        var baseline = AnnualRatioFeature.NetMargin.Definition;

        Assert.NotEqual(baseline.Digest(), Vary(baseline, description: "something else").Digest());
        Assert.NotEqual(baseline.Digest(), Vary(baseline, ordinality: FeatureOrdinality.HigherMeansMoreEvidence).Digest());
        Assert.NotEqual(baseline.Digest(), Vary(baseline, denominator: "something else").Digest());
        Assert.NotEqual(baseline.Digest(), Vary(baseline, window: 90).Digest());

        Assert.NotEqual(
            baseline.Digest(),
            Vary(baseline, inputs:
            [
                new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.NetIncome, 2),
                new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1),
            ]).Digest());
    }

    // ---- O. the machine's locale is not an input ---------------------------------------------------------

    /// <summary>
    /// A comma-decimal culture produces byte-identical digests.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A canonical form that used the ambient culture would write <c>1,1</c> under a
    /// comma-decimal locale and <c>1.1</c> elsewhere, and the same evidence would hash to two
    /// different answers on two machines. Both directions are checked: the digests match, and the
    /// culture really was in force, which a test that silently failed to switch would not prove.
    /// </para>
    /// <para>
    /// The culture is built by cloning the invariant one and swapping its separators rather than by
    /// naming <c>de-DE</c>. This build runs in globalization-invariant mode, where named cultures
    /// cannot be constructed at all - and the swap isolates the separator, which is the thing that
    /// actually threatens the digest.
    /// </para>
    /// </remarks>
    [Fact]
    public void O_a_comma_decimal_locale_does_not_move_any_digest()
    {
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();

        comma.NumberFormat.NumberDecimalSeparator = ",";
        comma.NumberFormat.NumberGroupSeparator = ".";

        var candidates = new[]
        {
            FeatureEvidence.AnnualRevenue(Alpha, 2022, 1_234_567.89m),
            FeatureEvidence.AnnualRevenue(Alpha, 2023, 2_345_678.91m),
        };

        var invariant = Under(CultureInfo.InvariantCulture, () =>
            FeatureEvidence.Run(FeatureEvidence.Snapshot(candidates), [Alpha]));

        var swapped = Under(comma, () =>
        {
            // The switch is real: under this culture a plain ToString writes a comma.
            Assert.Equal("1,5", 1.5m.ToString(CultureInfo.CurrentCulture));

            return FeatureEvidence.Run(FeatureEvidence.Snapshot(candidates), [Alpha]);
        });

        Assert.Equal(invariant.CatalogueDigest, swapped.CatalogueDigest);
        Assert.Equal(invariant.InputDigest, swapped.InputDigest);
        Assert.Equal(invariant.ResultDigest(), swapped.ResultDigest());

        // And the computed growth is the same number, not merely the same hash.
        Assert.Equal(
            FeatureEvidence.Result(invariant, ResearchFeatureKeys.RevenueGrowthYoY, Alpha).Value!.Amount,
            FeatureEvidence.Result(swapped, ResearchFeatureKeys.RevenueGrowthYoY, Alpha).Value!.Amount);
    }

    /// <summary>Scale and negative zero are normalised, so one number is one string.</summary>
    [Fact]
    public void O_the_canonical_number_form_normalises_scale_and_negative_zero()
    {
        Assert.Equal(FeatureNumericPolicy.Canonical(1.1m), FeatureNumericPolicy.Canonical(1.10m));
        Assert.Equal(FeatureNumericPolicy.Canonical(1.1m), FeatureNumericPolicy.Canonical(1.100000m));
        Assert.Equal(FeatureNumericPolicy.Canonical(0m), FeatureNumericPolicy.Canonical(-0.0m));
        Assert.Equal("1.1", FeatureNumericPolicy.Canonical(1.10m));

        // And extreme magnitudes round-trip rather than overflowing into an exponent nobody parses.
        Assert.Equal("79228162514264337593543950335", FeatureNumericPolicy.Canonical(decimal.MaxValue));
    }

    private static T Under<T>(CultureInfo culture, Func<T> action)
    {
        var previous = Thread.CurrentThread.CurrentCulture;

        try
        {
            Thread.CurrentThread.CurrentCulture = culture;
            return action();
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    private static FeatureDefinition Vary(
        FeatureDefinition baseline,
        string? description = null,
        FeatureOrdinality? ordinality = null,
        string? denominator = null,
        int? window = null,
        IEnumerable<FeatureInputRequirement>? inputs = null) =>
        FeatureDefinition.Create(
            baseline.Key,
            baseline.AlgorithmVersion,
            description ?? baseline.Description,
            inputs ?? baseline.RequiredInputs,
            baseline.SubjectScope,
            baseline.Unit,
            baseline.MissingData,
            baseline.Revisions,
            baseline.CorporateActions,
            ordinality ?? baseline.Ordinality,
            denominator ?? baseline.DenominatorSemantics,
            window ?? baseline.TemporalWindowDays);
}
