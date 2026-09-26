using System.Text.Json;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Where a human verification of the SS21 Arabic clause text stands.</summary>
public enum NpiArabicVerificationStatus
{
    /// <summary>Not evaluated. The zero value.</summary>
    NotEvaluated = 0,

    /// <summary>No human verification record exists. A model transcription never substitutes for one.</summary>
    NotProvided = 1,

    /// <summary>At least one required clause has no human answer. Refused.</summary>
    Incomplete = 2,

    /// <summary>The verifier role is missing or not a permitted text-verifier role. Refused.</summary>
    VerifierRoleNotPermitted = 3,

    /// <summary>A clause is bound to a different source digest or page than the packet. Refused.</summary>
    SourceMismatch = 4,

    /// <summary>A VERIFIED or CORRECTION answer does not carry consistent Arabic. Refused.</summary>
    MalformedAnswer = 5,

    /// <summary>Every required clause verified exactly as transcribed.</summary>
    VerifiedAsTranscribed = 6,

    /// <summary>Every required clause answered, and at least one was corrected.</summary>
    VerifiedWithCorrections = 7,
}

/// <summary>The outcome of validating a human Arabic verification record.</summary>
public sealed record NpiArabicVerificationResult(
    NpiArabicVerificationStatus Status, IReadOnlyList<string> Problems, IReadOnlyList<string> CorrectedClauses)
{
    /// <summary>True when every required clause carries a human answer that validated.</summary>
    public bool Complete => Status is NpiArabicVerificationStatus.VerifiedAsTranscribed
        or NpiArabicVerificationStatus.VerifiedWithCorrections;
}

/// <summary>
/// The SHAR-REVIEW-NPI-R human gate on the Arabic text of SS21 3/4/4 to 3/4/6/4.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Text only.</strong> The record verifies what the page says. It carries no religious
/// interpretation and no owner selection, and its verifier attests to the text only: a
/// qualified-scholar role is not accepted here, and neither is any AI or model transcription.
/// </para>
/// <para>
/// <strong>A correction invalidates the V1 matrices.</strong> Whether a correction is material is itself
/// an interpretive judgement, so the guard does not make it: any correction means the SHAR-REVIEW-NPI
/// question and option matrices must be re-derived as successors before an owner selection can seal
/// against them.
/// </para>
/// </remarks>
public static class NpiArabicHumanVerification
{
    /// <summary>The roles a text verifier may hold.</summary>
    public static IReadOnlyList<string> PermittedVerifierRoles { get; } =
        ["IndependentArabicTextVerifier", "ProjectOwnerArabicVerification"];

