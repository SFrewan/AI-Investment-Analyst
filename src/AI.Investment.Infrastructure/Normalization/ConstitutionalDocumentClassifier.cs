using System.Globalization;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// Whether an exhibit type declared on a filing index is an Article 3 exhibit.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A prefix match on "EX-3" is wrong, and it was measured to be wrong.</strong> It accepts
/// <c>EX-31.1</c> and <c>EX-32.1</c> - the Section 302 and Section 906 certifications every annual
/// report carries - and a 150-filing probe in SHAR-DATA-1A′ duly counted 9 EX-31.1, 8 EX-31.2, 8
/// EX-32.1 and 7 EX-32.2 as constitutional documents before the rule was corrected.
/// </para>
/// <para>
/// The rule lives here, in production, rather than in the test that found the defect, because a
/// guard that only exists inside one canary protects only that canary. The character after
/// <c>EX-3</c> must not be a digit: <c>EX-3</c>, <c>EX-3.1</c>, <c>EX-3.2</c> and <c>EX-3(II)</c>
/// are charters or bylaws; <c>EX-31</c> and <c>EX-32</c> are certifications and have nothing to
/// say about a corporation's objects.
/// </para>
/// <para>
/// <strong>And passing this check is not a classification.</strong> It decides only that an
/// exhibit is a <em>candidate</em>. What the document is comes from
/// <see cref="ConstitutionalDocumentClassifier"/> reading its content.
/// </para>
/// </remarks>
public static class ConstitutionalExhibitType
{
    /// <summary>The prefix an Article 3 exhibit type begins with.</summary>
    public const string ArticleThreePrefix = "EX-3";

