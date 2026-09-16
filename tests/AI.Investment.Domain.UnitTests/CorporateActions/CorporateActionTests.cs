using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Domain.UnitTests.CorporateActions;

/// <summary>
/// The corporate-action foundation: identity, evidence, time and the rules that keep a claim from
/// becoming a guess.
/// </summary>
public sealed class CorporateActionTests
{
    private static readonly SecurityId Security = SecurityId.Create(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly SourceId Eodhd = SourceId.Create("eodhd");
    private static readonly SourceId Other = SourceId.Create("other-vendor");
    private static readonly ContentHash Evidence = ContentHash.Compute("splits-document"u8);
    private static readonly DateOnly Effective = new(2022, 6, 6);
    private static readonly DateTime Published = new(2022, 6, 6, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Recorded = new(2022, 6, 7, 3, 0, 0, DateTimeKind.Utc);

    private static CorporateActionDates Dates(
        DateOnly? effective = null,
        DateTime? published = null,
        DateTime? recorded = null,
        DateTime? announced = null,
        DateOnly? exDate = null,
        DateOnly? payable = null) =>
        CorporateActionDates.Create(
            effective ?? Effective,
            published ?? Published,
            recorded ?? Recorded,
            announcedAtUtc: announced,
            exDate: exDate,
            payableDate: payable);

    private static CorporateActionEvidence Source(SourceId? sourceId = null, string record = "AAPL.US") =>
        CorporateActionEvidence.Create(sourceId ?? Eodhd, record, Evidence, "eodhd-splits@1");

    private static CorporateAction Split(
        CorporateActionId? id = null,
        SplitRatio? ratio = null,
        CorporateActionDates? dates = null,
        CorporateActionEvidence? evidence = null,
        CorporateActionSupersession? supersession = null) =>
        CorporateAction.Record(
            id ?? CorporateActionId.New(),
            Security,
            CorporateActionType.Split,
            dates ?? Dates(),
            evidence ?? Source(),
            ratio ?? SplitRatio.Create(4m, 1m),
            supersession);

    // ---------------------------------------------------------------------------------------
    // Valid creation
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_split_records_its_security_its_ratio_and_its_evidence()
    {
        var action = Split();

        Assert.Equal(Security, action.SecurityId);
        Assert.Equal(CorporateActionType.Split, action.Type);
        Assert.Equal(4m, action.SplitNewShares);
        Assert.Equal(1m, action.SplitOldShares);
        Assert.Equal(Effective, action.EffectiveDate);
        Assert.Equal(Eodhd, action.SourceId);
        Assert.Equal(Evidence, action.EvidenceContentHash);
        Assert.Equal("eodhd-splits@1", action.NormalizationRule);
        Assert.False(action.IsSuperseding);
    }

    // ---------------------------------------------------------------------------------------
    // SecurityId is required, and a ticker is never the identity
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_corporate_action_without_a_security_is_refused()
    {
        var error = Assert.Throws<DomainValidationException>(() => CorporateAction.Record(
            CorporateActionId.New(),
            default,
            CorporateActionType.Split,
            Dates(),
            Source(),
            SplitRatio.Create(2m, 1m)));

        Assert.Contains("security", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The vendor symbol travels as provenance and is never promoted to identity. Two actions
    /// carrying the same symbol but different securities are different claims, and one carrying the
    /// same security under two symbols is still about that security.
    /// </summary>
    [Fact]
    public void The_source_symbol_is_provenance_and_not_identity()
    {
        var other = SecurityId.Create(Guid.Parse("22222222-2222-2222-2222-222222222222"));

        var first = Split(evidence: Source(record: "AAPL.US"));

        var second = CorporateAction.Record(
            CorporateActionId.New(),
            other,
            CorporateActionType.Split,
            Dates(),
            Source(record: "AAPL.US"),
            SplitRatio.Create(4m, 1m));

        // Same symbol, different security: not the same claim.
        Assert.False(first.IsSameClaimAs(second));
        Assert.NotEqual(first.DeduplicationFingerprint, second.DeduplicationFingerprint);
    }

    [Fact]
    public void A_corporate_action_exposes_no_ticker_or_company()
    {
        var names = typeof(CorporateAction)
            .GetProperties()
            .Select(p => p.Name)
            .ToList();

        Assert.DoesNotContain(names, n => n.Contains("Ticker", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Symbol", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Company", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Exchange", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------------------------------
    // Evidence is required
    // ---------------------------------------------------------------------------------------
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Evidence_without_a_source_record_is_refused(string record)
    {
        Assert.Throws<DomainValidationException>(() =>
            CorporateActionEvidence.Create(Eodhd, record, Evidence, "eodhd-splits@1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Evidence_without_a_rule_version_is_refused(string rule)
    {
        Assert.Throws<DomainValidationException>(() =>
            CorporateActionEvidence.Create(Eodhd, "AAPL.US", Evidence, rule));
    }

    [Fact]
    public void Evidence_without_an_archived_document_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() =>
            CorporateActionEvidence.Create(Eodhd, "AAPL.US", null!, "eodhd-splits@1"));
    }

    // ---------------------------------------------------------------------------------------
    // Stable identity and idempotency
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void The_same_claim_recorded_twice_carries_the_same_fingerprint()
    {
        var first = Split(id: CorporateActionId.New());
        var second = Split(id: CorporateActionId.New());

        Assert.NotEqual(first.Id, second.Id);
        Assert.True(first.IsSameClaimAs(second));
    }

    /// <summary>
    /// Re-acquiring the document, or re-normalising it a day later, must not look like a new claim.
    /// </summary>
    [Fact]
    public void The_fingerprint_ignores_the_evidence_hash_and_every_timestamp()
    {
        var original = Split();

        var reacquired = Split(
            dates: Dates(published: Published.AddDays(30), recorded: Recorded.AddDays(30)),
            evidence: CorporateActionEvidence.Create(
                Eodhd,
                "AAPL.US",
                ContentHash.Compute("a-different-archive-entry"u8),
                "eodhd-splits@1"));

        Assert.True(original.IsSameClaimAs(reacquired));
    }

    /// <summary>
    /// Two vendors saying the same thing are two pieces of evidence. If the fingerprint collapsed
    /// them the unique index would discard the second.
    /// </summary>
    [Fact]
    public void Two_sources_claiming_the_same_event_are_not_the_same_claim()
    {
        var first = Split(evidence: Source(Eodhd));
        var second = Split(evidence: Source(Other));

        Assert.False(first.IsSameClaimAs(second));
    }

    [Fact]
    public void A_different_ratio_for_the_same_day_is_a_different_claim()
    {
        var first = Split(ratio: SplitRatio.Create(4m, 1m));
        var second = Split(ratio: SplitRatio.Create(2m, 1m));

        Assert.False(first.IsSameClaimAs(second));
    }

    [Fact]
    public void The_fingerprint_is_computable_without_building_the_row()
    {
        var action = Split(ratio: SplitRatio.Create(7m, 2m));

        var precomputed = CorporateAction.ComputeFingerprint(
            Security,
            CorporateActionType.Split,
            Effective,
            Eodhd,
            "AAPL.US",
            SplitRatio.Create(7m, 2m));

        Assert.Equal(action.DeduplicationFingerprint, precomputed);
    }

    // ---------------------------------------------------------------------------------------
    // Type and payload
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void An_unknown_action_type_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => CorporateAction.Record(
            CorporateActionId.New(),
            Security,
            CorporateActionType.Unknown,
            Dates(),
            Source()));
    }

    [Fact]
    public void An_undefined_action_type_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => CorporateAction.Record(
            CorporateActionId.New(),
            Security,
            (CorporateActionType)99,
            Dates(),
            Source()));
    }

    [Fact]
    public void A_split_without_a_ratio_is_refused()
    {
        var error = Assert.Throws<DomainValidationException>(() => CorporateAction.Record(
            CorporateActionId.New(),
            Security,
            CorporateActionType.Split,
            Dates(),
            Source(),
            splitRatio: null));

        Assert.Contains("ratio", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------------------------
    // Temporal model
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void Unstated_dates_stay_null_rather_than_being_invented()
    {
        var action = Split();

        Assert.Null(action.AnnouncedAtUtc);
        Assert.Null(action.ExDate);
        Assert.Null(action.PayableDate);

        // And in particular they are not quietly filled from the effective date.
        Assert.Equal(Effective, action.EffectiveDate);
    }

    [Fact]
    public void Stated_optional_dates_are_kept_distinct()
    {
        var announced = new DateTime(2022, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var ex = new DateOnly(2022, 6, 7);
        var payable = new DateOnly(2022, 6, 10);

        var action = Split(dates: Dates(announced: announced, exDate: ex, payable: payable));

        Assert.Equal(announced, action.AnnouncedAtUtc);
        Assert.Equal(ex, action.ExDate);
        Assert.Equal(payable, action.PayableDate);
        Assert.NotEqual(action.EffectiveDate, action.ExDate);
    }

    [Fact]
    public void A_row_cannot_be_recorded_before_the_claim_became_knowable()
    {
        Assert.Throws<DomainRuleViolationException>(() =>
            Dates(published: Recorded, recorded: Published));
    }

    [Fact]
    public void A_claim_cannot_be_announced_after_it_was_recorded()
    {
        Assert.Throws<DomainRuleViolationException>(() =>
            Dates(announced: Recorded.AddDays(1)));
    }

    /// <summary>
    /// Unusual, and deliberately permitted: a retroactively announced or retroactively corrected
    /// action is real, and a domain rule must not declare it impossible.
    /// </summary>
    [Fact]
    public void An_announcement_after_the_effective_date_is_allowed()
    {
        var announced = new DateTime(2022, 6, 6, 21, 0, 0, DateTimeKind.Utc);

        var action = Split(dates: Dates(announced: announced));

        Assert.Equal(announced, action.AnnouncedAtUtc);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void A_non_utc_instant_is_refused(DateTimeKind kind)
    {
        var published = DateTime.SpecifyKind(new DateTime(2022, 6, 6, 20, 0, 0), kind);

        Assert.ThrowsAny<Exception>(() =>
            CorporateActionDates.Create(Effective, published, Recorded));
    }

    [Fact]
    public void Point_in_time_reads_filter_on_publication_not_on_the_effective_date()
    {
        // Published three days AFTER it took effect - the ordinary vendor case.
        var action = Split(dates: Dates(
            effective: new DateOnly(2022, 6, 6),
            published: new DateTime(2022, 6, 9, 20, 0, 0, DateTimeKind.Utc),
            recorded: new DateTime(2022, 6, 9, 21, 0, 0, DateTimeKind.Utc)));

        // A reconstruction of the 7th must not see it, even though it had already taken effect.
        Assert.False(action.WasKnownAt(new DateTime(2022, 6, 7, 23, 59, 0, DateTimeKind.Utc)));
        Assert.True(action.WasKnownAt(new DateTime(2022, 6, 9, 20, 0, 0, DateTimeKind.Utc)));
    }

    // ---------------------------------------------------------------------------------------
    // Correction and supersession
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_correction_is_a_new_row_that_names_its_predecessor()
    {
        var original = Split(ratio: SplitRatio.Create(4m, 1m));

        var correction = Split(
            ratio: SplitRatio.Create(2m, 1m),
            supersession: CorporateActionSupersession.Create(
                original.Id,
                CorporateActionSupersessionKind.Correction,
                "vendor restated the ratio"));

        Assert.True(correction.IsSuperseding);
        Assert.Equal(original.Id, correction.SupersedesId);
        Assert.Equal(CorporateActionSupersessionKind.Correction, correction.SupersessionKind);

        // The predecessor is untouched: it still says what it always said.
        Assert.Equal(4m, original.SplitNewShares);
        Assert.False(original.IsSuperseding);
    }

    [Fact]
    public void A_cancellation_names_the_claim_it_withdraws()
    {
        var original = Split();

        var cancellation = Split(
            supersession: CorporateActionSupersession.Create(
                original.Id,
                CorporateActionSupersessionKind.Cancellation,
                "vendor withdrew the split"));

        Assert.Equal(CorporateActionSupersessionKind.Cancellation, cancellation.SupersessionKind);
        Assert.Equal(original.Id, cancellation.SupersedesId);
    }

    [Fact]
    public void A_corporate_action_cannot_supersede_itself()
    {
        var id = CorporateActionId.New();

        Assert.Throws<DomainRuleViolationException>(() => Split(
            id: id,
            supersession: CorporateActionSupersession.Create(
                id,
                CorporateActionSupersessionKind.Correction,
                "impossible")));
    }

    [Fact]
    public void A_supersession_must_state_a_kind_and_a_reason()
    {
        var target = CorporateActionId.New();

        Assert.Throws<DomainValidationException>(() => CorporateActionSupersession.Create(
            target, CorporateActionSupersessionKind.None, "reason"));

        Assert.Throws<DomainValidationException>(() => CorporateActionSupersession.Create(
            target, CorporateActionSupersessionKind.Correction, "  "));

        Assert.Throws<DomainValidationException>(() => CorporateActionSupersession.Create(
            default, CorporateActionSupersessionKind.Correction, "reason"));
    }

    // ---------------------------------------------------------------------------------------
    // Immutability
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_corporate_action_exposes_no_public_setter_and_no_mutator()
    {
        var settable = typeof(CorporateAction)
            .GetProperties()
            .Where(p => p.SetMethod is { IsPublic: true })
            .Select(p => p.Name)
            .ToList();

        Assert.Empty(settable);

        // No method that could change what the row says. Only readers and the factory.
        var mutators = typeof(CorporateAction)
            .GetMethods()
            .Where(m => !m.IsSpecialGetter())
            .Where(m => m.DeclaringType == typeof(CorporateAction))
            .Where(m => !m.IsStatic)
            .Where(m => m.Name is not (nameof(CorporateAction.IsSameClaimAs) or nameof(CorporateAction.WasKnownAt)))
            .Select(m => m.Name)
            .ToList();

        Assert.Empty(mutators);
    }

    // ---------------------------------------------------------------------------------------
    // The taxonomy's boundary - what must never become representable by accident
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// The architecture's rule, as a test. Trading cessation and suspension stay unrepresented until
    /// a venue-complete source exists, which it does not - so no enum member, and nothing that could
    /// be defaulted into one.
    /// </summary>
    [Fact]
    public void No_corporate_action_type_can_express_trading_cessation_or_suspension()
    {
        var names = Enum.GetNames<CorporateActionType>();

        Assert.DoesNotContain(names, n => n.Contains("Cessation", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Suspension", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Suspend", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Halt", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Listing status is venue-qualified and belongs to <c>ListingEvent</c>. A second, unqualified
    /// answer here would be exactly the market-wide claim the venue-completeness rule forbids.
    /// </summary>
    [Fact]
    public void No_corporate_action_type_duplicates_the_listing_lifecycle()
    {
        var names = Enum.GetNames<CorporateActionType>();

        Assert.DoesNotContain(names, n => n.Contains("Delist", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Listing", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("SymbolChange", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every member must be one the platform can hold evidence for. Today that is exactly one.
    /// Adding a member is therefore a deliberate act with this test attached.
    /// </summary>
    /// <summary>The closed set F6v sealed, member for member and in order.</summary>
    private static readonly string[] SealedTaxonomy =
    [
        "Unknown", "Split", "ReverseSplit", "CashDistribution",
        "StockDistribution", "SpinOff", "MergerConversion", "SecurityCancellation",
    ];

    [Fact]
    public void The_taxonomy_mirrors_the_sealed_candidate_contract()
    {
        Assert.Equal(SealedTaxonomy, Enum.GetNames<CorporateActionType>());
    }

    /// <summary>
    /// Only a split carries a ratio, and only a split restates a price. Recording any other kind is
    /// evidence, not an adjustment.
    /// </summary>
    [Theory]
    [InlineData(CorporateActionType.CashDistribution)]
    [InlineData(CorporateActionType.StockDistribution)]
    [InlineData(CorporateActionType.SpinOff)]
    [InlineData(CorporateActionType.MergerConversion)]
    [InlineData(CorporateActionType.SecurityCancellation)]
    public void A_non_split_kind_records_without_a_ratio_and_refuses_one(CorporateActionType type)
    {
        var action = CorporateAction.Record(
            CorporateActionId.New(), Security, type, Dates(), Source());

        Assert.Equal(type, action.Type);
        Assert.Null(action.SplitNewShares);
        Assert.Null(action.SplitRatio);
        Assert.False(CorporateAction.IsSplit(type));

        Assert.Throws<DomainRuleViolationException>(() => CorporateAction.Record(
            CorporateActionId.New(), Security, type, Dates(), Source(), SplitRatio.Create(2m, 1m)));
    }

    /// <summary>
    /// The one hazard a separate ReverseSplit member introduces: a label that contradicts the ratio
    /// it labels. The ratio is the evidence, so the label must match it.
    /// </summary>
    [Fact]
    public void A_kind_whose_orientation_contradicts_its_ratio_is_refused()
    {
        Assert.Throws<DomainRuleViolationException>(() => CorporateAction.Record(
            CorporateActionId.New(), Security, CorporateActionType.ReverseSplit,
            Dates(), Source(), SplitRatio.Create(4m, 1m)));

        Assert.Throws<DomainRuleViolationException>(() => CorporateAction.Record(
            CorporateActionId.New(), Security, CorporateActionType.Split,
            Dates(), Source(), SplitRatio.Create(1m, 8m)));
    }

    [Fact]
    public void A_reverse_split_records_with_a_reducing_ratio()
    {
        var action = CorporateAction.Record(
            CorporateActionId.New(), Security, CorporateActionType.ReverseSplit,
            Dates(), Source(), SplitRatio.Create(1m, 8m));

        Assert.Equal(CorporateActionType.ReverseSplit, action.Type);
        Assert.True(action.SplitRatio!.IsReverse);
        Assert.True(CorporateAction.IsSplit(action.Type));
    }

    /// <summary>
    /// The record date is carried so a validated candidate can be stored without loss, and stays
    /// null while no source states one.
    /// </summary>
    [Fact]
    public void The_record_date_is_carried_and_defaults_to_unstated()
    {
        Assert.Null(Split().RecordDate);

        var stated = new DateOnly(2022, 6, 3);
        var dates = CorporateActionDates.Create(Effective, Published, Recorded, recordDate: stated);

        Assert.Equal(stated, dates.RecordDate);
    }
}

internal static class MethodInfoExtensions
{
    public static bool IsSpecialGetter(this System.Reflection.MethodInfo method) =>
        method.IsSpecialName || method.DeclaringType == typeof(object);
}
