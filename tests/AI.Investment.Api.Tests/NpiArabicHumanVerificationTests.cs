using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The SHAR-REVIEW-NPI-R human gate: the Arabic text of SS21 3/4/4 to 3/4/6/4 must be verified by a
/// human before any owner NPI research interpretation can seal, a correction forces successor
/// matrices, and methodology-source requests never carry a personal identifier.
/// </summary>
public sealed class NpiArabicHumanVerificationTests
{
    private static readonly string[] RequiredClauses = ["3/4/4", "3/4/5", "3/4/6", "3/4/6/1", "3/4/6/4"];

    private static readonly string[] ScannedRoots = ["src", "scripts"];

    private static string DeclarationPath(string name) => Universe.RepositoryPath("declarations", "shariah-review", name);

    private static JsonElement Template() =>
        JsonDocument.Parse(File.ReadAllText(DeclarationPath("npi-arabic-human-verification-template.json"))).RootElement;

    private static JsonElement Review() =>
        JsonDocument.Parse(File.ReadAllText(DeclarationPath("npi-official-source-review.json"))).RootElement;

    /// <summary>A synthetic, fully answered record built from the template. Test data only.</summary>
    private static JsonObject Filled(string role = "ProjectOwnerArabicVerification")
    {
        var record = JsonNode.Parse(File.ReadAllText(DeclarationPath("npi-arabic-human-verification-template.json")))!.AsObject();
        record["Verifier"]!["Role"] = role;

        foreach (var clause in record["Clauses"]!.AsArray())
        {
            clause!["Status"] = "VERIFIED";
            clause["VerifiedArabic"] = clause["ClaudeTranscription"]!.GetValue<string>();
        }

        return record;
    }

    private static JsonObject Clause(JsonObject record, string id) =>
        record["Clauses"]!.AsArray().Single(c => c!["Clause"]!.GetValue<string>() == id)!.AsObject();

    private static NpiArabicVerificationResult Validate(JsonNode? record) =>
        NpiArabicHumanVerification.Validate(Template(), record is null ? null : JsonDocument.Parse(record.ToJsonString()).RootElement);

    private static string Digest(JsonNode record) =>
        NpiArabicHumanVerification.Digest(JsonDocument.Parse(record.ToJsonString()).RootElement);

    // ---- the packet template ----------------------------------------------------------------------------

    /// <summary>
    /// The template is bound to the reviewed source: same PDF digest, same page images, and the
    /// transcription the review relied on for each load-bearing clause.
    /// </summary>
    [Fact]
    public void Template_is_bound_to_the_reviewed_source_and_transcription()
    {
        var template = Template();
        var review = Review();

        var arabic = review.GetProperty("SourceManifest").EnumerateArray().Single(s => s.GetProperty("Id").GetString() == "SS21-AR");
        Assert.Equal(arabic.GetProperty("Sha256").GetString(), template.GetProperty("Source").GetProperty("Sha256").GetString());

        var pages = review.GetProperty("ArabicPageImages").GetProperty("Pages");
        var aligned = review.GetProperty("ClauseAlignment").EnumerateArray()
            .ToDictionary(c => c.GetProperty("Clause").GetString()!, c => c.GetProperty("Arabic").GetString()!);

        var clauses = template.GetProperty("Clauses").EnumerateArray().ToList();
        Assert.Equal(RequiredClauses, clauses.Select(c => c.GetProperty("Clause").GetString()));

        foreach (var clause in clauses)
        {
            var page = clause.GetProperty("PdfPage").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(pages.GetProperty(page).GetString(), clause.GetProperty("PageImageSha256").GetString());
            Assert.True(clause.GetProperty("RequiredForSeal").GetBoolean());

            var transcription = clause.GetProperty("ClaudeTranscription").GetString()!;
            var reviewed = aligned[clause.GetProperty("Clause").GetString()!];

            // 3/4/6/4 was quoted with an ellipsis in the review; the packet carries the whole clause.
            if (reviewed.EndsWith(" ...", StringComparison.Ordinal))
            {
                Assert.StartsWith(reviewed[..^4], transcription, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(reviewed, transcription);
            }
        }
    }

    /// <summary>The template is neutral: no role, no status, no Arabic answer, nothing defaulted.</summary>
    [Fact]
    public void Template_is_neutral_with_no_default_answer()
    {
        var template = Template();

        Assert.Equal(JsonValueKind.Null, template.GetProperty("Verifier").GetProperty("Role").ValueKind);
        Assert.DoesNotContain("QualifiedShariahScholar", template.GetProperty("Verifier").GetProperty("PermittedRoles")
            .EnumerateArray().Select(r => r.GetString()));

        foreach (var clause in template.GetProperty("Clauses").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, clause.GetProperty("Status").ValueKind);
            Assert.Equal(JsonValueKind.Null, clause.GetProperty("VerifiedArabic").ValueKind);
            Assert.Equal(JsonValueKind.Null, clause.GetProperty("Correction").ValueKind);
        }

        Assert.Equal(NpiArabicVerificationStatus.VerifierRoleNotPermitted,
            NpiArabicHumanVerification.Validate(template, template).Status);
    }

