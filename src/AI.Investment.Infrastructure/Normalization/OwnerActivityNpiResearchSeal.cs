using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Where the owner activity NPI research selection stands against its seal preconditions.</summary>
public enum OwnerActivitySealStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>The selection is not sealable: verification incomplete, a digest unbound, or an option undefined.</summary>
    SelectionNotSealable = 1,

    /// <summary>A bound digest differs from what the declarations recompute to.</summary>
    BindingMismatch = 2,

    /// <summary>The authority is not an owner-adopted research interpretation.</summary>
    AuthorityNotPermitted = 3,

    /// <summary>It claims execution, paper or live trading, or no need for external review.</summary>
    ExecutionClaimed = 4,

    /// <summary>The selection is valid but not representable, or not marked sealed.</summary>
    SelectionRefused = 5,

    /// <summary>Sealed for offline research. Never for execution.</summary>
    SealedForOfflineResearch = 6,
}

/// <summary>The outcome of validating the owner activity selection.</summary>
public sealed record OwnerActivitySealResult(
    OwnerActivitySealStatus Status, IReadOnlyList<string> Problems, OwnerActivityNpiResearchInterpretation? Interpretation);

/// <summary>
/// The SHAR-REVIEW-NPI-B-R-SEAL gate: the owner's RA-Q1/RA-Q2 selection is accepted only on the complete
/// human verification of 2/1 and 3/4/1, against the re-derived option matrix, extending the sealed owner
/// NPI research interpretation without changing it, with every digest re-derived.
/// </summary>
public static class OwnerActivityNpiResearchSeal
{
    /// <summary>Validates the owner activity interpretation declaration.</summary>
    /// <param name="verificationTemplate">The activity Arabic verification template.</param>
    /// <param name="verificationRecord">The human activity Arabic verification record.</param>
    /// <param name="activityReview">The re-derived activity option matrix declaration.</param>
    /// <param name="declaration">The owner activity interpretation declaration.</param>
    /// <param name="parentInterpretationDigest">The digest of the sealed owner NPI research interpretation.</param>
    /// <param name="methodologyDigest">The base methodology digest.</param>
    public static OwnerActivitySealResult Validate(
        JsonElement verificationTemplate,
        JsonElement? verificationRecord,
        JsonElement activityReview,
        JsonElement declaration,
        string parentInterpretationDigest,
        string methodologyDigest)
    {
        if (!NpiActivityAuthorityReview.SelectionSealable(verificationTemplate, verificationRecord, activityReview, declaration))
        {
            return Refuse(OwnerActivitySealStatus.SelectionNotSealable, "the selection is not sealable against the verified Arabic and the activity option matrix");
        }

        var mismatches = new List<string>();

        if (Text(declaration, "BaseMethodologyDigest") != methodologyDigest)
        {
            mismatches.Add("BaseMethodologyDigest");
        }

        if (Text(declaration, "ParentOwnerNpiResearchInterpretationDigest") != parentInterpretationDigest)
        {
            mismatches.Add("ParentOwnerNpiResearchInterpretationDigest");
        }

        if (mismatches.Count > 0)
        {
            return Refuse(OwnerActivitySealStatus.BindingMismatch, [.. mismatches]);
        }

        if (Text(declaration, "AuthorityType") != nameof(ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation))
        {
            return Refuse(OwnerActivitySealStatus.AuthorityNotPermitted, "authority '" + Text(declaration, "AuthorityType") + "'");
        }

        if (Flag(declaration, "ExecutionAuthorized") is not false
            || Flag(declaration, "PaperTradingAuthorized") is not false
            || Flag(declaration, "LiveTradingAuthorized") is not false
            || Flag(declaration, "ExternalQualifiedReviewRequiredForExecution") is not true)
        {
            return Refuse(OwnerActivitySealStatus.ExecutionClaimed, "an execution flag is not in its required state");
        }

        if (Flag(declaration, "Sealed") is not true)
        {
            return Refuse(OwnerActivitySealStatus.SelectionRefused, "not marked Sealed");
        }

        try
        {
            var selections = declaration.GetProperty("Selections").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null, StringComparer.Ordinal);

            var interpretation = OwnerActivityNpiResearchInterpretation.Create(
                methodologyDigest,
                Text(declaration, "ActivityArabicHumanVerificationDigest"),
                Text(declaration, "ActivityOptionMatrixDigest"),
                parentInterpretationDigest,
                selections,
                declaration.GetProperty("InterpretationVersion").GetInt32());

            return new OwnerActivitySealResult(OwnerActivitySealStatus.SealedForOfflineResearch, [], interpretation);
        }
        catch (DomainRuleViolationException e)
        {
            return Refuse(OwnerActivitySealStatus.SelectionRefused, e.Message);
        }
    }

    private static OwnerActivitySealResult Refuse(OwnerActivitySealStatus status, params string[] problems) => new(status, problems, null);

    private static bool? Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
