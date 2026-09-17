using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// The <c>corporate-action@2</c> contract: lossless halves, its own hash domain, and <c>@1</c> left
/// exactly as it was.
/// </summary>
public sealed class CorporateActionEvidenceV2Tests
{
    private static readonly SecurityId Security =
        SecurityId.Create(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));

    private static readonly SourceId Splits = SourceId.Create("eodhd-splits");
    private static readonly ContentHash Evidence = ContentHash.Compute("archived-splits-document"u8);
    private static readonly DateOnly Effective = new(2022, 12, 27);

    private static CorporateActionCandidateV2 Candidate(
        decimal numerator = 1m,
        decimal denominator = 22m,
        CorporateActionType type = CorporateActionType.ReverseSplit,
        string record = "HOFV.US",
        ContentHash? evidence = null) =>
        new(
            Security,
            type,
            new SplitRatioHalves(numerator, denominator),
            null,
            Effective,
            null,
            null,
            Splits,
            record,
            evidence ?? Evidence);

    // ---------------------------------------------------------------------------------------
    // @1 is immutable. These are the regression tests the stage turns on.
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// The <c>@1</c> header is the hash domain of evidence already sealed under it. If this value
    /// ever changes, every previously computed <c>@1</c> hash silently stops describing its content.
    /// </summary>
    [Fact]
    public void The_v1_content_hash_header_is_unchanged()
    {
        Assert.Equal("corporate-action@1", CorporateActionCandidateRule.ContentHashHeader);
    }

    /// <summary>
    /// A representative <c>@1</c> candidate still hashes to the same value it did before <c>@2</c>
    /// existed. Pinned literally, so a change to the rule cannot pass by recomputing the expectation.
    /// </summary>
    [Fact]
    public void A_representative_v1_hash_is_unchanged()
    {
        var candidate = new CorporateActionCandidate(
            Security,
            CorporateActionType.ReverseSplit,
            0.0454545454545455m,
            null,
            Effective,
            null,
            null,
            Splits,
            Evidence);

        var verdict = CorporateActionCandidateRule.Validate(candidate);

        Assert.True(verdict.IsAccepted);

        // Pinned literally, and captured from the @1 rule as it stands - EvidenceBoundaries.cs is
        // untouched by this stage and last changed at 6a5a184, before any of this work. If @2 ever
        // moves this value, previously sealed @1 evidence has stopped describing its own content.
        Assert.Equal(
            "724ede7b223c36aa9d0a81c0d48354f3c47a7a672c1dfedc7e0a3f01883fa6ce",
            verdict.ContentHash!.Value);
    }

    /// <summary>The @1 rule still accepts and refuses exactly what it did.</summary>
    [Fact]
    public void The_v1_rule_still_validates_as_before()
    {
        var accepted = CorporateActionCandidateRule.Validate(new CorporateActionCandidate(
            Security, CorporateActionType.Split, 4m, null, Effective, null, null, Splits, Evidence));

        Assert.True(accepted.IsAccepted);

        var refused = CorporateActionCandidateRule.Validate(new CorporateActionCandidate(
            null, CorporateActionType.Split, 4m, null, Effective, null, null, Splits, Evidence));

        Assert.False(refused.IsAccepted);
        Assert.Contains(CorporateActionRefusal.MissingSecurityId, refused.Refusals);
    }

    /// <summary>@1 and @2 are different hash domains, so they cannot collide by version.</summary>
    [Fact]
    public void The_two_versions_have_distinct_hash_domains()
    {
        Assert.NotEqual(CorporateActionCandidateRule.ContentHashHeader, CorporateActionV2Rule.ContentHashHeader);
        Assert.Equal("corporate-action@2", CorporateActionV2Rule.ContentHashHeader);

        var v1 = CorporateActionCandidateRule.Validate(new CorporateActionCandidate(
            Security, CorporateActionType.ReverseSplit, 0.125m, null, Effective, null, null, Splits, Evidence));

        var v2 = CorporateActionV2Rule.Validate(Candidate(1m, 8m));

        Assert.True(v1.IsAccepted);
        Assert.True(v2.IsAccepted);
        Assert.NotEqual(v1.ContentHash, v2.ContentHash);
    }

    // ---------------------------------------------------------------------------------------
    // Lossless halves - the two real cases that motivated the contract
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// HOFV.US 2022-12-27. The archive says 1/22; the legacy store holds 0.0454545454545455, which
    /// multiplied by 22 is not 1.
    /// </summary>
    [Fact]
    public void A_one_for_twentytwo_is_preserved_exactly()
    {
        var ratio = new SplitRatioHalves(1m, 22m);

        Assert.Equal(1m, ratio.Numerator);
        Assert.Equal(22m, ratio.Denominator);
        Assert.Equal("1/22", ratio.Canonical);
        Assert.True(ratio.IsReverse);

        // The exactness the quotient cannot express.
        Assert.Equal(1m, ratio.Numerator * 22m / ratio.Denominator);
        Assert.NotEqual(1m, 0.0454545454545455m * 22m);
    }

    /// <summary>SEEL.US 2023-11-28. The archive says 1/30; the store holds a truncated 0.0333…</summary>
    [Fact]
    public void A_one_for_thirty_is_preserved_exactly()
    {
        var ratio = new SplitRatioHalves(1m, 30m);

        Assert.Equal("1/30", ratio.Canonical);
        Assert.NotEqual(1m, 0.0333333333333333m * 30m);
    }

    [Theory]
    [InlineData("1.000000/12.000000", "1/12")]
    [InlineData("1.0/12.0", "1/12")]
    [InlineData("1/12", "1/12")]
    [InlineData("959692.000000/319897.000000", "959692/319897")]
    [InlineData("97.000000/100.000000", "97/100")]
    [InlineData("1749.000000/1000.000000", "1749/1000")]
    public void Equivalent_source_spellings_canonicalise_identically(string text, string canonical)
    {
        Assert.True(SplitRatioHalves.TryParse(text, out var ratio));
        Assert.Equal(canonical, ratio!.Canonical);
    }

    /// <summary>
    /// Canonicalisation removes trailing zeros and nothing else. It never reduces, so a vendor's own
    /// terms survive and two sources stating the same proportion differently stay distinguishable.
    /// </summary>
    [Fact]
    public void Canonicalisation_does_not_reduce_the_fraction()
    {
        var stated = new SplitRatioHalves(2m, 4m);

        Assert.Equal("2/4", stated.Canonical);
        Assert.NotEqual("1/2", stated.Canonical);

        // The economic question is answered separately, by cross-multiplication.
        Assert.True(stated.HasSameProportionAs(new SplitRatioHalves(1m, 2m)));
    }

    [Fact]
    public void The_ratio_uses_no_floating_point()
    {
        var numerator = typeof(SplitRatioHalves).GetProperty(nameof(SplitRatioHalves.Numerator))!;
        var denominator = typeof(SplitRatioHalves).GetProperty(nameof(SplitRatioHalves.Denominator))!;

        Assert.Equal(typeof(decimal), numerator.PropertyType);
        Assert.Equal(typeof(decimal), denominator.PropertyType);

        Assert.DoesNotContain(
            typeof(SplitRatioHalves).GetProperties().Select(p => p.PropertyType),
            t => t == typeof(double) || t == typeof(float));
    }

    [Theory]
    [InlineData("0/1")]
    [InlineData("1/0")]
    [InlineData("-2/1")]
    [InlineData("1/-2")]
    [InlineData("1/1")]
    [InlineData("4")]
    [InlineData("")]
    [InlineData(null)]
    public void An_unusable_ratio_is_refused(string? text)
    {
        Assert.False(SplitRatioHalves.TryParse(text, out var ratio));
        Assert.Null(ratio);
    }

    // ---------------------------------------------------------------------------------------
    // Hash behaviour
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void The_same_semantic_evidence_hashes_the_same()
    {
        Assert.Equal(
            CorporateActionV2Rule.ComputeHash(Candidate()),
            CorporateActionV2Rule.ComputeHash(Candidate()));
    }

    [Theory]
    [InlineData(1, 23)]
    [InlineData(2, 22)]
    public void A_changed_half_changes_the_hash(decimal numerator, decimal denominator)
    {
        Assert.NotEqual(
            CorporateActionV2Rule.ComputeHash(Candidate()),
            CorporateActionV2Rule.ComputeHash(Candidate(numerator, denominator)));
    }

    /// <summary>Trailing zeros are not information, so they must not change the hash.</summary>
    [Fact]
    public void The_hash_does_not_depend_on_the_sources_decimal_scale()
    {
        Assert.Equal(
            CorporateActionV2Rule.ComputeHash(Candidate(1m, 22m)),
            CorporateActionV2Rule.ComputeHash(Candidate(1.000000m, 22.000000m)));
    }

    [Fact]
    public void The_hash_binds_the_archived_provenance()
    {
        Assert.NotEqual(
            CorporateActionV2Rule.ComputeHash(Candidate()),
            CorporateActionV2Rule.ComputeHash(Candidate(evidence: ContentHash.Compute("other"u8))));

        Assert.NotEqual(
            CorporateActionV2Rule.ComputeHash(Candidate()),
            CorporateActionV2Rule.ComputeHash(Candidate(record: "OTHER.US")));
    }

    // ---------------------------------------------------------------------------------------
    // Validation
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_split_without_halves_is_refused_and_never_estimated()
    {
        var verdict = CorporateActionV2Rule.Validate(Candidate() with { Ratio = null });

        Assert.False(verdict.IsAccepted);
        Assert.Contains(CorporateActionV2Refusal.MissingOrInvalidRatioHalves, verdict.Refusals);
    }

    [Fact]
    public void A_candidate_without_archive_provenance_is_refused()
    {
        var verdict = CorporateActionV2Rule.Validate(Candidate() with { SourceRecordId = null });

        Assert.False(verdict.IsAccepted);
        Assert.Contains(CorporateActionV2Refusal.MissingArchiveProvenance, verdict.Refusals);
    }

    [Fact]
    public void A_kind_that_contradicts_the_ratios_orientation_is_refused()
    {
        var verdict = CorporateActionV2Rule.Validate(
            Candidate(4m, 1m, CorporateActionType.ReverseSplit));

        Assert.False(verdict.IsAccepted);
        Assert.Contains(CorporateActionV2Refusal.OrientationContradictsRatio, verdict.Refusals);
    }

    // ---------------------------------------------------------------------------------------
    // Translation into the domain
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void Translation_produces_the_exact_two_half_domain_ratio()
    {
        var result = CorporateActionTranslation.TranslateV2(
            Candidate(),
            new DateTime(2022, 12, 27, 20, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc));

        Assert.Equal(CorporateActionLandingOutcome.Accepted, result.Outcome);

        var action = result.Action!;

        Assert.Equal(1m, action.SplitNewShares);
        Assert.Equal(22m, action.SplitOldShares);
        Assert.Equal("1/22", action.SplitRatio!.Canonical);
        Assert.Equal(Domain.CorporateActions.CorporateActionType.ReverseSplit, action.Type);
        Assert.Equal("corporate-action@2", action.NormalizationRule);

        // Exactly the archived proportion, with no division anywhere on the path.
        Assert.Equal(1m, action.SplitNewShares!.Value * 22m / action.SplitOldShares!.Value);
    }

    [Fact]
    public void Translation_refuses_a_split_without_halves()
    {
        var result = CorporateActionTranslation.TranslateV2(
            Candidate() with { Ratio = null },
            new DateTime(2022, 12, 27, 20, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc));

        Assert.NotEqual(CorporateActionLandingOutcome.Accepted, result.Outcome);
    }

    /// <summary>
    /// The @1 path still works and still re-expresses its quotient as q/1 - unchanged, so nothing
    /// that depends on it moves.
    /// </summary>
    [Fact]
    public void The_v1_translation_path_is_unchanged()
    {
        var result = CorporateActionTranslation.Translate(
            new CorporateActionCandidate(
                Security, CorporateActionType.Split, 4m, null, Effective, null, null, Splits, Evidence),
            "HOFV.US",
            new DateTime(2022, 12, 27, 20, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc));

        Assert.Equal(CorporateActionLandingOutcome.Accepted, result.Outcome);
        Assert.Equal(4m, result.Action!.SplitNewShares);
        Assert.Equal(1m, result.Action.SplitOldShares);
        Assert.Equal("corporate-action@1", result.Action.NormalizationRule);
    }
}