    /// <summary>
    /// Repository state: with no human verification record, no owner NPI research interpretation may
    /// exist - the model's own transcription is never a verification.
    /// </summary>
    [Fact]
    public void No_owner_npi_interpretation_exists_without_a_validated_human_verification()
    {
        var recordPath = DeclarationPath("npi-arabic-human-verification.json");
        var interpretationPath = DeclarationPath("owner-npi-research-interpretation.json");

        if (!File.Exists(recordPath))
        {
            Assert.False(File.Exists(interpretationPath));
            return;
        }

        var verification = NpiArabicHumanVerification.Validate(Template(), JsonDocument.Parse(File.ReadAllText(recordPath)).RootElement);
        Assert.True(verification.Complete, string.Join("; ", verification.Problems));
    }

    // ---- failure injections -----------------------------------------------------------------------------

    /// <summary>A: no human verification - refused, and the V1 matrices cannot seal.</summary>
    [Fact]
    public void A_no_human_verification_refuses_the_seal()
    {
        var result = Validate(null);

        Assert.Equal(NpiArabicVerificationStatus.NotProvided, result.Status);
        Assert.False(result.Complete);
        Assert.False(NpiArabicHumanVerification.V1MatricesSealable(result));
    }

    /// <summary>A complete verification with no correction permits sealing against the V1 matrices.</summary>
    [Fact]
    public void Complete_verification_without_correction_is_sealable_against_v1()
    {
        var result = Validate(Filled());

        Assert.Equal(NpiArabicVerificationStatus.VerifiedAsTranscribed, result.Status);
        Assert.True(NpiArabicHumanVerification.V1MatricesSealable(result));
    }

    /// <summary>B: one clause unverified - refused.</summary>
    [Theory]
    [InlineData("3/4/4")]
    [InlineData("3/4/5")]
    [InlineData("3/4/6")]
    [InlineData("3/4/6/1")]
    [InlineData("3/4/6/4")]
    public void B_one_unverified_clause_refuses(string clause)
    {
        var record = Filled();
        Clause(record, clause)["Status"] = null;

        var result = Validate(record);

        Assert.Equal(NpiArabicVerificationStatus.Incomplete, result.Status);
        Assert.False(NpiArabicHumanVerification.V1MatricesSealable(result));
    }

    /// <summary>B: a clause removed from the record - refused.</summary>
    [Fact]
    public void B_missing_clause_refuses()
    {
        var record = Filled();
        record["Clauses"]!.AsArray().Remove(Clause(record, "3/4/6/1"));

        Assert.Equal(NpiArabicVerificationStatus.Incomplete, Validate(record).Status);
    }

    /// <summary>C: a human correction means the V1 question and option matrices cannot seal.</summary>
    [Fact]
    public void C_corrected_arabic_blocks_the_v1_matrices()
    {
        var record = Filled();
        var clause = Clause(record, "3/4/4");
        clause["Status"] = "CORRECTION";
        clause["Correction"] = "نص مصحح";
        clause["VerifiedArabic"] = "نص مصحح";

        var result = Validate(record);

        Assert.Equal(NpiArabicVerificationStatus.VerifiedWithCorrections, result.Status);
        Assert.True(result.Complete);
        Assert.Equal(["3/4/4"], result.CorrectedClauses);
        Assert.False(NpiArabicHumanVerification.V1MatricesSealable(result));
    }

    /// <summary>G and H: AI and qualified-scholar authority are not text-verifier roles.</summary>
    [Theory]
    [InlineData("AIModelTranscription")]
    [InlineData("Claude")]
    [InlineData("QualifiedShariahScholar")]
    [InlineData("ShariahBoard")]
    [InlineData("")]
    public void G_H_non_text_verifier_roles_are_refused(string role)
    {
        Assert.Equal(NpiArabicVerificationStatus.VerifierRoleNotPermitted, Validate(Filled(role)).Status);
    }

    /// <summary>Both permitted roles validate.</summary>
    [Theory]
    [InlineData("IndependentArabicTextVerifier")]
    [InlineData("ProjectOwnerArabicVerification")]
    public void Permitted_text_verifier_roles_validate(string role)
    {
        Assert.Equal(NpiArabicVerificationStatus.VerifiedAsTranscribed, Validate(Filled(role)).Status);
    }

    /// <summary>VERIFIED with altered Arabic, or a CORRECTION identical to the transcription, is malformed.</summary>
    [Fact]
    public void Inconsistent_answers_are_malformed()
    {
        var altered = Filled();
        Clause(altered, "3/4/5")["VerifiedArabic"] = "نص آخر";
        Assert.Equal(NpiArabicVerificationStatus.MalformedAnswer, Validate(altered).Status);

        var sameCorrection = Filled();
        var clause = Clause(sameCorrection, "3/4/6");
        clause["Status"] = "CORRECTION";
        clause["Correction"] = clause["ClaudeTranscription"]!.GetValue<string>();
        Assert.Equal(NpiArabicVerificationStatus.MalformedAnswer, Validate(sameCorrection).Status);
    }

