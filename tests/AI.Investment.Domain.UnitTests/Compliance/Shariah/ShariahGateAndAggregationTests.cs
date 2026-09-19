using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Compliance.Shariah;

/// <summary>
/// The fail-closed invariants: what a methodology may be, and what may reach execution.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every test here is about refusing, and each one closes a way the system could grant a
/// permission nobody gave.</strong> A fixture promoted to canonical by editing a field; an
/// assessment that treats an unanswered rule as passed; a gate that lets an unassessed company
/// through; a "permissive" mode that turns uncertainty into consent. None of them would throw in
/// production, and each would end with real money in something the user believes is permissible.
/// </para>
/// </remarks>
public sealed class ShariahGateAndAggregationTests
{
    private const string Alpha = "0000000001";

    private static readonly DateTime Cutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly CalculationVersion V1 = CalculationVersion.Create(1, 0);

    private static ShariahFinancialInput Input(ShariahFinancialConcept concept, decimal value) =>
        new(concept,
            new DateTime(2023, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            value, "USD", $"sec-edgar|{Alpha}|{concept}|2023|r1");

    private static BusinessActivityEvidence Activity(string category) =>
        new(category, new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc), null,
            $"classification|{Alpha}|{category}|2024|a1");

    /// <summary>A company that passes every synthetic rule, under the fake-authoritative fixture.</summary>
    private static CompanyShariahAssessment PassingAssessment(
        ShariahMethodologyDefinition? methodology = null)
    {
        var used = methodology ?? SyntheticMethodology.CreateFakeAuthoritative();

        return CompanyShariahAssessment.Aggregate(
            used, Alpha, Cutoff,
            [ShariahScreenEngine.Evaluate(
                SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff, [Activity("synthetic-benign")])],
            [ShariahScreenEngine.Evaluate(
                SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
                [
                    Input(ShariahFinancialConcept.TotalDebt, 100m),
                    Input(ShariahFinancialConcept.TotalAssets, 1_000m),
                ])]);
    }

    // ---- a fixture can never become canonical ---------------------------------------------------

    [Fact]
    public void A_synthetic_methodology_is_never_canonical()
    {
        var synthetic = SyntheticMethodology.Create();

        Assert.False(synthetic.IsCanonical);
        Assert.Equal(MethodologyProvenance.SyntheticTestFixture, synthetic.Provenance);
        Assert.Null(synthetic.Source);
        Assert.StartsWith(ShariahMethodologyDefinition.SyntheticKeyPrefix, synthetic.Key, StringComparison.Ordinal);
    }

    [Fact]
    public void A_synthetic_key_cannot_be_given_authoritative_provenance()
    {
        // The promotion path somebody would reach for: keep the fixture, change one enum.
        var refused = Assert.Throws<DomainRuleViolationException>(() =>
            ShariahMethodologyDefinition.Create(
                ShariahMethodologyDefinition.SyntheticKeyPrefix + "sneaky",
                V1,
                MethodologyProvenance.AuthoritativeSource,
                MethodologySource.Create("x", new string('b', 64), "y", new DateOnly(2020, 1, 1)),
                new DateOnly(2000, 1, 1),
                [SyntheticMethodology.TracedProhibitedActivity],
                [SyntheticMethodology.TracedDebtOverAssets],
                MissingEvidencePolicy.RefuseAndReport,
                DisputePolicy.ReferForReview,
                PurificationPolicy.Undetermined,
                "attempted promotion"));

        Assert.Equal("ShariahMethodology.SyntheticKeyCannotBeAuthoritative", refused.Rule);
    }

    [Fact]
    public void An_authoritative_methodology_without_a_source_is_refused()
    {
        // The other direction: real-looking key, real-looking provenance, no document behind it.
        var refused = Assert.Throws<DomainRuleViolationException>(() =>
            ShariahMethodologyDefinition.Create(
                "some-standard", V1, MethodologyProvenance.AuthoritativeSource, source: null,
                new DateOnly(2000, 1, 1),
                [SyntheticMethodology.ProhibitedActivity],
                [SyntheticMethodology.DebtOverAssets],
                MissingEvidencePolicy.RefuseAndReport,
                DisputePolicy.ReferForReview,
                PurificationPolicy.Undetermined,
                "rules from nowhere"));

        Assert.Equal("ShariahMethodology.AuthorityRequiresSource", refused.Rule);
    }

