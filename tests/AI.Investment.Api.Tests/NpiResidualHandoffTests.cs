using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-B: the activity Arabic verification gate (Track A), the ownership external-review
/// package and reviewer contract (Track B), and the privacy blocker. Failure injections A-P.
/// </summary>
public sealed partial class NpiResidualHandoffTests
{
    internal const string PackageDigest = "75d25e5a338a8ffb1e63bc24d6f31a9a0b29a4547f260bc8dc14bda6fdb4c2bc";

    private static readonly string[] ActivityClauses = ["2/1", "3/4/1"];

    private static readonly string[] OwnershipCategories = ["A", "B", "C", "D", "E", "F", "G"];

    private static readonly string[] ProseFields = ["Purpose", "Question", "ConditionalRule", "EvidenceTypeNote"];

    private static readonly string[] NonNeutralWords =
        ["coverage", "unlock", "conservative", "more companies", "pass", "fail", "return", "ranking", "recommended", "preferred"];

    [GeneratedRegex(@"\b\d{10}\b")]
    private static partial Regex Cik();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    private static string Path(string name) => Universe.RepositoryPath("declarations", "shariah-review", name);

    private static JsonElement Json(string name) => JsonDocument.Parse(File.ReadAllText(Path(name))).RootElement;

    private static JsonObject Node(string name) => JsonNode.Parse(File.ReadAllText(Path(name)))!.AsObject();

