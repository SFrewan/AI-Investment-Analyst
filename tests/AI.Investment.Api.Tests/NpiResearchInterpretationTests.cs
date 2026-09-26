using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-R: the human Arabic verification, the successor (V2) matrices it required, the
/// sealed owner NPI research interpretation, and the lower-bound 3/4/4 research evaluator.
/// </summary>
public sealed partial class NpiResearchInterpretationTests
{
    internal const string VerificationDigest = "41f278a69cb386b41c86443ca22b4613a46bbb8c3c9e94556a709c7e7979fe36";

    internal const string ClauseAlignmentDigestV2 = "48aa4cc3e6741e02773c8634d189e0acd995aa85ca56c0fab000d7936910e159";

    internal const string QuestionMatrixDigestV2 = "9b9a345145dbea61b19d47c64c2bf511d0ff34a66c4d12f1fec9d1fa3f651856";

    internal const string OptionMatrixDigestV2 = "f530d60fa618aa4bde9310ae5c67b43ceab65ea74dd5fe4c6e2934e703bdc82c";

    internal const string InterpretationDigest = "01fe8f4f933586936f1de8e08b5c20f5b805f0cc2d479ac2dd638abb60fe2eff";

    private static readonly string[] CorrectedClauses = ["3/4/6/1", "3/4/6/4"];

