using System.Globalization;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// How specific an incorporation instrument's statement of objects is.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This taxonomy is evidentiary and it is not a Shariah verdict.</strong> It answers
/// "what does the objects clause say about itself", which is a question about drafting. Nothing
/// here decides whether a stated object is permissible, whether a generic clause satisfies
/// AAOIFI's clause 3/4/1, or whether any company may be invested in. Those are questions for the
/// sealed methodology and for a scholar.
/// </para>
/// <para>
/// <strong>It exists because "a charter was found" and "an objective was stated" are different
/// facts.</strong> SHAR-DATA-1A′ could not tell them apart, because no instrument had been
/// opened, and recorded the distinction as the single most decision-relevant unknown left: if a
/// corporation's charter states only that it may engage in any lawful activity, no amount of
/// further acquisition will produce a stated objective, and the blocker has moved from data to
/// interpretation.
/// </para>
/// </remarks>
public enum CorporatePurposeSpecificity
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unknown = 0,

    /// <summary>The clause names business objects beyond a general grant of capacity.</summary>
    SpecificPurposeStatement = 1,

    /// <summary>The clause states only that the entity may engage in any lawful activity.</summary>
    GenericLawfulPurpose = 2,

    /// <summary>The clause names objects and also grants general lawful capacity.</summary>
    MixedSpecificAndGenericPurpose = 3,

    /// <summary>The instrument was read and states no purpose or objects clause.</summary>
    PurposeClauseAbsent = 4,

    /// <summary>
    /// A clause was located and its specificity cannot be decided, or two clauses in one
    /// instrument disagree.
    /// </summary>
    PurposeClauseAmbiguous = 5,

    /// <summary>
    /// Extraction does not apply or cannot be performed: the document is not an incorporation
    /// instrument, carries no machine-readable text, or is in a language this path does not read.
    /// </summary>
    PurposeExtractionUnsupported = 6,
}

/// <summary>One extracted objects clause, or the reason there is not one.</summary>
/// <param name="Specificity">What the clause says about itself, on the evidentiary taxonomy.</param>
/// <param name="Text">The exact normalised source excerpt. Empty when nothing was extracted.</param>
/// <param name="StartOffset">Where the clause began in the extracted plain text.</param>
/// <param name="AnchorExcerpt">The anchor phrase the clause was found by, for a reviewer to check.</param>
/// <param name="ClausesFound">How many distinct purpose clauses the instrument contained.</param>
public sealed record CorporatePurposeClause(
    CorporatePurposeSpecificity Specificity,
    string Text,
    int StartOffset,
    string AnchorExcerpt,
    int ClausesFound)
{
    /// <summary>Whether a clause was actually extracted.</summary>
    public bool IsExtracted => Text.Length > 0 && Specificity is
        CorporatePurposeSpecificity.SpecificPurposeStatement
        or CorporatePurposeSpecificity.GenericLawfulPurpose
        or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose;
}

/// <summary>
/// Pulls the statement of objects out of an incorporation instrument, deterministically.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It extracts and it labels drafting; it interprets nothing.</strong> The output is the
/// filer's own words and the offset they were found at. No summary, no paraphrase, no model. A
/// summary of a corporation's objects would be a claim nobody filed, and clause 3/4/1 is about
/// what the corporation <em>stated</em>.
/// </para>
/// <para>
/// <strong>Bylaws are refused by kind, before any text is read.</strong> A bylaw document can
/// contain the word "purpose" - committees have purposes - and extracting from one would put an
/// internal-procedure sentence where a corporate object belongs. Clause 3/4/1 asks about the
/// constitutional instrument, so only an incorporation instrument is read.
/// </para>
/// <para>
/// <strong>The generic formula is the thing worth measuring.</strong> Delaware's General
/// Corporation Law permits a charter to state its purpose as "any lawful act or activity for which
/// corporations may be organized", and most modern charters say exactly that and nothing else.
/// That is a stated purpose in the drafting sense and states no business objective, and the
/// difference decides whether the remaining blocker is data or interpretation.
/// </para>
/// </remarks>
public static partial class CorporatePurposeExtractor
{
    /// <summary>This extractor's generation, bound into every purpose-evidence locator.</summary>
    public const int Version = 1;

    /// <summary>The extractor identity recorded on every extracted clause.</summary>
    public static string ExtractorId { get; } =
        "CorporatePurposeExtractor@" + Version.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The longest a single objects clause may be before it is truncated.
    /// </summary>
    /// <remarks>
    /// A structural bound on how far a clause may run when no following clause marker is found,
    /// not a judgement about any charter. Delaware purpose clauses are one sentence; a Companies
    /// Act objects clause can enumerate dozens of objects over several pages.
    /// </remarks>
    public const int MaximumClauseLength = 12_000;