    private static JsonElement E(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement;

    private static JsonElement Package() => Json("npi-ownership-external-review-package.json");

    /// <summary>A synthetic, fully answered decision. Test data only; no reviewer has answered.</summary>
    private static JsonObject Answered(string authority = "ShariahBoard")
    {
        var decision = Node("reviewer-ownership-income-decision-template.json");
        decision["Reviewer"]!["AuthorityType"] = authority;
        decision["Reviewer"]!["AuthorityReference"] = "mandate-ref";
        decision["Reviewer"]!["RulingArtifactReference"] = "ruling-ref";
        decision["Basis"] = "SS21 3/4/4";

        foreach (var id in OwnershipCategories)
        {
            decision["CategoryDecisions"]![id]!["Decision"] = "Unresolved";
        }

        decision["ZeroEvidenceRule"] = "rule text";
        decision["CompletenessRule"] = "rule text";

        return decision;
    }

    // ---- Track A -------------------------------------------------------------------------------------

    /// <summary>The activity template covers 2/1 and 3/4/1, bound to the SS21-AR source and page renders, and is neutral.</summary>
    [Fact]
    public void Activity_template_is_bound_and_neutral()
    {
        var template = Json("npi-activity-arabic-human-verification-template.json");
        var review = Json("npi-official-source-review.json");

        Assert.Equal(ActivityClauses, template.GetProperty("Clauses").EnumerateArray().Select(c => c.GetProperty("Clause").GetString()));
        Assert.Equal(
            review.GetProperty("SourceManifest").EnumerateArray().Single(s => s.GetProperty("Id").GetString() == "SS21-AR").GetProperty("Sha256").GetString(),
            template.GetProperty("Source").GetProperty("Sha256").GetString());

        // The page renders are the same deterministic renderer's output as SHAR-REVIEW-NPI's page 8.
        Assert.Equal(review.GetProperty("ArabicPageImages").GetProperty("Pages").GetProperty("8").GetString(),
            template.GetProperty("Clauses")[1].GetProperty("PageImageSha256").GetString());

        Assert.Equal(JsonValueKind.Null, template.GetProperty("Verifier").GetProperty("Role").ValueKind);
        Assert.All(template.GetProperty("Clauses").EnumerateArray(), c =>
        {
            Assert.Equal(JsonValueKind.Null, c.GetProperty("Status").ValueKind);
            Assert.Equal(JsonValueKind.Null, c.GetProperty("VerifiedArabic").ValueKind);
        });
    }

    /// <summary>A and B: no verification, or either clause unverified, cannot seal an activity taxonomy.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("2/1")]
    [InlineData("3/4/1")]
    public void A_B_unverified_activity_text_cannot_seal_a_taxonomy(string? unverified)
    {
        var template = Json("npi-activity-arabic-human-verification-template.json");

        if (unverified is null)
        {
            Assert.False(NpiResidualAuthorityReview.ActivityTaxonomySealable(template, null));
            return;
        }

        var record = Node("npi-activity-arabic-human-verification-template.json");
        record["Verifier"]!["Role"] = "ProjectOwnerArabicVerification";

        foreach (var clause in record["Clauses"]!.AsArray())
        {
            clause!["Status"] = clause["Clause"]!.GetValue<string>() == unverified ? null : "VERIFIED";
            clause["VerifiedArabic"] = clause["ClaudeTranscription"]!.GetValue<string>();
        }

        Assert.False(NpiResidualAuthorityReview.ActivityTaxonomySealable(template, E(record)));
    }

    /// <summary>
    /// Repository state: the activity verification record now exists (SHAR-REVIEW-NPI-B-R), but no
    /// RA-Q1/RA-Q2 selection or taxonomy exists.
    /// </summary>
    [Fact]
    public void No_activity_selection_or_taxonomy_exists_without_verification()
    {
        Assert.True(NpiResidualAuthorityReview.ActivityTaxonomySealable(
            Json("npi-activity-arabic-human-verification-template.json"), Json("npi-activity-arabic-human-verification.json")));
        Assert.False(File.Exists(Path("owner-residual-npi-selection.json")));
        Assert.False(File.Exists(Path("owner-research-activity-taxonomy.json")));
        Assert.Null(NpiResidualCompleteness.ActivityRevenueSourceAuthority);
    }

    /// <summary>C and D: RA-Q1 and RA-Q2 have no default - the owner template leaves both unanswered.</summary>
    [Fact]
    public void C_D_no_default_for_ra_q1_or_ra_q2()
    {
        var problems = NpiResidualAuthorityReview.SelectionProblems(
            Json("npi-residual-authority-review.json"), Json("owner-residual-npi-selection-template.json").GetProperty("Selections"));

        Assert.Contains("RA-Q1: no selection", problems);
        Assert.Contains("RA-Q2: no selection", problems);
    }

    /// <summary>E, F and G: no name, AI or unreconciled breakdown can classify a segment or produce an explicit zero.</summary>
    [Fact]
    public void E_F_G_no_segment_classification_or_explicit_zero()
    {
        var date = new DateOnly(2023, 12, 31);
        var filed = new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        RevenueDisaggregationFact F(string? axis, string? member, decimal amount) =>
            new("a", filed, date.AddDays(-364), date, "Revenues", axis, member, amount, "USD", 0);

        var unreconciled = RevenueDisaggregationReader.Assess(
            [F(null, null, 1000m), F("ProductOrServiceAxis", "x:HalalMember", 500m), F("ProductOrServiceAxis", "x:OtherMember", 400m)],
            date, filed.AddDays(10));

        Assert.False(unreconciled.ExhaustiveActivityDisaggregation);
        Assert.False(unreconciled.ActivityClassifiable);
        Assert.False(unreconciled.PotentialExplicitZeroActivityResidual);
    }

    // ---- Track B -------------------------------------------------------------------------------------

    /// <summary>The package digest is pinned and invariant to key and array order.</summary>
    [Fact]
    public void Package_digest_is_pinned_and_order_invariant()
    {
        var template = Json("reviewer-ownership-income-decision-template.json");

        Assert.Equal(PackageDigest, NpiOwnershipExternalReview.PackageDigest(Package(), template));

        var reordered = Node("npi-ownership-external-review-package.json");

        foreach (var key in new[] { "SourceClauses", "Categories", "FurtherQuestions", "EvidenceTypeAppendix" })
        {
            reordered[key] = new JsonArray([.. reordered[key]!.AsArray().Select(n => n!.DeepClone()).Reverse()]);
        }

        var shuffled = new JsonObject(reordered.Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, kv.Value?.DeepClone())).Reverse());

