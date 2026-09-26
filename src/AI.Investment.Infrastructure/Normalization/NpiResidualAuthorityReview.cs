using System.Text.Json;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// Digests and the selection guard of the SHAR-REVIEW-NPI-A residual prohibited-revenue authority
/// review. Every digest is built from lines sorted ordinally, so declaration order cannot change it.
/// </summary>
public static class NpiResidualAuthorityReview
{
    /// <summary>The four residual-authority questions.</summary>
    public static IReadOnlyList<string> QuestionIds { get; } = ["RA-Q1", "RA-Q2", "RA-Q3", "RA-Q4"];

    /// <summary>ResidualNpiAuthorityReviewDigest: inherited bindings, families, findings and question statuses.</summary>
    public static string ReviewDigest(JsonElement review)
    {
        var inherited = review.GetProperty("Inherited");
        var lines = new List<string>
        {
            "inherited|interpretation|" + Text(inherited, "OwnerNpiResearchInterpretationDigest"),
            "inherited|verification|" + Text(inherited, "ArabicHumanVerificationDigest"),
            "inherited|resultV1|" + Text(inherited, "Rule344ResearchResultV1Digest"),
        };

        lines.AddRange(review.GetProperty("Families").EnumerateArray().Select(f => "family|" + Text(f, "Id") + "|" + Text(f, "Status") + "|" + Text(f, "Source")));
        lines.AddRange(review.GetProperty("Findings").EnumerateArray().Select(f => "finding|" + Text(f, "Id") + "|" + Text(f, "Kind") + "|" + Text(f, "Source") + "|" + Text(f, "Text")));
        lines.AddRange(review.GetProperty("Questions").EnumerateArray().Select(q => "question|" + Text(q, "Id") + "|" + Text(q, "Status") + "|" + Text(q, "Text")
            + "|" + string.Join(',', q.GetProperty("Basis").EnumerateArray().Select(b => b.GetString()).Order(StringComparer.Ordinal))));

        return TotalDebtDefinition.Digest("shar-review-npi-a-residual-review@1", lines.Order(StringComparer.Ordinal).ToList());
    }

    /// <summary>ResidualNpiOptionMatrixDigest.</summary>
    public static string OptionMatrixDigest(JsonElement review) =>
        TotalDebtDefinition.Digest("shar-review-npi-a-residual-option-matrix@1", review.GetProperty("Options").EnumerateArray()
            .Select(o => string.Join('|', Text(o, "Id"), Text(o, "Question"), Text(o, "Resolution"), Text(o, "Semantics"),
                string.Join(',', o.GetProperty("RelyOn").EnumerateArray().Select(r => r.GetString()).Order(StringComparer.Ordinal)),
                Text(o, "Requires"), Text(o, "Refuses")))
            .Order(StringComparer.Ordinal).ToList());

    /// <summary>
    /// The problems with a residual-authority selection: a missing answer, or an option not defined
    /// for that question. An empty list is the only acceptable result; nothing is defaulted.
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
    /// Whether an owner research activity taxonomy (RA-Q1) may be sealed: only on a complete human
    /// verification of the Arabic of 2/1 and 3/4/1. A null record - no verification - refuses.
    /// </summary>
    public static bool ActivityTaxonomySealable(JsonElement activityTemplate, JsonElement? activityVerification) =>
        NpiArabicHumanVerification.Validate(activityTemplate, activityVerification).Complete;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