    /// <summary>
    /// Validates a human verification record against the packet template. A null record is
    /// <see cref="NpiArabicVerificationStatus.NotProvided"/>.
    /// </summary>
    public static NpiArabicVerificationResult Validate(JsonElement template, JsonElement? record)
    {
        if (record is not { ValueKind: JsonValueKind.Object } answer)
        {
            return new NpiArabicVerificationResult(NpiArabicVerificationStatus.NotProvided, ["no human verification record"], []);
        }

        var role = answer.TryGetProperty("Verifier", out var verifier) && verifier.ValueKind == JsonValueKind.Object
            ? Text(verifier, "Role")
            : string.Empty;

        if (!PermittedVerifierRoles.Contains(role, StringComparer.Ordinal))
        {
            return new NpiArabicVerificationResult(NpiArabicVerificationStatus.VerifierRoleNotPermitted,
                ["verifier role '" + role + "' is not a permitted text-verifier role"], []);
        }

        var sourceSha = Text(template.GetProperty("Source"), "Sha256");

        if (!answer.TryGetProperty("Source", out var answerSource) || Text(answerSource, "Sha256") != sourceSha)
        {
            return new NpiArabicVerificationResult(NpiArabicVerificationStatus.SourceMismatch,
                ["the record is not bound to source " + sourceSha], []);
        }

        var answers = answer.TryGetProperty("Clauses", out var clauses) && clauses.ValueKind == JsonValueKind.Array
            ? clauses.EnumerateArray().GroupBy(c => Text(c, "Clause"), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal)
            : [];

        var incomplete = new List<string>();
        var mismatched = new List<string>();
        var malformed = new List<string>();
        var corrected = new List<string>();

        foreach (var expected in template.GetProperty("Clauses").EnumerateArray().Where(c => c.GetProperty("RequiredForSeal").GetBoolean()))
        {
            var clause = Text(expected, "Clause");

            if (!answers.TryGetValue(clause, out var found) || found.Count != 1)
            {
                incomplete.Add(clause + ": no single answer");
                continue;
            }

            var given = found[0];

            if (!given.TryGetProperty("PdfPage", out var page) || page.ValueKind != JsonValueKind.Number
                || page.GetInt32() != expected.GetProperty("PdfPage").GetInt32()
                || Text(given, "PageImageSha256") != Text(expected, "PageImageSha256"))
            {
                mismatched.Add(clause + ": page or page image does not match the packet");
                continue;
            }

            var transcription = Text(expected, "ClaudeTranscription");
            var verified = Text(given, "VerifiedArabic");
            var correction = Text(given, "Correction");

            switch (Text(given, "Status"))
            {
                case "VERIFIED":
                    if (verified != transcription || correction.Length != 0)
                    {
                        malformed.Add(clause + ": VERIFIED must repeat the transcription exactly and carry no correction");
                    }

                    break;

                case "CORRECTION":
                    if (string.IsNullOrWhiteSpace(correction) || correction == transcription || verified != correction)
                    {
                        malformed.Add(clause + ": CORRECTION must carry corrected Arabic that differs from the transcription");
                    }
                    else
                    {
                        corrected.Add(clause);
                    }

                    break;

                default:
                    incomplete.Add(clause + ": no VERIFIED or CORRECTION answer");
                    break;
            }
        }

        if (incomplete.Count > 0)
        {
            return new NpiArabicVerificationResult(NpiArabicVerificationStatus.Incomplete, incomplete, corrected);
        }

        if (mismatched.Count > 0)
        {
            return new NpiArabicVerificationResult(NpiArabicVerificationStatus.SourceMismatch, mismatched, corrected);
        }

        if (malformed.Count > 0)
        {
            return new NpiArabicVerificationResult(NpiArabicVerificationStatus.MalformedAnswer, malformed, corrected);
        }

        return corrected.Count == 0
            ? new NpiArabicVerificationResult(NpiArabicVerificationStatus.VerifiedAsTranscribed, [], [])
            : new NpiArabicVerificationResult(NpiArabicVerificationStatus.VerifiedWithCorrections, [], corrected);
    }

    /// <summary>
    /// The NpiArabicHumanVerificationDigest. Semantic lines only: source, verifier role, and each
    /// clause's page, status and verified Arabic. No date, machine or path.
    /// </summary>
    public static string Digest(JsonElement record) =>
        TotalDebtDefinition.Digest("shar-review-npi-arabic-human-verification@1",
            new[] { "source|" + Text(record.GetProperty("Source"), "Sha256"), "role|" + Text(record.GetProperty("Verifier"), "Role") }
                .Concat(record.GetProperty("Clauses").EnumerateArray().Select(c => string.Join('|', Text(c, "Clause"),
                    c.GetProperty("PdfPage").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Text(c, "PageImageSha256"), Text(c, "Status"), Text(c, "VerifiedArabic"))))
                .Order(StringComparer.Ordinal).ToList());

    /// <summary>
    /// Whether an owner NPI research interpretation may seal against the SHAR-REVIEW-NPI (V1)
    /// matrices. Only a complete verification with no correction permits it.
    /// </summary>
    public static bool V1MatricesSealable(NpiArabicVerificationResult verification) =>
        verification.Status == NpiArabicVerificationStatus.VerifiedAsTranscribed;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
