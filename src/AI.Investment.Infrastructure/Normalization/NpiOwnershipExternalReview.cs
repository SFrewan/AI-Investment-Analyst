using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Where a qualified reviewer's ownership-income decision stands.</summary>
public enum OwnershipDecisionStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>Nothing has been answered. The neutral template is in this state.</summary>
    NoDecision = 1,

    /// <summary>The authority type may not issue rulings, or its references are missing. Refused.</summary>
    AuthorityRefused = 2,

    /// <summary>The decision answers another methodology or clause, or rests on unresolved 3/4/3. Refused.</summary>
    ScopeRefused = 3,

    /// <summary>A category decision is not an allowed value, or a Conditional has no condition text. Refused.</summary>
    Malformed = 4,

    /// <summary>Recorded against its authority. Unanswered fields remain Unresolved.</summary>
    Recorded = 5,
}

/// <summary>The outcome of validating a reviewer's ownership-income decision.</summary>
public sealed record OwnershipDecisionResult(
    OwnershipDecisionStatus Status,
    IReadOnlyList<string> Problems,
    IReadOnlyDictionary<string, string> CategoryDecisions,
    bool ZeroRuleResolved,
    bool CompletenessRuleResolved)
{
    /// <summary>
    /// Whether ownership-derived completeness could be executed: a recorded decision with every
    /// category decided and both the completeness and zero-evidence rules answered.
    /// </summary>
    public bool OwnershipCompletenessExecutable => Status == OwnershipDecisionStatus.Recorded
        && CategoryDecisions.Values.All(v => v != "Unresolved") && ZeroRuleResolved && CompletenessRuleResolved;
}

/// <summary>
/// The SHAR-REVIEW-NPI-B external review of ownership-derived prohibited revenue («تملك لمحرم»):
/// the package digest, the neutral-template check and the decision validator.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The platform asks and records; it never answers.</strong> Only a body that
/// <see cref="ShariahReviewAuthority.MayIssueRulings"/> admits may answer. A missing answer stays
/// Unresolved and is never filled with a default, and an unresolved clause 3/4/3 can never be the
/// basis of an answer.
/// </para>
/// </remarks>
public static class NpiOwnershipExternalReview
{
    /// <summary>The allowed category decisions.</summary>
    public static IReadOnlyList<string> AllowedDecisions { get; } = ["Included", "Excluded", "Conditional", "Unresolved"];

    private static readonly string[] AnswerFields =
        ["Basis", "OutsideOwnershipRevenue", "GrossNetRule", "CompletenessRule", "ZeroEvidenceRule", "UnresolvedFields", "EffectiveDate", "Version"];

    /// <summary>
    /// ExternalNpiOwnershipReviewPackageDigest over the package declaration and the reviewer
    /// template. Canonical path=value lines, sorted: object key order and array order (arrays of
    /// identified entries are keyed by identity, string arrays are sets) cannot change it.
    /// </summary>
    public static string PackageDigest(JsonElement package, JsonElement template) =>
        TotalDebtDefinition.Digest("shar-review-npi-b-ownership-package@1",
            Flatten("package", package).Concat(Flatten("template", template)).Order(StringComparer.Ordinal).ToList());

    /// <summary>Whether a decision template preselects nothing: every answer field is null.</summary>
    public static bool TemplateIsNeutral(JsonElement template)
    {
        var reviewer = template.GetProperty("Reviewer");
        var answers = reviewer.EnumerateObject().Select(p => p.Value)
            .Concat(template.GetProperty("CategoryDecisions").EnumerateObject().SelectMany(c => c.Value.EnumerateObject().Select(p => p.Value)))
            .Concat(AnswerFields.Select(n => template.GetProperty(n)));

        return answers.All(v => v.ValueKind == JsonValueKind.Null);
    }

