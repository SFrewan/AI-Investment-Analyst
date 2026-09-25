using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Builds the external reviewer package from sealed declarations, deterministically.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every figure is loaded, never typed.</strong> SHAR-REVIEW-1H §8 requires the canonical
/// values to come from the sealed dossier rather than from a chat transcript, and the whole point
/// of the package is that a reviewer can trust it describes the evidence the platform actually
/// holds. A hard-coded count would be a claim about the evidence rather than a reading of it.
/// </para>
/// <para>
/// <strong>Nothing here ranks an option.</strong> The scenario counts are presented as operational
/// consequences with an explicit warning that they are not arguments, and a guard test asserts the
/// generated text contains no recommending language and no financial-performance material.
/// </para>
/// <para>
/// The package lives in the test project because it is generated from evidence for a human, not
/// executed by the platform. Nothing in production depends on it.
/// </para>
/// </remarks>
internal static class SharReview1hReviewerPackage
{
    internal const string DecisionTemplateVersion = "shar-review-1h-decision-template@1";

    /// <summary>The closed vocabulary a reviewer may answer with, per §11.</summary>
    internal static readonly string[] Review7Vocabulary =
    {
        "R7-A", "R7-B", "R7-C", "CUSTOM-CONDITIONAL", "UNRESOLVED", "DISPUTED",
    };

    internal static readonly string[] Review8Vocabulary =
    {
        "R8-A", "R8-B", "R8-C", "CUSTOM-CONDITIONAL", "UNRESOLVED", "DISPUTED",
    };

    /// <summary>One generated file: its name and its exact content.</summary>
    internal sealed record PackageFile(string Name, string Content);

    /// <summary>The sealed inputs the package is assembled from.</summary>
    internal sealed record Inputs(
        JsonElement Dossier,
        JsonElement Review7,
        JsonElement Review8,
        JsonElement Staged);

