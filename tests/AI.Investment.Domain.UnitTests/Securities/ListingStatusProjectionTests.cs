using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Securities;

/// <summary>
/// LISTING-FOUNDATION-OFFLINE-1: the listing evidence contract, the deterministic point-in-time listing projection and
/// its place in the real-security eligibility AND-gate (stage §7 cases 1-27; 28-30 are Integration/Architecture). Every
/// source approval here is a test-only fixture: the shipping policy is <see cref="ListingSourcePolicy.None"/>.
/// </summary>
public sealed class ListingStatusProjectionTests
{
    private static readonly SecurityId X = new(Guid.Parse("6a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d"));
    private static readonly SecurityId Y = new(Guid.Parse("7b2c3d4e-5f6a-4b7c-9d8e-1f2a3b4c5d6e"));
    private static readonly VenueId V1 = VenueId.Create("TVENUE1");
    private static readonly VenueId V2 = VenueId.Create("TVENUE2");
    private static readonly VenueId V3 = VenueId.Create("TVENUE3");
    private static readonly SourceId Src = SourceId.Create("test-venue-notices");
    private static readonly DateTime Cutoff = new(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly AsOf = new(2026, 11, 24);
    private static readonly DateOnly Since = new(2000, 1, 1);
    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly Venue[] Registry =
    [
        Venue.Create(V1, "Test Venue One", Since, Cutoff),
        Venue.Create(V2, "Test Venue Two", Since, Cutoff),
        Venue.Create(V3, "Test Venue Three (closed 2015)", Since, Cutoff, validTo: new DateOnly(2015, 12, 31)),
    ];

    private static ListingSourcePolicy Approved(bool continuity = true) => new(
    [
        new ListingSourceApproval(Src, V1, continuity, Since, null, "test-only-approval-v1"),
        new ListingSourceApproval(Src, V2, continuity, Since, null, "test-only-approval-v2"),
        new ListingSourceApproval(Src, V3, continuity, Since, null, "test-only-approval-v3"),
    ]);

    private static string Sha(int n) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("listing-evidence-" + n))).ToLowerInvariant();

    private static ListingEvidence Statement(
        VenueId? venue, ListingStatus status, DateOnly? effective, int n = 1, SecurityId? security = null, DateTime? published = null, DateTime? ingested = null) =>
        Build(security ?? X, venue, ListingEvidenceKind.VenueStatusStatement, status, effective, n, published, ingested, "Venue stated status");

    private static ListingEvidence Build(
        SecurityId security, VenueId? venue, ListingEvidenceKind kind, ListingStatus status, DateOnly? effective, int n, DateTime? published, DateTime? ingested, string? reason)
    {
        var at = published ?? (effective ?? new DateOnly(2020, 1, 2)).ToDateTime(new TimeOnly(6, 0), DateTimeKind.Utc);
        return new ListingEvidence(security, venue, "Test Venue Name", kind, status, "doc-" + n, Sha(n), true, Src, SourceAuthority.Primary,
            at, ingested ?? at.AddHours(1), effective, ListingStatusProjector.EvidenceContract, ListingIdentityBasis.PersistedIdentifierInterval, Since, null, reason);
    }

    private static ListingStatusProjection Project(
        IEnumerable<ListingEvidence> evidence, ListingSourcePolicy? policy = null, DateOnly? asOf = null, DateTime? cutoff = null, IEnumerable<ListingContinuityBreak>? breaks = null) =>
        ListingStatusProjector.Project(X, asOf ?? AsOf, cutoff ?? Cutoff, evidence, policy ?? Approved(), Registry, breaks);

    private static string Disposition(ListingStatusProjection d, ListingEvidence e) => d.Evidence.Single(a => a.EvidenceLine == e.CanonicalLine()).Disposition;

    // ---- the eligibility AND-gate around a projection ----------------------------------------------------------------

    private static RealSecurityEligibilityFacts Facts(
        ListingStatusProjection? listing, bool? instrument = true, bool realSwitch = true, bool live = false, KillSwitchState kill = KillSwitchState.Disengaged,
        bool issuerEvidenced = true, ListingStatus? rawListing = null) =>
        new(X, Cutoff, true, "SecurityMaster", instrument, rawListing, new RealSecurityMarketData(Money.Create(10m, Usd), Cutoff.AddMinutes(-1), "evidence:1", true),
            TimeSpan.FromMinutes(15), RiskDecision.Accepted, RiskDecision.Accepted, AccountExecutionState.Normal, false, new FinalShariahExecutionEligibilityGate().Evaluate(X),
            realSwitch, live, kill, InLatestReferenceSnapshot: true,
            IssuerStatusFacts: issuerEvidenced ? [new IssuerStatusFact(IssuerStatus.OperatingCompany, Cutoff.AddDays(-1), Sha(900), true)] : null,
            ListingStatusProjection: listing);

    private static RealSecurityGateResult Gate(RealSecurityEligibilityBreakdown b, RealSecurityGate gate) => b.Gates.Single(g => g.Gate == gate);

    private static ListingStatusProjection ListedProjection() => Project([Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2))]);

    // 1
    [Fact]
    public void A_valid_authoritative_listing_event_from_an_approved_source_determines_listed_on_that_venue()
    {
        var e = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        var d = Project([e]);

        Assert.Equal((ListingProjectionOutcome.Listed, ListingStatus.Listed, "Listed"), (d.Outcome, d.Status, d.Reason));
        var venue = Assert.Single(d.Venues);
        Assert.Equal((V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), Sha(1)), (venue.VenueId, venue.Status, venue.DecidingEffectiveDate, venue.DecidingEvidenceSha256));
        Assert.Equal(ListingStatusProjector.Admitted, Disposition(d, e));
        Assert.True(d.DigestMatches());
        Assert.False(ListingStatusProjection.VenueSetComplete);
        Assert.False(ListingStatusProjection.AuthorizesExecution);
        Assert.Equal((RealSecurityGateStatus.Pass, "Listed"), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(d)));
    }

    // 2
    [Fact]
    public void No_evidence_is_unknown_and_not_evaluable_never_a_pass_or_a_refusal()
    {
        var d = Project([]);

        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatus.Unknown, ListingStatusProjector.NotEvidenced), (d.Outcome, d.Status, d.Reason));
        Assert.Empty(d.Venues);
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, ListingStatusProjector.NotEvidenced), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(d)));
        Assert.Equal(RealSecurityGateStatus.NotEvaluable, Gate(RealSecurityEligibilityEvaluator.Evaluate(Facts(d)), RealSecurityGate.InstrumentEligibility).Status);
    }

    // 3
    [Fact]
    public void Evidence_without_a_source_or_a_document_reference_never_decides()
    {
        var noSource = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { SourceId = null };
        var noDocument = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 2) with { SourceDocumentReference = " " };
        var noDigest = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 3) with { EvidenceSha256 = null };
        var d = Project([noSource, noDocument, noDigest]);

        Assert.Equal(ListingProjectionOutcome.NotEvaluable, d.Outcome);
        Assert.Equal(ListingStatusProjector.SourceMissing, Disposition(d, noSource));
        Assert.Equal(ListingStatusProjector.SourceMissing, Disposition(d, noDocument));
        Assert.Equal(ListingStatusProjector.EvidenceDigestMissing, Disposition(d, noDigest));
        Assert.Equal(ListingStatusProjector.SourceMissing, d.Reason);
    }

    // 4
    [Fact]
    public void Tampered_evidence_refuses_the_projection_and_fails_the_gate()
    {
        var good = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        var unverified = Statement(V2, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 2) with { DigestVerified = false };
        var malformed = Statement(V2, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 3) with { EvidenceSha256 = Sha(3).ToUpperInvariant() };

        foreach (var bad in new[] { unverified, malformed })
        {
            var d = Project([good, bad]);
            Assert.Equal((ListingProjectionOutcome.Refused, ListingStatusProjector.EvidenceUntrusted), (d.Outcome, d.Reason));
            Assert.Equal((RealSecurityGateStatus.Fail, ListingStatusProjector.EvidenceUntrusted), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(d)));
        }

        // A projection altered after the fact (for example to claim Listed) no longer matches its digest.
        var refused = Project([good, unverified]);
        var forged = refused with { Outcome = ListingProjectionOutcome.Listed, Status = ListingStatus.Listed, Reason = "Listed" };
        Assert.False(forged.DigestMatches());
        Assert.Equal((RealSecurityGateStatus.Fail, "ListingProjectionDigestMismatch"), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(forged)));
    }

    // 5
    [Fact]
    public void Evidence_for_another_security_is_ignored_and_a_projection_for_another_security_fails()
    {
        var other = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), security: Y);
        var d = Project([other]);

        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.NotEvidenced), (d.Outcome, d.Reason));
        Assert.Equal(ListingStatusProjector.WrongSecurity, Disposition(d, other));

        var forY = ListingStatusProjector.Project(Y, AsOf, Cutoff, [other], Approved(), Registry);
        Assert.Equal(ListingProjectionOutcome.Listed, forY.Outcome);
        Assert.Equal((RealSecurityGateStatus.Fail, "ListingProjectionForAnotherSecurity"), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(forY)));
    }

    // 6
    [Fact]
    public void A_statement_about_an_unknown_closed_or_unapproved_venue_never_decides()
    {
        var unregistered = Statement(VenueId.Create("NOTAVENUE"), ListingStatus.Listed, new DateOnly(2020, 1, 2));
        var closed = Statement(V3, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 2);
        var onlyV1 = new ListingSourcePolicy([new ListingSourceApproval(Src, V1, true, Since, null, "test-only-approval-v1")]);
        var otherVenue = Statement(V2, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 3);

        var d = Project([unregistered, closed, otherVenue], onlyV1);

        Assert.Equal(ListingProjectionOutcome.NotEvaluable, d.Outcome);
        Assert.Equal(ListingStatusProjector.VenueNotInRegistry, Disposition(d, unregistered));
        Assert.Equal(ListingStatusProjector.VenueNotValidAtEffectiveDate, Disposition(d, closed));
        Assert.Equal(ListingStatusProjector.SourceNotApproved, Disposition(d, otherVenue));
        Assert.Empty(d.Venues);
    }

    // 7
    [Fact]
    public void Simultaneous_listings_are_reported_per_venue()
    {
        var d = Project([Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)), Statement(V2, ListingStatus.Listed, new DateOnly(2021, 3, 4), n: 2)]);

        Assert.Equal(ListingProjectionOutcome.Listed, d.Outcome);
        Assert.Equal([(V1, ListingStatus.Listed), (V2, ListingStatus.Listed)], d.Venues.Select(v => (v.VenueId, v.Status)).ToArray());
    }

    // 8
    [Fact]
    public void A_venue_transfer_is_a_removal_on_one_venue_and_an_admission_on_another()
    {
        var transfer = new DateOnly(2025, 12, 9);
        ListingEvidence[] evidence =
        [
            Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)),
            Statement(V1, ListingStatus.Removed, transfer, n: 2),
            Statement(V2, ListingStatus.Listed, transfer, n: 3),
        ];

        var after = Project(evidence);
        Assert.Equal(ListingProjectionOutcome.Listed, after.Outcome);
        Assert.Equal([(V1, ListingStatus.Removed), (V2, ListingStatus.Listed)], after.Venues.Select(v => (v.VenueId, v.Status)).ToArray());

        // Before the transfer took effect: listed on V1 only; the V2 admission is not yet effective.
        var before = Project(evidence, asOf: new DateOnly(2024, 6, 3));
        Assert.Equal([(V1, ListingStatus.Listed)], before.Venues.Select(v => (v.VenueId, v.Status)).ToArray());
        Assert.Equal(ListingStatusProjector.NotYetEffective, Disposition(before, evidence[2]));
    }

    // 9
    [Fact]
    public void An_authoritative_removal_refuses_even_when_the_instrument_class_is_not_recorded()
    {
        var d = Project([Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)), Statement(V1, ListingStatus.Removed, new DateOnly(2024, 6, 1), n: 2)]);

        Assert.Equal((ListingProjectionOutcome.NotListed, ListingStatus.Removed, "ListingRemoved"), (d.Outcome, d.Status, d.Reason));

        foreach (bool? instrument in new bool?[] { true, null })
        {
            var gate = Gate(RealSecurityEligibilityEvaluator.Evaluate(Facts(d, instrument)), RealSecurityGate.InstrumentEligibility);
            Assert.Equal((RealSecurityGateStatus.Fail, "ListingRemoved"), (gate.Status, gate.Reason));
        }

        // An unsupported class still reports itself first: both are refusals.
        var unsupported = Gate(RealSecurityEligibilityEvaluator.Evaluate(Facts(d, instrument: false)), RealSecurityGate.InstrumentEligibility);
        Assert.Equal((RealSecurityGateStatus.Fail, "InstrumentClassUnsupported"), (unsupported.Status, unsupported.Reason));
    }

    // 10
    [Fact]
    public void A_relisting_is_read_at_each_point_in_time()
    {
        ListingEvidence[] evidence =
        [
            Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)),
            Statement(V1, ListingStatus.Removed, new DateOnly(2022, 5, 2), n: 2),
            Statement(V1, ListingStatus.Listed, new DateOnly(2024, 2, 1), n: 3),
        ];

        Assert.Equal(ListingProjectionOutcome.Listed, Project(evidence).Outcome);
        Assert.Equal(ListingProjectionOutcome.NotListed, Project(evidence, asOf: new DateOnly(2023, 1, 3)).Outcome);
        Assert.Equal(ListingProjectionOutcome.Listed, Project(evidence, asOf: new DateOnly(2021, 1, 4)).Outcome);
        Assert.Equal(ListingProjectionOutcome.NotEvaluable, Project(evidence, asOf: new DateOnly(2019, 12, 31)).Outcome);
    }

    // 11
    [Fact]
    public void Duplicate_statements_count_once()
    {
        var first = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        var again = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 2, published: new DateTime(2020, 1, 3, 6, 0, 0, DateTimeKind.Utc));
        var d = Project([again, first, first]);

        Assert.Equal(ListingProjectionOutcome.Listed, d.Outcome);
        Assert.Equal(2, d.Evidence.Count(a => a.Disposition == ListingStatusProjector.Duplicate));
        Assert.Equal(1, d.Evidence.Count(a => a.Disposition == ListingStatusProjector.Admitted));
        Assert.Equal(Sha(1), Assert.Single(d.Venues).DecidingEvidenceSha256);
    }

    // 12
    [Fact]
    public void Conflicting_statements_are_refused_never_resolved_by_preference()
    {
        var listed = Statement(V1, ListingStatus.Listed, new DateOnly(2024, 6, 1));
        var removed = Statement(V1, ListingStatus.Removed, new DateOnly(2024, 6, 1), n: 2, published: new DateTime(2024, 6, 2, 6, 0, 0, DateTimeKind.Utc));
        var d = Project([listed, removed]);

        Assert.Equal((ListingProjectionOutcome.Refused, ListingStatusProjector.Conflicting, true), (d.Outcome, d.Reason, d.Conflicted));
        Assert.Empty(d.Venues);
        Assert.Equal((RealSecurityGateStatus.Fail, ListingStatusProjector.Conflicting), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(d)));
    }

    // 13
    [Fact]
    public void Future_dated_evidence_is_untrusted_and_a_not_yet_effective_statement_does_not_decide()
    {
        var published = new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc);
        var publishedAfterIngestion = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), published: published, ingested: published.AddDays(-1));
        Assert.Equal((ListingProjectionOutcome.Refused, ListingStatusProjector.EvidenceUntrusted), (Project([publishedAfterIngestion]).Outcome, Project([publishedAfterIngestion]).Reason));
        Assert.Equal(ListingStatusProjector.PublishedAfterIngestion, Disposition(Project([publishedAfterIngestion]), publishedAfterIngestion));

        var scheduled = Statement(V1, ListingStatus.Listed, new DateOnly(2027, 1, 4), published: published);
        var d = Project([scheduled]);
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.NotYetEffective), (d.Outcome, d.Reason));
    }

    // 14
    [Fact]
    public void Evidence_ingested_after_the_cutoff_did_not_exist_for_that_cutoff()
    {
        var late = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), ingested: Cutoff.AddMinutes(1));

        var atCutoff = Project([late]);
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.NotYetIngested), (atCutoff.Outcome, atCutoff.Reason));

        var later = Project([late], asOf: AsOf.AddDays(1), cutoff: Cutoff.AddDays(1));
        Assert.Equal(ListingProjectionOutcome.Listed, later.Outcome);
    }

    // 15
    [Fact]
    public void A_statement_without_an_effective_date_or_a_reason_never_decides()
    {
        var undated = Statement(V1, ListingStatus.Listed, null);
        var d = Project([undated]);
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.EffectiveDateMissing), (d.Outcome, d.Reason));

        var reasonless = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { ReasonCode = null };
        Assert.Equal(ListingStatusProjector.ReasonMissing, Project([reasonless]).Reason);

        var statusless = Statement(V1, ListingStatus.Unknown, new DateOnly(2020, 1, 2));
        Assert.Equal(ListingStatusProjector.StatusMissing, Project([statusless]).Reason);
    }

    // 16
    [Fact]
    public void Point_in_time_reads_separate_the_effective_date_from_when_the_statement_was_knowable()
    {
        var admitted = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        // A removal effective 2024-06-01 that was only published on 2024-06-05.
        var removal = Statement(V1, ListingStatus.Removed, new DateOnly(2024, 6, 1), n: 2, published: new DateTime(2024, 6, 5, 6, 0, 0, DateTimeKind.Utc));
        ListingEvidence[] evidence = [admitted, removal];

        // What could have been known on 2024-06-03: still listed.
        var then = Project(evidence, asOf: new DateOnly(2024, 6, 3), cutoff: new DateTime(2024, 6, 3, 20, 0, 0, DateTimeKind.Utc));
        Assert.Equal(ListingProjectionOutcome.Listed, then.Outcome);
        Assert.Equal(ListingStatusProjector.NotYetIngested, Disposition(then, removal));

        // What is now known about 2024-06-03: removed.
        var now = Project(evidence, asOf: new DateOnly(2024, 6, 3));
        Assert.Equal(ListingProjectionOutcome.NotListed, now.Outcome);

        // The two reads are different projections, with different digests.
        Assert.NotEqual(then.Digest, now.Digest);
    }

    // 17
    [Fact]
    public void A_removal_with_another_observed_venue_is_incomplete_coverage_and_never_a_market_wide_statement()
    {
        var removal = Statement(V1, ListingStatus.Removed, new DateOnly(2024, 6, 1));
        var otherVenue = Build(X, null, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown, null, 2, new DateTime(2025, 3, 3, 21, 0, 0, DateTimeKind.Utc), null, null)
            with { SourceVenueName = "Some Other Exchange", IngestedAtUtc = new DateTime(2025, 3, 4, 0, 0, 0, DateTimeKind.Utc) };

        var d = Project([removal, otherVenue]);

        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.VenueCoverageIncomplete), (d.Outcome, d.Reason));
        Assert.Equal([(V1, ListingStatus.Removed)], d.Venues.Select(v => (v.VenueId, v.Status)).ToArray());
        Assert.False(ListingStatusProjection.VenueSetComplete);
    }

    // 18
    [Fact]
    public void An_unapproved_or_secondary_source_never_decides_and_the_shipping_policy_approves_nothing()
    {
        Assert.Empty(ListingSourcePolicy.None.Approvals);

        var e = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        var unapproved = Project([e], ListingSourcePolicy.None);
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.SourceNotApproved), (unapproved.Outcome, unapproved.Reason));

        var secondary = Project([e with { Authority = SourceAuthority.Secondary }]);
        Assert.Equal(ListingStatusProjector.SourceNotApproved, secondary.Reason);

        var otherSource = Project([e with { SourceId = SourceId.Create("another-source") }]);
        Assert.Equal(ListingStatusProjector.SourceNotApproved, otherSource.Reason);
    }

    // 19
    [Theory]
    [InlineData(ListingIdentityBasis.Unknown)]
    [InlineData(ListingIdentityBasis.SymbolOnly)]
    [InlineData(ListingIdentityBasis.CompanyNameOnly)]
    [InlineData(ListingIdentityBasis.CikOnly)]
    [InlineData(ListingIdentityBasis.VendorSuffix)]
    [InlineData(ListingIdentityBasis.ModelOutput)]
    public void Only_a_persisted_interval_bound_identifier_binds_evidence(ListingIdentityBasis basis)
    {
        var e = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { IdentityBasis = basis };
        var d = Project([e]);
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.IdentityNotBound), (d.Outcome, d.Reason));
    }

    // 19 (ticker reuse)
    [Fact]
    public void A_reused_symbol_does_not_bind_evidence_outside_the_identifier_interval()
    {
        // The symbol belonged to THIS security only from 2023; a 2020 statement is about its previous holder.
        var e = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { IdentityValidFrom = new DateOnly(2023, 1, 1) };
        Assert.Equal(ListingStatusProjector.IdentityIntervalMismatch, Project([e]).Reason);

        var ended = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { IdentityValidTo = new DateOnly(2019, 12, 31) };
        Assert.Equal(ListingStatusProjector.IdentityIntervalMismatch, Project([ended]).Reason);
    }

    // 20
    [Fact]
    public void An_unresolved_corporate_action_breaks_continuity_and_an_identifier_change_does_not()
    {
        var e = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        var merger = new ListingContinuityBreak(X, new DateOnly(2023, 7, 3), "test-merger-conversion", ContinuityEstablished: false);

        var broken = Project([e], breaks: [merger]);
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.CorporateActionContinuityUnresolved), (broken.Outcome, broken.Reason));

        Assert.Equal(ListingProjectionOutcome.Listed, Project([e], breaks: [merger with { ContinuityEstablished = true }]).Outcome);
        Assert.Equal(ListingProjectionOutcome.Listed, Project([e], breaks: [merger with { SecurityId = Y }]).Outcome);
        Assert.Equal(ListingProjectionOutcome.Listed, Project([e], asOf: new DateOnly(2023, 7, 2), breaks: [merger]).Outcome);

        // An identifier change keeps the SecurityId, so it does not touch the listing: two bindings, one listing.
        var renamed = Statement(V1, ListingStatus.Listed, new DateOnly(2024, 1, 2), n: 2) with { IdentityValidFrom = new DateOnly(2024, 1, 1) };
        var d = Project([e with { IdentityValidTo = new DateOnly(2023, 12, 31) }, renamed]);
        Assert.Equal(ListingProjectionOutcome.Listed, d.Outcome);
        Assert.Single(d.Venues);
    }

    // continuity basis
    [Fact]
    public void A_status_is_carried_forward_only_under_an_approved_continuity_basis()
    {
        var e = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2));

        var noBasis = Project([e], Approved(continuity: false));
        Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.ContinuityBasisMissing), (noBasis.Outcome, noBasis.Reason));

        // On the effective date itself nothing is carried forward.
        Assert.Equal(ListingProjectionOutcome.Listed, Project([e], Approved(continuity: false), asOf: new DateOnly(2020, 1, 2), cutoff: new DateTime(2020, 1, 2, 12, 0, 0, DateTimeKind.Utc)).Outcome);

        // An approval that ended before the as-of date gives no basis for today.
        var lapsed = new ListingSourcePolicy([new ListingSourceApproval(Src, V1, true, Since, new DateOnly(2022, 12, 31), "test-only-approval-lapsed")]);
        Assert.Equal(ListingStatusProjector.ContinuityBasisMissing, Project([e], lapsed).Reason);
    }

    // 21
    [Fact]
    public void An_exchange_named_on_a_registration_statement_is_an_observation_and_never_a_current_listing_status()
    {
        var observation = Build(X, V1, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown, null, 1, new DateTime(2026, 3, 3, 21, 0, 0, DateTimeKind.Utc), null, "12(b) row");
        var claimed = observation with { StatedStatus = ListingStatus.Listed, EffectiveDate = new DateOnly(2026, 3, 3) };

        foreach (var e in new[] { observation, claimed })
        {
            var d = Project([e]);
            Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatusProjector.ObservationOnly), (d.Outcome, d.Reason));
            Assert.Equal(ListingStatusProjector.ObservationOnly, Disposition(d, e));
            Assert.Empty(d.Venues);
        }
    }

    // 22
    [Fact]
    public void Absence_from_a_vendor_list_is_never_a_removal()
    {
        var absent = Build(X, V1, ListingEvidenceKind.VendorListObservation, ListingStatus.Removed, new DateOnly(2026, 1, 5), 1, null, null, "symbol not in vendor list");
        var d = Project([Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 2), absent]);

        Assert.Equal(ListingStatusProjector.ObservationOnly, Disposition(d, absent));
        Assert.NotEqual(ListingProjectionOutcome.NotListed, Project([absent]).Outcome);
        Assert.Equal(ListingProjectionOutcome.Listed, d.Outcome);
    }

    // 23
    [Fact]
    public void The_projection_does_not_depend_on_input_order()
    {
        ListingEvidence[] evidence =
        [
            Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)),
            Statement(V1, ListingStatus.Removed, new DateOnly(2025, 12, 9), n: 2),
            Statement(V2, ListingStatus.Listed, new DateOnly(2025, 12, 9), n: 3),
            Statement(V2, ListingStatus.Listed, new DateOnly(2025, 12, 9), n: 4),
            Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2), n: 5) with { DigestVerified = true, IdentityBasis = ListingIdentityBasis.SymbolOnly },
            Build(X, null, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown, null, 6, null, null, null),
        ];

        var reference = Project(evidence);
        var random = new Random(20261206);
        for (var i = 0; i < 50; i++)
        {
            var shuffled = evidence.OrderBy(_ => random.Next()).ToArray();
            var d = Project(shuffled);
            Assert.Equal(reference.Digest, d.Digest);
            Assert.Equal(reference.Evidence, d.Evidence);
            Assert.Equal(reference.Venues, d.Venues);
        }

        Assert.Equal(ListingProjectionOutcome.Listed, reference.Outcome);
    }

    // 24
    [Fact]
    public void Without_a_projection_every_previously_reachable_gate_answer_is_unchanged_except_a_hidden_non_listed_status()
    {
        // (class supported, raw listing) -> the instrument gate, before and after this stage. Only the two rows marked
        // "changed" differ: an unrecorded class used to hide an authoritative non-listed status as NotEvaluable.
        (bool? Class, ListingStatus? Listing, RealSecurityGateStatus Status, string Reason)[] matrix =
        [
            (null, null, RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"),
            (null, ListingStatus.Unknown, RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"),
            (null, ListingStatus.Listed, RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"),
            (null, ListingStatus.Suspended, RealSecurityGateStatus.Fail, "ListingSuspended"), // changed (was NotEvaluable)
            (null, ListingStatus.Removed, RealSecurityGateStatus.Fail, "ListingRemoved"), // changed (was NotEvaluable)
            (false, null, RealSecurityGateStatus.Fail, "InstrumentClassUnsupported"),
            (false, ListingStatus.Listed, RealSecurityGateStatus.Fail, "InstrumentClassUnsupported"),
            (false, ListingStatus.Removed, RealSecurityGateStatus.Fail, "InstrumentClassUnsupported"),
            (true, null, RealSecurityGateStatus.NotEvaluable, "ListingStatusUnknown"),
            (true, ListingStatus.Unknown, RealSecurityGateStatus.NotEvaluable, "ListingStatusUnknown"),
            (true, ListingStatus.Listed, RealSecurityGateStatus.Pass, "Listed"),
            (true, ListingStatus.Suspended, RealSecurityGateStatus.Fail, "ListingSuspended"),
            (true, ListingStatus.Removed, RealSecurityGateStatus.Fail, "ListingRemoved"),
        ];

        foreach (var (instrument, listing, status, reason) in matrix)
        {
            var b = RealSecurityEligibilityEvaluator.Evaluate(Facts(null, instrument, rawListing: listing));
            Assert.Equal((status, reason), (Gate(b, RealSecurityGate.InstrumentEligibility).Status, Gate(b, RealSecurityGate.InstrumentEligibility).Reason));
            Assert.Equal(12, b.Gates.Count);
        }

        // Both inputs at once are ambiguous; a projection from after the evaluation, or for another date, is not used.
        Assert.Equal((RealSecurityGateStatus.Fail, "ListingInputAmbiguous"), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(ListedProjection(), rawListing: ListingStatus.Listed)));
        var later = ListingStatusProjector.Project(X, AsOf, Cutoff.AddMinutes(1), [Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2))], Approved(), Registry);
        Assert.Equal((RealSecurityGateStatus.Fail, "ListingProjectionAfterEvaluationTime"), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(later)));
        var stale = Project([Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2))], asOf: AsOf.AddDays(-1), cutoff: Cutoff.AddDays(-1));
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, "ListingProjectionNotAtEvaluationDate"), RealSecurityEligibilityEvaluator.ListingJudgement(Facts(stale)));
    }

    // 25
    [Fact]
    public void A_listed_projection_never_bypasses_the_mandatory_issuer_status_gate()
    {
        var b = RealSecurityEligibilityEvaluator.Evaluate(Facts(ListedProjection(), issuerEvidenced: false));

        Assert.Equal(RealSecurityGateStatus.Pass, Gate(b, RealSecurityGate.InstrumentEligibility).Status);
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, "IssuerStatusNotEvidenced"), (Gate(b, RealSecurityGate.IssuerStatus).Status, Gate(b, RealSecurityGate.IssuerStatus).Reason));
        Assert.NotEqual(RealSecurityEligibilityDecision.Eligible, b.Decision);
    }

    // 26
    [Fact]
    public void A_listed_projection_never_bypasses_the_shariah_veto()
    {
        var b = RealSecurityEligibilityEvaluator.Evaluate(Facts(ListedProjection()));

        Assert.Equal(12, b.Gates.Count);
        Assert.Equal((RealSecurityGateStatus.Fail, "QualifiedExternalShariahApprovalPending"), (Gate(b, RealSecurityGate.Shariah).Status, Gate(b, RealSecurityGate.Shariah).Reason));
        Assert.All(b.Gates.Where(g => g.Gate != RealSecurityGate.Shariah), g => Assert.Equal(RealSecurityGateStatus.Pass, g.Status));
        Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision);
        Assert.False(RealSecurityEligibilityBreakdown.AuthorizesExecution);
    }

    // 27
    [Fact]
    public void A_listed_projection_never_bypasses_the_execution_switches()
    {
        var cases = new[]
        {
            (Facts(ListedProjection(), realSwitch: false), RealSecurityGate.RealSecurityPaperSwitch, "RealSecurityPaperDisabled"),
            (Facts(ListedProjection(), live: true), RealSecurityGate.LiveSwitch, "LiveVenueMustStayDisabledForPaper"),
            (Facts(ListedProjection(), kill: KillSwitchState.Engaged), RealSecurityGate.KillSwitch, "KillSwitchEngaged"),
        };

        foreach (var (facts, gate, reason) in cases)
        {
            var b = RealSecurityEligibilityEvaluator.Evaluate(facts);
            Assert.Equal((RealSecurityGateStatus.Fail, reason), (Gate(b, gate).Status, Gate(b, gate).Reason));
            Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision);
        }
    }

    // contract screening
    [Fact]
    public void Untimed_unversioned_and_unknown_kind_evidence_never_decides()
    {
        var untimed = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { PublishedAtUtc = null };
        Assert.Equal(ListingStatusProjector.Untimed, Project([untimed]).Reason);

        var notIngested = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { IngestedAtUtc = null };
        Assert.Equal(ListingStatusProjector.IngestionUntimed, Project([notIngested]).Reason);

        var version = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { ProvenanceVersion = "listing-evidence@0" };
        Assert.Equal(ListingStatusProjector.ProvenanceUnsupported, Project([version]).Reason);

        var kind = Statement(V1, ListingStatus.Listed, new DateOnly(2020, 1, 2)) with { Kind = ListingEvidenceKind.Unknown };
        Assert.Equal(ListingStatusProjector.KindUnknown, Project([kind]).Reason);

        var unbound = Statement(null, ListingStatus.Listed, new DateOnly(2020, 1, 2));
        Assert.Equal(ListingStatusProjector.VenueIdentityNotEstablished, Project([unbound]).Reason);

        Assert.Throws<ArgumentException>(() => ListingStatusProjector.Project(X, AsOf, DateTime.SpecifyKind(Cutoff, DateTimeKind.Unspecified), [], Approved(), Registry));
    }
}