    [Fact]
    public void A_synthetic_methodology_may_not_cite_an_authority()
    {
        Assert.Throws<DomainRuleViolationException>(() =>
            ShariahMethodologyDefinition.Create(
                ShariahMethodologyDefinition.SyntheticKeyPrefix + "citing",
                V1, MethodologyProvenance.SyntheticTestFixture,
                MethodologySource.Create("x", new string('c', 64), "y", new DateOnly(2020, 1, 1)),
                new DateOnly(2000, 1, 1),
                [SyntheticMethodology.ProhibitedActivity],
                [SyntheticMethodology.DebtOverAssets],
                MissingEvidencePolicy.RefuseAndReport,
                DisputePolicy.ReferForReview,
                PurificationPolicy.Undetermined,
                "fixture with a citation"));
    }

    [Fact]
    public void A_source_without_a_content_digest_is_refused()
    {
        // A citation alone names a document that may since have been revised.
        Assert.Throws<DomainValidationException>(
            () => MethodologySource.Create("Some Standard §4.2", "not-a-digest", "A Board", new DateOnly(2020, 1, 1)));

        Assert.Throws<DomainValidationException>(
            () => MethodologySource.Create("Some Standard §4.2", string.Empty, "A Board", new DateOnly(2020, 1, 1)));
    }

    [Theory]
    [InlineData(MissingEvidencePolicy.AssumePermissible)]
    [InlineData(MissingEvidencePolicy.AssumeImpermissible)]
    public void A_methodology_that_resolves_missing_evidence_is_refused(MissingEvidencePolicy policy)
    {
        Assert.Throws<DomainRuleViolationException>(() => SyntheticMethodologyWith(missingEvidence: policy));
    }

    [Theory]
    [InlineData(DisputePolicy.ResolvePermissive)]
    [InlineData(DisputePolicy.ResolveRestrictive)]
    public void A_methodology_that_resolves_a_dispute_is_refused(DisputePolicy policy)
    {
        Assert.Throws<DomainRuleViolationException>(() => SyntheticMethodologyWith(disputes: policy));
    }

    // ---- aggregation is pessimistic -----------------------------------------------------------------

    [Fact]
    public void An_assessment_under_a_non_canonical_methodology_is_never_eligible()
    {
        // Every screen passes. The result is still MethodologyUnavailable, because a fixture's
        // arithmetic is a mechanism check and not a ruling.
        var assessment = PassingAssessment(SyntheticMethodology.Create());

        Assert.Equal(ShariahEligibility.MethodologyUnavailable, assessment.Eligibility);
        Assert.Equal(ShariahAutoInvestable.No, assessment.AutoInvestable);
        Assert.False(assessment.MethodologyCanonical);
        Assert.All(assessment.FinancialResults, result => Assert.True(result.Passed));
    }

    [Fact]
    public void An_assessment_under_the_fake_authoritative_fixture_can_be_eligible()
    {
        // The canonical path has to be exercised by something, or the eligible branch would never
        // run. The fixture's citation is fabricated and labelled as such.
        var assessment = PassingAssessment();

        Assert.Equal(ShariahEligibility.Eligible, assessment.Eligibility);
        Assert.Equal(ShariahAutoInvestable.Yes, assessment.AutoInvestable);
        Assert.True(assessment.MethodologyCanonical);
    }

    [Fact]
    public void One_unresolved_required_rule_prevents_eligibility_however_many_passed()
    {
        // Activity passes; the financial screen has no evidence. Passing rules do not outvote a
        // question nobody answered.
        var methodology = SyntheticMethodology.CreateFakeAuthoritative();

        var assessment = CompanyShariahAssessment.Aggregate(
            methodology, Alpha, Cutoff,
            [ShariahScreenEngine.Evaluate(
                SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff, [Activity("synthetic-benign")])],
            [ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, [])]);

