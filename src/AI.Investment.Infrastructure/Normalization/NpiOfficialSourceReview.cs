using System.Text.Json;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Where an owner research selection stands.</summary>
public enum NpiSelectionStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>At least one question has no selection. Refused; nothing is defaulted.</summary>
    IncompleteSelection = 1,

    /// <summary>A selection names an option the review does not define for that question. Refused.</summary>
    UnknownOption = 2,

    /// <summary>Every question has a defined option, but the interpretation is not sealed. Refused.</summary>
    NotSealed = 3,

    /// <summary>Every question selected and the interpretation sealed. Offline research only.</summary>
    SealedForOfflineResearch = 4,

    /// <summary>A selection names an option the successor matrix marks non-conformant or unsupported. Refused.</summary>
    NonConformantOption = 5,
}

/// <summary>The outcome of validating an owner research selection.</summary>
public sealed record NpiSelectionResult(NpiSelectionStatus Status, IReadOnlyList<string> Problems)
{
    /// <summary>True only for a complete, sealed selection. Never grants execution.</summary>
    public bool UsableForOfflineResearch => Status == NpiSelectionStatus.SealedForOfflineResearch;
}

/// <summary>
/// Digests of the SHAR-REVIEW-NPI official-source review, and the guard on owner selections.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The review is data, bound by digest.</strong> Each digest is computed from canonical
/// lines sorted ordinally, so the order in which sources, clauses, questions or options are written
/// cannot change it.
/// </para>
/// <para>
/// <strong>No selection is ever defaulted.</strong> A missing answer refuses, an answer naming an
/// option the review does not define for that question refuses, and even a complete selection
/// refuses until it is sealed. There is no first-option fallback anywhere.
/// </para>
/// </remarks>
public static class NpiOfficialSourceReview
{
    /// <summary>The seven review questions.</summary>
    public static IReadOnlyList<string> QuestionIds { get; } = ["Q1", "Q2", "Q3", "Q4", "Q5", "Q6", "Q7"];

    private static readonly string[] AlignedFields = ["Arabic", "English", "Draft2026", "Difference"];

    private static readonly string[] AlignedFieldsV2 = ["Arabic", "English", "Draft2026", "Difference", "TextStatus"];