    /// <summary>How far before an anchor the enclosing clause marker is looked for.</summary>
    public const int ClauseMarkerLookBehind = 400;

    /// <summary>Extracts the objects clause an incorporation instrument states, if it states one.</summary>
    /// <param name="documentText">The document's markup or plain text.</param>
    /// <param name="kind">What the document was classified as, by content.</param>
    public static CorporatePurposeClause Extract(string documentText, ConstitutionalDocumentKind kind)
    {
        ArgumentNullException.ThrowIfNull(documentText);

        // Refused by kind, before a byte of text is read. Bylaws, certifications and officer
        // certificates are not incorporation instruments, and clause 3/4/1 asks about one.
        if (!ConstitutionalDocumentKinds.IsIncorporationInstrument(kind))
        {
            return Unsupported();
        }

        var plain = BusinessDisclosureSectionExtractor.PlainText(documentText);

        if (plain.Length < ConstitutionalDocumentClassifier.MinimumReadableLength)
        {
            return Unsupported();
        }

        var anchors = PurposeAnchor().Matches(plain);

        if (anchors.Count == 0)
        {
            return new CorporatePurposeClause(
                CorporatePurposeSpecificity.PurposeClauseAbsent, string.Empty, 0, string.Empty, 0);
        }

        var clauses = new List<(int Start, string Text, string Anchor)>();

        foreach (Match anchor in anchors)
        {
            var start = ClauseStart(plain, anchor.Index);
            var end = ClauseEnd(plain, anchor.Index + anchor.Length);

            if (end <= start)
            {
                continue;
            }

            var text = plain[start..end].Trim();

            if (text.Length == 0)
            {
                continue;
            }

            // Distinct clauses only. A charter that prints its purpose article twice - a
            // conformed copy stapled to a filing copy - states one purpose, not two.
            if (clauses.Any(existing => string.Equals(existing.Text, text, StringComparison.Ordinal)))
            {
                continue;
            }

            clauses.Add((start, text, anchor.Value.Trim()));
        }

        if (clauses.Count == 0)
        {
            return new CorporatePurposeClause(
                CorporatePurposeSpecificity.PurposeClauseAbsent, string.Empty, 0, string.Empty, 0);
        }

        var verdicts = clauses
            .Select(clause => (clause, Specificity: Classify(clause.Text)))
            .ToList();

        // The clause that carries the most information wins, and disagreement is reported rather
        // than resolved: a specific statement in one clause and a generic grant in another is the
        // Mixed case the taxonomy has a name for, not a tie to be broken.
        var distinct = verdicts
            .Select(entry => entry.Specificity)
            .Distinct()
            .ToList();

        var chosen = verdicts
            .OrderBy(entry => Rank(entry.Specificity))
            .ThenBy(entry => entry.clause.Start)
            .First();

        var specificity = distinct.Count == 1
            ? distinct[0]
            : distinct.Contains(CorporatePurposeSpecificity.SpecificPurposeStatement)
                && distinct.Contains(CorporatePurposeSpecificity.GenericLawfulPurpose)
                    ? CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose
                    : chosen.Specificity;

        return new CorporatePurposeClause(
            specificity, chosen.clause.Text, chosen.clause.Start, chosen.clause.Anchor, clauses.Count);
    }

    private static CorporatePurposeClause Unsupported() =>
        new(CorporatePurposeSpecificity.PurposeExtractionUnsupported, string.Empty, 0, string.Empty, 0);

    /// <summary>Which verdict is preferred when an instrument states several clauses.</summary>
    /// <remarks>
    /// Ordered by how much the clause actually says, most first, so an instrument that enumerates
    /// objects in one article and grants general capacity in another is represented by the
    /// enumeration rather than by the boilerplate.
    /// </remarks>
    private static int Rank(CorporatePurposeSpecificity specificity) => specificity switch
    {
        CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose => 0,
        CorporatePurposeSpecificity.SpecificPurposeStatement => 1,
        CorporatePurposeSpecificity.GenericLawfulPurpose => 2,
        CorporatePurposeSpecificity.PurposeClauseAmbiguous => 3,
        _ => 4,
    };

    /// <summary>
    /// What one clause says about itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two independent tests over the same text, and the pair of answers is the verdict. The
    /// generic test looks for the statutory formula - a grant of capacity to do anything lawful.
    /// The specific test looks for a named line of business.
    /// </para>
    /// <para>
    /// <strong>A clause that trips neither is ambiguous, not absent.</strong> The clause exists;
    /// what it says could not be decided by these rules, and calling that "no purpose stated"
    /// would report a fact about this code as a fact about the charter.
    /// </para>
    /// </remarks>
    private static CorporatePurposeSpecificity Classify(string clause)
    {
        var generic = GenericLawfulFormula().IsMatch(clause);
        var specific = SpecificObject().IsMatch(clause);

        return (specific, generic) switch
        {
            (true, true) => CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose,
            (true, false) => CorporatePurposeSpecificity.SpecificPurposeStatement,
            (false, true) => CorporatePurposeSpecificity.GenericLawfulPurpose,
            _ => CorporatePurposeSpecificity.PurposeClauseAmbiguous,
        };
    }