    /// <summary>
    /// Whether a filer-declared exhibit type is an Article 3 exhibit and not a certification.
    /// </summary>
    public static bool IsArticleThreeExhibit(string? declaredType)
    {
        if (string.IsNullOrWhiteSpace(declaredType))
        {
            return false;
        }

        var type = declaredType.Trim();

        if (!type.StartsWith(ArticleThreePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // EX-3 exactly, or EX-3 followed by anything that is not a digit. A digit here means the
        // exhibit is EX-30..EX-39 - in practice EX-31 and EX-32, the Sarbanes-Oxley pair.
        return type.Length == ArticleThreePrefix.Length
            || !char.IsAsciiDigit(type[ArticleThreePrefix.Length]);
    }
}

/// <summary>
/// What a document filed as an Article 3 exhibit actually turns out to be, read from its content.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Named for the instrument, never for a conclusion about the issuer.</strong> No member
/// of this enum says a company is eligible, permissible or anything of the kind. The enum answers
/// "what is this document", which is a question about paper.
/// </para>
/// <para>
/// <strong>Bylaws are a member of this enum and are not a charter.</strong> They govern internal
/// procedure - meetings, officers, quorum - and ordinarily state no corporate objects at all.
/// SHAR-DATA-1A′ found real bylaws filed under EX-3.1 and EX-3.2, so this is a measured hazard
/// rather than a theoretical one, and <see cref="ConstitutionalDocumentKinds.IsIncorporationInstrument"/>
/// excludes them by name.
/// </para>
/// </remarks>
public enum ConstitutionalDocumentKind
{
    /// <summary>The content carries no title this classifier recognises. Never assumed to be a charter.</summary>
    Unknown = 0,

    /// <summary>An original certificate or articles of incorporation, or an equivalent formation instrument.</summary>
    IncorporationConstitution = 1,

    /// <summary>An amended and restated, or restated, incorporation instrument.</summary>
    RestatedIncorporationConstitution = 2,

    /// <summary>A certificate or articles of amendment to an incorporation instrument.</summary>
    AmendmentToIncorporationConstitution = 3,

    /// <summary>A memorandum and articles of association, the instrument AAOIFI's clause names.</summary>
    ForeignMemorandumAndArticles = 4,

    /// <summary>Articles of association, statutes, or a constitution under home-jurisdiction terminology.</summary>
    ForeignArticlesOrStatutes = 5,

    /// <summary>Bylaws or bye-laws. Internal procedure; not an incorporation instrument.</summary>
    Bylaws = 6,

    /// <summary>An amendment to bylaws.</summary>
    AmendmentToBylaws = 7,

    /// <summary>A secretary's or officer's certificate attesting to something, not the instrument itself.</summary>
    OfficerOrSecretaryCertificate = 8,

    /// <summary>A Section 302 or Section 906 certification. Never constitutional, under any exhibit number.</summary>
    SarbanesOxleyCertification = 9,

    /// <summary>A document whose title is recognised and is not a constitutional instrument.</summary>
    OtherNonConstitutional = 10,

    /// <summary>
    /// The governing agreement of a non-corporate entity - a limited liability company agreement,
    /// a limited partnership agreement.
    /// </summary>
    /// <remarks>
    /// Held apart deliberately. These instruments do often state a purpose, but whether one is the
    /// equivalent of AAOIFI's "memorandum of association" is the same class of question as
    /// REVIEW-7 and is not answered by putting it in the charter bucket.
    /// </remarks>
    EntityGoverningAgreement = 11,
}

/// <summary>Which document kinds are incorporation instruments, and which are not.</summary>
public static class ConstitutionalDocumentKinds
{
    /// <summary>
    /// Whether a kind is an instrument of incorporation, as opposed to internal governance.
    /// </summary>
    /// <remarks>
    /// <strong>This is the boundary clause 3/4/1 cares about, and bylaws are on the wrong side of
    /// it.</strong> A bylaw document cannot satisfy a corporate-purpose requirement, and neither
    /// can an officer's certificate or a Sarbanes-Oxley certification. Whether any of the
    /// instruments that <em>are</em> on the right side is an acceptable equivalent of AAOIFI's
    /// named "memorandum of association" is REVIEW-7 and is not decided here.
    /// </remarks>
    public static bool IsIncorporationInstrument(ConstitutionalDocumentKind kind) => kind switch
    {
        ConstitutionalDocumentKind.IncorporationConstitution => true,
        ConstitutionalDocumentKind.RestatedIncorporationConstitution => true,
        ConstitutionalDocumentKind.AmendmentToIncorporationConstitution => true,
        ConstitutionalDocumentKind.ForeignMemorandumAndArticles => true,
        ConstitutionalDocumentKind.ForeignArticlesOrStatutes => true,
        _ => false,
    };

    /// <summary>Whether a kind is a bylaw instrument, which can never stand in for a charter.</summary>
    public static bool IsBylawInstrument(ConstitutionalDocumentKind kind) =>
        kind is ConstitutionalDocumentKind.Bylaws or ConstitutionalDocumentKind.AmendmentToBylaws;
}

/// <summary>Why a document could not be classified from its content, when it could not.</summary>
public enum ConstitutionalClassificationRefusal
{
    /// <summary>Classified. Not a refusal.</summary>
    None = 0,

    /// <summary>The bytes carry no extractable text - an image scan, or an unreadable encoding.</summary>
    NoMachineReadableText = 1,

    /// <summary>Text was read and carries no instrument title this classifier recognises.</summary>
    NoRecognisedInstrumentTitle = 2,

    /// <summary>
    /// The text is not in a language this classifier reads, so its meaning cannot be established
    /// deterministically.
    /// </summary>
    /// <remarks>
    /// A refusal, never a translation. Machine translation would create authoritative evidence out
    /// of a guess about meaning, which is exactly what a deterministic evidence path may not do.
    /// </remarks>
    LanguageNotSupported = 3,
}

/// <summary>What a document is, and the title text that says so.</summary>
/// <param name="Kind">The instrument this document's own content names it as.</param>
/// <param name="Refusal">Why there is no classification, when there is none.</param>
/// <param name="MatchedTitle">The exact text matched, so a reviewer can check the call.</param>
/// <param name="MatchOffset">Where in the extracted plain text the title was found.</param>
public sealed record ConstitutionalDocumentClassification(
    ConstitutionalDocumentKind Kind,
    ConstitutionalClassificationRefusal Refusal,
    string MatchedTitle,
    int MatchOffset)
{
    /// <summary>Whether the document was classified at all.</summary>
    public bool IsClassified => Refusal == ConstitutionalClassificationRefusal.None;
}

/// <summary>
/// Decides what a document filed as an Article 3 exhibit is, by reading it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Metadata cannot answer this, and that was measured.</strong> Of the 1,197 EX-3 exhibits
/// SHAR-DATA-1A′ located across the sealed 400, 1,085 carry no usable filer description - the
/// description is "EX-3.1" or "EXHIBIT 3.1" or blank. The exhibit number is not authority either:
/// the same probe found "AMENDED AND RESTATED BY-LAWS" filed as EX-3.1, and a certificate of
/// designation filed as EX-3.1 beside it. So the only thing left that can tell a charter from a
/// bylaw is the document.
/// </para>
/// <para>
/// <strong>The rule is the title, and only the title.</strong> A constitutional instrument states
/// what it is in its first lines, and everything after that is provisions. Searching the whole
/// document would be actively wrong rather than merely wasteful: bylaws refer to "the Certificate
/// of Incorporation" constantly, so a whole-document search for that phrase classifies bylaws as
/// charters - the precise error §8 of this stage exists to prevent. The title region is bounded at
/// <see cref="TitleRegionLength"/> characters of extracted plain text.
/// </para>
/// <para>
/// <strong>Earliest match wins, then longest.</strong> "AMENDED AND RESTATED CERTIFICATE OF
/// INCORPORATION" contains "CERTIFICATE OF INCORPORATION", and "CERTIFICATE OF AMENDMENT TO THE
/// RESTATED CERTIFICATE OF INCORPORATION" contains both. Taking the match that starts earliest
/// resolves all three to the instrument the document announces itself as, deterministically and
/// without a precedence table anybody has to maintain.
/// </para>
/// <para>
/// <strong>No model, no summary, no inference from context.</strong> A neighbouring exhibit being
/// a charter says nothing about this one, and a filename containing "charter" says nothing at all.
/// </para>
/// </remarks>
public static partial class ConstitutionalDocumentClassifier
{
    /// <summary>
    /// This classifier's generation, bound into every classification locator.
    /// </summary>
    /// <remarks>
    /// Bumped whenever classification semantics change, for the same reason
    /// <see cref="BusinessDisclosureSectionExtractor.Version"/> is: evidence built from a
    /// classifier is only as identifiable as the classifier is.
    /// </remarks>
    public const int Version = 1;

    /// <summary>The classifier identity recorded on every classified document.</summary>
    public static string ClassifierId { get; } =
        "ConstitutionalDocumentClassifier@" + Version.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// How much of the document's plain text counts as its title region.
    /// </summary>
    /// <remarks>
    /// Generous enough to clear an exhibit header, a conformed-copy stamp and a state filing
    /// endorsement, and far short of the first substantive article. It is a structural bound on
    /// where a document announces itself, not a judgement about any document's contents.
    /// </remarks>
    public const int TitleRegionLength = 4000;

    /// <summary>
    /// The shortest plain text that can carry a title at all.
    /// </summary>
    /// <remarks>
    /// Below this the bytes are a stub, a redirect or an image wrapper, and calling the result
    /// "no recognised title" would confuse an unreadable document with a readable unrecognised one.
    /// </remarks>
    public const int MinimumReadableLength = 40;

    /// <summary>
    /// The shortest plain text that can carry a title <em>and</em> any provision at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Below this, the bytes are an exhibit header wrapped around a picture.</strong> A
    /// scanned charter reaches EDGAR as an HTML file containing the exhibit number, some
    /// non-breaking spaces and an <c>&lt;img&gt;</c> tag: its whole plain text is about thirty
    /// characters. A real one-page certificate of amendment is thousands. Forty-four of the 1,197
    /// documents in this stage's corpus are of the first kind, and every one of them was verified
    /// by reading it.
    /// </para>
    /// <para>
    /// The bound matters because without it those documents reached the language test, which found
    /// no English function words in "EX-3.1 2 ex3-1.htm Exhibit 3.1" and called twelve image scans
    /// foreign-language documents. A stub and a document in a language this path does not read are
    /// different facts and must not share an answer.
    /// </para>
    /// </remarks>
    public const int MinimumClassifiableLength = 200;

    /// <summary>Classifies a document from its own content.</summary>
    public static ConstitutionalDocumentClassification Classify(string documentText)
    {
        ArgumentNullException.ThrowIfNull(documentText);

        var plain = BusinessDisclosureSectionExtractor.PlainText(documentText);

        if (plain.Length < MinimumClassifiableLength)
        {
            return Refused(ConstitutionalClassificationRefusal.NoMachineReadableText);
        }

        var title = plain.Length <= TitleRegionLength ? plain : plain[..TitleRegionLength];

        var best = Best(title);

        if (best is not null)
        {
            return new ConstitutionalDocumentClassification(
                best.Value.Kind, ConstitutionalClassificationRefusal.None,
                best.Value.Text, best.Value.Offset);
        }

        // Nothing recognised. Before saying so, decide whether that is because the document is in
        // a language this classifier does not read - which is a different answer, and the one
        // §16 of this stage requires for a foreign instrument whose meaning cannot be established
        // without translating it.
        return Refused(
            IsLikelyNonEnglish(title)
                ? ConstitutionalClassificationRefusal.LanguageNotSupported
                : ConstitutionalClassificationRefusal.NoRecognisedInstrumentTitle);
    }

    private static ConstitutionalDocumentClassification Refused(ConstitutionalClassificationRefusal refusal) =>
        new(ConstitutionalDocumentKind.Unknown, refusal, string.Empty, 0);

    /// <summary>The earliest, then longest, recognised instrument title in the region.</summary>
    private static (ConstitutionalDocumentKind Kind, string Text, int Offset)? Best(string title)
    {
        (ConstitutionalDocumentKind Kind, string Text, int Offset)? best = null;

        foreach (var (pattern, kind) in Signatures)
        {
            var match = pattern.Match(title);

            if (!match.Success)
            {
                continue;
            }

            if (best is null
                || match.Index < best.Value.Offset
                || (match.Index == best.Value.Offset && match.Length > best.Value.Text.Length))
            {
                best = (kind, match.Value, match.Index);
            }
        }

        return best;
    }

    /// <summary>
    /// Whether a title region is probably not English.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately crude and deliberately one-directional: it is used only to choose between two
    /// refusals, never to classify anything. A document that trips it is refused as
    /// <see cref="ConstitutionalClassificationRefusal.LanguageNotSupported"/> and a document that
    /// does not is refused as unrecognised. Neither outcome produces evidence.
    /// </para>
    /// <para>
    /// The test is the density of Latin letters outside ASCII plus the absence of the commonest
    /// English function words. An English charter contains "of" and "the" in its first lines;
    /// a French or German one does not.
    /// </para>
    /// </remarks>
    private static bool IsLikelyNonEnglish(string title)
    {
        var letters = 0;
        var nonAscii = 0;

        foreach (var character in title)
        {
            if (!char.IsLetter(character))
            {
                continue;
            }

            letters++;

            if (!char.IsAscii(character))
            {
                nonAscii++;
            }
        }

        if (letters == 0)
        {
            return false;
        }

        if (nonAscii * 10 > letters)
        {
            return true;
        }

        return !EnglishFunctionWords().IsMatch(title);
    }

    /// <summary>
    /// The instrument titles, as the documents themselves print them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Order in this table is not precedence.</strong> The winner is chosen by position in
    /// the document, so adding a pattern cannot silently outrank an existing one - it can only win
    /// where it genuinely appears earlier. The table is grouped for reading, not for priority.
    /// </para>
    /// <para>
    /// <strong>The Sarbanes-Oxley entries are here even though
    /// <see cref="ConstitutionalExhibitType"/> already excludes EX-31 and EX-32.</strong> Two
    /// independent guards, because the exhibit-type guard depends on a filer declaring the type
    /// correctly and this one does not depend on metadata at all. A certification mis-filed as
    /// EX-3.1 gets through the first and is caught by the second.
    /// </para>
    /// </remarks>
    private static readonly (Regex Pattern, ConstitutionalDocumentKind Kind)[] Signatures =
    [
        // ---- never constitutional, whatever the exhibit number says -------------------------
        (SarbanesOxleyTitle(), ConstitutionalDocumentKind.SarbanesOxleyCertification),
        (OfficerCertificateTitle(), ConstitutionalDocumentKind.OfficerOrSecretaryCertificate),

        // ---- bylaws, and amendments to them --------------------------------------------------
        (BylawAmendmentTitle(), ConstitutionalDocumentKind.AmendmentToBylaws),
        (BylawTitle(), ConstitutionalDocumentKind.Bylaws),

        // ---- incorporation instruments ---------------------------------------------------------
        (CharterAmendmentTitle(), ConstitutionalDocumentKind.AmendmentToIncorporationConstitution),
        (RestatedCharterTitle(), ConstitutionalDocumentKind.RestatedIncorporationConstitution),
        (CharterTitle(), ConstitutionalDocumentKind.IncorporationConstitution),

        // ---- home-jurisdiction terminology -------------------------------------------------------
        (MemorandumTitle(), ConstitutionalDocumentKind.ForeignMemorandumAndArticles),
        (ForeignArticlesTitle(), ConstitutionalDocumentKind.ForeignArticlesOrStatutes),

        // ---- recognised, and not a constitutional instrument -----------------------------------
        (GoverningAgreementTitle(), ConstitutionalDocumentKind.EntityGoverningAgreement),
        (OtherRecognisedTitle(), ConstitutionalDocumentKind.OtherNonConstitutional),
    ];

    private const RegexOptions TitleOptions =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>Section 302 and Section 906 certifications, in the forms filers print them.</summary>
    [GeneratedRegex(
        @"CERTIFICATION[S]?\s+(PURSUANT\s+TO|REQUIRED\s+BY|OF\s+(THE\s+)?(PRINCIPAL\s+|CHIEF\s+))"
        + @"|PURSUANT\s+TO\s+(SECTION|RULE)\s*(302|906|13a-14|15d-14)"
        + @"|18\s*U\.?\s*S\.?\s*C\.?\s*(SECTION\s*|SEC\.\s*|§\s*)?1350"
        + @"|SARBANES\s*[-–—]?\s*OXLEY",
        TitleOptions)]
    private static partial Regex SarbanesOxleyTitle();

    /// <summary>A secretary's or officer's certificate: an attestation, not the instrument.</summary>
    [GeneratedRegex(
        @"(ASSISTANT\s+|CORPORATE\s+|CHIEF\s+\w+\s+)?"
        + @"(SECRETARY|OFFICER|TREASURER|PRESIDENT)(?:'|’)?S\s+CERTIFICATE"
        + @"|CERTIFICATE\s+OF\s+THE\s+((ASSISTANT|CORPORATE)\s+)?(SECRETARY|OFFICER|TREASURER)",
        TitleOptions)]
    private static partial Regex OfficerCertificateTitle();

    /// <summary>
    /// An amendment to bylaws, which a restatement of bylaws is not.
    /// </summary>
    /// <remarks>
    /// "AMENDED AND RESTATED BY-LAWS" is a complete set of bylaws and is matched by
    /// <see cref="BylawTitle"/>; "AMENDMENT NO. 1 TO THE BY-LAWS" replaces part of one and is
    /// matched here. The distinction is the noun: an amendment names what it amends.
    /// </remarks>
    [GeneratedRegex(
        @"AMENDMENT\s+(NO\.?\s*\d+\s+)?TO\s+(THE\s+)?([A-Z][\w'’\-]*\s+){0,6}?BY\s*[-–—]?\s*E?\s*[-–—]?\s*LAWS"
        + @"|AMENDMENT\s+TO\s+ARTICLE\s+[IVXLCDM0-9]+[^.]{0,40}?BY\s*[-–—]?\s*E?\s*[-–—]?\s*LAWS",
        TitleOptions)]
    private static partial Regex BylawAmendmentTitle();

    /// <summary>
    /// Bylaws under every name the corpus uses for them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>"Code of regulations" is Ohio's statutory name for bylaws</strong>, not a different
    /// kind of instrument: Ohio Revised Code §1701.11 gives a corporation "regulations" where
    /// Delaware gives it bylaws. Cardinal Health and Diamond Hill both file theirs as EX-3.x, and
    /// without this alternative an Ohio corporation's bylaws are unrecognised - which is a worse
    /// answer than the right one but a much better answer than "charter".
    /// </para>
    /// <para>
    /// "Bye-laws" is the Bermuda and Cayman spelling and is handled by the same expression.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"\bBY\s*[-–—]?\s*E?\s*[-–—]?\s*LAWS\b"
        + @"|\bCODE\s+OF\s+REGULATIONS\b",
        TitleOptions)]
    private static partial Regex BylawTitle();

