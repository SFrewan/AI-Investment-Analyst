using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Infrastructure.Compliance;

/// <summary>
/// A sealed interpretive review question and whatever decision has been recorded against it,
/// parsed from a declaration file.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Parses content, never reads a file.</strong> The same shape
/// <see cref="ShariahMethodologyDeclaration"/> uses, and for the same reason: the caller owns file
/// access and the loader owns verification. It matters more here, because the decision document a
/// resolved review cites will in general be a scholar's signed artifact that this repository has
/// no business holding.
/// </para>
/// <para>
/// <strong>The loader cannot manufacture a resolution.</strong> Every declaration is handed to
/// <see cref="ShariahInterpretationDecision.Create"/>, which refuses an active decision without an
/// authorised authority kind, a followable reference and a document digest. A declaration file
/// edited to claim <c>Resolved</c> by a <c>ModelGeneratedNote</c> is rejected at parse time rather
/// than loaded and filtered downstream.
/// </para>
/// </remarks>
public sealed class ShariahInterpretationReviewDeclaration
{
    private ShariahInterpretationReviewDeclaration(
        ShariahInterpretationQuestion question,
        ShariahInterpretationDecision decision)
    {
        Question = question;
        Decision = decision;
    }

    /// <summary>The question exactly as it was sealed.</summary>
    public ShariahInterpretationQuestion Question { get; }

    /// <summary>The decision recorded against it, which is <c>Pending</c> until a reviewer answers.</summary>
    public ShariahInterpretationDecision Decision { get; }

    public static ShariahInterpretationReviewDeclaration Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new DomainValidationException(nameof(json), "the declaration is empty.");
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var schema = String(root, "Schema");

        if (!string.Equals(schema, ExpectedSchema, StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.UnknownDeclarationSchema",
                $"'{schema}' is not '{ExpectedSchema}'. A declaration written against another "
                + "schema may mean something different by the same field names.");
        }

        var questionElement = Object(root, "Question");

        var options = Array(questionElement, "Options")
            .Select(option => ShariahInterpretationOption.Create(
                String(option, "OptionKey"),
                String(option, "Statement"),
                String(option, "Consequence")))
            .ToList();

        var question = ShariahInterpretationQuestion.Create(
            String(root, "ReviewId"),
            String(questionElement, "MethodologyKey"),
            String(questionElement, "MethodologyDigest"),
            String(questionElement, "ClausePath"),
            questionElement.GetProperty("QuestionVersion").GetInt32(),
            String(questionElement, "IssueStatement"),
            options);

        var declaredQuestionDigest = String(root, "QuestionDigest");

        if (!string.Equals(declaredQuestionDigest, question.Digest(), StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.QuestionDigestMismatch",
                $"The declaration states question digest {declaredQuestionDigest} and the question "
                + $"it contains digests to {question.Digest()}. The wording was changed without "
                + "resealing, so no decision recorded against it can be trusted to answer it.");
        }

        var decisionElement = Object(root, "Decision");

        var status = Enum<ShariahDecisionStatus>(decisionElement, "Status");
        var authority = Enum<ShariahDecisionAuthorityKind>(decisionElement, "AuthorityKind");

        var conditions = decisionElement.TryGetProperty("Conditions", out var conditionArray)
            ? conditionArray.EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToList()
            : new List<string>();

        var decision = ShariahInterpretationDecision.Create(
            question,
            status,
            Optional(decisionElement, "ChosenOptionKey"),
            conditions,
            OptionalInstant(decisionElement, "EffectiveFromUtc"),
            String(decisionElement, "Scope"),
            authority,
            Optional(decisionElement, "AuthorityReference"),
            Optional(decisionElement, "DecisionDocumentDigest"),
            Instant(decisionElement, "RecordedAtUtc"),
            Optional(decisionElement, "SupersedesDecisionDigest"),
            Optional(decisionElement, "Notes") ?? string.Empty);

        var declaredDecisionDigest = String(root, "DecisionDigest");

        if (!string.Equals(declaredDecisionDigest, decision.Digest(), StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException(
                "ShariahInterpretation.DecisionDigestMismatch",
                $"The declaration states decision digest {declaredDecisionDigest} and the decision "
                + $"it contains digests to {decision.Digest()}. Something was edited after sealing.");
        }

        return new ShariahInterpretationReviewDeclaration(question, decision);
    }

    private const string ExpectedSchema = "shariah-interpretation-review@1";

    private static JsonElement Object(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : throw new DomainValidationException(name, "must be an object.");

    private static JsonElement.ArrayEnumerator Array(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : throw new DomainValidationException(name, "must be an array.");

    private static string String(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new DomainValidationException(name, "must be a string.");

    private static string? Optional(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static T Enum<T>(JsonElement parent, string name)
        where T : struct, Enum
    {
        var text = String(parent, name);

        return System.Enum.TryParse<T>(text, ignoreCase: false, out var parsed)
            ? parsed
            : throw new DomainValidationException(name, $"'{text}' is not a {typeof(T).Name}.");
    }

    private static DateTime Instant(JsonElement parent, string name) => DateTime
        .Parse(String(parent, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        .ToUniversalTime();

    private static DateTime? OptionalInstant(JsonElement parent, string name) =>
        Optional(parent, name) is { } text && !string.IsNullOrWhiteSpace(text)
            ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime()
            : null;
}
