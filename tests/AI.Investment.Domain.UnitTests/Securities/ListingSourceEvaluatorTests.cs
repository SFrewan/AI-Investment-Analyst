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
/// LISTING-SOURCE-AND-VENUE-FOUNDATION-1: source contracts, venue aliases and evidence availability (stage §9 cases 1-28;
/// 29-30 are Integration). Every verified contract, sealed alias and coverage record here is a test-only fixture: the
/// shipping catalog verifies no source and seals no alias.
/// </summary>
public sealed class ListingSourceEvaluatorTests
{
    private static readonly SecurityId X = new(Guid.Parse("6a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d"));
    private static readonly SecurityId Y = new(Guid.Parse("7b2c3d4e-5f6a-4b7c-9d8e-1f2a3b4c5d6e"));
    private static readonly VenueId V1 = VenueId.Create("TVENUE1");
    private static readonly VenueId V2 = VenueId.Create("TVENUE2");
    private static readonly VenueId Segment = VenueId.Create("TVENUE1S");
    private static readonly SourceId Src = SourceId.Create("test-venue-notices");
    private static readonly SourceId Other = SourceId.Create("test-other-notices");
    private static readonly DateTime Cutoff = new(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly AsOf = new(2026, 11, 24);
    private static readonly DateOnly Since = new(2000, 1, 1);
    private static readonly DateOnly Admission = new(2020, 1, 2);
    private static readonly DateOnly Departure = new(2022, 3, 4);
    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly Venue[] Registry =
    [
        Venue.Create(V1, "Test Venue One", Since, Cutoff),
        Venue.Create(V2, "Test Venue Two", Since, Cutoff),
        Venue.Create(Segment, "Test Venue One Segment", Since, Cutoff),
    ];

    private static string Sha(string n) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("listing-source-" + n))).ToLowerInvariant();

    private static DateTime At(DateOnly date) => date.ToDateTime(new TimeOnly(6, 0), DateTimeKind.Utc);

    private static ListingSourceContract Contract(SourceId? source = null, string? verifiedBy = "spec", ListingFeedCompleteness completeness = ListingFeedCompleteness.Complete, params VenueId[] venues) =>
        new(source ?? Src, "Test", "test", venues.Length == 0 ? [V1, V2] : venues,
            [ListingStatementNature.PointInTimeObservation, ListingStatementNature.EffectiveEvent, ListingStatementNature.PendingEvent, ListingStatementNature.Cancellation, ListingStatementNature.Correction],
            [ListingStatus.Listed, ListingStatus.Suspended, ListingStatus.Removed], completeness, verifiedBy is null ? null : Sha(verifiedBy), "test-only");

    private static VenueAliasMapping Alias(string name, VenueId venue, DateOnly? from = null, DateOnly? to = null, SourceId? source = null, MicLevel level = MicLevel.Operating, VenueId? operating = null, DateTime? available = null) =>
        new(source ?? Src, name, venue, level, operating ?? venue, SourceAuthority.Primary, from ?? Since, to ?? AsOf, Sha("alias"), available ?? At(Since), VenueAliasCatalog.Version);

    private static ListingFeedCoverage Coverage(VenueId venue, SourceId? source = null, bool gapFree = true, DateOnly? to = null, DateTime? available = null) =>
        new(source ?? Src, venue, Since, to ?? AsOf, gapFree, "test-only continuity", Sha("coverage"), available ?? At(AsOf));

    private static readonly VenueAliasMapping[] Aliases = [Alias("Venue One", V1), Alias("Venue Two", V2), Alias("Venue One", V1, source: Other)];

    private static ListingSourceStatement Statement(
        ListingStatementNature nature, ListingStatus status, DateOnly? effective, string doc, string venue = "Venue One", DateOnly? published = null, string? target = null,
        DateOnly? tentative = null, SourceId? source = null, SecurityId? security = null, string? basis = "Notice, section 1")
    {
        var at = At(published ?? effective ?? Admission);
        return new(new ListingEvidence(security ?? X, null, venue, ListingEvidenceKind.VenueStatusStatement, status, doc, Sha(doc), true, source ?? Src, SourceAuthority.Primary,
            at, at.AddHours(1), effective, ListingStatusProjector.EvidenceContractV2, ListingIdentityBasis.PersistedIdentifierInterval, Since, null, "Venue stated status"),
            nature, basis, target, tentative);
    }

    private static ListingSourceStatement Event(ListingStatus status, DateOnly effective, string doc, string venue = "Venue One", DateOnly? published = null, SourceId? source = null) =>
        Statement(ListingStatementNature.EffectiveEvent, status, effective, doc, venue, published, source: source);

    private static readonly ListingSourceStatement Listed = Event(ListingStatus.Listed, Admission, "listed");

    private static ListingSourceEvaluation Evaluate(
        IEnumerable<ListingSourceStatement> statements, IEnumerable<ListingSourceContract>? contracts = null, IEnumerable<VenueAliasMapping>? aliases = null,
        IEnumerable<ListingFeedCoverage>? coverage = null, DateOnly? asOf = null, DateTime? cutoff = null) =>
        ListingSourceEvaluator.Evaluate(X, asOf ?? AsOf, cutoff ?? Cutoff, statements, contracts ?? [Contract()], aliases ?? Aliases, Registry, coverage ?? [Coverage(V1), Coverage(V2)]);

    private static string Disposition(ListingSourceEvaluation e, ListingSourceStatement s) => e.Statements.Single(a => a.EvidenceLine == s.Evidence.CanonicalLine()).Disposition;

    private static void AssertNotEvaluable(ListingSourceEvaluation e) => Assert.Equal((ListingProjectionOutcome.NotEvaluable, ListingStatus.Unknown), (e.Projection.Outcome, e.Projection.Status));

    private static RealSecurityEligibilityFacts Facts(ListingStatusProjection listing, bool realSwitch = true, bool issuerEvidenced = true) =>
        new(X, Cutoff, true, "SecurityMaster", true, null, new RealSecurityMarketData(Money.Create(10m, Usd), Cutoff.AddMinutes(-1), "evidence:1", true),
            TimeSpan.FromMinutes(15), RiskDecision.Accepted, RiskDecision.Accepted, AccountExecutionState.Normal, false, new FinalShariahExecutionEligibilityGate().Evaluate(X),
            realSwitch, false, KillSwitchState.Disengaged, InLatestReferenceSnapshot: true,
            IssuerStatusFacts: issuerEvidenced ? [new IssuerStatusFact(IssuerStatus.OperatingCompany, Cutoff.AddDays(-1), Sha("issuer"), true)] : null,
            ListingStatusProjection: listing);

    // The positive control: without it every refusal below could pass for the wrong reason.
    [Fact]
    public void A_verified_source_with_a_mapped_venue_and_proven_coverage_decides()
    {
        var e = Evaluate([Listed]);

        Assert.Equal((ListingProjectionOutcome.Listed, ListingStatus.Listed), (e.Projection.Outcome, e.Projection.Status));
        Assert.Equal(V1, Assert.Single(e.Projection.Venues).VenueId);
        Assert.Equal(ListingStatusProjector.Admitted, Disposition(e, Listed));
    }

    // 1
    [Fact]
    public void An_approved_source_cannot_state_what_its_contract_does_not_cover()
    {
        var noEvents = Contract() with { Natures = [ListingStatementNature.PointInTimeObservation] };
        var removalsOnly = Contract() with { Statuses = [ListingStatus.Removed] };

        foreach (var contract in new[] { noEvents, removalsOnly })
        {
            var e = Evaluate([Listed], [contract]);
            AssertNotEvaluable(e);
            Assert.Equal(ListingSourceEvaluator.CapabilityUnsupported, Disposition(e, Listed));
        }
    }

    // 1, 2
    [Fact]
    public void An_unverified_unknown_secondary_or_doubly_contracted_source_never_decides()
    {
        Assert.Equal(ListingSourceEvaluator.CapabilityUnverified, Disposition(Evaluate([Listed], [Contract(verifiedBy: null)]), Listed));
        Assert.Equal(ListingStatusProjector.SourceNotApproved, Disposition(Evaluate([Listed], []), Listed));
        Assert.Equal(ListingStatusProjector.SourceNotApproved, Disposition(Evaluate([Listed], [Contract(), Contract()]), Listed));

        var secondary = Listed with { Evidence = Listed.Evidence with { Authority = SourceAuthority.Secondary } };
        Assert.Equal(ListingStatusProjector.SourceNotApproved, Disposition(Evaluate([secondary]), secondary));
        AssertNotEvaluable(Evaluate([secondary]));
        AssertNotEvaluable(Evaluate([Listed], [Contract(verifiedBy: null)]));
        AssertNotEvaluable(Evaluate([Listed], []));
    }

    // 1: the shipping state
    [Fact]
    public void The_shipping_catalog_verifies_no_source_seals_no_alias_and_has_no_vendor()
    {
        Assert.Equal(
            ["nasdaq-daily-list", "nasdaq-symbol-directory", "nyse-delisting-notices", "nyse-listing-notices", "nyse-listings-directory", "sec-edgar"],
            ListingSourceCatalog.Candidates.Select(c => c.SourceId.Value).Order(StringComparer.Ordinal));
        Assert.All(ListingSourceCatalog.Candidates, c => Assert.Null(c.CapabilityEvidenceSha256));
        Assert.All(ListingSourceCatalog.Candidates, c => Assert.Equal(ListingFeedCompleteness.Unknown, c.Completeness));
        Assert.Empty(VenueAliasCatalog.Sealed);
        Assert.Equal(["XASE", "XNAS", "XNYS"], VenueAliasCatalog.Candidates.Select(c => c.Mic.Value).Order(StringComparer.Ordinal));

        // Levels come from the held ISO 10383 register: NYSE American is a segment of XNYS, not a separate operating venue.
        Assert.Equal(
            [("XASE", MicLevel.Segment, "XNYS"), ("XNAS", MicLevel.Operating, "XNAS"), ("XNYS", MicLevel.Operating, "XNYS")],
            VenueAliasCatalog.Candidates.OrderBy(c => c.Mic.Value, StringComparer.Ordinal).Select(c => (c.Mic.Value, c.Level, c.OperatingMic.Value)));
        Assert.All(VenueAliasCatalog.Candidates, c => Assert.Equal(VenueAliasCatalog.IsoRegisterSha256, c.RegisterSha256));

        foreach (var contract in ListingSourceCatalog.Candidates)
        {
            var s = Event(ListingStatus.Removed, AsOf, "removed", source: contract.SourceId);
            AssertNotEvaluable(Evaluate([s], ListingSourceCatalog.Candidates, [Alias("Venue One", contract.Venues[0], source: contract.SourceId)]));
        }

        var changed = ListingSourceCatalog.Candidates.Select((c, i) => i == 0 ? c with { Completeness = ListingFeedCompleteness.Complete } : c);
        Assert.NotEqual(ListingSourceCatalog.ComputeDigest(ListingSourceCatalog.Candidates), ListingSourceCatalog.ComputeDigest(changed));
    }

    // 3
    [Fact]
    public void A_point_observation_never_decides_even_from_a_verified_source()
    {
        var directoryRow = Statement(ListingStatementNature.PointInTimeObservation, ListingStatus.Listed, AsOf, "directory");
        var coverPageAsEvent = Listed with { Evidence = Listed.Evidence with { Kind = ListingEvidenceKind.RegistrationObservation } };

        foreach (var s in new[] { directoryRow, coverPageAsEvent })
        {
            var e = Evaluate([s]);
            AssertNotEvaluable(e);
            Assert.Equal(ListingStatusProjector.ObservationOnly, Disposition(e, s));
        }
    }

    // 4
    [Fact]
    public void A_pending_delisting_never_removes_and_blocks_the_old_status_only_once_its_date_passes_unsettled()
    {
        var pending = Statement(ListingStatementNature.PendingEvent, ListingStatus.Removed, null, "pending", published: new DateOnly(2022, 2, 1), tentative: Departure);

        Assert.Equal(ListingProjectionOutcome.Listed, Evaluate([Listed, pending], asOf: Departure.AddDays(-1)).Projection.Outcome);

        var due = Evaluate([Listed, pending], asOf: Departure);
        AssertNotEvaluable(due);
        Assert.Equal(ListingSourceEvaluator.Pending, Disposition(due, pending));
        Assert.Equal(ListingSourceEvaluator.VenueHistoryUnresolved, Disposition(due, Listed));

        // Settled by the effective removal, even one that took effect before the tentative date.
        var settled = Evaluate([Listed, pending, Event(ListingStatus.Removed, Departure.AddDays(-5), "removed", published: Departure)]);
        Assert.Equal((ListingProjectionOutcome.NotListed, ListingStatus.Removed), (settled.Projection.Outcome, settled.Projection.Status));
    }

    // 5
    [Fact]
    public void A_cancellation_withdraws_its_target_only_from_when_it_was_knowable()
    {
        var removed = Event(ListingStatus.Removed, Departure, "removed");
        var cancelled = Statement(ListingStatementNature.Cancellation, ListingStatus.Unknown, null, "cancel", published: new DateOnly(2022, 6, 1), target: "removed");

        var after = Evaluate([Listed, removed, cancelled]);
        Assert.Equal(ListingProjectionOutcome.Listed, after.Projection.Outcome);
        Assert.Equal(ListingSourceEvaluator.Withdrawn, Disposition(after, removed));

        var before = new DateOnly(2022, 5, 1);
        var then = Evaluate([Listed, removed, cancelled], coverage: [Coverage(V1, to: before, available: At(before))], asOf: before, cutoff: At(before));
        Assert.Equal(ListingProjectionOutcome.NotListed, then.Projection.Outcome);
    }

    // 5
    [Fact]
    public void A_correction_replaces_its_target_and_can_itself_be_corrected()
    {
        var removed = Event(ListingStatus.Removed, Departure, "removed");
        var first = Statement(ListingStatementNature.Correction, ListingStatus.Removed, Departure.AddDays(7), "fix1", published: Departure.AddDays(1), target: "removed");
        var second = Statement(ListingStatementNature.Correction, ListingStatus.Removed, Departure.AddDays(9), "fix2", published: Departure.AddDays(2), target: "fix1");

        var e = Evaluate([Listed, removed, first, second]);

        Assert.Equal(Departure.AddDays(9), Assert.Single(e.Projection.Venues).DecidingEffectiveDate);
        Assert.Equal(ListingSourceEvaluator.Withdrawn, Disposition(e, removed));
        Assert.Equal(ListingSourceEvaluator.Withdrawn, Disposition(e, first));
    }

    // 5: a withdrawal that cannot be resolved never leaves a convenient status standing
    [Theory]
    [InlineData("no-such-document", 0)]
    [InlineData("removed", -900)]
    public void A_withdrawal_without_one_earlier_target_leaves_the_venue_unresolved(string target, int publishedOffset)
    {
        var removed = Event(ListingStatus.Removed, Departure, "removed");
        var cancel = Statement(ListingStatementNature.Cancellation, ListingStatus.Unknown, null, "cancel", published: Departure.AddDays(publishedOffset), target: target);

        var e = Evaluate([Listed, removed, cancel]);

        AssertNotEvaluable(e);
        Assert.Equal(ListingSourceEvaluator.WithdrawalUnresolved, Disposition(e, cancel));
    }

    // 5
    [Fact]
    public void Competing_withdrawals_and_a_cancelled_withdrawal_leave_the_venue_unresolved()
    {
        var removed = Event(ListingStatus.Removed, Departure, "removed");
        ListingSourceStatement Cancel(string doc, string target) => Statement(ListingStatementNature.Cancellation, ListingStatus.Unknown, null, doc, published: Departure.AddDays(3), target: target);

        AssertNotEvaluable(Evaluate([Listed, removed, Cancel("c1", "removed"), Cancel("c2", "removed")]));
        AssertNotEvaluable(Evaluate([Listed, removed, Cancel("c1", "removed"), Cancel("c2", "c1")]));
    }

    // 6, 7
    [Fact]
    public void A_status_is_not_carried_forward_without_complete_gap_free_proven_coverage()
    {
        var cases = new (ListingSourceContract Contract, ListingFeedCoverage[] Coverage)[]
        {
            (Contract(completeness: ListingFeedCompleteness.Partial), [Coverage(V1)]),
            (Contract(completeness: ListingFeedCompleteness.Unknown), [Coverage(V1)]),
            (Contract(), []),
            (Contract(), [Coverage(V1, gapFree: false)]),
            (Contract(), [Coverage(V2)]),
            (Contract(), [Coverage(V1, to: AsOf.AddDays(-1))]),
            (Contract(), [Coverage(V1, available: Cutoff.AddSeconds(1))]),
            (Contract(), [Coverage(V1, to: AsOf.AddDays(30))]),
        };

        foreach (var (contract, coverage) in cases)
        {
            var e = Evaluate([Listed], [contract], coverage: coverage);
            AssertNotEvaluable(e);
            Assert.Equal(ListingStatusProjector.ContinuityBasisMissing, e.Projection.Reason);
        }
    }

    // 8, 13
    [Fact]
    public void A_transfer_is_two_venue_specific_events_and_never_inferred_from_one()
    {
        var left = Event(ListingStatus.Removed, Departure, "left");
        var joined = Event(ListingStatus.Listed, Departure, "joined", "Venue Two");
        var e = Evaluate([Listed, left, joined]);

        Assert.Equal(ListingProjectionOutcome.Listed, e.Projection.Outcome);
        Assert.Equal([(V1, ListingStatus.Removed), (V2, ListingStatus.Listed)], e.Projection.Venues.Select(v => (v.VenueId, v.Status)));
        Assert.Equal([(V1, ListingStatus.Listed)], Evaluate([Listed, left, joined], asOf: Departure.AddDays(-1)).Projection.Venues.Select(v => (v.VenueId, v.Status)));

        // Joining another venue says nothing about leaving the first.
        Assert.All(Evaluate([Listed, joined]).Projection.Venues, v => Assert.Equal(ListingStatus.Listed, v.Status));
    }

    // 9
    [Fact]
    public void A_segment_mic_binds_the_segment_and_never_its_operating_venue()
    {
        var segment = Alias("Venue One", Segment, level: MicLevel.Segment, operating: V1);
        var e = Evaluate([Listed], aliases: [segment]);

        AssertNotEvaluable(e);
        Assert.Equal(ListingSourceEvaluator.NotAuthoritativeForVenue, Disposition(e, Listed));
        Assert.Equal(Segment, Assert.Single(e.Statements).VenueId);

        foreach (var inconsistent in new[] { segment with { OperatingMic = Segment }, segment with { Level = MicLevel.Operating }, segment with { Level = MicLevel.Unknown } })
        {
            Assert.Equal(new VenueAliasResolution(null, VenueAliasCatalog.MicLevelNotEstablished), VenueAliasCatalog.Resolve(Src, "Venue One", Admission, Cutoff, [inconsistent]));
        }
    }

    // 10, 11, 12
    [Fact]
    public void An_alias_binds_only_its_exact_name_source_interval_and_knowledge_time()
    {
        string Resolve(string? name, DateOnly date, params VenueAliasMapping[] aliases) => VenueAliasCatalog.Resolve(Src, name, date, Cutoff, aliases).Disposition;
        var alias = Alias("Venue One", V1, new DateOnly(2010, 1, 1), new DateOnly(2015, 12, 31));

        Assert.Equal(VenueAliasCatalog.Mapped, Resolve("Venue One", new DateOnly(2015, 12, 31), alias));
        Assert.Equal(VenueAliasCatalog.Ambiguous, Resolve("Venue One", new DateOnly(2012, 1, 1), alias, Alias("Venue One", V2)));
        Assert.Equal(VenueAliasCatalog.Expired, Resolve("Venue One", new DateOnly(2016, 1, 1), alias));
        Assert.Equal(VenueAliasCatalog.NotYetValid, Resolve("Venue One", new DateOnly(2009, 12, 31), alias));
        Assert.Equal(VenueAliasCatalog.OutsideIntervals, Resolve("Venue One", new DateOnly(2017, 1, 1), alias, Alias("Venue One", V1, new DateOnly(2018, 1, 1))));
        Assert.Equal(VenueAliasCatalog.Untrusted, Resolve("Venue One", new DateOnly(2012, 1, 1), alias with { EvidenceSha256 = "-" }));
        Assert.Equal(VenueAliasCatalog.Untrusted, Resolve("Venue One", new DateOnly(2012, 1, 1), alias with { MappingAuthority = SourceAuthority.Secondary }));
        Assert.Equal(VenueAliasCatalog.Untrusted, Resolve("Venue One", new DateOnly(2012, 1, 1), alias with { Version = "venue-alias-map@0" }));

        foreach (var name in new[] { "VENUE ONE", "Venue One ", "Venue One LLC", null })
        {
            Assert.Equal(VenueAliasCatalog.Unmapped, Resolve(name, new DateOnly(2012, 1, 1), alias));
        }

        Assert.Equal(VenueAliasCatalog.Unmapped, Resolve("Venue One", new DateOnly(2012, 1, 1), alias with { SourceId = Other }));
        Assert.Equal(VenueAliasCatalog.Unmapped, Resolve("Venue One", new DateOnly(2012, 1, 1), alias with { AvailableAtUtc = Cutoff.AddSeconds(1) }));
    }

    // 10, 16: an event that cannot be used must not leave an older "listed" standing
    [Fact]
    public void An_unresolvable_event_from_a_verified_source_blocks_rather_than_disappears()
    {
        var unmapped = Event(ListingStatus.Removed, Departure, "unmapped", "Some Other Name");
        var undated = Statement(ListingStatementNature.EffectiveEvent, ListingStatus.Removed, null, "undated", published: Departure);
        var unproven = Statement(ListingStatementNature.EffectiveEvent, ListingStatus.Removed, Departure, "unproven", basis: null);

        foreach (var (s, reason) in new[] { (unmapped, VenueAliasCatalog.Unmapped), (undated, ListingStatusProjector.EffectiveDateMissing), (unproven, ListingSourceEvaluator.EffectivenessNotEstablished) })
        {
            var e = Evaluate([Listed, s]);
            AssertNotEvaluable(e);
            Assert.Equal(reason, Disposition(e, s));
            Assert.Equal(ListingSourceEvaluator.VenueHistoryUnresolved, Disposition(e, Listed));
        }

        // Known to be about the other venue: this one is unaffected.
        Assert.Equal(ListingProjectionOutcome.Listed, Evaluate([Listed, Statement(ListingStatementNature.EffectiveEvent, ListingStatus.Removed, null, "undated2", "Venue Two", Departure)]).Projection.Outcome);
    }

    // 14, 15
    [Fact]
    public void Another_security_or_a_venue_outside_the_contract_never_decides()
    {
        var wrongSecurity = Statement(ListingStatementNature.EffectiveEvent, ListingStatus.Listed, Admission, "other-security", security: Y);
        Assert.Equal(ListingStatusProjector.WrongSecurity, Disposition(Evaluate([wrongSecurity]), wrongSecurity));
        AssertNotEvaluable(Evaluate([wrongSecurity]));

        Assert.Equal(ListingSourceEvaluator.NotAuthoritativeForVenue, Disposition(Evaluate([Listed], [Contract(venues: V2)]), Listed));
        AssertNotEvaluable(Evaluate([Listed], [Contract(venues: V2)]));

        // A venue supplied by the caller is ignored: only the printed name binds.
        var supplied = Event(ListingStatus.Listed, Admission, "supplied", "Some Other Name");
        supplied = supplied with { Evidence = supplied.Evidence with { VenueId = V1 } };
        AssertNotEvaluable(Evaluate([supplied]));
    }

    // 17
    [Fact]
    public void A_statement_published_after_the_cutoff_does_not_exist_yet()
    {
        var removed = Event(ListingStatus.Removed, Departure, "removed", published: new DateOnly(2022, 6, 1));
        var before = new DateOnly(2022, 5, 1);
        var e = Evaluate([Listed, removed], coverage: [Coverage(V1, to: before, available: At(before))], asOf: before, cutoff: At(before));

        Assert.Equal(ListingProjectionOutcome.Listed, e.Projection.Outcome);
        Assert.Equal(ListingStatusProjector.NotYetIngested, Disposition(e, removed));
    }

    // 18, 20, 21
    [Fact]
    public void Re_verified_evidence_is_usable_from_then_on_and_never_before()
    {
        var verifiedAt = Cutoff.AddHours(-1);
        var unknown = Listed with { Evidence = Listed.Evidence with { IngestedAtUtc = null } };
        var reverified = unknown with { Evidence = unknown.Evidence with { VerifiedAvailableAtUtc = verifiedAt } };

        Assert.Equal(ListingStatusProjector.IngestionUntimed, Disposition(Evaluate([unknown]), unknown));
        Assert.Equal(ListingProjectionOutcome.Listed, Evaluate([reverified]).Projection.Outcome);

        var earlier = Evaluate([reverified], cutoff: verifiedAt.AddTicks(-1));
        AssertNotEvaluable(earlier);
        Assert.Equal(ListingStatusProjector.NotYetAvailable, Disposition(earlier, reverified));

        // It can no more refuse the past than approve it.
        var removed = Event(ListingStatus.Removed, Departure, "removed");
        removed = removed with { Evidence = removed.Evidence with { IngestedAtUtc = null, VerifiedAvailableAtUtc = verifiedAt } };
        Assert.Equal(ListingProjectionOutcome.Listed, Evaluate([Listed, removed], cutoff: verifiedAt.AddTicks(-1)).Projection.Outcome);
        Assert.Equal(ListingProjectionOutcome.NotListed, Evaluate([Listed, removed]).Projection.Outcome);
    }

    // 18, 19, 20, 21
    [Fact]
    public void Only_an_archive_receipt_proves_original_ingestion()
    {
        var (sha, published, t) = (Sha("doc"), At(Admission), At(Departure));
        AvailabilityRecord Record(AvailabilityRecordKind kind, DateTime at, long length = 10, string? digest = null) => new(kind, digest ?? sha, at, length, "test");
        EvidenceAvailability Resolve(bool verified, params AvailabilityRecord[] records) => EvidenceAvailabilityRule.Resolve(sha, 10, verified, published, Cutoff, records);

        Assert.Equal(new(sha, null, null, EvidenceAvailabilityRule.Unknown),
            Resolve(true, Record(AvailabilityRecordKind.GitReference, t), Record(AvailabilityRecordKind.FileSystemTimestamp, t), Record(AvailabilityRecordKind.Unknown, t)));
        Assert.Equal(new(sha, null, Cutoff, EvidenceAvailabilityRule.ReVerifiedProspectively),
            Resolve(true, Record(AvailabilityRecordKind.GitReference, t), Record(AvailabilityRecordKind.ReVerification, Cutoff)));
        Assert.Equal(new(sha, t, null, EvidenceAvailabilityRule.OriginalIngestionProven),
            Resolve(true, Record(AvailabilityRecordKind.ArchiveReceipt, t), Record(AvailabilityRecordKind.ReVerification, t.AddDays(-1))));
        Assert.Equal(new(sha, null, null, EvidenceAvailabilityRule.BytesNotVerified), Resolve(false, Record(AvailabilityRecordKind.ArchiveReceipt, t)));

        // Another document, another length, before publication, or in the future.
        Assert.Equal(EvidenceAvailabilityRule.Unknown, Resolve(true,
            Record(AvailabilityRecordKind.ArchiveReceipt, t, digest: Sha("other")), Record(AvailabilityRecordKind.ArchiveReceipt, t, length: 11),
            Record(AvailabilityRecordKind.ArchiveReceipt, published.AddSeconds(-1)), Record(AvailabilityRecordKind.ArchiveReceipt, Cutoff.AddSeconds(1))).Reason);
    }

    // 22
    [Fact]
    public void Conflicting_authoritative_sources_refuse()
    {
        var other = Event(ListingStatus.Removed, Admission, "other", source: Other);
        var e = Evaluate([Listed, other], [Contract(), Contract(Other)]);

        Assert.Equal((ListingProjectionOutcome.Refused, true), (e.Projection.Outcome, e.Projection.Conflicted));
    }

    // 23
    [Fact]
    public void Input_order_never_changes_the_result()
    {
        ListingSourceStatement[] statements =
        [
            Listed, Event(ListingStatus.Removed, Departure, "removed"), Event(ListingStatus.Listed, Departure, "joined", "Venue Two"),
            Statement(ListingStatementNature.Correction, ListingStatus.Removed, Departure.AddDays(1), "fix", published: Departure.AddDays(2), target: "removed"),
            Statement(ListingStatementNature.PendingEvent, ListingStatus.Removed, null, "pending", published: Admission.AddDays(9), tentative: Departure),
            Statement(ListingStatementNature.PointInTimeObservation, ListingStatus.Unknown, null, "row", "Some Other Name"),
        ];
        var expected = Evaluate(statements);
        var random = new Random(7);

        for (var i = 0; i < 50; i++)
        {
            var shuffled = statements.OrderBy(_ => random.Next()).ToList();
            var e = Evaluate(shuffled);
            Assert.Equal(expected.Projection.Digest, e.Projection.Digest);
            Assert.Equal(expected.Statements, e.Statements);
        }
    }

    // 24
    [Fact]
    public void An_evidence_v1_line_is_unchanged_and_cannot_borrow_the_v2_availability()
    {
        var v1 = Listed.Evidence with { ProvenanceVersion = ListingStatusProjector.EvidenceContract, VenueId = V1 };

        Assert.DoesNotContain("verified-available", v1.CanonicalLine(), StringComparison.Ordinal);
        Assert.EndsWith("|2000-01-01|-|Venue stated status", v1.CanonicalLine(), StringComparison.Ordinal);

        var policy = new ListingSourcePolicy([new ListingSourceApproval(Src, V1, true, Since, null, "test-only")]);
        string Reason(ListingEvidence e) => ListingStatusProjector.Project(X, AsOf, Cutoff, [e], policy, Registry).Evidence.Single().Disposition;
        Assert.Equal(ListingStatusProjector.Admitted, Reason(v1));
        Assert.Equal(ListingStatusProjector.IngestionUntimed, Reason(v1 with { IngestedAtUtc = null, VerifiedAvailableAtUtc = Cutoff }));
        Assert.Equal(ListingStatusProjector.ProvenanceUnsupported, Reason(v1 with { VerifiedAvailableAtUtc = Cutoff }));
        Assert.Equal(ListingStatusProjector.EvidenceUntrusted, Reason(Listed.Evidence with { VenueId = V1, VerifiedAvailableAtUtc = v1.IngestedAtUtc!.Value.AddTicks(-1) }));
    }

    // 25, 26, 27, 28
    [Fact]
    public void A_listed_result_opens_no_other_gate()
    {
        var listed = Evaluate([Listed]).Projection;
        var b = RealSecurityEligibilityEvaluator.Evaluate(Facts(listed));
        RealSecurityGateStatus Gate(RealSecurityEligibilityBreakdown x, RealSecurityGate g) => x.Gates.Single(r => r.Gate == g).Status;

        Assert.Equal(12, b.Gates.Count);
        Assert.Equal(RealSecurityGateStatus.Pass, Gate(b, RealSecurityGate.InstrumentEligibility));
        Assert.Equal(RealSecurityGateStatus.Fail, Gate(b, RealSecurityGate.Shariah));
        Assert.NotEqual(RealSecurityEligibilityDecision.Eligible, b.Decision);
        Assert.Equal(RealSecurityGateStatus.NotEvaluable, Gate(RealSecurityEligibilityEvaluator.Evaluate(Facts(listed, issuerEvidenced: false)), RealSecurityGate.IssuerStatus));
        Assert.Equal(RealSecurityGateStatus.Fail, Gate(RealSecurityEligibilityEvaluator.Evaluate(Facts(listed, realSwitch: false)), RealSecurityGate.RealSecurityPaperSwitch));
    }
}