        Assert.Equal(PackageDigest, NpiOwnershipExternalReview.PackageDigest(E(shuffled), template));
    }

    /// <summary>The package carries the human-verified Arabic of 3/4/4, 3/4/6, 3/4/6/1 and 3/4/6/4, exactly.</summary>
    [Fact]
    public void Package_quotes_the_human_verified_arabic()
    {
        var verified = Json("npi-arabic-human-verification.json").GetProperty("Clauses").EnumerateArray()
            .ToDictionary(c => c.GetProperty("Clause").GetString()!, c => c.GetProperty("VerifiedArabic").GetString()!);
        var clauses = Package().GetProperty("SourceClauses").EnumerateArray().ToList();

        Assert.Equal(["3/4/4", "3/4/6", "3/4/6/1", "3/4/6/4"], clauses.Select(c => c.GetProperty("Clause").GetString()));
        Assert.All(clauses, c =>
        {
            Assert.Equal(verified[c.GetProperty("Clause").GetString()!], c.GetProperty("VerifiedArabic").GetString());
            Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("ApprovedEnglish").GetString()));
        });
    }

    /// <summary>
    /// Neutrality: no company identity, no result, no preference, no coverage language, and every
    /// category A-G plus questions H, I, J and Z is asked.
    /// </summary>
    [Fact]
    public void Package_is_neutral_and_complete()
    {
        var package = Package();
        var text = package.GetRawText() + Json("reviewer-ownership-income-decision-template.json").GetRawText();
        var prose = string.Join(" ", ProseFields.Select(k => package.GetProperty(k).GetString())
            .Concat(package.GetProperty("Categories").EnumerateArray().Select(c => c.GetProperty("Text").GetString()))
            .Concat(package.GetProperty("FurtherQuestions").EnumerateArray().Select(c => c.GetProperty("Text").GetString()))
            .Concat(package.GetProperty("EvidenceTypeAppendix").EnumerateArray().Select(c => c.GetProperty("Type").GetString()))
            .Concat(package.GetProperty("PlatformContext").EnumerateArray().Select(c => c.GetString())));

        Assert.All(NonNeutralWords, w => Assert.DoesNotMatch(@"\b" + Regex.Escape(w) + @"\b", prose.ToLowerInvariant()));
        Assert.DoesNotMatch(Cik(), text);
        Assert.DoesNotMatch(Email(), text);

        Assert.Equal(OwnershipCategories, package.GetProperty("Categories").EnumerateArray().Select(c => c.GetProperty("Id").GetString()));
        Assert.Equal(["H", "I", "J", "Z"], package.GetProperty("FurtherQuestions").EnumerateArray().Select(c => c.GetProperty("Id").GetString()));
        Assert.Equal(NpiOwnershipExternalReview.AllowedDecisions, package.GetProperty("AllowedCategoryDecisions").EnumerateArray().Select(v => v.GetString()));
    }

    /// <summary>The package's authority contract is exactly the existing ShariahReviewAuthority contract.</summary>
    [Fact]
    public void Authority_contract_matches_the_domain()
    {
        var contract = Package().GetProperty("AuthorityContract");
        var permitted = contract.GetProperty("Permitted").EnumerateArray().Select(v => v.GetString()!).ToList();
        var refused = contract.GetProperty("Refused").EnumerateArray().Select(v => v.GetString()!).ToList();

        Assert.Equal(
            Enum.GetValues<ShariahAuthorityType>().Where(ShariahReviewAuthority.MayIssueRulings).Select(t => t.ToString()).Order(StringComparer.Ordinal),
            permitted.Order(StringComparer.Ordinal));
        Assert.Equal(
            Enum.GetValues<ShariahAuthorityType>().Where(t => t != ShariahAuthorityType.Unstated && !ShariahReviewAuthority.MayIssueRulings(t)).Select(t => t.ToString()).Order(StringComparer.Ordinal),
            refused.Order(StringComparer.Ordinal));
    }

    /// <summary>J: the reviewer template preselects nothing, and as submitted it is not a decision.</summary>
    [Fact]
    public void J_reviewer_template_preselects_nothing()
    {
        var template = Json("reviewer-ownership-income-decision-template.json");

        Assert.True(NpiOwnershipExternalReview.TemplateIsNeutral(template));

        var result = NpiOwnershipExternalReview.ValidateDecision(Package(), template);
        Assert.Equal(OwnershipDecisionStatus.NoDecision, result.Status);
        Assert.False(result.OwnershipCompletenessExecutable);

        var preselected = Node("reviewer-ownership-income-decision-template.json");
        preselected["CategoryDecisions"]!["A"]!["Decision"] = "Included";
        Assert.False(NpiOwnershipExternalReview.TemplateIsNeutral(E(preselected)));
    }

    /// <summary>K: a missing zero or completeness answer stays unresolved, and completeness is not executable.</summary>
    [Fact]
    public void K_missing_zero_rule_remains_unresolved()
    {
        var decision = Answered();

        foreach (var id in OwnershipCategories)
        {
            decision["CategoryDecisions"]![id]!["Decision"] = "Excluded";
        }

        decision["ZeroEvidenceRule"] = null;

        var result = NpiOwnershipExternalReview.ValidateDecision(Package(), E(decision));

        Assert.Equal(OwnershipDecisionStatus.Recorded, result.Status);
        Assert.False(result.ZeroRuleResolved);
        Assert.False(result.OwnershipCompletenessExecutable);

        decision["ZeroEvidenceRule"] = "rule text";
        Assert.True(NpiOwnershipExternalReview.ValidateDecision(Package(), E(decision)).OwnershipCompletenessExecutable);

        var partial = Answered();
        partial["CategoryDecisions"]!["C"]!["Decision"] = null;
        var partialResult = NpiOwnershipExternalReview.ValidateDecision(Package(), E(partial));
        Assert.Equal("Unresolved", partialResult.CategoryDecisions["C"]);
        Assert.False(partialResult.OwnershipCompletenessExecutable);
    }

    /// <summary>H and L: an owner preference, a developer, an AI, an anonymous source or a commercial screener is refused.</summary>
    [Theory]
    [InlineData("UserPreferenceOnly")]
    [InlineData("Developer")]
    [InlineData("ArtificialIntelligence")]
    [InlineData("Anonymous")]
    [InlineData("CommercialScreener")]
    [InlineData("ProjectOwner")]
    [InlineData("")]
    public void H_L_non_qualified_authority_is_refused(string authority)
    {
        Assert.Equal(OwnershipDecisionStatus.AuthorityRefused, NpiOwnershipExternalReview.ValidateDecision(Package(), E(Answered(authority))).Status);
    }

    /// <summary>Every permitted authority type is accepted when its references are present.</summary>
    [Theory]
    [InlineData("QualifiedShariahScholar")]
    [InlineData("ShariahAdvisoryFirm")]
    [InlineData("ShariahBoard")]
    [InlineData("OfficialAAOIFIInterpretationAuthority")]
    public void Qualified_authorities_are_recorded(string authority)
    {
        Assert.Equal(OwnershipDecisionStatus.Recorded, NpiOwnershipExternalReview.ValidateDecision(Package(), E(Answered(authority))).Status);

        var unreferenced = Answered(authority);
        unreferenced["Reviewer"]!["RulingArtifactReference"] = null;
        Assert.Equal(OwnershipDecisionStatus.AuthorityRefused, NpiOwnershipExternalReview.ValidateDecision(Package(), E(unreferenced)).Status);
    }

    /// <summary>I: unresolved 3/4/3 cannot be the basis; another clause or methodology is out of scope; RA-Q3 has no owner option.</summary>
    [Fact]
    public void I_three_four_three_and_other_scopes_are_refused()
    {
        var basis = Answered();
        basis["Basis"] = "SS21 3/4/3 interest-bearing securities";
        Assert.Equal(OwnershipDecisionStatus.ScopeRefused, NpiOwnershipExternalReview.ValidateDecision(Package(), E(basis)).Status);

        var clause = Answered();
        clause["Clause"] = "3/4/2";
        Assert.Equal(OwnershipDecisionStatus.ScopeRefused, NpiOwnershipExternalReview.ValidateDecision(Package(), E(clause)).Status);

        Assert.DoesNotContain(Json("npi-residual-authority-review.json").GetProperty("Options").EnumerateArray(),
            o => o.GetProperty("Question").GetString() == "RA-Q3" && o.GetProperty("Resolution").GetString() == "OwnerResearchChoice");
        Assert.Null(NpiResidualCompleteness.OwnershipAssetAuthority);
    }

    /// <summary>A Conditional without condition text, or an unknown decision value, is malformed.</summary>
    [Fact]
    public void Malformed_decisions_are_refused()
    {
        var conditional = Answered();
        conditional["CategoryDecisions"]!["B"]!["Decision"] = "Conditional";
        Assert.Equal(OwnershipDecisionStatus.Malformed, NpiOwnershipExternalReview.ValidateDecision(Package(), E(conditional)).Status);

        conditional["CategoryDecisions"]!["B"]!["ConditionText"] = "stated condition";
        Assert.Equal(OwnershipDecisionStatus.Recorded, NpiOwnershipExternalReview.ValidateDecision(Package(), E(conditional)).Status);

        var unknown = Answered();
        unknown["CategoryDecisions"]!["D"]!["Decision"] = "Probably";
        Assert.Equal(OwnershipDecisionStatus.Malformed, NpiOwnershipExternalReview.ValidateDecision(Package(), E(unknown)).Status);
    }

    // ---- privacy blocker and execution -----------------------------------------------------------------

    /// <summary>The external-HTTP contact blocker is tracked, and it stores no personal value.</summary>
    [Fact]
    public void Personal_contact_blocker_is_tracked_without_the_value()
    {
        var path = Universe.RepositoryPath("declarations", "operational-blocker-external-http-contact.json");
        var blocker = JsonDocument.Parse(File.ReadAllText(path)).RootElement;

        Assert.Equal("ExternalHttpPersonalContactConfiguration", blocker.GetProperty("Id").GetString());
        // PAPER-REAL-READINESS-1: resolved in code (ProjectContactPolicy); the non-personal deployment value is still required.
        Assert.Equal("ENGINEERING_RESOLVED_DEPLOYMENT_VALUE_REQUIRED", blocker.GetProperty("Status").GetString());
        Assert.False(blocker.GetProperty("ProviderNetworkEnabled").GetBoolean());
        Assert.False(blocker.GetProperty("PersonalValueStoredHere").GetBoolean());
        Assert.DoesNotMatch(Email(), File.ReadAllText(path));
    }

    /// <summary>P: nothing in this stage enables execution or creates a revenue-source authority.</summary>
    [Fact]
    public void P_execution_stays_blocked()
    {
        Assert.False(OwnerNpiResearchInterpretation.ExecutionAuthorized);
        Assert.False(OwnerNpiResearchInterpretation.PaperTradingAuthorized);
        Assert.False(OwnerNpiResearchInterpretation.LiveTradingAuthorized);
        Assert.False(NpiSealResult.Rule344ExecutionPolicyReady);
        Assert.False(Json("npi-residual-authority-review.json").GetProperty("RevenueSourceClassificationAuthority").GetProperty("Created").GetBoolean());
    }
}
