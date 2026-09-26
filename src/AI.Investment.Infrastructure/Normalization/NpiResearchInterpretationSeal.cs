using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Where an owner NPI research interpretation stands against its seal preconditions.</summary>
public enum NpiSealStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>The Arabic text it rests on has no complete human verification. Refused.</summary>
    ArabicVerificationIncomplete = 1,

    /// <summary>It binds the V1 matrices although a human correction invalidated them. Refused.</summary>
    StaleMatrices = 2,

    /// <summary>A bound digest does not match what the declarations recompute to. Refused.</summary>
    BindingMismatch = 3,

    /// <summary>The authority is not an owner-adopted research interpretation. Refused.</summary>
    AuthorityNotPermitted = 4,

    /// <summary>It claims to authorise execution, paper or live trading, or to need no external review. Refused.</summary>
    ExecutionClaimed = 5,

    /// <summary>A selection is missing, unknown, non-conformant or outcome-motivated. Refused.</summary>
    SelectionRefused = 6,

    /// <summary>Every selection is valid, but the interpretation is not sealed. Refused.</summary>
    NotSealed = 7,

    /// <summary>Sealed for offline research. Never for execution.</summary>
    SealedForOfflineResearch = 8,
}

/// <summary>The outcome of validating an owner NPI research interpretation.</summary>
public sealed record NpiSealResult(NpiSealStatus Status, IReadOnlyList<string> Problems, OwnerNpiResearchInterpretation? Interpretation)
{
    /// <summary>Rule344ResearchPolicyReady: true only for a sealed interpretation.</summary>
    public bool Rule344ResearchPolicyReady => Status == NpiSealStatus.SealedForOfflineResearch;

    /// <summary>Rule344ExecutionPolicyReady: always false. No owner interpretation can make it true.</summary>
    public static bool Rule344ExecutionPolicyReady => OwnerNpiResearchInterpretation.Rule344ExecutionPolicyReady;
}

/// <summary>
/// The SHAR-REVIEW-NPI-R seal gate: an owner NPI research interpretation is accepted only on a
/// complete human Arabic verification, against the matrices that verification leaves valid, with
/// every digest re-derived from the declarations it names.
/// </summary>
public static class NpiResearchInterpretationSeal
{
    private static readonly string[] OutcomeMotivatedRationale =
        ["more companies", "more passes", "more pass", "improves returns", "higher returns", "maximise coverage", "maximize coverage", "more coverage"];

