using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// The boundaries: a link never resolves, a listing event and a corporate action are only validated, and
/// Gate 6's rule is exactly what it was.
/// </summary>
public sealed class ResolutionBoundaryTests
{
    private static readonly DateTime Now = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ContentHash Evidence = ContentHash.Create(new string('c', 64));

    // ---------- breach evidence link ----------

    [Fact]
    public void No_link_state_can_express_resolution_or_explanation()
    {
        var names = Enum.GetNames<BreachEvidenceState>();

        Assert.Equal(["Unknown", "Candidate", "EvidencedEvent", "CompanyBound", "TemporallyLinked"], names);
        Assert.DoesNotContain(names, n =>
            n.Contains("Resolv", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Explain", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Attribut", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Reconcil", StringComparison.OrdinalIgnoreCase));

        Assert.DoesNotContain(
            Enum.GetNames<TemporalCorrespondence>(),
            n => n.Contains("Resolv", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_shpw_bankruptcy_on_its_breach_date_reaches_temporally_linked_and_no_further()
    {
        var breach = EvidenceFixtures.BreachesOf(EvidenceFixtures.Shpw).Single(b => b.Interval.From == new DateOnly(2024, 7, 2));
        var company = Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", Now, cik: Cik.Create(EvidenceFixtures.Shpw));
        var evidence = FilingFactDigestTests.ShpwEvidence();

        var link = Assert.Single(BreachEvidenceLinker.Evidence(breach, evidence, CompanyCikLinkage.Link(evidence, [company])));

        Assert.Equal(BreachEvidenceState.TemporallyLinked, link.State);
        Assert.Equal(TemporalCorrespondence.InsideInterval, link.Temporal.Correspondence);
        Assert.Equal("1.03", link.ItemCode);
        Assert.DoesNotContain("resolved=", link.CanonicalOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_evidence_against_a_later_shpw_breach_stays_company_bound()
    {
        var later = EvidenceFixtures.BreachesOf(EvidenceFixtures.Shpw).Single(b => b.Interval.From == new DateOnly(2024, 7, 5));
        var company = Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", Now, cik: Cik.Create(EvidenceFixtures.Shpw));
        var evidence = FilingFactDigestTests.ShpwEvidence();

        var link = Assert.Single(BreachEvidenceLinker.Evidence(later, evidence, CompanyCikLinkage.Link(evidence, [company])));

        Assert.Equal(BreachEvidenceState.CompanyBound, link.State);
        Assert.Equal(TemporalCorrespondence.OutsideInterval, link.Temporal.Correspondence);
    }

    [Fact]
    public void Without_a_company_binding_evidence_stays_at_evidenced_event_even_on_the_breach_date()
    {
        var breach = EvidenceFixtures.BreachesOf(EvidenceFixtures.Shpw).Single(b => b.Interval.From == new DateOnly(2024, 7, 2));
        var evidence = FilingFactDigestTests.ShpwEvidence();

        var link = Assert.Single(BreachEvidenceLinker.Evidence(breach, evidence, CompanyCikLinkage.Link(evidence, [])));

        Assert.Equal(BreachEvidenceState.EvidencedEvent, link.State);
    }

    [Fact]
    public void Evidence_of_another_issuer_links_to_nothing()
    {
        var qumuBreach = EvidenceFixtures.BreachesOf(EvidenceFixtures.Qumu).Single();
        var evidence = FilingFactDigestTests.ShpwEvidence();

        Assert.Empty(BreachEvidenceLinker.Evidence(qumuBreach, evidence, CompanyCikLinkage.Link(evidence, [])));
    }

    [Fact]
    public void A_link_is_shaped_for_the_existing_determination_store_and_is_not_written_to_it()
    {
        var breach = EvidenceFixtures.BreachesOf(EvidenceFixtures.Shpw).Single(b => b.Interval.From == new DateOnly(2024, 7, 2));
        var evidence = FilingFactDigestTests.ShpwEvidence();
        var link = BreachEvidenceLinker.Evidence(breach, evidence, CompanyCikLinkage.Link(evidence, []))[0];

        var determination = Determination.Record(
            DeterminationId.New(),
            ClaimKind.Calculation,
            BreachEvidenceLink.RuleId,
            BreachEvidenceLink.RuleVersion,
            link.Inputs,
            link.CanonicalOutput,
            Now,
            Now);

        Assert.Equal([breach.SeriesPayloadHash, evidence.DocumentHash, evidence.FactSetDigest], determination.Inputs);
        Assert.Equal(link.CanonicalOutput, determination.OutputCanonical);
        Assert.Equal(link.CanonicalOutput, BreachEvidenceLinker.Evidence(breach, evidence, CompanyCikLinkage.Link(evidence, []))[0].CanonicalOutput);
    }

    [Fact]
    public void A_breach_id_ignores_the_vendor_symbol_and_depends_on_what_the_breach_was_computed_from()
    {
        var series = ContentHash.Create(new string('a', 64));
        var from = new DateOnly(2024, 7, 2);
        var to = new DateOnly(2024, 7, 3);

        var one = new BreachReference(EvidenceFixtures.Shpw, "SHPW.US", series, from, to);
        var renamed = new BreachReference(EvidenceFixtures.Shpw, "RECYCLED.US", series, from, to);
        var otherSeries = new BreachReference(EvidenceFixtures.Shpw, "SHPW.US", ContentHash.Create(new string('b', 64)), from, to);

        Assert.Equal(one.Id, renamed.Id);
        Assert.NotEqual(one.Id, otherSeries.Id);
        Assert.Contains("unexplained-move-ratio=0.5", one.CanonicalText, StringComparison.Ordinal);
    }

    // ---------- gate 6 is unchanged ----------

    [Fact]
    public void The_inherited_threshold_is_the_executable_one_and_the_boundary_discrepancy_is_pinned_not_changed()
    {
        Assert.Equal(0.5m, GateSixResolutionContract.UnexplainedMoveRatio);
        Assert.Equal(SplitAdjustment.DefaultMaxUnexplainedMove, GateSixResolutionContract.UnexplainedMoveRatio);

        static ClosingPrice Close(int day, decimal value) => new(new DateTime(2024, 1, day, 21, 0, 0, DateTimeKind.Utc), value);

        // Exactly 50% is not refused by the code, although the sealed text says "50 per cent or more".
        var exactlyHalf = SplitAdjustment.Apply([Close(2, 10m), Close(3, 15m)], [], SplitAdjustment.DefaultMaxUnexplainedMove);
        var aboveHalf = SplitAdjustment.Apply([Close(2, 10m), Close(3, 15.01m)], [], SplitAdjustment.DefaultMaxUnexplainedMove);

        Assert.True(exactlyHalf.IsUsable);
        Assert.Equal(SeriesRefusal.UnexplainedDiscontinuity, aboveHalf.Refusal);
        Assert.Contains("50 per cent or more", GateSixResolutionContract.ThresholdTextDiscrepancy, StringComparison.Ordinal);
    }

    [Fact]
    public void The_coverage_evaluator_takes_no_evidence_input_and_a_refused_series_is_still_a_fault()
    {
        var parameters = typeof(CoverageEvaluation).GetMethod(nameof(CoverageEvaluation.Evaluate))!
            .GetParameters()
            .Select(p => p.Name)
            .ToList();

        Assert.Equal(["acquirable", "sessions", "spanFrom", "spanTo", "refusedAsDiscontinuous", "wasRequested"], parameters);

        var verdict = CoverageEvaluation.Evaluate(
            acquirable: true,
            sessions: [new DateOnly(2024, 7, 2), new DateOnly(2024, 7, 3)],
            spanFrom: new DateOnly(2024, 7, 2),
            spanTo: new DateOnly(2024, 7, 3),
            refusedAsDiscontinuous: true);

        Assert.True(verdict.IsFault);
        Assert.Equal([CoverageEvaluation.UnexplainedDiscontinuity], verdict.Faults);
    }

    // ---------- listing event boundary ----------

    private static ListingEventCandidate CandidateFor(ListingEvidenceBasis basis, ListingStatus status) =>
        new(SecurityId.New(), VenueId.Create("XNAS"), status, new DateOnly(2023, 2, 8), basis, SourceAuthority.Primary, Evidence);

    [Theory]
    [InlineData(ListingEvidenceBasis.ListingDelinquencyNotice)]
    [InlineData(ListingEvidenceBasis.ConditionalDelistingConsequence)]
    [InlineData(ListingEvidenceBasis.NoImmediateEffectOnListing)]
    [InlineData(ListingEvidenceBasis.CessationOfOperations)]
    [InlineData(ListingEvidenceBasis.BankruptcyPetition)]
    [InlineData(ListingEvidenceBasis.ListingRemovalInitiated)]
    public void Evidence_only_statements_fail_even_with_a_security_a_venue_and_a_date(ListingEvidenceBasis basis)
    {
        foreach (var status in new[] { ListingStatus.Listed, ListingStatus.Suspended, ListingStatus.Removed })
        {
            var verdict = ListingEventCandidateRule.Validate(CandidateFor(basis, status));

            Assert.False(verdict.IsAccepted);
            Assert.Equal([ListingEventRefusal.NotAStatusTransition], verdict.Refusals);
        }
    }

    [Fact]
    public void Every_classification_the_parser_can_emit_maps_to_an_evidence_only_basis()
    {
        foreach (var classification in Enum.GetValues<StatementClassification>())
        {
            var basis = ListingEventCandidateRule.BasisOf(classification);

            Assert.False(ListingEventCandidateRule.Validate(CandidateFor(basis, ListingStatus.Removed)).IsAccepted);
        }
    }

    [Fact]
    public void An_actual_transition_needs_security_venue_matching_status_stated_date_primary_source_and_bytes()
    {
        Assert.True(ListingEventCandidateRule.Validate(CandidateFor(ListingEvidenceBasis.VenueRemovalStatement, ListingStatus.Removed)).IsAccepted);

        var bare = new ListingEventCandidate(null, null, ListingStatus.Unknown, null, ListingEvidenceBasis.VenueRemovalStatement, SourceAuthority.Secondary, null);

        Assert.Equal(
            [
                ListingEventRefusal.MissingSecurityId,
                ListingEventRefusal.MissingVenueId,
                ListingEventRefusal.MissingStatus,
                ListingEventRefusal.MissingStatedEffectiveDate,
                ListingEventRefusal.NotAuthoritative,
                ListingEventRefusal.MissingEvidenceContentHash,
            ],
            ListingEventCandidateRule.Validate(bare).Refusals);

        Assert.Equal(
            [ListingEventRefusal.BasisDoesNotMatchStatus],
            ListingEventCandidateRule.Validate(CandidateFor(ListingEvidenceBasis.VenueRemovalStatement, ListingStatus.Suspended)).Refusals);
    }

    // ---------- corporate action boundary ----------

    [Fact]
    public void Only_splits_can_ever_adjust_a_price_under_gate_six_version_one()
    {
        var adjusting = Enum.GetValues<CorporateActionType>()
            .Where(CorporateActionCandidateRule.IsPriceAdjustingUnderGateSixVersionOne)
            .ToList();

        Assert.Equal([CorporateActionType.Split, CorporateActionType.ReverseSplit], adjusting);
        Assert.DoesNotContain(Enum.GetNames<CorporateActionType>(), n => n.Contains("Bankrupt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_corporate_action_candidate_needs_a_security_type_stated_date_source_bytes_and_for_a_split_a_ratio()
    {
        var bare = new CorporateActionCandidate(null, CorporateActionType.ReverseSplit, null, null, null, null, null, null, null);

        Assert.Equal(
            [
                CorporateActionRefusal.MissingSecurityId,
                CorporateActionRefusal.MissingStatedEffectiveDate,
                CorporateActionRefusal.MissingSource,
                CorporateActionRefusal.MissingEvidenceContentHash,
                CorporateActionRefusal.MissingOrInvalidRatio,
            ],
            CorporateActionCandidateRule.Validate(bare).Refusals);

        var security = SecurityId.New();
        var valid = new CorporateActionCandidate(
            security, CorporateActionType.ReverseSplit, 0.125m, null, new DateOnly(2023, 6, 23), null, null, SourceId.Create("eodhd-splits"), Evidence);

        var verdict = CorporateActionCandidateRule.Validate(valid);
        Assert.True(verdict.IsAccepted);
        Assert.Equal(verdict.ContentHash, CorporateActionCandidateRule.Validate(valid with { }).ContentHash);
        Assert.NotEqual(verdict.ContentHash, CorporateActionCandidateRule.Validate(valid with { RatioNewSharesPerOldShare = 0.25m }).ContentHash);
    }

    [Fact]
    public void A_corporate_action_candidate_has_no_ticker_cik_or_company_field()
    {
        Assert.DoesNotContain(
            typeof(CorporateActionCandidate).GetProperties().Select(p => p.Name),
            n => n.Contains("Ticker", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Symbol", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Cik", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Company", StringComparison.OrdinalIgnoreCase));
    }
}
