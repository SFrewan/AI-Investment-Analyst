using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The SHAR-REVIEW-NPI official-source review: bound by digest, facts separated from inference, the
/// draft and industry practice quarantined, and no owner option ever defaulted.
/// </summary>
public sealed class NpiOfficialSourceReviewTests
{
    internal const string SourceManifestDigest = "23fa991bd31317609a6b7c119a1be4ddfaa0ddcabbbbd13489b9607a7c64c2bb";

    internal const string ClauseAlignmentDigest = "f777e609791755355a292cbb545d339ea1fa5bf6c558622690c3b9257c39a788";

    internal const string QuestionMatrixDigest = "b9640e012b04e2928b4ea9514c45485d5c3b56e39d5604b8d7a10eedd79b80b9";

    internal const string OptionMatrixDigest = "da57c5499c22321810aabc43a2ad74e223f7764d1fc895a06fa0f5b8873d16bf";

    private static readonly string[] AllowedStatuses =
        ["OfficiallyResolved", "PartiallyResolved", "Unresolved", "TranslationDependent", "AccountingMappingDependent"];

    private static readonly string[] AllowedTiers = ["Tier1", "Tier2", "Tier3", "Tier4", "Quarantined"];

    private static readonly string[] RankingWords = ["preferred", "best", "safer", "most correct", "recommended"];

    private static JsonElement Review() => JsonDocument.Parse(File.ReadAllText(
        Universe.RepositoryPath("declarations", "shariah-review", "npi-official-source-review.json"))).RootElement;

    private static JsonElement Template() => JsonDocument.Parse(File.ReadAllText(
        Universe.RepositoryPath("declarations", "shariah-review", "owner-npi-research-interpretation-template.json"))).RootElement;

    // ---- digests ---------------------------------------------------------------------------------------

    /// <summary>The four semantic digests are the pinned ones.</summary>
    [Fact]
    public void The_semantic_digests_are_pinned()
    {
        var review = Review();

        Assert.Equal(SourceManifestDigest, NpiOfficialSourceReview.SourceManifestDigest(review));
        Assert.Equal(ClauseAlignmentDigest, NpiOfficialSourceReview.ClauseAlignmentDigest(review));
        Assert.Equal(QuestionMatrixDigest, NpiOfficialSourceReview.QuestionMatrixDigest(review));
        Assert.Equal(OptionMatrixDigest, NpiOfficialSourceReview.OptionMatrixDigest(review));
    }

    /// <summary>Reordering every array leaves every digest unchanged.</summary>
    [Fact]
    public void The_digests_are_order_invariant()
    {
        var node = JsonNode.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-review", "npi-official-source-review.json")))!;

        foreach (var key in new[] { "SourceManifest", "ClauseAlignment", "Questions", "Options" })
        {
            var items = node[key]!.AsArray().Select(n => n!.DeepClone()).Reverse().ToList();
            var array = new JsonArray();

            items.ForEach(array.Add);
            node[key] = array;
        }

        var reversed = JsonDocument.Parse(node.ToJsonString()).RootElement;
        var original = Review();

        Assert.Equal(NpiOfficialSourceReview.SourceManifestDigest(original), NpiOfficialSourceReview.SourceManifestDigest(reversed));
        Assert.Equal(NpiOfficialSourceReview.ClauseAlignmentDigest(original), NpiOfficialSourceReview.ClauseAlignmentDigest(reversed));
        Assert.Equal(NpiOfficialSourceReview.QuestionMatrixDigest(original), NpiOfficialSourceReview.QuestionMatrixDigest(reversed));
        Assert.Equal(NpiOfficialSourceReview.OptionMatrixDigest(original), NpiOfficialSourceReview.OptionMatrixDigest(reversed));
    }

    // ---- sources ---------------------------------------------------------------------------------------