    /// <summary>Validates the interpretation declaration against its preconditions.</summary>
    public static NpiSealResult Validate(
        JsonElement verificationTemplate,
        JsonElement? verificationRecord,
        JsonElement reviewV1,
        JsonElement reviewV2,
        JsonElement interpretation,
        string methodologyDigest)
    {
        var verification = NpiArabicHumanVerification.Validate(verificationTemplate, verificationRecord);

        if (!verification.Complete)
        {
            return Refuse(NpiSealStatus.ArabicVerificationIncomplete, verification.Problems.Prepend(verification.Status.ToString()));
        }

        var verificationDigest = NpiArabicHumanVerification.Digest(verificationRecord!.Value);

        // Which matrices does it bind? V1 is usable only if the verification corrected nothing.
        var boundQuestions = Text(interpretation, "QuestionMatrixDigest");
        var boundOptions = Text(interpretation, "OptionMatrixDigest");
        var bindsV1 = boundQuestions == NpiOfficialSourceReview.QuestionMatrixDigest(reviewV1)
            || boundOptions == NpiOfficialSourceReview.OptionMatrixDigest(reviewV1);

        if (bindsV1 && !NpiArabicHumanVerification.V1MatricesSealable(verification))
        {
            return Refuse(NpiSealStatus.StaleMatrices,
                ["the V1 matrices cannot seal after human corrections to " + string.Join(", ", verification.CorrectedClauses)]);
        }

        var review = bindsV1 ? reviewV1 : reviewV2;
        var expected = bindsV1
            ? (Clause: NpiOfficialSourceReview.ClauseAlignmentDigest(review), Questions: NpiOfficialSourceReview.QuestionMatrixDigest(review), Options: NpiOfficialSourceReview.OptionMatrixDigest(review))
            : (Clause: NpiOfficialSourceReview.ClauseAlignmentDigestV2(review), Questions: NpiOfficialSourceReview.QuestionMatrixDigestV2(review), Options: NpiOfficialSourceReview.OptionMatrixDigestV2(review));

        var mismatches = new List<string>();

        Expect(mismatches, "ArabicHumanVerificationDigest", Text(interpretation, "ArabicHumanVerificationDigest"), verificationDigest);
        Expect(mismatches, "BaseMethodologyDigest", Text(interpretation, "BaseMethodologyDigest"), methodologyDigest);
        Expect(mismatches, "SourceManifestDigest", Text(interpretation, "SourceManifestDigest"), NpiOfficialSourceReview.SourceManifestDigest(review));
        Expect(mismatches, "ClauseAlignmentDigest", Text(interpretation, "ClauseAlignmentDigest"), expected.Clause);
        Expect(mismatches, "QuestionMatrixDigest", boundQuestions, expected.Questions);
        Expect(mismatches, "OptionMatrixDigest", boundOptions, expected.Options);

        if (!bindsV1)
        {
            Expect(mismatches, "V2 HumanVerification.Digest",
                review.GetProperty("HumanVerification").GetProperty("Digest").GetString() ?? string.Empty, verificationDigest);
        }

        if (mismatches.Count > 0)
        {
            return Refuse(NpiSealStatus.BindingMismatch, mismatches);
        }

        if (Text(interpretation, "AuthorityType") != nameof(ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation))
        {
            return Refuse(NpiSealStatus.AuthorityNotPermitted,
                ["authority '" + Text(interpretation, "AuthorityType") + "' is not an owner-adopted research interpretation"]);
        }

        if (Flag(interpretation, "ExecutionAuthorized") != false || Flag(interpretation, "PaperTradingAuthorized") != false
            || Flag(interpretation, "LiveTradingAuthorized") != false || Flag(interpretation, "Rule344ExecutionPolicyReady") != false
            || Flag(interpretation, "ExternalQualifiedReviewRequiredForExecution") != true)
        {
            return Refuse(NpiSealStatus.ExecutionClaimed, ["an owner research interpretation cannot authorise execution"]);
        }

        var rationale = Text(interpretation, "SelectionRationale");

        if (OutcomeMotivatedRationale.Any(p => rationale.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return Refuse(NpiSealStatus.SelectionRefused, ["the selection rationale is outcome- or coverage-motivated"]);
        }

        var selection = bindsV1
            ? NpiOfficialSourceReview.ValidateSelection(review, interpretation)
            : NpiOfficialSourceReview.ValidateSelectionV2(review, interpretation);

        if (selection.Status == NpiSelectionStatus.NotSealed)
        {
            return Refuse(NpiSealStatus.NotSealed, selection.Problems);
        }

        if (selection.Status != NpiSelectionStatus.SealedForOfflineResearch)
        {
            return Refuse(NpiSealStatus.SelectionRefused, selection.Problems.Prepend(selection.Status.ToString()));
        }

        OwnerNpiResearchInterpretation adopted;

        try
        {
            var selections = interpretation.GetProperty("Selections");

            adopted = OwnerNpiResearchInterpretation.Create(
                Text(interpretation, "BaseMethodologyKey"),
                methodologyDigest,
                verificationDigest,
                NpiOfficialSourceReview.SourceManifestDigest(review),
                expected.Clause,
                expected.Questions,
                expected.Options,
                OwnerNpiResearchInterpretation.QuestionIds.ToDictionary(q => q, q => selections.GetProperty(q).GetString(), StringComparer.Ordinal),
                interpretation.GetProperty("InterpretationVersion").GetInt32());
        }
        catch (DomainException ex)
        {
            return Refuse(NpiSealStatus.SelectionRefused, [ex.Message]);
        }

        var declared = Text(interpretation, "OwnerNpiResearchInterpretationDigest");

        if (declared.Length > 0 && declared != adopted.Digest())
        {
            return Refuse(NpiSealStatus.BindingMismatch, ["OwnerNpiResearchInterpretationDigest does not match the recomputed digest"]);
        }

        return new NpiSealResult(NpiSealStatus.SealedForOfflineResearch, [], adopted);
    }

    private static NpiSealResult Refuse(NpiSealStatus status, IEnumerable<string> problems) => new(status, problems.ToList(), null);

    private static void Expect(List<string> mismatches, string name, string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            mismatches.Add(name + " is " + (actual.Length == 0 ? "missing" : actual) + ", expected " + expected);
        }
    }

    private static bool? Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