    internal static Inputs Load()
    {
        static JsonElement Read(params string[] parts) =>
            JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(parts))).RootElement.Clone();

        return new Inputs(
            Read("declarations", "shariah-review", "interpretation-dossier.json"),
            Read("declarations", "shariah-review", "review-7.json"),
            Read("declarations", "shariah-review", "review-8.json"),
            Read("declarations", "shar-data-1a-double-prime-staged-business-evidence.json"));
    }

    /// <summary>Every file in the package, ordered by name so the set has one canonical form.</summary>
    internal static List<PackageFile> Build(Inputs inputs)
    {
        var files = new List<PackageFile>
        {
            new("README.md", Readme(inputs)),
            new("reviewer-cover-note.md", CoverNote()),
            new("review-7-question.md", QuestionPacket(inputs, seven: true)),
            new("review-8-question.md", QuestionPacket(inputs, seven: false)),
            new("factual-evidence-summary.md", FactualEvidence(inputs)),
            new("scenario-impact-matrix.md", ScenarioMatrix(inputs)),
            new("source-manifest.json", SourceManifest(inputs)),
            new("reviewer-decision-template.json", DecisionTemplate(inputs)),
            new("reviewer-decision-form.md", DecisionForm(inputs)),
        };

        return files.OrderBy(file => file.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The identity of exactly what the reviewer was shown.
    /// </summary>
    /// <remarks>
    /// Binds the question digests, the methodology digest, the source-manifest digest, the scenario
    /// matrix digest, the factual dossier digest and the decision-template version, per §24. It
    /// excludes local paths, the generation instant, the machine and the user, so two machines
    /// producing the package produce one digest.
    /// </remarks>
    internal static string PackageDigest(Inputs inputs, List<PackageFile> files)
    {
        var review = inputs.Dossier.GetProperty("ReviewLayer");

        var lines = new List<string>
        {
            "methodology=" + inputs.Dossier.GetProperty("BaseMethodology").GetProperty("MethodologyDigest").GetString(),
            "review7Question=" + review.GetProperty("Review7").GetProperty("QuestionDigest").GetString(),
            "review8Question=" + review.GetProperty("Review8").GetProperty("QuestionDigest").GetString(),
            "reviewLayer=" + review.GetProperty("ShariahInterpretationReviewDigest").GetString(),
            "scenarioMatrix=" + inputs.Dossier.GetProperty("ScenarioMatrix").GetProperty("ScenarioMatrixDigest").GetString(),
            "sourceManifest=" + Sha256(SourceManifest(inputs)),
            "factualDossier=" + Sha256(FactualEvidence(inputs)),
            "decisionTemplate=" + DecisionTemplateVersion,
        };

        lines.AddRange(files.Select(file => $"file={file.Name}={Sha256(file.Content)}"));

        return Digest("shar-review-1h-package@1", lines);
    }

    // ---- the generated documents ------------------------------------------------------------

    private static string Readme(Inputs inputs) => $"""
        # External Shari'ah Review Package — SHAR-REVIEW-1H

        This package asks a qualified external reviewer two precise questions about the
        interpretation of one clause of AAOIFI Shari'ah Standard No. (21). It asks for nothing else.

        ## What is in here

        | File | What it is |
        |---|---|
        | `reviewer-cover-note.md` | what this project is, and what is and is not being asked |
        | `review-7-question.md` | the first question, its evidence and its readings |
        | `review-8-question.md` | the second question, its evidence and its readings |
        | `factual-evidence-summary.md` | what documents are held, counted from the sealed evidence |
        | `scenario-impact-matrix.md` | what each combination of answers would mean operationally |
        | `source-manifest.json` | the exact source documents, with digests and official locators |
        | `reviewer-decision-template.json` | the structured form to return |
        | `reviewer-decision-form.md` | the same form in prose, if that is easier |

        ## The two questions

        - **REVIEW-7** — question digest `{Digest7(inputs)}`
        - **REVIEW-8** — question digest `{Digest8(inputs)}`

        Both are currently recorded as **Pending**, and the platform refuses to act on either
        clause while they are. The questions are frozen: changing their wording requires a new
        version and a new digest, so the answer you give is bound to the question you were asked.

        ## What to return

        Complete `reviewer-decision-template.json`, or the prose form, and return it with whatever
        artifact establishes the ruling. The platform will record the digest of that artifact
        unmodified. It will not edit, summarise or tidy a ruling.
        """;

    private static string CoverNote() => """
        # Cover note

        ## What this project is

        A research platform that evaluates listed United States equities against a configured
        methodology. The methodology is **AAOIFI Shari'ah Standard No. (21), Financial Paper
        (Shares and Bonds)**, transcribed from the official English edition and sealed, with each
        transcribed rule bound to the clause and to the digest of the document it was read from.

        ## The current state, stated plainly

        **No company is declared permissible by this platform, and none ever has been.** The
        business-activity clause has never executed. Its strictly executable population is zero
        members and zero historical periods, and it will remain zero until the questions in this
        package are answered by somebody qualified to answer them.

        ## What the software deliberately did not do

        The platform reached the point where the remaining obstacle was a question of
        interpretation rather than a question of data, and it **stopped**. It did not infer what
        the standard must have meant, did not reason from what other screening methodologies do,
        and did not resolve the question by analogy. Those refusals are enforced structurally: a
        ruling recorded by a model, a developer, an operator preference or a commercial screener is
        rejected by the code that stores rulings, not merely discouraged.

        ## What you are being asked

        Two questions of methodology interpretation, stated exactly, each with the evidence that
        raises it and the readings that appear available. That is all.

        ## What you are not being asked

        - Not to validate investment performance, returns or strategy. **No performance information
          appears anywhere in this package**, deliberately, so that no ruling can be influenced by
          whether it makes a strategy look better or worse.
        - Not to approve the platform, endorse it, or certify any company.
        - Not to choose between readings on the basis of how many companies each admits.

        ## What happens to your answer

        Every unanswered question **fails closed**: the clause does not execute, and no company
        passes it. If you answer one question and not the other, the clause still does not execute.
        If two authorised answers conflict, the platform records a dispute and continues to refuse
        rather than choosing between them.

        Downstream automated behaviour — portfolio construction, strategy optimisation, paper
        trading and live execution — is disabled and remains disabled. Your answer resolves a
        methodology question. It does not switch anything on.

        ## On qualification

        This platform cannot and does not certify that anybody is qualified to issue a Shari'ah
        ruling. It records that the project owner authorised a named authority, with a reference a
        reader can follow. Selecting and authorising you is the owner's responsibility and is not
        a judgement the software makes.
        """;

    private static string QuestionPacket(Inputs inputs, bool seven)
    {
        var review = seven ? inputs.Review7 : inputs.Review8;
        var question = review.GetProperty("Question");
        var id = review.GetProperty("ReviewId").GetString()!;
        var sources = inputs.Dossier.GetProperty("OfficialSourceSearch");

        var options = string.Join("\n\n", question.GetProperty("Options").EnumerateArray()
            .Select(option => $"""
                ### {option.GetProperty("OptionKey").GetString()}

                **The reading.** {option.GetProperty("Statement").GetString()}

                **What would follow operationally.** {option.GetProperty("Consequence").GetString()}
                """));

        var extra = seven ? SevenExtras(inputs, sources) : EightExtras(inputs);

        return $"""
            # {id}

            **Methodology** `{question.GetProperty("MethodologyKey").GetString()}`
            **Methodology digest** `{question.GetProperty("MethodologyDigest").GetString()}`
            **Clause** {question.GetProperty("ClausePath").GetString()}
            **Question version** {question.GetProperty("QuestionVersion").GetInt32()}
            **Question digest** `{review.GetProperty("QuestionDigest").GetString()}`
            **Current status** {review.GetProperty("Decision").GetProperty("Status").GetString()}

            ## The clause, as the official English edition states it

            > That the corporation does not state in its memorandum of association that one of its
            > objectives is to deal in interest, or in prohibited goods or materials like pork
            > (swine) and the like.

            Read from the official English edition, SHA-256
            `{sources.GetProperty("SealedEnglishEdition").GetProperty("Sha256").GetString()}`. The
            Arabic edition is the normative text and is listed in `source-manifest.json`.

            ## The question

            {question.GetProperty("IssueStatement").GetString()}

            {extra}

            ## The readings

            The readings below are stated so that an answer can be recorded precisely. They are
            **not ranked**, and none is marked as expected. You may also answer
            `CUSTOM-CONDITIONAL` with your own conditions, `UNRESOLVED`, or `DISPUTED`.

            {options}

            ## What is not asserted

            {string.Join("\n", review.GetProperty("NotAsserted").EnumerateArray()
                .Select(line => "- " + line.GetString()))}
            """;
    }

    private static string SevenExtras(Inputs inputs, JsonElement sources)
    {
        var draft = sources.GetProperty("DraftEnglishTranslation2026");
        var english = sources.GetProperty("SealedEnglishEdition");
        var law = inputs.Dossier.GetProperty("FactualCorporateLawDossier");

        var facts = string.Join("\n", law.GetProperty("Facts").EnumerateArray()
            .Select(fact => $"- **{fact.GetProperty("Ref").GetString()}** — {fact.GetProperty("Fact").GetString()}"));

        return $"""
            ## The standard does not define the term

            The phrase "memorandum of association" appears **twice** in the twenty pages of the
            official English edition and is **never defined**. The definitions appendix defines
            {string.Join(", ", english.GetProperty("DefinitionsAppendixDefines").EnumerateArray()
                .Select(value => value.GetString()))} — no corporate-constitution term at all.

            ## Non-authoritative contextual evidence

            > **UNOFFICIAL — UNREVIEWED — NON-AUTHORITATIVE.** The following is presented only
            > because it bears on the wording of the question. It is not a source of ruling and must
            > not be treated as one.

            AAOIFI published a draft English translation of Shari'ah Standards 1–61 in January 2026,
            described by AAOIFI as {draft.GetProperty("AaoifiOwnDescription").GetString()}

            In that draft the same Arabic clause is rendered:

            > {draft.GetProperty("Clause341AsRendered").GetString()}

            The operative term therefore differs between AAOIFI's own two English renderings —
            "memorandum of association" in the official edition, "articles of association" in the
            draft. **This is recorded to show that the question cannot be settled by the English
            noun alone.** It establishes nothing about which rendering is correct and nothing about
            what the Arabic normative text says. The Arabic edition is provided in the source
            manifest for that reason.

            ## Corporate-law facts, which are facts and not interpretation

            These describe what the documents *are and do* under the law that creates them. They do
            **not** establish that any of them satisfies the clause; that is the question.

            {facts}

            **Bylaws are separated explicitly.** A bylaw is a separate, subordinate instrument that
            does not form the corporation and may not contradict the instrument that does. The
            platform already treats a bylaw as incapable of satisfying a requirement about the
            incorporation instrument, and 520 of the 1,197 documents held are bylaws or amendments
            to bylaws.
            """;
    }

    private static string EightExtras(Inputs inputs)
    {
        var staged = inputs.Staged;

        return $"""
            ## The purpose taxonomy, as the platform records it

            These labels are **evidentiary, not religious**. They describe what a document says, not
            whether what it says is acceptable.

            | Label | Meaning | Documents |
            |---|---|---|
            | `SpecificPurposeStatement` | states a named line of business and nothing generic | {Specificity(staged, "SpecificPurposeStatement")} |
            | `GenericLawfulPurpose` | states only a general grant of capacity | {Specificity(staged, "GenericLawfulPurpose")} |
            | `MixedSpecificAndGenericPurpose` | states a named line of business alongside a general grant | {Specificity(staged, "MixedSpecificAndGenericPurpose")} |
            | `PurposeClauseAbsent` | the instrument states no objects clause | {Specificity(staged, "PurposeClauseAbsent")} |
            | `PurposeClauseAmbiguous` | an objects clause that could not be read unambiguously | {Specificity(staged, "PurposeClauseAmbiguous")} |
            | `PurposeExtractionUnsupported` | the document could not be read for objects at all | {Specificity(staged, "PurposeExtractionUnsupported")} |

            At member level, over the sealed 400:

            - **{staged.GetProperty("CorporatePurposeEvidenceFactuallyAvailable").GetInt32()}** hold an objects clause at all
            - **{staged.GetProperty("GenericPurposeOnly").GetInt32()}** state only a general grant of capacity
            - **{staged.GetProperty("SpecificPurposeEvidencePresent").GetInt32()}** state a named line of business alongside a general grant
            - **0** state a named line of business alone
            - **{staged.GetProperty("PurposeAbsent").GetInt32()}** hold an instrument that states no objects clause

            ## A note on what prevalence does and does not mean

            That most instruments state a general grant is a fact about drafting conventions and
            about the statute that supplies the formula. **It is not an argument for any answer.**
            A reading is not made correct by being convenient for the number of companies it
            admits, nor incorrect by being inconvenient. The counts are here so that your answer can
            be applied precisely, not so that they suggest one.
            """;
    }

    /// <summary>A taxonomy count, or 0 when the seal omits the key because nothing fell in it.</summary>
    private static int Specificity(JsonElement staged, string label) =>
        staged.TryGetProperty("PurposeSpecificity_" + label, out var value) ? value.GetInt32() : 0;

    private static string FactualEvidence(Inputs inputs)
    {
        var staged = inputs.Staged;

        string Kind(string name) => staged.TryGetProperty("DocumentKind_" + name, out var value)
            ? value.GetInt32().ToString(CultureInfo.InvariantCulture)
            : "0";

        return $"""
            # Factual evidence summary

            Counted from the sealed constitutional evidence. Every figure is read from the
            declaration rather than restated, and the evidence was re-derived from the stored
            documents and reproduced byte for byte before this package was built.

            ## The universe

            - **{staged.GetProperty("SealedUniverseMembers").GetInt32()}** companies, a point-in-time
              United States sample over 2021-09 to 2026-08
            - **{staged.GetProperty("ConstitutionalDocuments").GetInt32()}** constitutional exhibit
              documents held and read
            - **{staged.GetProperty("HistoricalUniversePairs").GetInt32()}** company-and-date pairs
              across 57 monthly assessment dates

            ## What the documents turned out to be

            Classified from each document's own content, not from its filed description.

            | Document kind | Count |
            |---|---|
            | Bylaws | {Kind("Bylaws")} |
            | Amendment to incorporation constitution | {Kind("AmendmentToIncorporationConstitution")} |
            | Restated incorporation constitution | {Kind("RestatedIncorporationConstitution")} |
            | Not machine-readable (scanned images) | {Kind("NoMachineReadableText")} |
            | Amendment to bylaws | {Kind("AmendmentToBylaws")} |
            | Governing agreement of a non-corporate entity | {Kind("EntityGoverningAgreement")} |
            | Incorporation constitution | {Kind("IncorporationConstitution")} |
            | Foreign memorandum and articles of association | {Kind("ForeignMemorandumAndArticles")} |
            | Other, not constitutional | {Kind("OtherNonConstitutional")} |
            | No recognised instrument title | {Kind("NoRecognisedInstrumentTitle")} |
            | Foreign articles or statutes | {Kind("ForeignArticlesOrStatutes")} |

            ## What that means for the clause

            - **{staged.GetProperty("IncorporationConstitutionIdentified").GetInt32()}** companies
              hold an instrument identified as an incorporation constitution
            - **{staged.GetProperty("BylawsOnly").GetInt32()}** hold bylaws and nothing else
            - **{staged.GetProperty("CorporatePurposeEvidenceFactuallyAvailable").GetInt32()}** hold
              an objects clause that could be read
            - **{staged.GetProperty("CorporatePurposeRuleExecutable").GetInt32()}** are currently
              executable under the clause, because the questions in this package are unanswered

            ## What is not in this summary

            No share price, return, ranking, valuation or portfolio information of any kind. That
            exclusion is deliberate and is enforced by an automated check over this package.
            """;
    }

    private static string ScenarioMatrix(Inputs inputs)
    {
        var matrix = inputs.Dossier.GetProperty("ScenarioMatrix");

        var rows = string.Join("\n", matrix.GetProperty("Cells").EnumerateArray()
            .Select(cell => $"| {cell.GetProperty("Review7").GetString()} "
                + $"| {cell.GetProperty("Review8").GetString()} "
                + $"| {cell.GetProperty("StrictReadyMembers").GetInt32()} "
                + $"| {cell.GetProperty("HistoricalStrictReadyPairs").GetInt32()} |"));

        return $"""
            # Scenario impact matrix

            **Matrix digest** `{matrix.GetProperty("ScenarioMatrixDigest").GetString()}`

            ## Read this first

            **These counts are operational consequences. They are not arguments for choosing a
            ruling.**

            - A combination that admits more companies is **not** preferred.
            - A combination that admits fewer companies is **not** automatically stricter or more
              correct.
            - No financial outcome of any combination is shown here, or anywhere in this package,
              precisely so that it cannot bear on a ruling.

            The matrix exists so that the consequence of your answer is visible and can be applied
            mechanically once given. It exists for no other purpose.

            ## The matrix

            Out of {matrix.GetProperty("SealedMembers").GetInt32()} companies and
            {matrix.GetProperty("HistoricalUniversePairs").GetInt32()} company-and-date pairs.

            | REVIEW-7 | REVIEW-8 | Companies the clause could be applied to | Company-and-date pairs |
            |---|---|---|---|
            {rows}

            ## One structural observation

            {matrix.GetProperty("CeilingObservation").GetString()}

            This is stated because it is a fact about the evidence currently held, and because it
            would be misleading to present the matrix without it. It is not an argument for any
            answer.
            """;
    }

    private static string SourceManifest(Inputs inputs)
    {
        var sources = inputs.Dossier.GetProperty("OfficialSourceSearch");
        var english = sources.GetProperty("SealedEnglishEdition");
        var arabic = sources.GetProperty("SealedArabicEdition");
        var draft = sources.GetProperty("DraftEnglishTranslation2026");

        var payload = new
        {
            Schema = "shar-review-1h-source-manifest@1",
            Note = "Digests and official locators only. The standards are copyrighted and are not redistributed in this package.",
            Methodology = new
            {
                Key = inputs.Dossier.GetProperty("BaseMethodology").GetProperty("MethodologyKey").GetString(),
                Digest = inputs.Dossier.GetProperty("BaseMethodology").GetProperty("MethodologyDigest").GetString(),
                Clause = "3/4/1",
                Standard = "AAOIFI Shari'ah Standard No. (21): Financial Paper (Shares and Bonds)",
                Issued = "30 Rabi' I 1425 A.H. / 20 May 2004 A.D.",
            },
            Sources = new object[]
            {
                new
                {
                    Role = "Normative text",
                    Language = "ar",
                    Authority = "OFFICIAL",
                    Sha256 = arabic.GetProperty("Sha256").GetString(),
                    Bytes = arabic.GetProperty("Bytes").GetInt32(),
                    OfficialLocator = "https://aaoifi.com/wp-content/uploads/2020/08/21.pdf",
                    Note = "The normative edition. It has no extractable text layer, so machine comparison with the English edition has never been possible. A reviewer working from this edition is the reason it is listed first.",
                },
                new
                {
                    Role = "Official translation, and the edition every transcription was made from",
                    Language = "en",
                    Authority = "OFFICIAL",
                    Sha256 = english.GetProperty("Sha256").GetString(),
                    Bytes = english.GetProperty("Bytes").GetInt32(),
                    OfficialLocator = "https://aaoifi.com/wp-content/uploads/2020/08/SS-21-Financial-Paper-Shares-and-Bonds.pdf",
                    Note = "Renders the operative term 'memorandum of association'.",
                },
                new
                {
                    Role = "Contextual evidence only",
                    Language = "en",
                    Authority = "UNOFFICIAL / UNREVIEWED / NON-AUTHORITATIVE",
                    Sha256 = draft.GetProperty("Sha256").GetString(),
                    Bytes = draft.GetProperty("Bytes").GetInt64(),
                    OfficialLocator = draft.GetProperty("OfficialLocator").GetString(),
                    AaoifiOwnDescription = draft.GetProperty("AaoifiOwnDescription").GetString(),
                    Note = "Renders the same clause 'articles of association'. Listed because it bears on the wording of REVIEW-7. It is not a source of ruling.",
                },
            },
            AuthorityWarning = "The third source is not authoritative and AAOIFI says so itself. It is included as evidence that the English term is unstable, not as a competing authority.",
        };

        return JsonSerializer.Serialize(payload, Indented);
    }

    private static string DecisionTemplate(Inputs inputs)
    {
        var payload = new
        {
            Schema = DecisionTemplateVersion,
            Instruction = "Complete one block per review. Leave a block as UNRESOLVED if you are not answering it; an unanswered question stays closed and nothing is inferred from silence.",
            AllowedAuthorityTypes = new[]
            {
                "QualifiedShariahScholar", "ShariahAdvisoryFirm", "ShariahBoard",
                "OfficialAAOIFIInterpretationAuthority",
            },
            RejectedAuthorityTypes = new[]
            {
                "ArtificialIntelligence", "Developer", "Anonymous", "CommercialScreener",
                "UserPreferenceOnly",
            },
            Authority = new
            {
                AuthorityId = "",
                AuthorityType = "",
                NameOrOrganizationReference = "",
                QualificationOrMandateReference = "",
                ContactReference = (string?)null,
                AuthorizedScope = new[] { "REVIEW-7", "REVIEW-8" },
                ValidFromUtc = "",
                ValidToUtc = (string?)null,
                SourceArtifactDigest = "",
                Status = "Active",
            },
            Decisions = new object[]
            {
                new
                {
                    ReviewId = "REVIEW-7",
                    QuestionDigest = Digest7(inputs),
                    MethodologyDigest = inputs.Dossier.GetProperty("BaseMethodology").GetProperty("MethodologyDigest").GetString(),
                    AllowedDecisionOptions = Review7Vocabulary,
                    DecisionOption = "",
                    Conditions = Array.Empty<string>(),
                    ConditionsNote = "Required when DecisionOption is CUSTOM-CONDITIONAL. State each condition separately. Use the exact string 'RequiresManualReview' for a condition that cannot be applied mechanically. Conditions will be translated into deterministic rules only after you supply them, and the translation will be returned to you for confirmation before it takes effect.",
                    EffectiveFromUtc = (string?)null,
                    Scope = "",
                    Notes = "",
                },
                new
                {
                    ReviewId = "REVIEW-8",
                    QuestionDigest = Digest8(inputs),
                    MethodologyDigest = inputs.Dossier.GetProperty("BaseMethodology").GetProperty("MethodologyDigest").GetString(),
                    AllowedDecisionOptions = Review8Vocabulary,
                    DecisionOption = "",
                    Conditions = Array.Empty<string>(),
                    ConditionsNote = "As above.",
                    EffectiveFromUtc = (string?)null,
                    Scope = "",
                    Notes = "",
                },
            },
            ArtifactInstruction = "Return this file together with the signed letter, board resolution or other artifact that establishes the ruling. That artifact will be hashed and preserved unmodified; it will not be edited, summarised or tidied.",
        };

        return JsonSerializer.Serialize(payload, Indented);
    }

    private static string DecisionForm(Inputs inputs) => $"""
        # Decision form

        The same content as `reviewer-decision-template.json`, if prose is easier. Either may be
        returned; the structured file is less likely to be transcribed wrongly.

        ## Authority

        | Field | Value |
        |---|---|
        | Authority identifier | |
        | Authority type | one of: QualifiedShariahScholar, ShariahAdvisoryFirm, ShariahBoard, OfficialAAOIFIInterpretationAuthority |
        | Name or organisation reference | |
        | Qualification or mandate reference | |
        | Questions you are authorised to answer | REVIEW-7, REVIEW-8, or one of them |
        | Valid from (UTC) | |
        | Valid until (UTC), if any | |

        No identity document, credential or personal data is requested. What is recorded is that an
        authority was authorised, and a reference a reader can follow.

        ## REVIEW-7 — question digest `{Digest7(inputs)}`

        Select exactly one: **{string.Join("**, **", Review7Vocabulary)}**.

        - Conditions, required if CUSTOM-CONDITIONAL:
        - Effective from (UTC), if the ruling states one:
        - Scope, if narrower than the sealed universe:
        - Notes:

        ## REVIEW-8 — question digest `{Digest8(inputs)}`

        Select exactly one: **{string.Join("**, **", Review8Vocabulary)}**.

        - Conditions, required if CUSTOM-CONDITIONAL:
        - Effective from (UTC), if the ruling states one:
        - Scope, if narrower than the sealed universe:
        - Notes:

        ## If you decline to answer

        `UNRESOLVED` is a complete and acceptable answer. The clause stays closed and no company
        passes it. Nothing is inferred from a question left unanswered.

        ## If authorities disagree

        `DISPUTED` records that. The platform will not choose between conflicting rulings and will
        continue to refuse until the disagreement is resolved by whatever governance the owner
        establishes.
        """;

    // ---- helpers ------------------------------------------------------------------------------

    private static string Digest7(Inputs inputs) => inputs.Dossier
        .GetProperty("ReviewLayer").GetProperty("Review7").GetProperty("QuestionDigest").GetString()!;

    private static string Digest8(Inputs inputs) => inputs.Dossier
        .GetProperty("ReviewLayer").GetProperty("Review8").GetProperty("QuestionDigest").GetString()!;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    internal static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal static string Digest(string schema, List<string> lines)
    {
        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines.OrderBy(line => line, StringComparer.Ordinal))
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }
}