    /// <summary>
    /// A certificate or articles of amendment, and the statutory instruments that amend a charter
    /// without restating it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every alternative here is a named instrument under some state's corporation statute rather
    /// than a phrase one filer happened to use. "Articles supplementary" is Maryland's
    /// (Corporations &amp; Associations §2-208) and is how a Maryland REIT creates a class of
    /// preferred shares - five issuers in this corpus file one. "Certificate of designation",
    /// "certificate of elimination" and "certificate of withdrawal" are the Delaware and Nevada
    /// family for creating, retiring and withdrawing a series. "Amendment after issuance of stock"
    /// is the name Nevada's own filing system gives a certificate of amendment under NRS 78.385.
    /// </para>
    /// <para>
    /// <strong>All of them amend the charter and none of them states an object.</strong> They are
    /// classified as incorporation instruments because that is what they are, and they duly come
    /// out as <c>PurposeClauseAbsent</c>, which is a fact about the instrument rather than a gap.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"(CERTIFICATE|ARTICLES)\s+OF\s+(AMENDMENT|DESIGNATION[S]?|CHANGE|CORRECTION|ELIMINATION|WITHDRAWAL|MERGER\s+AND\s+AMENDMENT)"
        + @"|ARTICLES\s+SUPPLEMENTARY"
        + @"|AMENDMENT\s+AFTER\s+ISSUANCE\s+OF\s+STOCK"
        + @"|AMENDMENT\s+(NO\.?\s*\d+\s+)?TO\s+(THE\s+)?([A-Z][\w'’\-]*\s+){0,6}?"
        + @"(CERTIFICATE|ARTICLES)\s+OF\s+(INCORPORATION|FORMATION|ORGANI[SZ]ATION)"
        + @"|AMENDMENT\s+TO\s+ARTICLE\s+[IVXLCDM0-9]+[^.]{0,40}?(CERTIFICATE|ARTICLES)\s+OF\s+INCORPORATION",
        TitleOptions)]
    private static partial Regex CharterAmendmentTitle();

    /// <summary>A restated or amended-and-restated incorporation instrument.</summary>
    [GeneratedRegex(
        @"((SECOND|THIRD|FOURTH|FIFTH|SIXTH|SEVENTH|EIGHTH|NINTH|TENTH)\s+)?"
        + @"(AMENDED\s+AND\s+RESTATED|RESTATED|COMPOSITE|CONFORMED)\s+"
        + @"(CERTIFICATE|ARTICLES)\s+OF\s+(INCORPORATION|FORMATION|ORGANI[SZ]ATION|LIMITED\s+PARTNERSHIP)",
        TitleOptions)]
    private static partial Regex RestatedCharterTitle();

    /// <summary>An original incorporation or formation instrument.</summary>
    [GeneratedRegex(
        @"(CERTIFICATE|ARTICLES)\s+OF\s+(INCORPORATION|FORMATION|ORGANI[SZ]ATION|LIMITED\s+PARTNERSHIP)"
        + @"|CHARTER\s+OF\s+INCORPORATION",
        TitleOptions)]
    private static partial Regex CharterTitle();

    /// <summary>
    /// A memorandum of association, with or without articles beside it.
    /// </summary>
    /// <remarks>
    /// The one instrument AAOIFI's clause 3/4/1 names by name. Recognising it is still not
    /// resolving REVIEW-7, which asks the converse question: whether the instruments that are
    /// <em>not</em> called this may stand in for it.
    /// </remarks>
    [GeneratedRegex(
        @"MEMORANDUM\s+(AND\s+ARTICLES\s+)?OF\s+ASSOCIATION"
        + @"|MEMORANDUM\s+OF\s+INCORPORATION",
        TitleOptions)]
    private static partial Regex MemorandumTitle();

    /// <summary>Articles of association, statutes, or a constitution, under home terminology.</summary>
    [GeneratedRegex(
        @"ARTICLES\s+OF\s+ASSOCIATION"
        + @"|\bSTATUTE[S]?\s+OF\s+(THE\s+)?[A-Z]"
        + @"|CONSTITUTION\s+OF\s+(THE\s+)?[A-Z]"
        + @"|\bSATZUNG\b|\bSTATUTS\b|\bESTATUTOS\b",
        TitleOptions)]
    private static partial Regex ForeignArticlesTitle();

    /// <summary>
    /// The governing agreement of a non-corporate entity, and the designations that amend one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A limited liability company agreement, a limited partnership agreement and a statutory
    /// trust's trust agreement are each that entity's constitutional instrument, and each of them
    /// does often state a purpose. <strong>They are still held apart from the corporate charter
    /// bucket deliberately.</strong> Whether any of them is an acceptable equivalent of AAOIFI's
    /// "memorandum of association" is the same question as REVIEW-7 and is not answered by
    /// dropping them in beside certificates of incorporation, which is why
    /// <see cref="ConstitutionalDocumentKinds.IsIncorporationInstrument"/> excludes this kind.
    /// </para>
    /// <para>
    /// "Share designation" is the statutory trust's analogue of a certificate of designation and
    /// is classified with the instrument it amends, for the same reason.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"((SECOND|THIRD|FOURTH|FIFTH)\s+)?(AMENDED\s+AND\s+RESTATED\s+)?"
        + @"(LIMITED\s+LIABILITY\s+COMPANY|LIMITED\s+PARTNERSHIP|OPERATING|PARTNERSHIP|TRUST)\s+AGREEMENT"
        + @"|SHARE\s+DESIGNATION",
        TitleOptions)]
    private static partial Regex GoverningAgreementTitle();

    /// <summary>
    /// Recognised titles that are plainly not constitutional instruments.
    /// </summary>
    /// <remarks>
    /// The incentive-plan alternatives are not hypothetical: this corpus contains an omnibus
    /// incentive plan and a stock-option plan amendment, both filed under EX-3.1, and both would
    /// otherwise sit in the unrecognised residue where a later reader might assume a charter.
    /// </remarks>
    [GeneratedRegex(
        @"SPECIMEN\s+(COMMON\s+|PREFERRED\s+)?(STOCK\s+)?CERTIFICATE"
        + @"|(CERTIFICATE|ARTICLES|PLAN)\s+OF\s+(MERGER|CONVERSION|DOMESTICATION|DISSOLUTION|TRUST)"
        + @"|SUBSCRIPTION\s+AGREEMENT"
        + @"|(OMNIBUS|EQUITY|STOCK\s+OPTION)\s+(AND\s+INCENTIVE\s+)?(INCENTIVE\s+)?PLAN"
        + @"|INCENTIVE\s+PLAN\b"
        + @"|INDENTURE\b",
        TitleOptions)]
    private static partial Regex OtherRecognisedTitle();

    /// <summary>The commonest English function words, used only to pick between two refusals.</summary>
    [GeneratedRegex(@"\b(the|of|and|to|shall)\b", TitleOptions)]
    private static partial Regex EnglishFunctionWords();
}