    /// <summary>A record bound to another PDF, page or page image is refused.</summary>
    [Fact]
    public void Source_or_page_mismatch_refuses()
    {
        var otherPdf = Filled();
        otherPdf["Source"]!["Sha256"] = new string('0', 64);
        Assert.Equal(NpiArabicVerificationStatus.SourceMismatch, Validate(otherPdf).Status);

        var otherPage = Filled();
        Clause(otherPage, "3/4/6/4")["PdfPage"] = 9;
        Assert.Equal(NpiArabicVerificationStatus.SourceMismatch, Validate(otherPage).Status);

        var otherImage = Filled();
        Clause(otherImage, "3/4/4")["PageImageSha256"] = new string('1', 64);
        Assert.Equal(NpiArabicVerificationStatus.SourceMismatch, Validate(otherImage).Status);
    }

    // ---- digest ---------------------------------------------------------------------------------------

    /// <summary>
    /// The verification digest is order-invariant, ignores non-semantic fields, and moves with the
    /// verified Arabic and the verifier role.
    /// </summary>
    [Fact]
    public void Verification_digest_is_semantic_and_order_invariant()
    {
        var record = Filled();
        var baseline = Digest(record);

        var reversed = Filled();
        var clauses = reversed["Clauses"]!.AsArray().Select(c => c!.DeepClone()).Reverse().ToList();
        reversed["Clauses"] = new JsonArray([.. clauses]);
        Assert.Equal(baseline, Digest(reversed));

        var dated = Filled();
        dated["VerifiedOn"] = "2026-09-26";
        dated["Purpose"] = "other wording";
        Assert.Equal(baseline, Digest(dated));

        var corrected = Filled();
        Clause(corrected, "3/4/6/1")["VerifiedArabic"] = "نص مصحح";
        Assert.NotEqual(baseline, Digest(corrected));

        Assert.NotEqual(baseline, Digest(Filled("IndependentArabicTextVerifier")));
        Assert.Matches("^[0-9a-f]{64}$", baseline);
    }

    // ---- U: privacy ------------------------------------------------------------------------------------

    /// <summary>U: the AAOIFI source request carries only the generic User-Agent.</summary>
    [Fact]
    public void U_methodology_source_request_uses_generic_user_agent()
    {
        using var request = OfficialMethodologySourceRequest.Create(new Uri("https://aaoifi.com/wp-content/uploads/2020/08/21.pdf"));

        Assert.Equal(OfficialMethodologySourceRequest.UserAgent, string.Join(' ', request.Headers.GetValues("User-Agent")));
        Assert.DoesNotContain('@', OfficialMethodologySourceRequest.UserAgent);
        Assert.Empty(UserAgentPrivacyGuard.Violations(OfficialMethodologySourceRequest.UserAgent, []));
    }

    /// <summary>U: an email address or a named personal identifier in a User-Agent is a violation.</summary>
    [Theory]
    [InlineData("AI-Investment-Analyst someone.private@example.org", "")]
    [InlineData("AI-Investment-Analyst/1.0 (a.person@example.test)", "")]
    [InlineData("AI-Investment-Analyst/1.0 Jane Example", "jane example")]
    public void U_personal_identifier_in_user_agent_is_a_violation(string userAgent, string identifier)
    {
        Assert.NotEmpty(UserAgentPrivacyGuard.Violations(userAgent, [identifier]));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://aaoifi.com/");
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        Assert.Throws<InvalidOperationException>(() => UserAgentPrivacyGuard.ThrowIfViolated(request, [identifier]));
    }

    /// <summary>The helper refuses other hosts, plain HTTP, query strings and user information.</summary>
    [Theory]
    [InlineData("https://www.sec.gov/files/company_tickers.json")]
    [InlineData("http://aaoifi.com/wp-content/uploads/2020/08/21.pdf")]
    [InlineData("https://aaoifi.com/?contact=someone%40example.org")]
    [InlineData("https://someone@aaoifi.com/")]
    public void Methodology_source_helper_refuses_other_targets(string url)
    {
        Assert.Throws<ArgumentException>(() => OfficialMethodologySourceRequest.Create(new Uri(url)));
    }

    /// <summary>
    /// U: no source or script hardcodes an email address on a User-Agent line. Operator-configured
    /// contact values are outside this scan and are reported separately.
    /// </summary>
    [Fact]
    public void U_no_hardcoded_email_on_a_user_agent_line()
    {
        var email = new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant);
        var offenders = ScannedRoots
            .SelectMany(root => Directory.EnumerateFiles(Universe.RepositoryPath(root), "*", SearchOption.AllDirectories))
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".ps1", StringComparison.Ordinal)
                || path.EndsWith(".cmd", StringComparison.Ordinal) || path.EndsWith(".sh", StringComparison.Ordinal))
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .SelectMany(path => File.ReadLines(path).Select(line => (path, line)))
            .Where(x => (x.line.Contains("User-Agent", StringComparison.OrdinalIgnoreCase) || x.line.Contains("UserAgent", StringComparison.Ordinal))
                && email.IsMatch(x.line))
            .Select(x => x.path)
            .ToList();

        Assert.Empty(offenders);
    }
}