    /// <summary>The start of the clause containing an anchor: the nearest preceding clause marker.</summary>
    private static int ClauseStart(string plain, int anchorIndex)
    {
        var from = Math.Max(0, anchorIndex - ClauseMarkerLookBehind);
        var window = plain[from..anchorIndex];

        var markers = ClauseMarker().Matches(window);

        return markers.Count > 0 ? from + markers[^1].Index : anchorIndex;
    }

    /// <summary>The end of the clause: the next clause marker, or a bounded run.</summary>
    private static int ClauseEnd(string plain, int afterAnchor)
    {
        var limit = Math.Min(plain.Length, afterAnchor + MaximumClauseLength);
        var window = plain[afterAnchor..limit];

        var next = ClauseMarker().Match(window);

        return next.Success ? afterAnchor + next.Index : limit;
    }

    /// <summary>
    /// The phrases that open a statement of corporate objects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Anchored on the subject of the sentence rather than on the bare word "purpose", which
    /// appears in charters for unrelated reasons - "for the purpose of determining shareholders
    /// entitled to notice", "for this purpose". An anchor has to name the entity or the
    /// business, which is what an objects clause does and what a procedural sentence does not.
    /// </para>
    /// <para>
    /// The Companies Act phrasing - "the objects for which the Company is established are" - is
    /// here beside the Delaware phrasing, because §16 of this stage forbids forcing a U.S. pattern
    /// onto a foreign instrument.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"(THE\s+)?(NATURE\s+OF\s+THE\s+BUSINESS\s+(OR\s+PURPOSES?\s+)?(TO\s+BE\s+(CONDUCTED|PROMOTED))?)"
        + @"|(THE\s+)?PURPOSES?\s+(OF|FOR\s+WHICH)\s+(THE\s+)?(CORPORATION|COMPANY|ASSOCIATION|PARTNERSHIP|SOCIETY)"
        + @"\s+(IS|ARE|SHALL\s+BE|WAS|MAY\s+BE)?"
        + @"|(THE\s+)?OBJECTS?\s+(OF|FOR\s+WHICH)\s+(THE\s+)?(CORPORATION|COMPANY|ASSOCIATION|PARTNERSHIP|SOCIETY)"
        + @"|ARTICLE\s+[IVXLCDM0-9]+\s*[.:\-–—]?\s*(PURPOSES?|OBJECTS?)\b"
        + @"|\b(SECOND|THIRD|FOURTH|FIFTH)\s*[:.]\s*(THE\s+)?(PURPOSES?|OBJECTS?|NATURE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PurposeAnchor();

