using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-B-R: the human verification of the Arabic of SS21 2/1 and 3/4/1, and the RA-Q1 and
/// RA-Q2 options re-derived from it. Nothing is selected; the verification is not a Shari'ah ruling.
/// </summary>
public sealed class NpiActivityRederivationTests
{
    internal const string VerificationDigest = "b6306dbb27a128f0497b1891b112009ce0f4dd203f40067a75daeea4c7dac73c";

    internal const string MatrixDigest = "0d7068e2eef7616878251b182171dd6216062c52e4a40176121e72c23a3bf1d1";

    private static readonly string[] NonNeutralWords =
        ["coverage", "unlock", "conservative", "more companies", "pass", "fail", "return", "ranking", "recommended", "preferred", "best"];

    private static readonly string[] OptionProseFields = ["Semantics", "Requires", "Refuses", "Consequence"];

    private static readonly string[] BindingFields = ["Clause", "PageImageSha256", "CropImage", "CropImageSha256", "ClaudeTranscription"];

    private static readonly string[] ReviewArrays = ["Options", "ClassificationStates", "RefusedPrinciples", "Findings", "Questions", "VerifiedClauses"];

    private static string Path(string name) => Universe.RepositoryPath("declarations", "shariah-review", name);

    private static JsonElement Json(string name) => JsonDocument.Parse(File.ReadAllText(Path(name))).RootElement;

    private static JsonObject Node(string name) => JsonNode.Parse(File.ReadAllText(Path(name)))!.AsObject();