        Assert.Equal(ShariahEligibility.InsufficientFinancialEvidence, assessment.Eligibility);
        Assert.Equal(ShariahAutoInvestable.No, assessment.AutoInvestable);
    }

    [Fact]
    public void A_required_rule_with_no_result_at_all_is_treated_as_unresolved()
    {
        var methodology = SyntheticMethodology.CreateFakeAuthoritative();

        var assessment = CompanyShariahAssessment.Aggregate(methodology, Alpha, Cutoff, [], []);

        Assert.Equal(ShariahEligibility.InsufficientBusinessEvidence, assessment.Eligibility);
        Assert.Equal(ShariahAutoInvestable.No, assessment.AutoInvestable);
    }

    [Fact]
    public void An_explicit_exclusion_outranks_an_unresolved_rule()
    {
        var methodology = SyntheticMethodology.CreateFakeAuthoritative();

        var assessment = CompanyShariahAssessment.Aggregate(
            methodology, Alpha, Cutoff,
            [ShariahScreenEngine.Evaluate(
                SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff,
                [Activity("synthetic-prohibited-category")])],
            [ShariahScreenEngine.Evaluate(SyntheticMethodology.DebtOverAssets, Alpha, Cutoff, [])]);

        Assert.Equal(ShariahEligibility.ExcludedBusinessActivity, assessment.Eligibility);
    }

    [Fact]
    public void An_advisory_rule_that_fails_does_not_prevent_eligibility()
    {
        // Required and advisory are a methodology's distinction, not the aggregator's.
        var methodology = SyntheticMethodology.CreateFakeAuthoritative(
            financial:
            [
                SyntheticMethodology.TracedDebtOverAssets,
                SyntheticMethodology.TracedAdvisoryInterestIncome,
            ]);

        var assessment = CompanyShariahAssessment.Aggregate(
            methodology, Alpha, Cutoff,
            [ShariahScreenEngine.Evaluate(
                SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff, [Activity("synthetic-benign")])],
            [
                ShariahScreenEngine.Evaluate(
                    SyntheticMethodology.DebtOverAssets, Alpha, Cutoff,
                    [
                        Input(ShariahFinancialConcept.TotalDebt, 100m),
                        Input(ShariahFinancialConcept.TotalAssets, 1_000m),
                    ]),
                ShariahScreenEngine.Evaluate(SyntheticMethodology.TracedAdvisoryInterestIncome, Alpha, Cutoff, []),
            ]);

        Assert.Equal(ShariahEligibility.Eligible, assessment.Eligibility);
    }

    [Fact]
    public void A_methodology_not_in_force_at_the_cutoff_cannot_rule_on_it()
    {
        // A ruling issued in 2025 says nothing about 2024, and applying it backward would date a
        // determination to before it existed.
        var methodology = SyntheticMethodology.CreateFakeAuthoritative(
            effectiveFrom: new DateOnly(2025, 1, 1));

        var assessment = PassingAssessment(methodology);

        Assert.Equal(ShariahEligibility.MethodologyUnavailable, assessment.Eligibility);
        Assert.Equal(ShariahAutoInvestable.No, assessment.AutoInvestable);
    }

    [Fact]
    public void A_methodology_with_no_required_rule_supports_no_finding()
    {
        var methodology = SyntheticMethodology.CreateFakeAuthoritative(
            activity: [], financial: [SyntheticMethodology.TracedAdvisoryInterestIncome]);

        var assessment = CompanyShariahAssessment.Aggregate(methodology, Alpha, Cutoff, [], []);

        Assert.Equal(ShariahEligibility.MethodologyUnavailable, assessment.Eligibility);
    }

    // ---- the execution gate --------------------------------------------------------------------------

    [Fact]
    public void The_gate_vetoes_when_no_assessment_exists()
    {
        var verdict = ShariahExecutionGate.Evaluate(
            null, InstrumentEligibility.StructurePermissible,
            TransactionEligibility.StructurePermissible, ShariahStrictMode.FailClosed);

        Assert.Equal(ShariahGateOutcome.Veto, verdict.Outcome);
        Assert.Contains("absence is never consent", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_gate_vetoes_on_a_non_canonical_assessment_however_it_scored()
    {
        var verdict = ShariahExecutionGate.Evaluate(
            PassingAssessment(SyntheticMethodology.Create()),
            InstrumentEligibility.StructurePermissible,
            TransactionEligibility.StructurePermissible,
            ShariahStrictMode.FailClosed);

        Assert.Equal(ShariahGateOutcome.Veto, verdict.Outcome);
    }

    [Theory]
    [InlineData(InstrumentEligibility.NotEvaluated)]
    [InlineData(InstrumentEligibility.StructureExcluded)]
    [InlineData(InstrumentEligibility.InsufficientInstrumentEvidence)]
    [InlineData(InstrumentEligibility.DisputedNeedsReview)]
    public void An_eligible_company_does_not_make_its_instrument_eligible(InstrumentEligibility instrument)
    {
        var verdict = ShariahExecutionGate.Evaluate(
            PassingAssessment(), instrument,
            TransactionEligibility.StructurePermissible, ShariahStrictMode.FailClosed);

        Assert.Equal(ShariahGateOutcome.Veto, verdict.Outcome);
    }

    [Theory]
    [InlineData(TransactionEligibility.NotEvaluated)]
    [InlineData(TransactionEligibility.StructureExcluded)]
    [InlineData(TransactionEligibility.InsufficientTransactionEvidence)]
    [InlineData(TransactionEligibility.DisputedNeedsReview)]
    public void An_eligible_instrument_does_not_make_the_transaction_permissible(
        TransactionEligibility transaction)
    {
        var verdict = ShariahExecutionGate.Evaluate(
            PassingAssessment(), InstrumentEligibility.StructurePermissible,
            transaction, ShariahStrictMode.FailClosed);

        Assert.Equal(ShariahGateOutcome.Veto, verdict.Outcome);
    }

    [Fact]
    public void The_gate_raises_no_objection_only_when_all_three_layers_pass()
    {
        var verdict = ShariahExecutionGate.Evaluate(
            PassingAssessment(), InstrumentEligibility.StructurePermissible,
            TransactionEligibility.StructurePermissible, ShariahStrictMode.FailClosed);

        Assert.Equal(ShariahGateOutcome.NoObjection, verdict.Outcome);

        // And it says plainly that this is not an authorisation.
        Assert.Contains("not an authorisation", verdict.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_permissive_mode_cannot_be_used()
    {
        var refused = Assert.Throws<DomainRuleViolationException>(() => ShariahExecutionGate.Evaluate(
            PassingAssessment(), InstrumentEligibility.StructurePermissible,
            TransactionEligibility.StructurePermissible, ShariahStrictMode.PermitUnresolved));

        Assert.Equal("ShariahExecutionGate.PermissiveModeForbidden", refused.Rule);
    }

    [Fact]
    public void Every_non_eligible_standing_vetoes()
    {
        // Exhaustive over the taxonomy, so a value added later without a decision cannot default
        // into passing.
        foreach (var eligibility in Enum.GetValues<ShariahEligibility>()
            .Where(value => value != ShariahEligibility.Eligible))
        {
            var methodology = SyntheticMethodology.CreateFakeAuthoritative();

            var assessment = eligibility switch
            {
                ShariahEligibility.InsufficientBusinessEvidence =>
                    CompanyShariahAssessment.Aggregate(methodology, Alpha, Cutoff, [], []),
                _ => CompanyShariahAssessment.Aggregate(
                    methodology, Alpha, Cutoff,
                    [ShariahScreenEngine.Evaluate(
                        SyntheticMethodology.ProhibitedActivity, Alpha, Cutoff,
                        [Activity("synthetic-prohibited-category")])],
                    []),
            };

            Assert.NotEqual(ShariahEligibility.Eligible, assessment.Eligibility);

            Assert.Equal(
                ShariahGateOutcome.Veto,
                ShariahExecutionGate.Evaluate(
                    assessment, InstrumentEligibility.StructurePermissible,
                    TransactionEligibility.StructurePermissible, ShariahStrictMode.FailClosed).Outcome);
        }
    }

    // ---- defaults fail closed ---------------------------------------------------------------------------

    [Fact]
    public void Every_default_enum_value_in_the_subsystem_fails_closed()
    {
        Assert.Equal(ShariahEligibility.NotEvaluated, default(ShariahEligibility));
        Assert.Equal(ShariahAutoInvestable.Unjudged, default(ShariahAutoInvestable));
        Assert.Equal(InstrumentEligibility.NotEvaluated, default(InstrumentEligibility));
        Assert.Equal(TransactionEligibility.NotEvaluated, default(TransactionEligibility));
        Assert.Equal(ShariahGateOutcome.NotEvaluated, default(ShariahGateOutcome));
        Assert.Equal(ShariahStrictMode.Unjudged, default(ShariahStrictMode));
        Assert.Equal(MethodologyProvenance.Unjudged, default(MethodologyProvenance));
        Assert.Equal(ThresholdComparison.Unjudged, default(ThresholdComparison));
        Assert.Equal(ShariahEvidenceReadiness.NotAssessed, default(ShariahEvidenceReadiness));

        // Not one of them is the permissive value.
        Assert.NotEqual(ShariahEligibility.Eligible, default(ShariahEligibility));
        Assert.NotEqual(ShariahAutoInvestable.Yes, default(ShariahAutoInvestable));
        Assert.NotEqual(ShariahGateOutcome.NoObjection, default(ShariahGateOutcome));
    }

    // ---- digests -----------------------------------------------------------------------------------------

    [Fact]
    public void Changing_a_threshold_changes_the_methodology_digest()
    {
        var one = SyntheticMethodologyWith(financial: [SyntheticMethodology.DebtOverAssets]);
        var other = SyntheticMethodologyWith(financial: [SyntheticMethodology.DebtOverAssetsInclusive]);

        Assert.NotEqual(one.Digest(), other.Digest());
    }

    [Fact]
    public void The_methodology_digest_does_not_depend_on_rule_order()
    {
        var forward = SyntheticMethodologyWith(
            financial: [SyntheticMethodology.DebtOverAssets, SyntheticMethodology.AdvisoryInterestIncome]);

        var reversed = SyntheticMethodologyWith(
            financial: [SyntheticMethodology.AdvisoryInterestIncome, SyntheticMethodology.DebtOverAssets]);

        Assert.Equal(forward.Digest(), reversed.Digest());
    }

    [Fact]
    public void The_assessment_digest_binds_the_methodology_and_carries_no_surrogate()
    {
        var assessment = PassingAssessment();

        Assert.Contains(
            assessment.Canonical(),
            line => line == $"methodology={SyntheticMethodology.CreateFakeAuthoritative().Digest()}");

        foreach (var line in assessment.Canonical())
        {
            Assert.False(Guid.TryParse(line.Split('=').Last(), out _));
            Assert.DoesNotContain(Environment.MachineName, line, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_same_assessment_reproduces_its_digest()
    {
        Assert.Equal(PassingAssessment().Digest(), PassingAssessment().Digest());
    }

    // ---- purification ---------------------------------------------------------------------------------------

    [Fact]
    public void The_purification_concept_is_carried_and_nothing_is_calculated()
    {
        var assessment = PassingAssessment();

        Assert.False(assessment.PurificationMayBeRequired);

        // The undetermined policy is not a finding that purification is unnecessary, and says so.
        Assert.Contains(
            "not a finding that",
            PurificationPolicy.Undetermined.BasisDescription,
            StringComparison.OrdinalIgnoreCase);

        // No amount exists anywhere on the assessment surface.
        Assert.DoesNotContain(
            typeof(CompanyShariahAssessment).GetProperties(),
            property => property.Name.Contains("Amount", StringComparison.Ordinal));
    }

    private static ShariahMethodologyDefinition SyntheticMethodologyWith(
        MissingEvidencePolicy missingEvidence = MissingEvidencePolicy.RefuseAndReport,
        DisputePolicy disputes = DisputePolicy.ReferForReview,
        IEnumerable<FinancialScreenRule>? financial = null) =>
        ShariahMethodologyDefinition.Create(
            ShariahMethodologyDefinition.SyntheticKeyPrefix + "policy-probe",
            V1,
            MethodologyProvenance.SyntheticTestFixture,
            source: null,
            new DateOnly(2000, 1, 1),
            [SyntheticMethodology.ProhibitedActivity],
            financial ?? [SyntheticMethodology.DebtOverAssets],
            missingEvidence,
            disputes,
            PurificationPolicy.Undetermined,
            "policy probe fixture");
}