    /// <summary>
    /// The markers a constitutional instrument divides itself by.
    /// </summary>
    /// <remarks>
    /// The ordinal-with-colon form is Delaware's - "FIRST:", "SECOND:", "THIRD:" - and the article
    /// form is everyone else's. Both are structural features of the document rather than
    /// punctuation heuristics, which is why a clause boundary can be taken from them.
    /// </remarks>
    [GeneratedRegex(
        @"\b(FIRST|SECOND|THIRD|FOURTH|FIFTH|SIXTH|SEVENTH|EIGHTH|NINTH|TENTH|ELEVENTH|TWELFTH)\s*[:.]\s"
        + @"|\bARTICLE\s+[IVXLCDM]+\b"
        + @"|\bARTICLE\s+[0-9]+\b"
        + @"|\bCLAUSE\s+[0-9]+\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClauseMarker();

    /// <summary>
    /// A grant of capacity to do anything the law permits, in the forms charters actually print it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>One concept, several vocabularies.</strong> Delaware's §102(a)(3) safe harbour -
    /// "any lawful act or activity for which corporations may be organized" - is the commonest and
    /// was the only form the first version of this expression recognised. Reading the corpus showed
    /// the same grant written five other ways, and every one of them was being missed:
    /// </para>
    /// <list type="bullet">
    /// <item>"any <em>or all</em> lawful act or activity" - the conjunction breaks a contiguous
    /// "any lawful" match.</item>
    /// <item>"any activity within the purposes for which corporations may be incorporated" - the
    /// word "lawful" does not appear at all.</item>
    /// <item>"any business, enterprise or activity permitted by or under the Act" - the grant is
    /// by permission rather than by lawfulness, and the interposed nouns break adjacency.</item>
    /// <item>"the objects ... are unrestricted and the Company shall have full power ... to carry
    /// out any object not prohibited by the laws of the Cayman Islands" - the Cayman form, stated
    /// as an absence of restriction.</item>
    /// <item>"to do all lawful acts and things whatsoever" - "all" rather than "any".</item>
    /// </list>
    /// <para>
    /// <strong>The corrections all push the count of generic clauses up</strong>, which is the
    /// direction that strengthens this stage's central finding, so each alternative above is tied
    /// to a phrase quoted from a document in the corpus rather than to a shape that seemed likely.
    /// The pre-correction and post-correction figures are both reported.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"ANY\s+(OR\s+ALL\s+)?LAWFUL\s+(ACT|ACTS|ACTIVITY|ACTIVITIES|BUSINESS|PURPOSE|PURPOSES|THING|THINGS)"
        + @"|(ALL|ANY\s+AND\s+ALL)\s+LAWFUL\s+(ACTS?|ACTIVITIES|THINGS?|BUSINESS(ES)?|PURPOSES?)"
        + @"|ANY\s+OTHER\s+LAWFUL\s+(BUSINESS|ACT|ACTIVITY|PURPOSE)"
        + @"|ENGAGE\s+IN\s+ANY\s+(OTHER\s+)?(LAWFUL|LEGAL)\b"
        + @"|ANY\s+(BUSINESS|ACT|ACTS|ACTIVITY|ACTIVITIES|OBJECT|OBJECTS|PURPOSE|PURPOSES|ENTERPRISE)"
        + @"[^.;]{0,100}?(PERMITTED\s+BY|NOT\s+PROHIBITED|MAY\s+(LAWFULLY\s+)?BE\s+(LAWFULLY\s+)?"
        + @"(CONDUCTED|ORGANI[SZ]ED|INCORPORATED|CARRIED\s+ON|ENGAGED\s+IN|FORMED))"
        + @"|ANY\s+ACTIVITY\s+WITHIN\s+THE\s+PURPOSES\s+FOR\s+WHICH"
        + @"|ANY\s+PURPOSE\s+FOR\s+WHICH\s+(A\s+|AN\s+)?(CORPORATION|COMPAN(Y|IES)|PARTNERSHIP)"
        + @"|UNRESTRICTED\s+OBJECTS"
        + @"|OBJECTS?[^.;]{0,60}?\b(ARE|IS)\s+UNRESTRICTED"
        + @"|TO\s+DO\s+ALL\s+(SUCH\s+)?(LAWFUL\s+)?(ACTS|THINGS)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericLawfulFormula();

    /// <summary>
    /// A named line of business.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The complement of the generic formula: a clause that says what the entity is <em>for</em>.
    /// Two alternatives, both structural. The first is the standard framing - "to engage in the
    /// business of", "to carry on the business of" - with the generic continuation excluded, since
    /// "to conduct any business" is a capacity grant wearing the same verb. The second is an
    /// objects clause that enumerates: "the objects for which the Company is established are:
    /// (a) ...".
    /// </para>
    /// <para>
    /// <strong>There is no list of business verbs here, and there was.</strong> The first version
    /// of this expression accepted "to manufacture", "to lend", "to operate a" and two dozen
    /// similar verbs, on the theory that an objects clause uses them and a capacity grant does not.
    /// That is false, and the corpus said so: a REIT operating partnership whose stated purpose is
    /// "to conduct any business, enterprise or activity permitted by or under the Act" - as plain a
    /// generic grant as exists - was labelled a specific purpose statement because its <em>powers</em>
    /// clause, three sentences later, says the partnership may "borrow and lend money". Powers are
    /// what an entity may do; objects are what it is for; and every charter grants broad powers
    /// whatever its objects. The verb list was measuring the wrong clause.
    /// </para>
    /// <para>
    /// No pattern here maps to a permissible or impermissible category, and nothing downstream
    /// reads which alternative matched.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"(ENGAGE\s+IN|CARRY\s+ON|CONDUCT|TRANSACT)\s+(THE\s+)?BUSINESS(ES)?\s+OF\s+"
        + @"(?!ANY\b|A\s+LAWFUL\b|EVERY\b|ALL\b)"
        + @"|OBJECTS?\s+(FOR\s+WHICH|OF)\s+(THE\s+)?(COMPANY|CORPORATION|PARTNERSHIP)\s+"
        + @"(IS\s+(ESTABLISHED|FORMED|INCORPORATED)\s+)?(ARE|IS)\s*[:\-–—]\s*"
        + @"(\(?[A-Za-z0-9]{1,3}[.)]\s*)?TO\s+[A-Za-z]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpecificObject();
}