    /// <summary>Validates a reviewer's decision against the package.</summary>
    public static OwnershipDecisionResult ValidateDecision(JsonElement package, JsonElement decision)
    {
        var categories = package.GetProperty("Categories").EnumerateArray().Select(c => Text(c, "Id")).ToList();
        var decided = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var problems = new List<string>();

        if (TemplateIsNeutral(decision))
        {
            return Result(OwnershipDecisionStatus.NoDecision, ["no answer has been given"], categories.ToDictionary(c => c, _ => "Unresolved"), false, false);
        }

        var reviewer = decision.GetProperty("Reviewer");

        if (!Enum.TryParse<ShariahAuthorityType>(Text(reviewer, "AuthorityType"), ignoreCase: false, out var type)
            || !Enum.IsDefined(type) || !ShariahReviewAuthority.MayIssueRulings(type))
        {
            return Result(OwnershipDecisionStatus.AuthorityRefused,
                ["authority type '" + Text(reviewer, "AuthorityType") + "' may not issue rulings"], decided, false, false);
        }

        if (string.IsNullOrWhiteSpace(Text(reviewer, "AuthorityReference")) || string.IsNullOrWhiteSpace(Text(reviewer, "RulingArtifactReference")))
        {
            return Result(OwnershipDecisionStatus.AuthorityRefused, ["an authority reference and a ruling artifact reference are required"], decided, false, false);
        }

        if (Text(decision, "Methodology") != Text(package, "Methodology") || Text(decision, "Clause") != Text(package, "Clause"))
        {
            return Result(OwnershipDecisionStatus.ScopeRefused, ["the decision must answer AAOIFI-SS21 clause 3/4/4"], decided, false, false);
        }

        if (Text(decision, "Basis").Contains("3/4/3", StringComparison.Ordinal))
        {
            return Result(OwnershipDecisionStatus.ScopeRefused, ["clause 3/4/3 is unresolved and cannot be the basis of this answer"], decided, false, false);
        }

        var given = decision.GetProperty("CategoryDecisions");

        foreach (var id in categories)
        {
            var entry = given.TryGetProperty(id, out var e) ? e : default;
            var value = entry.ValueKind == JsonValueKind.Object ? Text(entry, "Decision") : string.Empty;

            if (value.Length == 0)
            {
                decided[id] = "Unresolved";
            }
            else if (!AllowedDecisions.Contains(value, StringComparer.Ordinal))
            {
                problems.Add(id + ": '" + value + "' is not an allowed decision");
            }
            else if (value == "Conditional" && string.IsNullOrWhiteSpace(Text(entry, "ConditionText")))
            {
                problems.Add(id + ": a Conditional decision needs explicit condition text");
            }
            else
            {
                decided[id] = value;
            }
        }

        if (problems.Count > 0)
        {
            return Result(OwnershipDecisionStatus.Malformed, problems, decided, false, false);
        }

        return Result(OwnershipDecisionStatus.Recorded, [], decided,
            !string.IsNullOrWhiteSpace(Text(decision, "ZeroEvidenceRule")),
            !string.IsNullOrWhiteSpace(Text(decision, "CompletenessRule")));
    }

    private static OwnershipDecisionResult Result(
        OwnershipDecisionStatus status, IReadOnlyList<string> problems, IDictionary<string, string> decided, bool zero, bool complete) =>
        new(status, problems, new SortedDictionary<string, string>(decided, StringComparer.Ordinal), zero, complete);

    private static IEnumerable<string> Flatten(string path, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in element.EnumerateObject())
                {
                    foreach (var line in Flatten(path + "." + p.Name, p.Value))
                    {
                        yield return line;
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var key = item.ValueKind == JsonValueKind.Object
                        ? Text(item, "Id") is { Length: > 0 } id ? id : Text(item, "Clause")
                        : null;

                    foreach (var line in Flatten(path + "[" + key + "]", item))
                    {
                        yield return line;
                    }
                }

                break;

            case JsonValueKind.String:
                yield return path + "=" + element.GetString();
                break;

            case JsonValueKind.Number:
                yield return path + "=" + element.GetDecimal().ToString(CultureInfo.InvariantCulture);
                break;

            default:
                yield return path + "=" + element.ValueKind;
                break;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