    private static readonly DateTime Cutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Filed = new(2024, 2, 20, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly PeriodEnd = new(2023, 12, 31);

    [GeneratedRegex(@"[\s\-–—،.:؛]")]
    private static partial Regex Punctuation();

    private static string Path(string name) => Universe.RepositoryPath("declarations", "shariah-review", name);

    private static JsonElement Json(string name) => JsonDocument.Parse(File.ReadAllText(Path(name))).RootElement;

    private static JsonObject Node(string name) => JsonNode.Parse(File.ReadAllText(Path(name)))!.AsObject();

    private static JsonElement E(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement;

    private static string MethodologyDigest() => Json("owner-research-interpretation.json").GetProperty("BaseMethodologyDigest").GetString()!;

    private static NpiSealResult Seal(JsonNode? record = null, JsonNode? interpretation = null, bool noRecord = false) =>
        NpiResearchInterpretationSeal.Validate(
            Json("npi-arabic-human-verification-template.json"),
            noRecord ? null : E(record ?? Node("npi-arabic-human-verification.json")),
            Json("npi-official-source-review.json"),
            Json("npi-official-source-review-v2.json"),
            E(interpretation ?? Node("owner-npi-research-interpretation.json")),
            MethodologyDigest());

    private static OwnerNpiResearchInterpretation Sealed() => Seal().Interpretation!;

    // ---- human verification ------------------------------------------------------------------------

    /// <summary>The recorded verification is complete, by the owner as a text verifier, with two corrections.</summary>
    [Fact]
    public void Human_verification_is_complete_with_two_punctuation_corrections()
    {
        var record = Json("npi-arabic-human-verification.json");
        var result = NpiArabicHumanVerification.Validate(Json("npi-arabic-human-verification-template.json"), record);

        Assert.Equal(NpiArabicVerificationStatus.VerifiedWithCorrections, result.Status);
        Assert.Equal(CorrectedClauses, result.CorrectedClauses);
        Assert.False(NpiArabicHumanVerification.V1MatricesSealable(result));
        Assert.Equal("ProjectOwnerArabicVerification", record.GetProperty("Verifier").GetProperty("Role").GetString());
        Assert.Equal(VerificationDigest, NpiArabicHumanVerification.Digest(record));

        // Text only: the record carries no interpretation, selection or authority claim.
        foreach (var forbidden in new[] { "Selections", "AuthorityType", "Interpretation", "Sealed" })
        {
            Assert.False(record.TryGetProperty(forbidden, out _), forbidden);
        }
    }

    /// <summary>Both corrections are punctuation-only: the letters equal the transcription exactly.</summary>
    [Fact]
    public void Corrections_are_punctuation_only_letter_for_letter()
    {
        foreach (var clause in Json("npi-arabic-human-verification.json").GetProperty("Clauses").EnumerateArray())
        {
            var transcription = clause.GetProperty("ClaudeTranscription").GetString()!;
            var verified = clause.GetProperty("VerifiedArabic").GetString()!;

            Assert.Equal(Punctuation().Replace(transcription, string.Empty), Punctuation().Replace(verified, string.Empty));
        }
    }

    // ---- successor matrices ------------------------------------------------------------------------

    /// <summary>The V1 declaration is untouched: V2 records V1's digests, and V1 still recomputes to them.</summary>
    [Fact]
    public void V1_is_preserved_and_bound_as_the_predecessor()
    {
        var v1 = Json("npi-official-source-review.json");
        var predecessor = Json("npi-official-source-review-v2.json").GetProperty("Predecessor");

        Assert.Equal(NpiOfficialSourceReviewTests.SourceManifestDigest, NpiOfficialSourceReview.SourceManifestDigest(v1));
        Assert.Equal(NpiOfficialSourceReviewTests.ClauseAlignmentDigest, predecessor.GetProperty("ClauseAlignmentDigest").GetString());
        Assert.Equal(NpiOfficialSourceReviewTests.QuestionMatrixDigest, predecessor.GetProperty("QuestionMatrixDigest").GetString());
        Assert.Equal(NpiOfficialSourceReviewTests.OptionMatrixDigest, predecessor.GetProperty("OptionMatrixDigest").GetString());
        Assert.Equal(NpiOfficialSourceReviewTests.ClauseAlignmentDigest, NpiOfficialSourceReview.ClauseAlignmentDigest(v1));
        Assert.Equal(NpiOfficialSourceReviewTests.QuestionMatrixDigest, NpiOfficialSourceReview.QuestionMatrixDigest(v1));
        Assert.Equal(NpiOfficialSourceReviewTests.OptionMatrixDigest, NpiOfficialSourceReview.OptionMatrixDigest(v1));
    }

    /// <summary>The V2 digests are the pinned ones and bind the human verification.</summary>
    [Fact]
    public void V2_digests_are_pinned_and_bound_to_the_verification()
    {
        var v2 = Json("npi-official-source-review-v2.json");

        Assert.Equal(NpiOfficialSourceReviewTests.SourceManifestDigest, NpiOfficialSourceReview.SourceManifestDigest(v2));
        Assert.Equal(ClauseAlignmentDigestV2, NpiOfficialSourceReview.ClauseAlignmentDigestV2(v2));
        Assert.Equal(QuestionMatrixDigestV2, NpiOfficialSourceReview.QuestionMatrixDigestV2(v2));
        Assert.Equal(OptionMatrixDigestV2, NpiOfficialSourceReview.OptionMatrixDigestV2(v2));
        Assert.Equal(VerificationDigest, v2.GetProperty("HumanVerification").GetProperty("Digest").GetString());
    }

    /// <summary>
    /// V2 is re-derived, not copied: verified clauses carry the human-verified Arabic, the quote
    /// check recomputes, statuses are unchanged, and every V1 option survives with its content.
    /// </summary>
    [Fact]
    public void V2_is_rederived_from_the_verified_text()
    {
        var v1 = Json("npi-official-source-review.json");
        var v2 = Json("npi-official-source-review-v2.json");
        var verified = Json("npi-arabic-human-verification.json").GetProperty("Clauses").EnumerateArray()
            .ToDictionary(c => c.GetProperty("Clause").GetString()!, c => c.GetProperty("VerifiedArabic").GetString()!);

        foreach (var clause in v2.GetProperty("ClauseAlignment").EnumerateArray())
        {
            var id = clause.GetProperty("Clause").GetString()!;

            if (verified.TryGetValue(id, out var text))
            {
                Assert.Equal("HumanVerified", clause.GetProperty("TextStatus").GetString());
                Assert.Equal(text, clause.GetProperty("Arabic").GetString());
            }
            else
            {
                Assert.Equal("NotInHumanVerifiedSet", clause.GetProperty("TextStatus").GetString());
            }
        }

        var verifiedText = string.Join(' ', verified.Values);

        foreach (var quote in v2.GetProperty("QuoteVerification").EnumerateArray())
        {
            var inVerified = verifiedText.Contains(quote.GetProperty("Quote").GetString()!, StringComparison.Ordinal);

            Assert.Equal(inVerified, quote.GetProperty("Status").GetString() == "InHumanVerifiedText");
        }

        Assert.Equal(
            v1.GetProperty("Questions").EnumerateArray().Select(q => q.GetProperty("Id").GetString() + "=" + q.GetProperty("Status").GetString()),
            v2.GetProperty("Questions").EnumerateArray().Select(q => q.GetProperty("Id").GetString() + "=" + q.GetProperty("Status").GetString()));

        var v2Options = v2.GetProperty("Options").EnumerateArray().ToDictionary(o => o.GetProperty("Id").GetString()!);

        foreach (var option in v1.GetProperty("Options").EnumerateArray())
        {
            var successor = v2Options[option.GetProperty("Id").GetString()!];

            foreach (var field in new[] { "Question", "Semantics", "AdditionalInference", "Refuses" })
            {
                Assert.Equal(option.GetProperty(field).GetString(), successor.GetProperty(field).GetString());
            }
        }

        var assessment = v2.GetProperty("SemanticChangeAssessment");

        Assert.Equal("PunctuationOnly", assessment.GetProperty("CorrectionKind").GetString());
        Assert.False(assessment.GetProperty("MaterialFindingChanged").GetBoolean());
    }

    /// <summary>The V2 digests do not depend on the order sources, clauses, questions or options are written.</summary>
    [Fact]
    public void V2_digests_are_order_invariant()
    {
        var reversed = Node("npi-official-source-review-v2.json");

        foreach (var key in new[] { "ClauseAlignment", "Questions", "QuoteVerification", "Options", "SourceManifest" })
        {
            reversed[key] = new JsonArray([.. reversed[key]!.AsArray().Select(n => n!.DeepClone()).Reverse()]);
        }

        var v2 = E(reversed);

        Assert.Equal(ClauseAlignmentDigestV2, NpiOfficialSourceReview.ClauseAlignmentDigestV2(v2));
        Assert.Equal(QuestionMatrixDigestV2, NpiOfficialSourceReview.QuestionMatrixDigestV2(v2));
        Assert.Equal(OptionMatrixDigestV2, NpiOfficialSourceReview.OptionMatrixDigestV2(v2));
        Assert.Equal(NpiOfficialSourceReviewTests.SourceManifestDigest, NpiOfficialSourceReview.SourceManifestDigest(v2));
    }

    // ---- the seal -----------------------------------------------------------------------------------

    /// <summary>The repository's interpretation seals for offline research only, with the pinned digest and selections.</summary>
    [Fact]
    public void Repository_interpretation_seals_for_offline_research_only()
    {
        var result = Seal();

        Assert.Equal(NpiSealStatus.SealedForOfflineResearch, result.Status);
        Assert.True(result.Rule344ResearchPolicyReady);
        Assert.False(NpiSealResult.Rule344ExecutionPolicyReady);
        Assert.Equal(InterpretationDigest, result.Interpretation!.Digest());
        Assert.Equal(NpiResearchProfileEvaluator.SealedProfile, result.Interpretation.Selections);

        var declared = Json("owner-npi-research-interpretation.json");

        Assert.Equal(OwnerNpiResearchInterpretation.DenominatorLimitation, declared.GetProperty("DenominatorLimitation").GetString());
        Assert.Equal(0, declared.GetProperty("AuthoritativeState").GetProperty("Rule344AuthoritativeComputablePairs").GetInt32());
    }

    /// <summary>The digest ignores declaration order and prose outside its semantic inputs.</summary>
    [Fact]
    public void Interpretation_digest_is_semantic()
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["AdoptionRecord"] = "reworded";
        interpretation["Selections"] = new JsonObject(interpretation["Selections"]!.AsObject()
            .Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, kv.Value!.DeepClone())).Reverse());

