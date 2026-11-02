using System.Text.Json;
using System.Text.Json.Nodes;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-B-R-SEAL: the owner's activity-side selection (RA-Q1-A2, RA-Q2-A2), its seal gate,
/// and failure injections A-P. Synthetic table entries are test data only; no member has been curated.
/// </summary>
public sealed class OwnerActivityNpiSealTests
{
    internal const string InterpretationDigest = "2cd8d039f8dc68396e4ff94029b0ec0635cea9ba0f50a39651420542d88dd5c1";

    private const string MethodologyDigest = "c428cfc03a5eab201d931adab2b15a6a557e468ed03c3a78114b84a2fd59e556";

    private static readonly DateOnly Period = new(2023, 12, 31);

    private static string Path(string name) => Universe.RepositoryPath("declarations", "shariah-review", name);

    private static JsonElement Json(string name) => JsonDocument.Parse(File.ReadAllText(Path(name))).RootElement;

    private static JsonObject Node(string name) => JsonNode.Parse(File.ReadAllText(Path(name)))!.AsObject();

    private static JsonElement E(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement;

    private static OwnerActivitySealResult Seal(JsonElement declaration) => OwnerActivityNpiResearchSeal.Validate(
        Json("npi-activity-arabic-human-verification-template.json"),
        Json("npi-activity-arabic-human-verification.json"),
        Json("npi-activity-authority-review-v2.json"),
        declaration,
        NpiResearchInterpretationTests.InterpretationDigest,
        MethodologyDigest);

    private static ActivityRevenueLine Line(string member, decimal amount = 100m) => new("0000000001", "ProductOrServiceAxis", member, Period, amount, "USD");

    private static ActivityTableEntry Entry(
        string member,
        ActivityTableEntryKind kind,
        NamedProhibitedActivity category = NamedProhibitedActivity.None,
        ActivityTableCurator curator = ActivityTableCurator.ProjectOwnerResearchCuration) =>
        new("0000000001", "ProductOrServiceAxis", member, Period, kind, category, curator, "synthetic test basis");

    // ---- the seal -------------------------------------------------------------------------------------

    /// <summary>The declaration seals for offline research, extends V1 unchanged, and its digest is pinned.</summary>
    [Fact]
    public void The_owner_activity_selection_seals_for_offline_research()
    {
        var result = Seal(Json("owner-activity-npi-research-interpretation.json"));

        Assert.Equal(OwnerActivitySealStatus.SealedForOfflineResearch, result.Status);
        Assert.Equal(InterpretationDigest, result.Interpretation!.Digest());
        Assert.Equal(InterpretationDigest, Json("owner-activity-npi-research-interpretation.json").GetProperty("OwnerActivityNpiResearchInterpretationDigest").GetString());
        Assert.Equal(NpiResearchInterpretationTests.InterpretationDigest, result.Interpretation.ParentInterpretationDigest);
        Assert.Equal("RA-Q1-A2", OwnerActivityNpiResearchInterpretation.Selections["RA-Q1"]);
        Assert.Equal("RA-Q2-A2", OwnerActivityNpiResearchInterpretation.Selections["RA-Q2"]);
    }

    /// <summary>It fills the neutral template's bindings exactly: the same verification and matrix digests.</summary>
    [Fact]
    public void The_selection_binds_what_the_neutral_template_binds()
    {
        var template = Json("owner-activity-npi-selection-template.json");
        var declaration = Json("owner-activity-npi-research-interpretation.json");

        Assert.Equal(template.GetProperty("ActivityArabicHumanVerificationDigest").GetString(), declaration.GetProperty("ActivityArabicHumanVerificationDigest").GetString());
        Assert.Equal(template.GetProperty("ActivityOptionMatrixDigest").GetString(), declaration.GetProperty("ActivityOptionMatrixDigest").GetString());
        Assert.Equal(JsonValueKind.Null, template.GetProperty("Selections").GetProperty("RA-Q1").ValueKind);
        Assert.Equal(["RA-Q1", "RA-Q2"], declaration.GetProperty("Selections").EnumerateObject().Select(p => p.Name));
    }

    /// <summary>No default, no first-option fallback, no other option, no unverified Arabic, no stale binding.</summary>
    [Theory]
    [InlineData("missing-q1")]
    [InlineData("q1-b")]
    [InlineData("q1-external")]
    [InlineData("q2-unresolved")]
    [InlineData("swapped")]
    [InlineData("parent")]
    [InlineData("authority")]
    [InlineData("execution")]
    [InlineData("unsealed")]
    [InlineData("matrix")]
    public void The_seal_refuses_every_broken_selection(string injection)
    {
        var d = Node("owner-activity-npi-research-interpretation.json");

        switch (injection)
        {
            case "missing-q1": d["Selections"]!["RA-Q1"] = null; break;
            case "q1-b": d["Selections"]!["RA-Q1"] = "RA-Q1-B"; break;
            case "q1-external": d["Selections"]!["RA-Q1"] = "RA-Q1-EXTERNAL"; break;
            case "q2-unresolved": d["Selections"]!["RA-Q2"] = "RA-Q2-UNRESOLVED"; break;
            case "swapped": d["Selections"]!["RA-Q1"] = "RA-Q2-A2"; break;
            case "parent": d["ParentOwnerNpiResearchInterpretationDigest"] = new string('0', 64); break;
            case "authority": d["AuthorityType"] = "QualifiedShariahScholar"; break;
            case "execution": d["ExecutionAuthorized"] = true; break;
            case "unsealed": d["Sealed"] = false; break;
            case "matrix": d["ActivityOptionMatrixDigest"] = new string('1', 64); break;
        }

        Assert.NotEqual(OwnerActivitySealStatus.SealedForOfflineResearch, Seal(E(d)).Status);
    }

    /// <summary>Without the human Arabic verification the selection cannot seal.</summary>
    [Fact]
    public void Unverified_arabic_refuses()
    {
        var result = OwnerActivityNpiResearchSeal.Validate(
            Json("npi-activity-arabic-human-verification-template.json"), null, Json("npi-activity-authority-review-v2.json"),
            Json("owner-activity-npi-research-interpretation.json"), NpiResearchInterpretationTests.InterpretationDigest, MethodologyDigest);

        Assert.Equal(OwnerActivitySealStatus.SelectionNotSealable, result.Status);
    }

    // ---- failure injections ---------------------------------------------------------------------------

    /// <summary>A and B: no permissible state exists, unnamed activity stays Unclassified, and no fourth category can be named.</summary>
    [Fact]
    public void A_B_no_permissible_classification_and_no_extension_of_the_named_list()
    {
        Assert.DoesNotContain(Enum.GetNames<ActivitySourceState>(), n => n.Contains("Permissible", StringComparison.OrdinalIgnoreCase));
        Assert.False(OwnerActivityNpiResearchInterpretation.PermissibleClassificationPossible);
        Assert.Equal(
            [NamedProhibitedActivity.LiquorManufacture, NamedProhibitedActivity.Swine, NamedProhibitedActivity.Riba],
            OwnerActivityNpiResearchInterpretation.NamedCategories);

        Assert.Equal(ActivitySourceState.Unclassified,
            OwnerActivityNpiResearchInterpretation.Classify(Line("x:SoftwareMember"), [Entry("x:SoftwareMember", ActivityTableEntryKind.NotNamedActivity)]));

        // "and the like" cannot be extended: a fourth category value is refused.
        Assert.Throws<DomainRuleViolationException>(() => OwnerActivityNpiResearchInterpretation.Classify(
            Line("x:CasinoMember"), [Entry("x:CasinoMember", ActivityTableEntryKind.NamedCategory, (NamedProhibitedActivity)4)]));
    }

    /// <summary>C: an AI-curated entry is never authority.</summary>
    [Fact]
    public void C_an_ai_label_cannot_become_authority()
    {
        Assert.Throws<DomainRuleViolationException>(() => OwnerActivityNpiResearchInterpretation.Classify(
            Line("x:BeerMember"),
            [Entry("x:BeerMember", ActivityTableEntryKind.NamedCategory, NamedProhibitedActivity.LiquorManufacture, ActivityTableCurator.ArtificialIntelligence)]));
    }

    /// <summary>D: matching is by exact key; a similar or suggestive member name classifies nothing.</summary>
    [Fact]
    public void D_a_fuzzy_member_name_maps_to_nothing()
    {
        var table = new[] { Entry("x:WineMember", ActivityTableEntryKind.NamedCategory, NamedProhibitedActivity.LiquorManufacture) };

        Assert.Equal(ActivitySourceState.Unclassified, OwnerActivityNpiResearchInterpretation.Classify(Line("x:WinesMember"), table));
        Assert.Equal(ActivitySourceState.Unclassified, OwnerActivityNpiResearchInterpretation.Classify(Line("x:wineMember"), table));
        Assert.Equal(ActivitySourceState.Unclassified, OwnerActivityNpiResearchInterpretation.Classify(Line("x:PorkProductsMember"), table));
        Assert.Equal(ActivitySourceState.Unclassified, OwnerActivityNpiResearchInterpretation.Classify(
            Line("x:WineMember") with { PeriodEnd = Period.AddYears(-1) }, table));
    }

    /// <summary>E: a company-level entry (no axis, no member) never attributes a line.</summary>
    [Fact]
    public void E_company_primary_activity_is_not_line_attribution()
    {
        var company = new ActivityTableEntry("0000000001", string.Empty, string.Empty, Period, ActivityTableEntryKind.NamedCategory,
            NamedProhibitedActivity.LiquorManufacture, ActivityTableCurator.ProjectOwnerResearchCuration, "primary activity");

        Assert.Equal(ActivitySourceState.Unclassified, OwnerActivityNpiResearchInterpretation.Classify(Line("x:SegmentAMember"), [company]));
    }

    /// <summary>F: a mixed line is neither whole nor zero.</summary>
    [Fact]
    public void F_a_mixed_line_is_never_counted_whole()
    {
        var members = new[] { Line("x:BeveragesMember", 400m), Line("x:OtherMember", 600m) };
        var table = new[] { Entry("x:BeveragesMember", ActivityTableEntryKind.Mixed), Entry("x:OtherMember", ActivityTableEntryKind.NotNamedActivity) };

        Assert.Equal(ActivitySourceState.Mixed, OwnerActivityNpiResearchInterpretation.Classify(members[0], table));
        Assert.Empty(OwnerActivityNpiResearchInterpretation.NamedAmounts(members, table));
        Assert.Equal(ActivityFamilyState.MixedActivityRevenueUnallocatable, OwnerActivityNpiResearchInterpretation.Family(true, members, table));
    }

    /// <summary>G: riba and interest are one economic source - one contribution, the larger lower bound.</summary>
    [Fact]
    public void G_interest_is_never_counted_twice()
    {
        var named = new Dictionary<NamedProhibitedActivity, decimal> { [NamedProhibitedActivity.Riba] = 80m, [NamedProhibitedActivity.LiquorManufacture] = 30m };

        Assert.Equal(100m, OwnerActivityNpiResearchInterpretation.Contribution(100m, named).InterestAndRiba);
        Assert.Equal(130m, OwnerActivityNpiResearchInterpretation.Contribution(100m, named).Total);
        Assert.Equal(80m, OwnerActivityNpiResearchInterpretation.Contribution(50m, named).InterestAndRiba);
        Assert.Equal(80m, OwnerActivityNpiResearchInterpretation.Contribution(null, named).InterestAndRiba);
        Assert.Equal(100m, OwnerActivityNpiResearchInterpretation.Contribution(100m, new Dictionary<NamedProhibitedActivity, decimal>()).Total);
    }

    /// <summary>H and I: a reconciled breakdown with no named activity, or with no curated entries, never proves zero.</summary>
    [Fact]
    public void H_I_a_reconciled_breakdown_never_establishes_a_zero_residual()
    {
        var members = new[] { Line("x:AMember", 600m), Line("x:BMember", 400m) };
        var curated = new[] { Entry("x:AMember", ActivityTableEntryKind.NotNamedActivity), Entry("x:BMember", ActivityTableEntryKind.NotNamedActivity) };

        Assert.True(OwnerActivityNpiResearchInterpretation.RevenueBreakdownComplete(true, members, curated));
        Assert.Equal(ActivityFamilyState.NoNamedProhibitedActivityEvidenceButResidualUnknown, OwnerActivityNpiResearchInterpretation.Family(true, members, curated));
        Assert.Equal(ActivityFamilyState.ActivityClassificationIncomplete, OwnerActivityNpiResearchInterpretation.Family(true, members, []));

        Assert.False(OwnerActivityNpiResearchInterpretation.RaQ4Executable);
        Assert.False(OwnerActivityNpiResearchInterpretation.ExplicitZeroActivityResidualPossible);
        Assert.False(OwnerActivityNpiResearchInterpretation.ActivityFamilyComplete);
        Assert.DoesNotContain(Enum.GetNames<ActivityFamilyState>(), n => n.Contains("Zero", StringComparison.OrdinalIgnoreCase) || n == "Complete");
    }

    /// <summary>J: an explicitly curated residual or unallocated member makes the breakdown incomplete; unreconciled does too.</summary>
    [Fact]
    public void J_an_explicit_residual_partition_fails_completeness()
    {
        var members = new[] { Line("x:AMember", 600m), Line("x:BMember", 400m) };
        var table = new[] { Entry("x:AMember", ActivityTableEntryKind.NotNamedActivity), Entry("x:BMember", ActivityTableEntryKind.ResidualOrUnallocated) };

        Assert.False(OwnerActivityNpiResearchInterpretation.RevenueBreakdownComplete(true, members, table));
        Assert.Equal(ActivityFamilyState.RevenueBreakdownIncomplete, OwnerActivityNpiResearchInterpretation.Family(true, members, table));

        var curated = new[] { Entry("x:AMember", ActivityTableEntryKind.NotNamedActivity), Entry("x:BMember", ActivityTableEntryKind.NotNamedActivity) };
        Assert.False(OwnerActivityNpiResearchInterpretation.RevenueBreakdownComplete(false, members, curated));
    }

    /// <summary>K: a label that reads residual decides nothing; only the curated kind does.</summary>
    [Fact]
    public void K_residual_is_never_detected_from_a_label()
    {
        var members = new[] { Line("x:AMember", 600m), Line("x:UnallocatedCorporateAndOtherMember", 400m) };
        var table = new[] { Entry("x:AMember", ActivityTableEntryKind.NotNamedActivity), Entry("x:UnallocatedCorporateAndOtherMember", ActivityTableEntryKind.NotNamedActivity) };

        Assert.True(OwnerActivityNpiResearchInterpretation.RevenueBreakdownComplete(true, members, table));
    }

    /// <summary>Positive evidence: an exactly curated named member with an explicit amount is established, as a lower bound only.</summary>
    [Fact]
    public void A_curated_named_member_is_positive_evidence_and_only_a_lower_bound()
    {
        var members = new[] { Line("x:SpiritsMember", 250m), Line("x:OtherMember", 750m) };
        var table = new[]
        {
            Entry("x:SpiritsMember", ActivityTableEntryKind.NamedCategory, NamedProhibitedActivity.LiquorManufacture),
            Entry("x:OtherMember", ActivityTableEntryKind.NotNamedActivity),
        };

        Assert.Equal(ActivitySourceState.ProhibitedNamedCategory, OwnerActivityNpiResearchInterpretation.Classify(members[0], table));
        Assert.Equal(250m, OwnerActivityNpiResearchInterpretation.NamedAmounts(members, table)[NamedProhibitedActivity.LiquorManufacture]);
        Assert.Equal(ActivityFamilyState.KnownPositiveProhibitedActivityRevenue, OwnerActivityNpiResearchInterpretation.Family(true, members, table));
        Assert.Equal(ClassificationAuthorityKind.SealedOwnerResearchInterpretation, OwnerActivityNpiResearchInterpretation.ClassificationAuthority);

        var conflict = table.Append(Entry("x:SpiritsMember", ActivityTableEntryKind.NotNamedActivity)).ToList();
        Assert.Equal(ActivityFamilyState.Conflict, OwnerActivityNpiResearchInterpretation.Family(true, members, conflict));
    }

    /// <summary>L: RA-Q4 cannot be enabled - RA-Q1-B is not representable here, and every RA-Q4 flag is a static false.</summary>
    [Fact]
    public void L_ra_q4_cannot_be_enabled_under_a2()
    {
        Assert.Throws<DomainRuleViolationException>(() => OwnerActivityNpiResearchInterpretation.Create(
            MethodologyDigest, new string('a', 64), new string('b', 64), new string('c', 64),
            new Dictionary<string, string?> { ["RA-Q1"] = "RA-Q1-B", ["RA-Q2"] = "RA-Q2-A2" }, 1));

        foreach (var name in new[] { nameof(OwnerActivityNpiResearchInterpretation.RaQ4Executable), nameof(OwnerActivityNpiResearchInterpretation.ExplicitZeroActivityResidualPossible), nameof(OwnerActivityNpiResearchInterpretation.PermissibleClassificationPossible) })
        {
            var property = typeof(OwnerActivityNpiResearchInterpretation).GetProperty(name)!;
            Assert.False(property.CanWrite);
            Assert.True(property.GetMethod!.IsStatic);
            Assert.False((bool)property.GetValue(null)!);
        }
    }

    /// <summary>N: no ownership authority exists or is created; RA-Q3 still has no owner option.</summary>
    [Fact]
    public void N_no_ownership_authority_is_created()
    {
        Assert.Null(NpiResidualCompleteness.OwnershipAssetAuthority);
        Assert.Equal("ExternalQualifiedReviewRequired", Json("owner-activity-npi-research-interpretation.json").GetProperty("OwnershipFamily").GetString());
        Assert.DoesNotContain(Json("npi-residual-authority-review.json").GetProperty("Options").EnumerateArray(),
            o => o.GetProperty("Question").GetString() == "RA-Q3" && o.GetProperty("Resolution").GetString() == "OwnerResearchChoice");
        Assert.Equal(NpiResidualHandoffTests.PackageDigest, NpiOwnershipExternalReview.PackageDigest(
            Json("npi-ownership-external-review-package.json"), Json("reviewer-ownership-income-decision-template.json")));
        Assert.True(NpiOwnershipExternalReview.TemplateIsNeutral(Json("reviewer-ownership-income-decision-template.json")));
    }

    /// <summary>O: the declaration records V2 exactly as sealed, and the V2 evaluator is untouched by this selection.</summary>
    [Fact]
    public void O_rule344_v2_is_preserved()
    {
        var v2 = Json("owner-activity-npi-research-interpretation.json").GetProperty("RuleThreeFourFourResearchV2");

        Assert.Equal(NpiResidualAuthorityBulkTests.ResultV2Digest, v2.GetProperty("ResultDigest").GetString());
        Assert.Equal(0, v2.GetProperty("Pass").GetInt32());
        Assert.Equal(55, v2.GetProperty("Fail").GetInt32());
        Assert.Equal(4525, v2.GetProperty("Refused").GetInt32());
        Assert.Null(NpiResidualCompleteness.ActivityRevenueSourceAuthority);
        Assert.Equal("8185850e3093063273e33ff2cb69da03154acef21e4bf0c75711d5c4731c482a", NpiResidualCompleteness.CompletenessDefinitionDigest);
    }

    /// <summary>P and the execution flags: nothing here authorises execution, and the curated table does not yet exist.</summary>
    [Fact]
    public void P_execution_stays_blocked_and_no_table_is_invented()
    {
        Assert.False(OwnerActivityNpiResearchInterpretation.ExecutionAuthorized);
        Assert.False(OwnerActivityNpiResearchInterpretation.PaperTradingAuthorized);
        Assert.False(OwnerActivityNpiResearchInterpretation.LiveTradingAuthorized);
        Assert.True(OwnerActivityNpiResearchInterpretation.ExternalQualifiedReviewRequiredForExecution);
        Assert.Equal(ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation, OwnerActivityNpiResearchInterpretation.AuthorityType);
        Assert.False(File.Exists(Path("owner-research-activity-taxonomy.json")));
        Assert.Equal(0, Json("owner-activity-npi-research-interpretation.json").GetProperty("CuratedMemberTable").GetProperty("Entries").GetInt32());
    }
}