    private static JsonElement E(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement;

    private static JsonElement Template() => Json("npi-activity-arabic-human-verification-template.json");

    private static JsonElement Verification() => Json("npi-activity-arabic-human-verification.json");

    private static JsonElement Review() => Json("npi-activity-authority-review-v2.json");

    private static IEnumerable<JsonElement> Options(string question) =>
        Review().GetProperty("Options").EnumerateArray().Where(o => o.GetProperty("Question").GetString() == question);

    private static JsonElement Option(string id) => Review().GetProperty("Options").EnumerateArray().Single(o => o.GetProperty("Id").GetString() == id);

    /// <summary>The owner's verification of both clauses validates as transcribed, by a permitted text-verifier role.</summary>
    [Fact]
    public void Activity_arabic_is_verified_as_transcribed()
    {
        var result = NpiArabicHumanVerification.Validate(Template(), Verification());

        Assert.Equal(NpiArabicVerificationStatus.VerifiedAsTranscribed, result.Status);
        Assert.Empty(result.CorrectedClauses);
        Assert.Equal("ProjectOwnerArabicVerification", Verification().GetProperty("Verifier").GetProperty("Role").GetString());
        Assert.True(NpiResidualAuthorityReview.ActivityTaxonomySealable(Template(), Verification()));
        Assert.Equal(VerificationDigest, NpiArabicHumanVerification.Digest(Verification()));
    }

    /// <summary>The record carries every page and crop binding of the packet template unchanged.</summary>
    [Fact]
    public void Verification_is_bound_to_the_packet()
    {
        var expected = Template().GetProperty("Clauses").EnumerateArray().ToList();
        var given = Verification().GetProperty("Clauses").EnumerateArray().ToList();

        Assert.Equal(expected.Count, given.Count);

        foreach (var (e, g) in expected.Zip(given))
        {
            foreach (var key in BindingFields)
            {
                Assert.Equal(e.GetProperty(key).GetString(), g.GetProperty(key).GetString());
            }

            Assert.Equal(e.GetProperty("PdfPage").GetInt32(), g.GetProperty("PdfPage").GetInt32());
            Assert.Equal(e.GetProperty("PrintedPage").GetInt32(), g.GetProperty("PrintedPage").GetInt32());
        }
    }

    /// <summary>A qualified-scholar role, or no role, is not a text verifier: the record verifies text, not a ruling.</summary>
    [Theory]
    [InlineData("QualifiedShariahScholar")]
    [InlineData("ArtificialIntelligence")]
    [InlineData("")]
    public void Text_verification_is_not_a_ruling_role(string role)
    {
        var record = Node("npi-activity-arabic-human-verification.json");
        record["Verifier"]!["Role"] = role;

        Assert.Equal(NpiArabicVerificationStatus.VerifierRoleNotPermitted, NpiArabicHumanVerification.Validate(Template(), E(record)).Status);
        Assert.False(Review().GetProperty("Flags").GetProperty("TextVerificationIsShariahRuling").GetBoolean());
    }

    /// <summary>The review inherits NPI-A unchanged and is bound to this verification.</summary>
    [Fact]
    public void Review_is_bound_to_npi_a_and_the_verification()
    {
        var inherited = Review().GetProperty("Inherited");
        var parent = Json("npi-residual-authority-review.json");

        Assert.Equal(NpiResidualAuthorityReview.ReviewDigest(parent), inherited.GetProperty("ResidualNpiAuthorityReviewDigest").GetString());
        Assert.Equal(NpiResidualAuthorityReview.OptionMatrixDigest(parent), inherited.GetProperty("ResidualNpiOptionMatrixDigest").GetString());
        Assert.Equal(VerificationDigest, inherited.GetProperty("ActivityArabicHumanVerificationDigest").GetString());
        Assert.False(inherited.GetProperty("Modified").GetBoolean());
    }

    /// <summary>The review quotes the verified Arabic exactly, and every finding's quote occurs in it.</summary>
    [Fact]
    public void Review_quotes_only_verified_arabic()
    {
        var verified = Verification().GetProperty("Clauses").EnumerateArray()
            .ToDictionary(c => c.GetProperty("Clause").GetString()!, c => c.GetProperty("VerifiedArabic").GetString()!);
        var clauses = Review().GetProperty("VerifiedClauses").EnumerateArray().ToList();

        Assert.Equal(["2/1", "3/4/1"], clauses.Select(c => c.GetProperty("Clause").GetString()));
        Assert.All(clauses, c => Assert.Equal(verified[c.GetProperty("Clause").GetString()!], c.GetProperty("VerifiedArabic").GetString()));

        var all = string.Join("\n", verified.Values);
        Assert.All(Review().GetProperty("Findings").EnumerateArray().Where(f => f.GetProperty("Source").GetString()!.StartsWith("SS21-AR", StringComparison.Ordinal)),
            f => Assert.Contains(f.GetProperty("Quote").GetString()!, all, StringComparison.Ordinal));
    }

    /// <summary>The named prohibited categories of RA-Q1-A2 are each quoted from the verified Arabic, and there are exactly three.</summary>
    [Fact]
    public void Named_categories_come_from_the_verified_text()
    {
        var all = string.Join("\n", Verification().GetProperty("Clauses").EnumerateArray().Select(c => c.GetProperty("VerifiedArabic").GetString()));
        var semantics = Option("RA-Q1-A2").GetProperty("Semantics").GetString()!;
        var categories = Regex.Matches(semantics, @"ACT-[A-Z-]+[A-Z]").Select(m => m.Value).Distinct().ToList();
        var quotes = Regex.Matches(semantics, "«([^»]+)»").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(["ACT-LIQUOR-MANUFACTURE", "ACT-SWINE", "ACT-RIBA"], categories);
        Assert.NotEmpty(quotes);
        Assert.All(quotes, q => Assert.Contains(q, all, StringComparison.Ordinal));
    }

    /// <summary>
    /// The open lists («مثل», «ونحوه») are refused as enumerations: "not listed implies permissible" is
    /// refused, and the text-only option supplies no permissibility, so it cannot reach a zero residual.
    /// </summary>
    [Fact]
    public void Open_lists_are_never_read_as_permissibility()
    {
        var refused = Review().GetProperty("RefusedPrinciples").EnumerateArray().Select(p => p.GetProperty("Id").GetString()).ToList();

        Assert.Contains("NotListedImpliesPermissible", refused);
        Assert.Contains("NameOrLabelMatching", refused);
        Assert.Contains("ModelClassification", refused);
        Assert.Contains("AnalogicalExtension", refused);

        Assert.False(NpiActivityAuthorityReview.SuppliesPermissibility(Option("RA-Q1-A2")));
        Assert.False(NpiActivityAuthorityReview.SuppliesPermissibility(Option("RA-Q1-UNRESOLVED")));
        Assert.True(NpiActivityAuthorityReview.SuppliesPermissibility(Option("RA-Q1-B")));
        Assert.True(NpiActivityAuthorityReview.SuppliesPermissibility(Option("RA-Q1-EXTERNAL")));

        // RA-Q1-B relies on no text for permissibility, and says so.
        Assert.Contains("supplies no basis for the permissibility", Option("RA-Q1-B").GetProperty("Semantics").GetString(), StringComparison.Ordinal);
    }

    /// <summary>Every RA-Q1 option that carries a taxonomy has the Unclassified, Mixed and residual states.</summary>
    [Fact]
    public void Taxonomy_options_carry_the_required_states()
    {
        foreach (var option in Options("RA-Q1").Where(o => o.GetProperty("Resolution").GetString() != "Unresolved"))
        {
            var states = option.GetProperty("States").EnumerateArray().Select(s => s.GetString()).ToList();
            Assert.All(NpiActivityAuthorityReview.RequiredStates, s => Assert.Contains(s, states));
        }

        var defined = Review().GetProperty("ClassificationStates").EnumerateArray().Select(s => s.GetProperty("Id").GetString()).ToHashSet();
        Assert.All(Options("RA-Q1").SelectMany(o => o.GetProperty("States").EnumerateArray()), s => Assert.Contains(s.GetString(), defined));
    }

    /// <summary>RA-Q2-A2 refuses a residual or unallocated member; the superseded RA-Q1-A and RA-Q2-A are no longer offered.</summary>
    [Fact]
    public void Superseded_options_are_withdrawn_and_q2_refuses_unallocated_members()
    {
        var ids = Review().GetProperty("Options").EnumerateArray().Select(o => o.GetProperty("Id").GetString()).ToList();
        var withdrawn = Review().GetProperty("WithdrawnOptions").EnumerateArray().Select(o => o.GetProperty("Id").GetString()).ToList();

        Assert.Equal(["RA-Q1-A", "RA-Q2-A"], withdrawn);
        Assert.DoesNotContain("RA-Q1-A", ids);
        Assert.DoesNotContain("RA-Q2-A", ids);
        Assert.Equal(["RA-Q1-A2", "RA-Q1-B", "RA-Q1-EXTERNAL", "RA-Q1-UNRESOLVED"], Options("RA-Q1").Select(o => o.GetProperty("Id").GetString()));
        Assert.Equal(["RA-Q2-A2", "RA-Q2-UNRESOLVED"], Options("RA-Q2").Select(o => o.GetProperty("Id").GetString()));
        Assert.Contains("ResidualOrUnallocated member", Option("RA-Q2-A2").GetProperty("Refuses").GetString(), StringComparison.Ordinal);
        Assert.Contains("no member identified as residual or unallocated from its name", Option("RA-Q2-A2").GetProperty("Semantics").GetString(), StringComparison.Ordinal);
    }

    /// <summary>The option matrix digest is pinned and invariant to declaration order.</summary>
    [Fact]
    public void Matrix_digest_is_pinned_and_order_invariant()
    {
        Assert.Equal(MatrixDigest, NpiActivityAuthorityReview.OptionMatrixDigest(Review()));

        var reordered = Node("npi-activity-authority-review-v2.json");

        foreach (var key in ReviewArrays)
        {
            reordered[key] = new JsonArray([.. reordered[key]!.AsArray().Select(n => n!.DeepClone()).Reverse()]);
        }

        Assert.Equal(MatrixDigest, NpiActivityAuthorityReview.OptionMatrixDigest(E(reordered)));

        var edited = Node("npi-activity-authority-review-v2.json");
        edited["Options"]![0]!["Refuses"] = "nothing";
        Assert.NotEqual(MatrixDigest, NpiActivityAuthorityReview.OptionMatrixDigest(E(edited)));
    }

    /// <summary>The owner template is bound to the verification and the matrix, and selects nothing; no default exists.</summary>
    [Fact]
    public void Selection_template_is_bound_and_neutral()
    {
        var template = Json("owner-activity-npi-selection-template.json");

        Assert.Equal(VerificationDigest, template.GetProperty("ActivityArabicHumanVerificationDigest").GetString());
        Assert.Equal(MatrixDigest, template.GetProperty("ActivityOptionMatrixDigest").GetString());
        Assert.False(template.GetProperty("Sealed").GetBoolean());
        Assert.False(template.GetProperty("ExecutionAuthorized").GetBoolean());

        var problems = NpiActivityAuthorityReview.SelectionProblems(Review(), template.GetProperty("Selections"));
        Assert.Equal(["RA-Q1: no selection", "RA-Q2: no selection"], problems);
        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), Verification(), Review(), template));
    }

    /// <summary>The seal guard: only a defined answer per question, bound to both digests, over a complete verification.</summary>
    [Fact]
    public void Selection_seal_guard()
    {
        JsonObject Selected(string q1, string q2)
        {
            var selection = Node("owner-activity-npi-selection-template.json");
            selection["Selections"]!["RA-Q1"] = q1;
            selection["Selections"]!["RA-Q2"] = q2;
            return selection;
        }

        // Synthetic test data only; no owner selection has been made.
        Assert.True(NpiActivityAuthorityReview.SelectionSealable(Template(), Verification(), Review(), E(Selected("RA-Q1-UNRESOLVED", "RA-Q2-UNRESOLVED"))));

        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), null, Review(), E(Selected("RA-Q1-UNRESOLVED", "RA-Q2-UNRESOLVED"))));
        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), Verification(), Review(), E(Selected("RA-Q1-A", "RA-Q2-A2"))));
        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), Verification(), Review(), E(Selected("RA-Q1-A2", "RA-Q2-A"))));
        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), Verification(), Review(), E(Selected("RA-Q2-A2", "RA-Q1-A2"))));

        var stale = Selected("RA-Q1-UNRESOLVED", "RA-Q2-UNRESOLVED");
        stale["ActivityOptionMatrixDigest"] = NpiResidualAuthorityReview.OptionMatrixDigest(Json("npi-residual-authority-review.json"));
        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), Verification(), Review(), E(stale)));

        var unverified = Node("npi-activity-arabic-human-verification.json");
        unverified["Clauses"]![0]!["Status"] = null;
        Assert.False(NpiActivityAuthorityReview.SelectionSealable(Template(), E(unverified), Review(), E(Selected("RA-Q1-UNRESOLVED", "RA-Q2-UNRESOLVED"))));
    }

    /// <summary>
    /// Repository state: no selection file, no curated taxonomy and no revenue-source authority in the V2
    /// pipeline. The owner's RA-Q1/RA-Q2 selection is sealed separately, in
    /// owner-activity-npi-research-interpretation.json (SHAR-REVIEW-NPI-B-R-SEAL), and classifies nothing
    /// until a human curates a member table.
    /// </summary>
    [Fact]
    public void Nothing_is_selected_or_classified()
    {
        Assert.False(File.Exists(Path("owner-activity-npi-selection.json")));
        Assert.False(File.Exists(Path("owner-residual-npi-selection.json")));
        Assert.False(File.Exists(Path("owner-research-activity-taxonomy.json")));
        Assert.Null(NpiResidualCompleteness.ActivityRevenueSourceAuthority);
        Assert.Null(NpiResidualCompleteness.OwnershipAssetAuthority);
        Assert.False(Review().GetProperty("RevenueSourceClassificationAuthority").GetProperty("Created").GetBoolean());
        Assert.False(Review().GetProperty("Flags").GetProperty("ExecutionPolicyReady").GetBoolean());
        Assert.False(Review().GetProperty("Flags").GetProperty("AIUsedAsReligiousAuthority").GetBoolean());
    }

    /// <summary>The option prose is neutral: no ranking, preference or outcome language.</summary>
    [Fact]
    public void Options_are_neutral()
    {
        var prose = string.Join(" ", Review().GetProperty("Options").EnumerateArray()
            .SelectMany(o => OptionProseFields.Select(k => o.GetProperty(k).GetString()))
            .Append(Review().GetProperty("SelectionPrinciple").GetString())).ToLowerInvariant();

        Assert.All(NonNeutralWords, w => Assert.DoesNotMatch(@"\b" + Regex.Escape(w) + @"\b", prose));
    }
}
