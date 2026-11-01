using System.Text.Json;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// Digests and the selection guard of the SHAR-REVIEW-NPI-B-R activity authority review: the RA-Q1
/// and RA-Q2 options re-derived from the human-verified Arabic of SS21 2/1 and 3/4/1. Every digest is
/// built from lines sorted ordinally, so declaration order cannot change it.
/// </summary>
/// <remarks>
/// The text verification attests to the printed Arabic only. It is never a Shari'ah ruling, and
/// nothing here classifies a revenue member or selects an option.
/// </remarks>
public static class NpiActivityAuthorityReview
{
    /// <summary>The two re-derived questions.</summary>
    public static IReadOnlyList<string> QuestionIds { get; } = ["RA-Q1", "RA-Q2"];

    /// <summary>The states every taxonomy-bearing RA-Q1 option must carry.</summary>
    public static IReadOnlyList<string> RequiredStates { get; } = ["Unclassified", "Mixed", "ResidualOrUnallocated"];

    /// <summary>ActivityOptionMatrixDigest: the re-derived options, their states and the refused principles.</summary>
    public static string OptionMatrixDigest(JsonElement review)
    {
        var lines = review.GetProperty("Options").EnumerateArray()
            .Select(o => string.Join('|', "option", Text(o, "Id"), Text(o, "Question"), Text(o, "Supersedes"), Text(o, "Resolution"), Text(o, "Semantics"),
                Set(o, "RelyOn"), Set(o, "States"), Text(o, "Requires"), Text(o, "Refuses"), Text(o, "Consequence")))
            .Concat(review.GetProperty("ClassificationStates").EnumerateArray().Select(s => "state|" + Text(s, "Id") + "|" + Text(s, "Meaning")))
            .Concat(review.GetProperty("RefusedPrinciples").EnumerateArray().Select(p => "refused|" + Text(p, "Id") + "|" + Text(p, "Text")))
            .Concat(review.GetProperty("Findings").EnumerateArray().Select(f => "finding|" + Text(f, "Id") + "|" + Text(f, "Kind") + "|" + Text(f, "Quote") + "|" + Text(f, "Text")))
            .Concat(review.GetProperty("Questions").EnumerateArray().Select(q => "question|" + Text(q, "Id") + "|" + Text(q, "Status") + "|" + Text(q, "Text") + "|" + Set(q, "Basis")))
            .Concat(review.GetProperty("VerifiedClauses").EnumerateArray().Select(c => "clause|" + Text(c, "Clause") + "|" + Text(c, "VerifiedArabic")));

        return TotalDebtDefinition.Digest("shar-review-npi-b-r-activity-option-matrix@2", lines.Order(StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// The problems with an RA-Q1/RA-Q2 selection: a missing answer, or an option not defined for that
    /// question. An empty list is the only acceptable result; nothing is defaulted.
    /// </summary>
    public static IReadOnlyList<string> SelectionProblems(JsonElement review, JsonElement selections)
    {
        var options = review.GetProperty("Options").EnumerateArray().Select(o => (Text(o, "Id"), Text(o, "Question"))).ToHashSet();
        var problems = new List<string>();

        foreach (var question in QuestionIds)
        {
            if (selections.ValueKind != JsonValueKind.Object || !selections.TryGetProperty(question, out var chosen)
                || chosen.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(chosen.GetString()))
            {
                problems.Add(question + ": no selection");
            }
            else if (!options.Contains((chosen.GetString()!, question)))
            {
                problems.Add(question + ": '" + chosen.GetString() + "' is not an option for this question");
            }
        }

        return problems;
    }

    /// <summary>
    /// Whether an owner selection may seal: the activity Arabic is completely human-verified, the
    /// selection is bound to that verification and to this option matrix, and every question has a
    /// defined answer.
    /// </summary>
    public static bool SelectionSealable(JsonElement verificationTemplate, JsonElement? verification, JsonElement review, JsonElement selection) =>
        verification is { } record
        && NpiArabicHumanVerification.Validate(verificationTemplate, record).Complete
        && Text(selection, "ActivityArabicHumanVerificationDigest") == NpiArabicHumanVerification.Digest(record)
        && Text(selection, "ActivityOptionMatrixDigest") == OptionMatrixDigest(review)
        && selection.TryGetProperty("Selections", out var selections)
        && SelectionProblems(review, selections).Count == 0;

    /// <summary>Whether an RA-Q1 option can place any member in a permissible state.</summary>
    public static bool SuppliesPermissibility(JsonElement option) =>
        option.TryGetProperty("States", out var states) && states.EnumerateArray().Any(s => s.GetString() == "PermissibleByAuthority");

    private static string Set(JsonElement element, string name) =>
        element.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
            ? string.Join(',', values.EnumerateArray().Select(v => v.GetString()).Order(StringComparer.Ordinal))
            : string.Empty;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