        Assert.Equal(InterpretationDigest, Seal(interpretation: interpretation).Interpretation!.Digest());
    }

    /// <summary>A: no human verification - the seal refuses.</summary>
    [Fact]
    public void A_seal_without_human_verification_refuses()
    {
        Assert.Equal(NpiSealStatus.ArabicVerificationIncomplete, Seal(noRecord: true).Status);
    }

    /// <summary>B: one clause unverified - the seal refuses.</summary>
    [Fact]
    public void B_seal_with_one_unverified_clause_refuses()
    {
        var record = Node("npi-arabic-human-verification.json");
        record["Clauses"]!.AsArray().Single(c => c!["Clause"]!.GetValue<string>() == "3/4/5")!["Status"] = null;

        Assert.Equal(NpiSealStatus.ArabicVerificationIncomplete, Seal(record).Status);
    }

    /// <summary>C: after a correction, an interpretation bound to the V1 matrices cannot seal.</summary>
    [Fact]
    public void C_interpretation_bound_to_v1_matrices_cannot_seal_after_correction()
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["QuestionMatrixDigest"] = NpiOfficialSourceReviewTests.QuestionMatrixDigest;
        interpretation["OptionMatrixDigest"] = NpiOfficialSourceReviewTests.OptionMatrixDigest;

        Assert.Equal(NpiSealStatus.StaleMatrices, Seal(interpretation: interpretation).Status);
    }

    /// <summary>D: one selection null - refused.</summary>
    [Theory]
    [InlineData("Q1")]
    [InlineData("Q5")]
    [InlineData("Q7")]
    public void D_null_selection_refuses(string question)
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["Selections"]![question] = null;

        Assert.Equal(NpiSealStatus.SelectionRefused, Seal(interpretation: interpretation).Status);
    }

    /// <summary>E: an unknown option - refused.</summary>
    [Fact]
    public void E_unknown_option_refuses()
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["Selections"]!["Q6"] = "Q6-QUARTERLY";

        Assert.Equal(NpiSealStatus.SelectionRefused, Seal(interpretation: interpretation).Status);
    }

    /// <summary>
    /// F: no default or first-option fallback - the neutral template refuses, and the domain type
    /// throws on a missing selection instead of filling one.
    /// </summary>
    [Fact]
    public void F_no_default_selection_exists()
    {
        var template = Json("owner-npi-research-interpretation-template.json");

        Assert.Equal(NpiSelectionStatus.IncompleteSelection,
            NpiOfficialSourceReview.ValidateSelectionV2(Json("npi-official-source-review-v2.json"), template).Status);

        var partial = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Q1"] = "Q1-C" };

        Assert.Throws<DomainRuleViolationException>(() => OwnerNpiResearchInterpretation.Create(
            "aaoifi.ss21.equity", MethodologyDigest(), VerificationDigest, NpiOfficialSourceReviewTests.SourceManifestDigest,
            ClauseAlignmentDigestV2, QuestionMatrixDigestV2, OptionMatrixDigestV2, partial, 1));
    }

    /// <summary>Stage rules §7-§11: an option the V2 matrix marks non-conformant or unsupported refuses.</summary>
    [Theory]
    [InlineData("Q1", "Q1-A")]
    [InlineData("Q2", "Q2-A")]
    [InlineData("Q3", "Q3-B")]
    [InlineData("Q4", "Q4-B")]
    [InlineData("Q5", "Q5-D3")]
    [InlineData("Q5", "Q5-D4")]
    public void Non_conformant_options_refuse(string question, string option)
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["Selections"]![question] = option;

        var result = Seal(interpretation: interpretation);

        Assert.Equal(NpiSealStatus.SelectionRefused, result.Status);
        Assert.Contains(nameof(NpiSelectionStatus.NonConformantOption), result.Problems);
    }

    /// <summary>G and H: AI authority, or a claimed scholar or board authority, refuses.</summary>
    [Theory]
    [InlineData("AIModelInterpretation")]
    [InlineData("QualifiedShariahScholar")]
    [InlineData("ShariahBoardDecision")]
    [InlineData("OfficialAAOIFIInterpretation")]
    [InlineData("")]
    public void G_H_non_owner_authority_refuses(string authority)
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["AuthorityType"] = authority;

        Assert.Equal(NpiSealStatus.AuthorityNotPermitted, Seal(interpretation: interpretation).Status);
    }

    /// <summary>O (declaration side): claiming execution, paper or live trading, or waiving external review refuses.</summary>
    [Theory]
    [InlineData("ExecutionAuthorized", true)]
    [InlineData("PaperTradingAuthorized", true)]
    [InlineData("LiveTradingAuthorized", true)]
    [InlineData("Rule344ExecutionPolicyReady", true)]
    [InlineData("ExternalQualifiedReviewRequiredForExecution", false)]
    public void O_execution_claims_refuse(string flag, bool value)
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation[flag] = value;

        Assert.Equal(NpiSealStatus.ExecutionClaimed, Seal(interpretation: interpretation).Status);
    }

    /// <summary>P: a coverage- or outcome-motivated rationale refuses.</summary>
    [Theory]
    [InlineData("Chosen because this option gives more companies.")]
    [InlineData("It produces more Passes.")]
    [InlineData("This improves returns.")]
    public void P_outcome_motivated_rationale_refuses(string rationale)
    {
        var interpretation = Node("owner-npi-research-interpretation.json");
        interpretation["SelectionRationale"] = rationale;

        Assert.Equal(NpiSealStatus.SelectionRefused, Seal(interpretation: interpretation).Status);
    }

    /// <summary>A tampered binding or an unsealed declaration refuses.</summary>
    [Fact]
    public void Tampered_or_unsealed_declarations_refuse()
    {
        var tampered = Node("owner-npi-research-interpretation.json");
        tampered["ArabicHumanVerificationDigest"] = new string('0', 64);
        Assert.Equal(NpiSealStatus.BindingMismatch, Seal(interpretation: tampered).Status);

        var digest = Node("owner-npi-research-interpretation.json");
        digest["OwnerNpiResearchInterpretationDigest"] = new string('1', 64);
        Assert.Equal(NpiSealStatus.BindingMismatch, Seal(interpretation: digest).Status);

        var unsealed = Node("owner-npi-research-interpretation.json");
        unsealed["Sealed"] = false;
        Assert.Equal(NpiSealStatus.NotSealed, Seal(interpretation: unsealed).Status);
    }

    // ---- the lower-bound evaluator ------------------------------------------------------------------

    private static NpiResearchProfileEvaluator Evaluator() => new(Sealed(), 0.05m, ThresholdComparison.AtOrBelow, 6);

    private static IncomePeriodPoint Revenue(decimal amount, DateTime? filed = null, string currency = "USD") =>
        new(PeriodEnd, filed ?? Filed, amount, currency, "0000000000-24-000001");

    private static IncomeCandidateFact Candidate(string concept, decimal amount, string currency = "USD", DateTime? filed = null, int days = 364)
    {
        var composition = IncomeCandidateEvidenceReader.Candidates.Single(c => c.Concept == concept).Composition;

        return new IncomeCandidateFact("0000000000-24-000001", filed ?? Filed, PeriodEnd.AddDays(-days), PeriodEnd, concept, amount, currency, -3, composition);
    }

    private static Rule344ResearchResult Run(decimal revenue, params IncomeCandidateFact[] facts) =>
        Evaluator().Evaluate([Revenue(revenue)], facts, Cutoff);

    /// <summary>The interest lower bound alone above 5% of revenue + gross other income is a research Fail.</summary>
    [Fact]
    public void Lower_bound_above_threshold_is_a_research_fail()
    {
        var result = Run(1000m, Candidate("InvestmentIncomeInterest", 60m));

        Assert.Equal(Rule344ResearchOutcome.ResearchFail, result.Outcome);
        Assert.Equal(1060m, result.Denominator);
        Assert.Equal(0.056604m, result.LowerBoundRatio);
        Assert.True(result.Computable);
        Assert.False(Rule344ResearchResult.NumeratorComplete);
    }

    /// <summary>At or below the threshold the lower bound decides nothing: refused, never a Pass.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(0)]
    public void Lower_bound_within_threshold_refuses_and_never_passes(int interest)
    {
        var result = Run(1000m, Candidate("InvestmentIncomeInterest", interest));

        Assert.Equal(Rule344ResearchOutcome.ResearchRefused, result.Outcome);
        Assert.Equal(Rule344ResearchRefusal.NumeratorIncomplete, result.Refusal);
    }

    /// <summary>A ratio exactly at 5% satisfies AtOrBelow, so the bound does not decide: refused.</summary>
    [Fact]
    public void Exact_threshold_is_not_a_fail()
    {
        // 50 / (950 + 50) = 0.05 exactly.
        var result = Run(950m, Candidate("InvestmentIncomeInterest", 50m));

        Assert.Equal(0.05m, result.LowerBoundRatio);
        Assert.Equal(Rule344ResearchRefusal.NumeratorIncomplete, result.Refusal);
    }

    /// <summary>Two interest lines are never summed: the lower bound is the largest single line.</summary>
    [Fact]
    public void Interest_lines_are_never_summed()
    {
        var result = Run(1000m, Candidate("InvestmentIncomeInterest", 30m), Candidate("InterestIncomeOther", 30m));

        Assert.Equal(30m, result.InterestLowerBound);
        Assert.Equal(1060m, result.Denominator);
        Assert.Equal(Rule344ResearchRefusal.NumeratorIncomplete, result.Refusal);
    }

    /// <summary>I: a mixed line is never counted whole or as zero - the period refuses.</summary>
    [Fact]
    public void I_mixed_line_refuses()
    {
        var result = Run(1000m, Candidate("InvestmentIncomeInterest", 90m), Candidate("InvestmentIncomeInterestAndDividend", 500m));

        Assert.Equal(Rule344ResearchRefusal.MixedIncomeUnallocatable, result.Refusal);
        Assert.Null(result.InterestLowerBound);
    }

    /// <summary>J: missing disclosure never becomes zero.</summary>
    [Fact]
    public void J_missing_disclosure_is_not_zero()
    {
        var result = Run(1000m, Candidate("OtherNonoperatingIncome", 5m));

        Assert.Equal(Rule344ResearchRefusal.NoCandidateDisclosure, result.Refusal);
        Assert.Null(result.InterestLowerBound);
        Assert.Null(result.LowerBoundRatio);
    }

    /// <summary>Q4-A: interest disclosed only netted refuses; no absolute value is taken.</summary>
    [Fact]
    public void Netted_only_interest_refuses()
    {
        var result = Run(1000m, Candidate("InvestmentIncomeDividend", 1m), Candidate("InterestIncomeExpenseNet", -300m));

        Assert.Equal(Rule344ResearchRefusal.NettedIncomeUnresolved, result.Refusal);
        Assert.Null(result.InterestLowerBound);
    }

    /// <summary>K: interest is counted only under the sealed profile; any other selection set refuses to evaluate.</summary>
    [Fact]
    public void K_interest_is_never_counted_outside_the_sealed_profile()
    {
        var selections = NpiResearchProfileEvaluator.SealedProfile.ToDictionary(kv => kv.Key, kv => (string?)kv.Value, StringComparer.Ordinal);
        selections["Q1"] = "Q1-UNRESOLVED";

        var other = OwnerNpiResearchInterpretation.Create(
            "aaoifi.ss21.equity", MethodologyDigest(), VerificationDigest, NpiOfficialSourceReviewTests.SourceManifestDigest,
            ClauseAlignmentDigestV2, QuestionMatrixDigestV2, OptionMatrixDigestV2, selections, 1);

        Assert.Throws<NotSupportedException>(() => new NpiResearchProfileEvaluator(other, 0.05m, ThresholdComparison.AtOrBelow, 6));
        Assert.Throws<NotSupportedException>(() => new NpiResearchProfileEvaluator(Sealed(), 0.05m, ThresholdComparison.AtOrAbove, 6));
    }

    /// <summary>L: without separately reported gross other income the denominator refuses; it never falls back to Revenue alone.</summary>
    [Fact]
    public void L_denominator_never_defaults_to_revenue()
    {
        var result = Run(1000m, Candidate("InterestIncomeExpenseNet", 80m));

        Assert.Equal(Rule344ResearchRefusal.DenominatorAccountingMappingUnavailable, result.Refusal);
        Assert.Null(result.Denominator);
        Assert.False(result.DenominatorReady);
    }

    /// <summary>M: only the annual period published by the cutoff counts; interim facts and unpublished periods do not.</summary>
    [Fact]
    public void M_period_is_annual_and_point_in_time()
    {
        var unpublished = Evaluator().Evaluate([Revenue(1000m, Cutoff.AddDays(1))], [Candidate("InvestmentIncomeInterest", 60m)], Cutoff);
        Assert.Equal(Rule344ResearchRefusal.PeriodNotAdmissible, unpublished.Refusal);

        var interim = Run(1000m, Candidate("InvestmentIncomeInterest", 60m, days: 90));
        Assert.Equal(Rule344ResearchRefusal.DenominatorAccountingMappingUnavailable, interim.Refusal);

        var late = Run(1000m, Candidate("InvestmentIncomeInterest", 60m, filed: Cutoff.AddDays(1)));
        Assert.Equal(Rule344ResearchRefusal.DenominatorAccountingMappingUnavailable, late.Refusal);
    }

    /// <summary>N: segment or other revenue concepts are never numerator evidence (Q7-B has no sealed authority).</summary>
    [Fact]
    public void N_segment_revenue_is_not_numerator_evidence()
    {
        Assert.DoesNotContain(NpiResearchProfileEvaluator.GrossInterest, c => c.Contains("Revenue", StringComparison.Ordinal) || c.Contains("Segment", StringComparison.Ordinal));
        Assert.All(IncomeCandidateEvidenceReader.Candidates, c => Assert.DoesNotContain("Segment", c.Concept, StringComparison.Ordinal));

        var result = Run(1000m, Candidate("InvestmentIncomeDividend", 200m));
        Assert.Equal(Rule344ResearchRefusal.NoCandidateDisclosure, result.Refusal);
    }

    /// <summary>Currency, conflict and sign guards refuse explicitly.</summary>
    [Fact]
    public void Currency_conflict_and_sign_guards_refuse()
    {
        Assert.Equal(Rule344ResearchRefusal.CurrencyMismatch, Run(1000m, Candidate("InvestmentIncomeInterest", 60m, "EUR")).Refusal);
        Assert.Equal(Rule344ResearchRefusal.OtherExplicitReason, Run(1000m, Candidate("InvestmentIncomeInterest", -60m)).Refusal);
        Assert.Equal(Rule344ResearchRefusal.ConflictingDisclosure,
            Run(1000m, Candidate("InvestmentIncomeInterest", 60m), Candidate("InvestmentIncomeInterest", 61m) with { Accession = "0000000000-24-000002" }).Refusal);
        Assert.Equal(Rule344ResearchRefusal.DenominatorNotPositive, Run(0m, Candidate("InvestmentIncomeInterest", 60m)).Refusal);
    }

    /// <summary>The result does not depend on the order facts or revenue points arrive in.</summary>
    [Fact]
    public void Evaluation_is_order_invariant()
    {
        IncomeCandidateFact[] facts = [Candidate("InterestIncomeOther", 40m), Candidate("InvestmentIncomeInterest", 70m), Candidate("InvestmentIncomeDividend", 5m)];
        IncomePeriodPoint[] revenue = [Revenue(1000m), new(PeriodEnd.AddYears(-1), Filed.AddYears(-1), 900m, "USD", "0000000000-23-000001")];

        var forward = Evaluator().Evaluate(revenue, facts, Cutoff);
        var backward = Evaluator().Evaluate([.. revenue.Reverse()], [.. facts.Reverse()], Cutoff);

        Assert.Equal(forward, backward);
        Assert.Equal(70m, forward.InterestLowerBound);
    }
}
