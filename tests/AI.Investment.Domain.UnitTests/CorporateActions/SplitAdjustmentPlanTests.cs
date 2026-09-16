using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Domain.UnitTests.CorporateActions;

/// <summary>
/// The split-adjustment plan: what follows from the corporate actions the platform held at an
/// instant. A calculation, never an event.
/// </summary>
/// <remarks>
/// Every corporate action here is a synthetic domain fixture built in-process. None of it is, or is
/// presented as, acquired evidence.
/// </remarks>
public sealed class SplitAdjustmentPlanTests
{
    private static readonly SecurityId Security = SecurityId.Create(Guid.Parse("55555555-5555-5555-5555-555555555555"));
    private static readonly SecurityId Other = SecurityId.Create(Guid.Parse("66666666-6666-6666-6666-666666666666"));
    private static readonly SourceId Eodhd = SourceId.Create("eodhd");
    private static readonly SourceId Rival = SourceId.Create("rival-vendor");
    private static readonly DateTime Now = new(2026, 9, 17, 0, 0, 0, DateTimeKind.Utc);

    private static CorporateAction Split(
        DateOnly effective,
        decimal newShares,
        decimal oldShares,
        DateTime? published = null,
        SourceId? source = null,
        string record = "TEST.US",
        CorporateActionId? id = null,
        CorporateActionSupersession? supersession = null)
    {
        var publishedAt = published ?? effective.ToDateTime(new TimeOnly(20, 0)).ToUniversalTime();
        publishedAt = DateTime.SpecifyKind(
            effective.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

        if (published is not null)
        {
            publishedAt = published.Value;
        }

        return CorporateAction.Record(
            id ?? CorporateActionId.New(),
            Security,
            newShares < oldShares ? CorporateActionType.ReverseSplit : CorporateActionType.Split,
            CorporateActionDates.Create(effective, publishedAt, publishedAt.AddHours(1)),
            CorporateActionEvidence.Create(
                source ?? Eodhd,
                record,
                ContentHash.Compute(System.Text.Encoding.UTF8.GetBytes($"{record}:{effective}:{newShares}/{oldShares}")),
                "corporate-action@1"),
            SplitRatio.Create(newShares, oldShares),
            supersession);
    }

    [Fact]
    public void A_security_with_no_actions_has_an_empty_plan()
    {
        var plan = SplitAdjustmentPlan.Build(Security, Now, []);

        Assert.False(plan.IsRefused);
        Assert.Empty(plan.Factors);
        Assert.Equal("none", plan.CanonicalOutput());
    }

    // ---------------------------------------------------------------------------------------
    // Multiple splits, composed deterministically
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void Two_for_one_then_three_for_one_compose_in_effective_date_order()
    {
        var first = Split(new DateOnly(2022, 3, 1), 2m, 1m);
        var second = Split(new DateOnly(2023, 5, 4), 3m, 1m);

        // Deliberately out of order on the way in.
        var plan = SplitAdjustmentPlan.Build(Security, Now, [second, first]);

        Assert.False(plan.IsRefused);
        Assert.Equal(2, plan.Factors.Count);
        Assert.Equal(new DateOnly(2022, 3, 1), plan.Factors[0].EffectiveDate);
        Assert.Equal(new DateOnly(2023, 5, 4), plan.Factors[1].EffectiveDate);
        Assert.Equal("2022-03-01=2/1;2023-05-04=3/1", plan.CanonicalOutput());
    }

    [Fact]
    public void A_reverse_split_then_a_forward_split_both_appear_with_their_orientation()
    {
        var reverse = Split(new DateOnly(2022, 3, 1), 1m, 8m);
        var forward = Split(new DateOnly(2024, 1, 9), 4m, 1m);

        var plan = SplitAdjustmentPlan.Build(Security, Now, [reverse, forward]);

        Assert.True(plan.Factors[0].IsReverse);
        Assert.False(plan.Factors[1].IsReverse);
        Assert.Equal("2022-03-01=1/8;2024-01-09=4/1", plan.CanonicalOutput());
    }

    [Fact]
    public void Another_securitys_actions_are_ignored()
    {
        var mine = Split(new DateOnly(2022, 3, 1), 2m, 1m);

        var theirs = CorporateAction.Record(
            CorporateActionId.New(),
            Other,
            CorporateActionType.Split,
            CorporateActionDates.Create(
                new DateOnly(2022, 3, 1),
                new DateTime(2022, 3, 1, 20, 0, 0, DateTimeKind.Utc),
                new DateTime(2022, 3, 1, 21, 0, 0, DateTimeKind.Utc)),
            CorporateActionEvidence.Create(Eodhd, "OTHER.US", ContentHash.Compute("x"u8), "corporate-action@1"),
            SplitRatio.Create(9m, 1m));

        var plan = SplitAdjustmentPlan.Build(Security, Now, [mine, theirs]);

        Assert.Single(plan.Factors);
        Assert.Equal("2022-03-01=2/1", plan.CanonicalOutput());
    }

    [Fact]
    public void A_non_split_action_contributes_no_factor()
    {
        var dividend = CorporateAction.Record(
            CorporateActionId.New(),
            Security,
            CorporateActionType.CashDistribution,
            CorporateActionDates.Create(
                new DateOnly(2022, 6, 1),
                new DateTime(2022, 6, 1, 20, 0, 0, DateTimeKind.Utc),
                new DateTime(2022, 6, 1, 21, 0, 0, DateTimeKind.Utc)),
            CorporateActionEvidence.Create(Eodhd, "TEST.US", ContentHash.Compute("d"u8), "corporate-action@1"));

        var plan = SplitAdjustmentPlan.Build(Security, Now, [dividend]);

        Assert.False(plan.IsRefused);
        Assert.Empty(plan.Factors);
    }

    // ---------------------------------------------------------------------------------------
    // Point in time - the rule that prevents look-ahead
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_split_published_after_the_instant_is_not_knowable_at_it()
    {
        // Effective in June, published in September.
        var late = Split(
            new DateOnly(2022, 6, 6),
            4m,
            1m,
            published: new DateTime(2022, 9, 9, 20, 0, 0, DateTimeKind.Utc));

        var inJuly = SplitAdjustmentPlan.Build(
            Security, new DateTime(2022, 7, 1, 0, 0, 0, DateTimeKind.Utc), [late]);

        // Its effective date had passed, and it still must not appear.
        Assert.Empty(inJuly.Factors);

        var inOctober = SplitAdjustmentPlan.Build(
            Security, new DateTime(2022, 10, 1, 0, 0, 0, DateTimeKind.Utc), [late]);

        Assert.Single(inOctober.Factors);
    }

    [Fact]
    public void The_as_at_instant_must_be_utc()
    {
        Assert.Throws<ArgumentException>(() => SplitAdjustmentPlan.Build(
            Security,
            DateTime.SpecifyKind(new DateTime(2026, 9, 17), DateTimeKind.Local),
            []));
    }

    // ---------------------------------------------------------------------------------------
    // Corrections and supersession
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_correction_replaces_its_predecessor_once_the_correction_is_knowable()
    {
        var originalId = CorporateActionId.New();

        var original = Split(
            new DateOnly(2022, 6, 6), 4m, 1m,
            published: new DateTime(2022, 6, 6, 20, 0, 0, DateTimeKind.Utc),
            id: originalId);

        var correction = Split(
            new DateOnly(2022, 6, 6), 2m, 1m,
            published: new DateTime(2022, 6, 20, 20, 0, 0, DateTimeKind.Utc),
            record: "TEST.US-corrected",
            supersession: CorporateActionSupersession.Create(
                originalId, CorporateActionSupersessionKind.Correction, "vendor restated"));

        // Before the correction was published, the original is what was believed.
        var before = SplitAdjustmentPlan.Build(
            Security, new DateTime(2022, 6, 10, 0, 0, 0, DateTimeKind.Utc), [original, correction]);

        Assert.Equal("2022-06-06=4/1", before.CanonicalOutput());

        // After, the correction stands and the predecessor is out - without either row changing.
        var after = SplitAdjustmentPlan.Build(
            Security, new DateTime(2022, 7, 1, 0, 0, 0, DateTimeKind.Utc), [original, correction]);

        Assert.Equal("2022-06-06=2/1", after.CanonicalOutput());
        Assert.Equal(4m, original.SplitNewShares);
    }

    [Fact]
    public void A_cancellation_withdraws_the_split_and_contributes_nothing()
    {
        var originalId = CorporateActionId.New();

        var original = Split(new DateOnly(2022, 6, 6), 4m, 1m, id: originalId);

        var cancellation = Split(
            new DateOnly(2022, 6, 6), 4m, 1m,
            published: new DateTime(2022, 6, 20, 20, 0, 0, DateTimeKind.Utc),
            record: "TEST.US-cancelled",
            supersession: CorporateActionSupersession.Create(
                originalId, CorporateActionSupersessionKind.Cancellation, "vendor withdrew"));

        var plan = SplitAdjustmentPlan.Build(Security, Now, [original, cancellation]);

        Assert.False(plan.IsRefused);
        Assert.Empty(plan.Factors);
    }

    // ---------------------------------------------------------------------------------------
    // Conflicts fail closed
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void Two_sources_disagreeing_about_the_same_date_refuse_the_plan()
    {
        var mine = Split(new DateOnly(2022, 6, 6), 4m, 1m, source: Eodhd, record: "TEST.US");
        var theirs = Split(new DateOnly(2022, 6, 6), 2m, 1m, source: Rival, record: "TEST");

        var plan = SplitAdjustmentPlan.Build(Security, Now, [mine, theirs]);

        Assert.True(plan.IsRefused);
        Assert.Equal(SplitAdjustmentPlanRefusal.UnresolvedConflict, plan.Refusal);
        Assert.Empty(plan.Factors);
        Assert.Contains("2022-06-06", plan.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Two sources agreeing is corroboration, not two splits. This is the case that would silently
    /// double-apply if the plan simply concatenated claims.
    /// </summary>
    [Fact]
    public void Two_sources_agreeing_about_the_same_date_contribute_one_factor()
    {
        var mine = Split(new DateOnly(2022, 6, 6), 4m, 1m, source: Eodhd, record: "TEST.US");
        var theirs = Split(new DateOnly(2022, 6, 6), 4m, 1m, source: Rival, record: "TEST");

        var plan = SplitAdjustmentPlan.Build(Security, Now, [mine, theirs]);

        Assert.False(plan.IsRefused);
        Assert.Single(plan.Factors);
        Assert.Equal("2022-06-06=4/1", plan.CanonicalOutput());
    }

    /// <summary>The same proportion spelled differently is still a disagreement about the claim.</summary>
    [Fact]
    public void Different_spellings_of_the_same_proportion_are_treated_as_a_conflict()
    {
        var mine = Split(new DateOnly(2022, 6, 6), 2m, 1m, source: Eodhd, record: "TEST.US");
        var theirs = Split(new DateOnly(2022, 6, 6), 4m, 2m, source: Rival, record: "TEST");

        var plan = SplitAdjustmentPlan.Build(Security, Now, [mine, theirs]);

        // Refused rather than silently reconciled: 2/1 and 4/2 are the same number but different
        // statements, and deciding they are interchangeable is a rule nobody has written down.
        Assert.True(plan.IsRefused);
    }

    // ---------------------------------------------------------------------------------------
    // Determinism
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void The_plan_is_byte_stable_regardless_of_input_order()
    {
        var a = Split(new DateOnly(2022, 3, 1), 2m, 1m);
        var b = Split(new DateOnly(2023, 5, 4), 3m, 1m);
        var c = Split(new DateOnly(2024, 7, 7), 1m, 10m);

        var forward = SplitAdjustmentPlan.Build(Security, Now, [a, b, c]);
        var reversed = SplitAdjustmentPlan.Build(Security, Now, [c, b, a]);

        Assert.Equal(forward.CanonicalOutput(), reversed.CanonicalOutput());
    }

    /// <summary>
    /// The halves come back from the database padded to scale 10. The canonical output must not
    /// change, or a reproduced plan would disagree with the one it reproduced.
    /// </summary>
    [Fact]
    public void The_canonical_output_does_not_depend_on_the_decimal_scale()
    {
        var plain = Split(new DateOnly(2022, 3, 1), 2m, 1m);
        var padded = Split(new DateOnly(2022, 3, 1), 2.0000000000m, 1.0000000000m);

        Assert.Equal(
            SplitAdjustmentPlan.Build(Security, Now, [plain]).CanonicalOutput(),
            SplitAdjustmentPlan.Build(Security, Now, [padded]).CanonicalOutput());
    }

    [Fact]
    public void The_input_hashes_name_the_contributing_evidence_in_order()
    {
        var a = Split(new DateOnly(2022, 3, 1), 2m, 1m);
        var b = Split(new DateOnly(2023, 5, 4), 3m, 1m);

        var plan = SplitAdjustmentPlan.Build(Security, Now, [a, b]);
        var inputs = plan.InputHashes([a, b]);

        Assert.Equal([a.EvidenceContentHash, b.EvidenceContentHash], inputs);
    }
}