    /// <summary>The source manifest digest.</summary>
    public static string SourceManifestDigest(JsonElement review) =>
        Digest("shar-review-npi-source-manifest@1", review.GetProperty("SourceManifest").EnumerateArray().Select(s =>
            string.Join('|', Text(s, "Id"), Text(s, "Tier"), Text(s, "Language"), Text(s, "Sha256"),
                s.GetProperty("Bytes").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture), Text(s, "Locator"))));

    /// <summary>The aligned clause-text digest.</summary>
    public static string ClauseAlignmentDigest(JsonElement review) =>
        Digest("shar-review-npi-clause-alignment@1", review.GetProperty("ClauseAlignment").EnumerateArray().SelectMany(c =>
            AlignedFields.Select(k => Text(c, "Clause") + "|" + k + "|" + Text(c, k))));

    /// <summary>The question-status matrix digest.</summary>
    public static string QuestionMatrixDigest(JsonElement review) =>
        Digest("shar-review-npi-question-matrix@1", QuestionLines(review));

    /// <summary>The research option matrix digest.</summary>
    public static string OptionMatrixDigest(JsonElement review) =>
        Digest("shar-review-npi-option-matrix@1", review.GetProperty("Options").EnumerateArray().Select(OptionLine));

    /// <summary>The successor (V2) aligned clause-text digest: binds whether each clause's Arabic is human-verified.</summary>
    public static string ClauseAlignmentDigestV2(JsonElement review) =>
        Digest("shar-review-npi-clause-alignment@2", review.GetProperty("ClauseAlignment").EnumerateArray().SelectMany(c =>
            AlignedFieldsV2.Select(k => Text(c, "Clause") + "|" + k + "|" + Text(c, k))));

    /// <summary>The successor (V2) question-matrix digest: the V1 lines plus the quote-verification lines.</summary>
    public static string QuestionMatrixDigestV2(JsonElement review) =>
        Digest("shar-review-npi-question-matrix@2", QuestionLines(review)
            .Concat(review.GetProperty("QuoteVerification").EnumerateArray().Select(q => "quote|" + Text(q, "Quote") + "|" + Text(q, "Status"))));

    /// <summary>The successor (V2) option-matrix digest: the V1 fields plus each option's conformance.</summary>
    public static string OptionMatrixDigestV2(JsonElement review) =>
        Digest("shar-review-npi-option-matrix@2", review.GetProperty("Options").EnumerateArray().Select(o =>
            OptionLine(o) + "|" + Text(o, "Conformance")));

    /// <summary>
    /// Validates an owner selection against a successor (V2) matrix: as <see cref="ValidateSelection"/>,
    /// and additionally refuses any option the matrix does not mark <c>Admissible</c>.
    /// </summary>
    public static NpiSelectionResult ValidateSelectionV2(JsonElement review, JsonElement selection)
    {
        var result = ValidateSelection(review, selection);

        if (result.Status is NpiSelectionStatus.IncompleteSelection or NpiSelectionStatus.UnknownOption)
        {
            return result;
        }

        var selections = selection.GetProperty("Selections");
        var nonConformant = QuestionIds
            .Select(q => selections.GetProperty(q).GetString()!)
            .Where(id => review.GetProperty("Options").EnumerateArray()
                .Single(o => Text(o, "Id") == id).GetProperty("Conformance").GetString() != "Admissible")
            .Select(id => id + " is not admissible under the stage rules")
            .ToList();

        return nonConformant.Count > 0 ? new NpiSelectionResult(NpiSelectionStatus.NonConformantOption, nonConformant) : result;
    }

    /// <summary>
    /// Validates an owner research selection against the review's options. Refuses unless every
    /// question has a defined option and the selection is sealed.
    /// </summary>
    public static NpiSelectionResult ValidateSelection(JsonElement review, JsonElement selection)
    {
        var options = review.GetProperty("Options").EnumerateArray()
            .Select(o => (Id: Text(o, "Id"), Question: Text(o, "Question"))).ToList();
        var problems = new List<string>();
        var selections = selection.TryGetProperty("Selections", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;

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

        if (problems.Any(p => p.EndsWith("no selection", StringComparison.Ordinal)))
        {
            return new NpiSelectionResult(NpiSelectionStatus.IncompleteSelection, problems);
        }

        if (problems.Count > 0)
        {
            return new NpiSelectionResult(NpiSelectionStatus.UnknownOption, problems);
        }

        var sealedFlag = selection.TryGetProperty("Sealed", out var sealedValue) && sealedValue.ValueKind == JsonValueKind.True;

        return sealedFlag
            ? new NpiSelectionResult(NpiSelectionStatus.SealedForOfflineResearch, [])
            : new NpiSelectionResult(NpiSelectionStatus.NotSealed, ["the selection is complete but not sealed"]);
    }

    private static IEnumerable<string> QuestionLines(JsonElement review) =>
        review.GetProperty("Questions").EnumerateArray().SelectMany(q =>
            new[] { Text(q, "Id") + "|status|" + Text(q, "Status") }
                .Concat(q.GetProperty("Facts").EnumerateArray().Select(f => Text(q, "Id") + "|fact|" + f.GetString()))
                .Concat(q.GetProperty("Inferences").EnumerateArray().Select(f => Text(q, "Id") + "|inference|" + f.GetString()))
                .Concat(q.GetProperty("Unresolved").EnumerateArray().Select(f => Text(q, "Id") + "|unresolved|" + f.GetString())));

    private static string OptionLine(JsonElement o) =>
        string.Join('|', Text(o, "Id"), Text(o, "Question"), Text(o, "Semantics"),
            string.Join(',', o.GetProperty("RelyOn").EnumerateArray().Select(r => r.GetString()).Order(StringComparer.Ordinal)),
            Text(o, "AdditionalInference"), o.GetProperty("OwnerResearchInterpretation").GetBoolean() ? "owner" : "none",
            Text(o, "Refuses"));

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static string Digest(string schema, IEnumerable<string> lines) =>
        TotalDebtDefinition.Digest(schema, lines.Order(StringComparer.Ordinal).ToList());
}