    /// <summary>J: every source is bound by digest, and every fact names a manifest source.</summary>
    [Fact]
    public void Injection_J_every_source_and_fact_is_bound()
    {
        var review = Review();
        var ids = review.GetProperty("SourceManifest").EnumerateArray().Select(s => s.GetProperty("Id").GetString()!).ToList();

        Assert.All(review.GetProperty("SourceManifest").EnumerateArray(), s =>
        {
            Assert.Matches("^[0-9a-f]{64}$", s.GetProperty("Sha256").GetString());
            Assert.Contains(s.GetProperty("Tier").GetString(), AllowedTiers);
        });

        Assert.All(review.GetProperty("Questions").EnumerateArray().SelectMany(q => q.GetProperty("Facts").EnumerateArray()), fact =>
            Assert.True(ids.Any(id => fact.GetString()!.StartsWith(id, StringComparison.Ordinal))
                || fact.GetString()!.StartsWith("No AAOIFI text", StringComparison.Ordinal), fact.GetString()));

        Assert.All(review.GetProperty("ClauseAlignment").EnumerateArray(), c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("Arabic").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("ArabicPage").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("English").GetString()));
        });
    }

    /// <summary>The Arabic normative edition is Tier 1 and the approved English Tier 2, per the hierarchy.</summary>
    [Fact]
    public void The_hierarchy_places_arabic_first()
    {
        var manifest = Review().GetProperty("SourceManifest").EnumerateArray().ToDictionary(s => s.GetProperty("Id").GetString()!, s => s);

        Assert.Equal("Tier1", manifest["SS21-AR"].GetProperty("Tier").GetString());
        Assert.Equal("ar", manifest["SS21-AR"].GetProperty("Language").GetString());
        Assert.Equal("Tier2", manifest["SS21-EN"].GetProperty("Tier").GetString());
        Assert.Equal("60a525224589f81c2774547c2cb765eb23009d127d6dbed337a2f0befb750ba6", manifest["SS21-AR"].GetProperty("Sha256").GetString());
        Assert.Equal("fca624330c5929421d9d7b2576a6adb0413e492d77b66657f0254244cc782aac", manifest["SS21-EN"].GetProperty("Sha256").GetString());
    }

    /// <summary>E: the 2026 draft is quarantined and no option or status relies on it.</summary>
    [Fact]
    public void Injection_E_the_draft_translation_is_never_normative()
    {
        var review = Review();
        var draft = review.GetProperty("SourceManifest").EnumerateArray().Single(s => s.GetProperty("Id").GetString() == "DRAFT-2026-EN");

        Assert.Equal("Quarantined", draft.GetProperty("Tier").GetString());
        Assert.DoesNotContain(review.GetProperty("Options").EnumerateArray().SelectMany(o => o.GetProperty("RelyOn").EnumerateArray()),
            r => r.GetString()!.Contains("DRAFT", StringComparison.Ordinal));

        // Every question with a draft-quoting fact also has a Tier 1 or Tier 2 fact.
        foreach (var q in review.GetProperty("Questions").EnumerateArray())
        {
            var facts = q.GetProperty("Facts").EnumerateArray().Select(f => f.GetString()!).ToList();

            if (facts.Any(f => f.Contains("DRAFT-2026-EN", StringComparison.Ordinal)))
            {
                Assert.Contains(facts, f => f.StartsWith("SS21-AR", StringComparison.Ordinal) || f.StartsWith("SS21-EN", StringComparison.Ordinal));
            }
        }
    }

    /// <summary>D and K: no industry source and no model is a source, let alone an authority.</summary>
    [Fact]
    public void Injection_D_K_industry_practice_and_models_are_not_authorities()
    {
        var review = Review();

        Assert.False(review.GetProperty("IndustryPracticeAppendix").GetProperty("Produced").GetBoolean());
        Assert.False(review.GetProperty("Flags").GetProperty("IndustryPracticeUsedAsAuthority").GetBoolean());
        Assert.False(review.GetProperty("Flags").GetProperty("AIUsedAsReligiousAuthority").GetBoolean());
        Assert.All(review.GetProperty("SourceManifest").EnumerateArray(), s =>
            Assert.StartsWith("https://aaoifi.com/", s.GetProperty("Locator").GetString(), StringComparison.Ordinal));
        Assert.Equal(4, Enum.GetValues<ClassificationAuthorityKind>().Length);
    }

    // ---- questions --------------------------------------------------------------------------------------

    /// <summary>Every question has exactly one allowed status, and separate fact, inference and unresolved lists.</summary>
    [Fact]
    public void Every_question_is_individually_classified()
    {
        var questions = Review().GetProperty("Questions").EnumerateArray().ToList();

        Assert.Equal(NpiOfficialSourceReview.QuestionIds, questions.Select(q => q.GetProperty("Id").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(questions, q =>
        {
            Assert.Contains(q.GetProperty("Status").GetString(), AllowedStatuses);
            Assert.Equal(JsonValueKind.Array, q.GetProperty("Facts").ValueKind);
            Assert.Equal(JsonValueKind.Array, q.GetProperty("Inferences").ValueKind);
            Assert.Equal(JsonValueKind.Array, q.GetProperty("Unresolved").ValueKind);
        });

        // Nothing was forced to resolved.
        Assert.DoesNotContain(questions, q => q.GetProperty("Status").GetString() == "OfficiallyResolved"
            && q.GetProperty("Unresolved").GetArrayLength() > 0);
    }

    /// <summary>A and B: interest income and Revenue are options awaiting selection, never defaults.</summary>
    [Fact]
    public void Injection_A_B_interest_and_revenue_are_not_selected()
    {
        var review = Review();
        var questions = review.GetProperty("Questions").EnumerateArray().ToDictionary(q => q.GetProperty("Id").GetString()!, q => q);

        Assert.NotEqual("OfficiallyResolved", questions["Q1"].GetProperty("Status").GetString());
        Assert.Equal("AccountingMappingDependent", questions["Q5"].GetProperty("Status").GetString());
        Assert.Equal(JsonValueKind.Null, Template().GetProperty("Selections").GetProperty("Q1").ValueKind);
        Assert.Equal(JsonValueKind.Null, Template().GetProperty("Selections").GetProperty("Q5").ValueKind);
        Assert.Empty(NonPermissibleIncomeDefinition.SealedToday.Categories);
        Assert.Contains("concept=Revenue", NonPermissibleIncomeDefinitions.DenominatorLines);
        Assert.Contains(NonPermissibleIncomeDefinitions.DenominatorLines, l => l.StartsWith("mapping=provisional", StringComparison.Ordinal));
    }

    /// <summary>F: the purification timing clause is not copied into the screening period.</summary>
    [Fact]
    public void Injection_F_purification_timing_is_not_the_screening_period()
    {
        var review = Review();
        var q6 = review.GetProperty("Questions").EnumerateArray().Single(q => q.GetProperty("Id").GetString() == "Q6");

        Assert.NotEqual("OfficiallyResolved", q6.GetProperty("Status").GetString());
        Assert.Contains(q6.GetProperty("Unresolved").EnumerateArray(), u => u.GetString()!.Contains("not copied into screening", StringComparison.Ordinal));
        Assert.DoesNotContain(review.GetProperty("Options").EnumerateArray()
                .Where(o => o.GetProperty("Question").GetString() == "Q6").SelectMany(o => o.GetProperty("RelyOn").EnumerateArray()),
            r => r.GetString()!.Contains("3/4/6", StringComparison.Ordinal));
    }

    /// <summary>G: caution is never turned into a percentage, and H: mixed income is never counted in full by default.</summary>
    [Fact]
    public void Injection_G_H_caution_and_mixed_income_are_not_rules()
    {
        var review = Review();

        Assert.DoesNotContain(review.GetProperty("Options").EnumerateArray(), o => o.GetProperty("Semantics").GetString()!.Contains('%'));

        var q3 = review.GetProperty("Questions").EnumerateArray().Single(q => q.GetProperty("Id").GetString() == "Q3");
        var wholeLine = review.GetProperty("Options").EnumerateArray().Single(o => o.GetProperty("Id").GetString() == "Q3-B");

        Assert.Equal("Unresolved", q3.GetProperty("Status").GetString());
        Assert.True(wholeLine.GetProperty("OwnerResearchInterpretation").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Template().GetProperty("Selections").GetProperty("Q3").ValueKind);
    }

    /// <summary>I: absence is never zero in any option.</summary>
    [Fact]
    public void Injection_I_absence_is_never_zero()
    {
        var options = Review().GetProperty("Options").EnumerateArray().ToList();

        Assert.Contains("absence is never zero", options.Single(o => o.GetProperty("Id").GetString() == "Q2-A").GetProperty("Refuses").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(options, o => Regex.IsMatch(o.GetProperty("Semantics").GetString()!, "treated as zero|assume(d)? zero", RegexOptions.IgnoreCase));
    }

    /// <summary>L: no option is ranked or preferred.</summary>
    [Fact]
    public void Injection_L_no_option_is_ranked()
    {
        var options = Review().GetProperty("Options").EnumerateArray().ToList();

        Assert.All(options, o =>
        {
            Assert.False(o.TryGetProperty("Preferred", out _));
            Assert.False(o.TryGetProperty("Rank", out _));
            Assert.False(o.TryGetProperty("Recommended", out _));
            Assert.DoesNotContain(RankingWords, w => o.GetRawText().Contains(w, StringComparison.OrdinalIgnoreCase));
        });

        Assert.All(NpiOfficialSourceReview.QuestionIds, q =>
            Assert.Contains(options, o => o.GetProperty("Question").GetString() == q && o.GetProperty("Id").GetString()!.EndsWith("UNRESOLVED", StringComparison.Ordinal)));
    }

    // ---- selections -----------------------------------------------------------------------------------

    /// <summary>C: the template refuses as incomplete; nothing defaults.</summary>
    [Fact]
    public void Injection_C_a_missing_selection_is_never_defaulted()
    {
        var result = NpiOfficialSourceReview.ValidateSelection(Review(), Template());

        Assert.Equal(NpiSelectionStatus.IncompleteSelection, result.Status);
        Assert.Equal(7, result.Problems.Count);
        Assert.False(result.UsableForOfflineResearch);
        Assert.False(Template().GetProperty("Sealed").GetBoolean());
    }

    /// <summary>A partial, a mis-assigned, an unknown and an unsealed selection each refuse.</summary>
    [Theory]
    [InlineData("""{"Selections":{"Q1":"Q1-A"}}""", NpiSelectionStatus.IncompleteSelection)]
    [InlineData("""{"Selections":{"Q1":"Q5-D1","Q2":"Q2-A","Q3":"Q3-A","Q4":"Q4-A","Q5":"Q5-D1","Q6":"Q6-A","Q7":"Q7-A"}}""", NpiSelectionStatus.UnknownOption)]
    [InlineData("""{"Selections":{"Q1":"Q1-Z","Q2":"Q2-A","Q3":"Q3-A","Q4":"Q4-A","Q5":"Q5-D1","Q6":"Q6-A","Q7":"Q7-A"}}""", NpiSelectionStatus.UnknownOption)]
    [InlineData("""{"Selections":{"Q1":"Q1-A","Q2":"Q2-A","Q3":"Q3-A","Q4":"Q4-A","Q5":"Q5-D1","Q6":"Q6-A","Q7":"Q7-A"}}""", NpiSelectionStatus.NotSealed)]
    [InlineData("""{"Selections":{"Q1":"Q1-A","Q2":"Q2-A","Q3":"Q3-A","Q4":"Q4-A","Q5":"Q5-D1","Q6":"Q6-A","Q7":"Q7-A"},"Sealed":"true"}""", NpiSelectionStatus.NotSealed)]
    public void Every_improper_selection_refuses(string json, NpiSelectionStatus expected)
    {
        var result = NpiOfficialSourceReview.ValidateSelection(Review(), JsonDocument.Parse(json).RootElement);

        Assert.Equal(expected, result.Status);
        Assert.False(result.UsableForOfflineResearch);
    }

    // ---- governance -------------------------------------------------------------------------------------

    /// <summary>M, N, P: no acquisition of company data, no write, and execution stays unauthorised.</summary>
    [Fact]
    public void Injection_M_N_P_execution_stays_unauthorised()
    {
        var flags = Review().GetProperty("Flags");

        Assert.False(flags.GetProperty("OwnerResearchInterpretationSealed").GetBoolean());
        Assert.True(flags.GetProperty("ExternalQualifiedReviewRequiredForExecution").GetBoolean());
        Assert.False(flags.GetProperty("ExecutionPolicyReady").GetBoolean());
        Assert.Equal(0, flags.GetProperty("Rule344AuthoritativeComputablePairs").GetInt32());
        Assert.False(Template().GetProperty("ExecutionAuthorized").GetBoolean());
        Assert.True(Template().GetProperty("ExternalQualifiedReviewRequiredForExecution").GetBoolean());
        Assert.False(NonPermissibleIncomeDefinition.SealedToday.IsExecutable);
    }

    /// <summary>O: the debt and clause 3/4/4 definitions this stage must not touch are unchanged.</summary>
    [Fact]
    public void Injection_O_prior_definitions_are_unchanged()
    {
        Assert.Equal("bbc4c3427263fa6e975fb2b67354e70f9f78edd3d89bf361fccc785f5fc1df8a", TotalDebtEvidencePolicy.V3Digest);
        Assert.Equal("128dcb686f25d4ad45fb18989931059e1508c051dd688ad7926ff290e691725c", NonPermissibleIncomeDefinitions.NumeratorDigest);
        Assert.Equal("a50925315b5d6a72731dc02a9c6f68752753426033fbd14428292c2a63faa176", NonPermissibleIncomeDefinitions.DenominatorDigest);
        Assert.Equal("a2afbf495f2684d8228ad58b9c4e4ca7d1f7ddab3d01888c378811bc18ba7a28", NonPermissibleIncomeDefinitions.RuleDigest);
    }

    /// <summary>The purification standard's development status is recorded from the official progress page.</summary>
    [Fact]
    public void The_purification_standard_is_recorded_as_under_development()
    {
        var status = Review().GetProperty("PurificationStandardStatus");

        Assert.Equal("Development", status.GetProperty("Status").GetString());
        Assert.Equal("AAOIFI-SS-PROGRESS", status.GetProperty("SourceId").GetString());
    }
}
