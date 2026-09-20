using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// Which disclosure a section is, in the filer's own document structure.
/// </summary>
/// <remarks>
/// Named by where the requirement comes from rather than by what it might say. A section is
/// evidence of what the issuer disclosed; it is never a classification of that disclosure.
/// </remarks>
public enum BusinessDisclosureKind
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unknown = 0,

    /// <summary>Form 10-K Item 1, "Business". The issuer's own account of what it does.</summary>
    AnnualReportBusiness = 1,

    /// <summary>Form 20-F Item 4, "Information on the Company".</summary>
    ForeignAnnualReportBusiness = 2,

    /// <summary>A constitutional document's statement of corporate purposes or objects.</summary>
    CorporatePurpose = 3,
}

/// <summary>
/// Why a section could not be extracted, when it could not.
/// </summary>
/// <remarks>
/// <strong>Every member is a refusal, and none of them is a guess.</strong> The alternative to
/// refusing is returning a section that might be the table of contents, the risk factors, or half
/// of each - and a business description that is silently the wrong text would produce a confident
/// screening result about a business the company is not in.
/// </remarks>
public enum SectionExtractionRefusal
{
    /// <summary>Extracted. Not a refusal.</summary>
    None = 0,

    /// <summary>No heading for the required item was found at all.</summary>
    HeadingNotFound = 1,

    /// <summary>A heading was found but nothing followed it before the next item.</summary>
    SectionEmpty = 2,

    /// <summary>
    /// Several candidate sections survived and no rule distinguishes them. Ambiguous rather than
    /// resolved: picking one would be choosing which description of the business to believe.
    /// </summary>
    Ambiguous = 3,

    /// <summary>The document carries no extractable text - an image scan, or an unreadable encoding.</summary>
    NoMachineReadableText = 4,

    /// <summary>The section was found and is too short to be the disclosure the form requires.</summary>
    ImplausiblyShort = 5,
}

/// <summary>One extracted disclosure section, or the reason there is not one.</summary>
/// <param name="Kind">Which disclosure was sought.</param>
/// <param name="Refusal">Why there is no text, when there is none.</param>
/// <param name="Text">The extracted section, whitespace-normalised. Empty on a refusal.</param>
/// <param name="StartOffset">Where the section began in the extracted plain text.</param>
/// <param name="Length">How long the section is, in characters of plain text.</param>
/// <param name="HeadingExcerpt">The heading line it was found by, for a reviewer to check.</param>
/// <param name="CandidateHeadings">How many candidate headings the document contained.</param>
/// <param name="TightCandidates">
/// How many candidate spans contained no second copy of the sought heading.
/// </param>
/// <param name="BestCandidateLength">The longest candidate span, in characters.</param>
/// <param name="RunnerUpCandidateLength">The second-longest candidate span, or zero.</param>
public sealed record BusinessDisclosureSection(
    BusinessDisclosureKind Kind,
    SectionExtractionRefusal Refusal,
    string Text,
    int StartOffset,
    int Length,
    string HeadingExcerpt,
    int CandidateHeadings,
    int TightCandidates = 0,
    int BestCandidateLength = 0,
    int RunnerUpCandidateLength = 0)
{
    public bool IsExtracted => Refusal == SectionExtractionRefusal.None && Text.Length > 0;
}

/// <summary>
/// Pulls an issuer's own business disclosure out of an annual report, deterministically.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It extracts; it does not interpret.</strong> The output is the filer's text and the
/// locator it was found at. Nothing here decides what the business is, whether any activity falls
/// in a category, or whether a category is permissible. Those are the sealed AAOIFI methodology's
/// questions, and answering any of them with a keyword search would be inventing a religious
/// ruling out of string matching.
/// </para>
/// <para>
/// <strong>No model, no summary, no paraphrase.</strong> The extracted text is a byte-faithful
/// span of the document with markup removed and whitespace collapsed. A summary would be a claim
/// nobody filed.
/// </para>
/// <para>
/// <strong>The table of contents is the trap.</strong> Nearly every 10-K states "Item 1. Business"
/// twice - once in the contents, once as the section - and a naive first match extracts a page
/// number. The rule here is to take the candidate with the most text before the next item heading,
/// which is the section rather than the index, and to refuse when two candidates are comparable
/// rather than pick one.
/// </para>
/// </remarks>
public static partial class BusinessDisclosureSectionExtractor
{
    /// <summary>
    /// This extractor's generation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Bumped whenever extraction semantics change</strong>, because evidence built from
    /// an extractor is only as identifiable as the extractor is. Generation 1 required Form 20-F's
    /// Item 4 heading to read "Information on the Company" and therefore missed every partnership
    /// filer; generation 2 frees the entity noun; generation 3 stops reading a quoted
    /// cross-reference as a heading.
    /// </para>
    /// <para>
    /// The version is bound into each evidence locator, so two generations of pointer for the same
    /// filing are distinguishable without re-deriving either. Nothing from any generation has been
    /// persisted to production, so generation 3 supersedes its predecessors outright rather than
    /// accumulating beside them - which is the concrete return on deferring that ingestion.
    /// </para>
    /// </remarks>
    public const int Version = 3;

    /// <summary>The parser identity recorded on every extracted section.</summary>
    public static string ParserId { get; } =
        "BusinessDisclosureSectionExtractor@" + Version.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The shortest plausible business section.
    /// </summary>
    /// <remarks>
    /// A contents-table entry is tens of characters; a real Item 1 is thousands. This is a
    /// structural floor for distinguishing them and is not a judgement about the business: a
    /// section shorter than this is refused as unextracted rather than read as a short description.
    /// </remarks>
    public const int MinimumSectionLength = 1000;

    /// <summary>
    /// How much longer the winning candidate must be than the runner-up to be unambiguous.
    /// </summary>
    /// <remarks>
    /// A contents entry and a real section differ by orders of magnitude, so a factor of four is
    /// generous. Two candidates within that factor are two plausible readings of the document, and
    /// two plausible readings are ambiguous rather than resolvable.
    /// </remarks>
    public const int AmbiguityFactor = 4;

    /// <summary>The longest section retained. Longer sections are kept whole up to this.</summary>
    public const int MaximumSectionLength = 400_000;

    /// <summary>Extracts the business disclosure an annual report of this form must contain.</summary>
    public static BusinessDisclosureSection Extract(string documentText, BusinessDisclosureKind kind)
    {
        ArgumentNullException.ThrowIfNull(documentText);

        if (kind == BusinessDisclosureKind.Unknown)
        {
            throw new ArgumentException("A disclosure kind must be stated.", nameof(kind));
        }

        var plain = PlainText(documentText);

        if (plain.Length == 0)
        {
            return Refused(kind, SectionExtractionRefusal.NoMachineReadableText, 0);
        }

        var headings = Headings(plain, kind);

        if (headings.Count == 0)
        {
            return Refused(kind, SectionExtractionRefusal.HeadingNotFound, 0);
        }

        // Each candidate runs to the next item heading of any number, or to the end.
        var candidates = new List<(int Start, int Length, string Heading)>();

        foreach (var heading in headings)
        {
            var bodyStart = heading.End;
            var next = NextItemHeading(plain, bodyStart, kind);
            var length = (next < 0 ? plain.Length : next) - bodyStart;

            if (length > 0)
            {
                candidates.Add((bodyStart, length, heading.Text));
            }
        }

        if (candidates.Count == 0)
        {
            return Refused(kind, SectionExtractionRefusal.SectionEmpty, headings.Count);
        }

        // A section cannot contain another copy of its own heading.
        //
        // This is what defeats a contents table whose own next-item entry is formatted so the
        // next-heading rule skips it: the contents candidate then runs past the real section and
        // swallows it, coming out LONGER than the section and close enough in size to look
        // ambiguous. Measured on the held Form 20-F corpus, that is precisely what happened once
        // the entity-noun fix let partnership headings be found at all - HeadingNotFound turned
        // into Ambiguous rather than into evidence.
        //
        // Discarding non-tight candidates is structural rather than a tiebreak: a document's
        // table of contents always precedes its body, so a span containing a second copy of the
        // heading is an index entry, not a section.
        var tight = candidates
            .Where(candidate => !headings.Any(heading =>
                heading.End > candidate.Start && heading.End < candidate.Start + candidate.Length))
            .ToList();

        var tightCount = tight.Count;

        if (tight.Count > 0)
        {
            candidates = tight;
        }

        var ordered = candidates.OrderByDescending(candidate => candidate.Length).ToList();
        var best = ordered[0];
        var runnerUp = ordered.Count > 1 ? ordered[1].Length : 0;

        if (best.Length < MinimumSectionLength)
        {
            return Refused(
                kind, SectionExtractionRefusal.ImplausiblyShort, headings.Count,
                tightCount, best.Length, runnerUp);
        }

        // Two comparable candidates are two readings of the document. Refuse rather than choose.
        if (runnerUp * AmbiguityFactor > best.Length)
        {
            return Refused(
                kind, SectionExtractionRefusal.Ambiguous, headings.Count,
                tightCount, best.Length, runnerUp);
        }

        var text = plain.Substring(best.Start, Math.Min(best.Length, MaximumSectionLength)).Trim();

        return new BusinessDisclosureSection(
            kind, SectionExtractionRefusal.None, text, best.Start, text.Length,
            best.Heading, headings.Count, tightCount, best.Length, runnerUp);
    }

    /// <summary>Which disclosure an EDGAR form type is required to carry.</summary>
    /// <remarks>
    /// Mapped from the form rather than sniffed from the text, so a document cannot be read as a
    /// kind of disclosure it is not required to contain.
    /// </remarks>
    public static BusinessDisclosureKind KindFor(string form) => form switch
    {
        "10-K" or "10-K/A" or "10-KT" or "10-KT/A" => BusinessDisclosureKind.AnnualReportBusiness,
        "20-F" or "20-F/A" or "40-F" or "40-F/A" => BusinessDisclosureKind.ForeignAnnualReportBusiness,
        _ => BusinessDisclosureKind.Unknown,
    };

    private static BusinessDisclosureSection Refused(
        BusinessDisclosureKind kind,
        SectionExtractionRefusal refusal,
        int candidates,
        int tight = 0,
        int best = 0,
        int runnerUp = 0) =>
        new(kind, refusal, string.Empty, 0, 0, string.Empty, candidates, tight, best, runnerUp);

    /// <summary>Every heading that opens the sought section.</summary>
    private static List<(int End, string Text)> Headings(string plain, BusinessDisclosureKind kind)
    {
        var pattern = kind == BusinessDisclosureKind.ForeignAnnualReportBusiness
            ? ForeignBusinessHeading()
            : BusinessHeading();

        var found = new List<(int, string)>();

        foreach (Match match in pattern.Matches(plain))
        {
            if (IsCrossReference(plain, match.Index))
            {
                continue;
            }

            found.Add((match.Index + match.Length, match.Value.Trim()));
        }

        return found;
    }

    /// <summary>Where the next item heading of any number starts, or -1.</summary>
    private static int NextItemHeading(string plain, int from, BusinessDisclosureKind kind)
    {
        var pattern = kind == BusinessDisclosureKind.ForeignAnnualReportBusiness
            ? AnyForeignItemHeading()
            : AnyItemHeading();

        // Cross-references are skipped here as well as in the heading scan, and that is the half
        // that actually mattered. A quoted "see Item 5. Operating and Financial Review" inside the
        // body of Item 4 ends the section 95,000 characters early, and the truncated span then
        // looks comparable to another truncated span, which is where the ambiguity came from.
        for (var match = pattern.Match(plain, from); match.Success; match = match.NextMatch())
        {
            if (!IsCrossReference(plain, match.Index))
            {
                return match.Index;
            }
        }

        return -1;
    }

    /// <summary>
    /// How far back a cross-reference's opening quotation mark or introducing verb may sit.
    /// </summary>
    /// <remarks>
    /// Long enough to clear <c>see also </c> and a quote, short enough that it cannot reach into
    /// the previous sentence. Structural, and not a judgement about any filing.
    /// </remarks>
    public const int CrossReferenceLookBehind = 24;

    /// <summary>
    /// Whether an item-heading match is a cross-reference in running prose rather than a heading.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This is the defect that held the foreign extraction rate down, and it is a
    /// convention rather than a quirk.</strong> SEC filings refer to their own items in quotation
    /// marks - <c>see "Item 5. Operating and Financial Review and Prospects - B. Liquidity"</c> -
    /// and once markup is stripped that string is indistinguishable from a heading. Every one of
    /// the 21 foreign annual reports that generation 2 refused as <c>Ambiguous</c> fails this way:
    /// Flex LNG's 2021 Form 20-F states "Item 4. Information on the Company" eleven times, nine of
    /// them quoted cross-references inside Item 3, and the real Item 4 section is bounded by a
    /// quoted reference to Item 5 that appears 95,000 characters before the real one.
    /// </para>
    /// <para>
    /// <strong>An opening quote is a reference; a closing quote is the end of the previous
    /// sentence.</strong> That distinction is the whole rule, and getting it wrong costs as much
    /// as not having the rule: a first attempt treated any quote as a reference and duly refused
    /// seven real headings, each of which reads
    /// <c>... Passive Foreign Investment Company.” Item 4. INFORMATION ON THE COMPANY</c>. The
    /// directional entities EDGAR actually files - 442 opening and 444 closing in one of those
    /// documents - are therefore preserved by <see cref="Decode"/> rather than flattened.
    /// </para>
    /// <para>
    /// A straight quote carries no direction, so it is read as opening only when the character
    /// before it does not end a sentence. And a reference introduced by "see", "in", "under" or
    /// "pursuant to" is a reference whether or not it is quoted. Nothing here is specific to a
    /// filer, and the same rule is applied to domestic filings, which use the same convention.
    /// </para>
    /// </remarks>
    private static bool IsCrossReference(string plain, int index)
    {
        var from = Math.Max(0, index - CrossReferenceLookBehind);
        var trimmed = plain[from..index].TrimEnd();

        if (trimmed.Length == 0)
        {
            return false;
        }

        // An unambiguous closing quote settles it: the sentence before the heading ended.
        if (trimmed[^1] is '”' or '’')
        {
            return false;
        }

        var withoutOpener = trimmed.TrimEnd('“', '‘', '"', '\'', '(', '[', ' ');
        var hadOpener = withoutOpener.Length != trimmed.Length;

        // "see Item 4 ..." is a reference whether or not the filer quoted it.
        if (IntroducingVerb().IsMatch(withoutOpener))
        {
            return true;
        }

        if (!hadOpener)
        {
            return false;
        }

        // A directional opening quote is a reference outright. A straight one is read as opening
        // unless what precedes it ends a sentence.
        //
        // Only a full stop, exclamation or question mark ends one. A comma does not, and the
        // distinction is load-bearing: filings cite several items in a list - see "Item 3. Key
        // Information - D. Risk Factors," "Item 4. Information on the Company - B. Business
        // Overview" - and the second reference in such a list is preceded by a closing quote and a
        // comma. Reading that comma as the end of a sentence admitted the second reference as a
        // heading, and the spurious section it opened ran to the end of the document, coming out
        // twice the length of the real Item 4 and dragging six filings into Ambiguous.
        return trimmed[^1] is '“' or '‘' or '(' or '['
            || withoutOpener.Length == 0
            || withoutOpener[^1] is not ('.' or '!' or '?');
    }

    /// <summary>The words that introduce a reference to an item rather than the item itself.</summary>
    [GeneratedRegex(
        @"\b(see|in|under|pursuant\s+to|described\s+in|discussed\s+in|refer\s+to|set\s+forth\s+in)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IntroducingVerb();

    /// <summary>
    /// Markup removed, entities resolved, whitespace collapsed.
    /// </summary>
    /// <remarks>
    /// Deterministic and dependency-free. Script and style bodies are dropped because their
    /// contents are not the filer's disclosure, and a filing that is entirely script has no
    /// disclosure to extract rather than a disclosure made of JavaScript.
    /// </remarks>
    public static string PlainText(string markup)
    {
        ArgumentNullException.ThrowIfNull(markup);

        var withoutScripts = ScriptOrStyle().Replace(markup, " ");

        // Inline elements are removed without leaving a space; everything else leaves one.
        //
        // This is how a browser renders them, and it is not cosmetic. Filers style parts of a
        // heading separately, and the tag boundary can fall inside a word: one Form 20-F in this
        // corpus writes <span ...>Item 4. Informatio</span><span ...>n on the Partnership</span>.
        // Replacing every tag with a space turns that into "Informatio n on the Partnership",
        // which no heading expression can match, and the filing is then refused for a reason that
        // has nothing to do with what it says.
        var withoutInline = InlineTag().Replace(withoutScripts, string.Empty);
        var withoutTags = Tag().Replace(withoutInline, " ");
        var decoded = Decode(withoutTags);

        return Whitespace().Replace(decoded, " ").Trim();
    }

    /// <summary>The handful of entities that actually appear in EDGAR HTML, plus numerics.</summary>
    private static string Decode(string text)
    {
        if (!text.Contains('&', StringComparison.Ordinal))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '&')
            {
                builder.Append(text[i]);

                continue;
            }

            var end = text.IndexOf(';', i);

            if (end < 0 || end - i > 10)
            {
                builder.Append(text[i]);

                continue;
            }

            var entity = text[(i + 1)..end];

            builder.Append(entity switch
            {
                "amp" => "&",
                "lt" => "<",
                "gt" => ">",
                "quot" => "\"",
                "apos" or "#39" => "'",
                "nbsp" or "#160" => " ",
                "mdash" or "#8212" => "-",
                "ndash" or "#8211" => "-",

                // Directional quotation marks are kept directional.
                //
                // Generation 2 flattened all four to a straight quote, and that discarded the one
                // piece of information that separates a cross-reference from a heading. SEC
                // filings write a reference as: see “Item 5. Operating and Financial Review” - and
                // they end the preceding sentence as: ... Passive Foreign Investment Company.”
                // Item 4. INFORMATION ON THE COMPANY. Flattened, both are a quote before a
                // heading; kept directional, the first is an opening quote and the second a
                // closing one, and only the first is a reference.
                "rsquo" or "#8217" => "’",
                "lsquo" or "#8216" => "‘",
                "rdquo" or "#8221" => "”",
                "ldquo" or "#8220" => "“",
                _ => Numeric(entity),
            });

            i = end;
        }

        return builder.ToString();
    }

    private static string Numeric(string entity)
    {
        if (entity.Length > 1 && entity[0] == '#')
        {
            var digits = entity[1..];

            var parsed = digits.StartsWith('x') || digits.StartsWith('X')
                ? int.TryParse(digits[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : -1
                : int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var dec) ? dec : -1;

            // A numeric reference in 0x80-0x9F names a Windows-1252 byte, not a Unicode code
            // point, and HTML requires it be remapped. Filers write &#147; and &#148; for curly
            // quotes as often as they write &#8220; and &#8221;, and taking them at face value
            // yields C1 control characters - which is how one Form 20-F in this corpus came to
            // have twenty-six unrecognisable cross-references and no extractable Item 4.
            if (parsed is >= 0x80 and <= 0x9F)
            {
                return Windows1252(parsed);
            }

            if (parsed is > 0 and <= 0x10FFFF)
            {
                return char.ConvertFromUtf32(parsed);
            }
        }

        return " ";
    }

    /// <summary>
    /// The replacement HTML mandates for a numeric reference naming a Windows-1252 byte.
    /// </summary>
    /// <remarks>
    /// The standard table, not a selection. The dashes are folded to a hyphen to match how the
    /// named entities <c>&amp;mdash;</c> and <c>&amp;ndash;</c> are already handled above, so the
    /// same character reaches the text by either spelling.
    /// </remarks>
    private static string Windows1252(int code) => code switch
    {
        0x80 => "€", 0x82 => "‚", 0x83 => "ƒ", 0x84 => "„",
        0x85 => "…", 0x86 => "†", 0x87 => "‡", 0x88 => "ˆ",
        0x89 => "‰", 0x8A => "Š", 0x8B => "‹", 0x8C => "Œ",
        0x8E => "Ž", 0x91 => "‘", 0x92 => "’", 0x93 => "“",
        0x94 => "”", 0x95 => "•", 0x96 => "-", 0x97 => "-",
        0x98 => "˜", 0x99 => "™", 0x9A => "š", 0x9B => "›",
        0x9C => "œ", 0x9E => "ž", 0x9F => "Ÿ",
        _ => " ",
    };

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptOrStyle();

    /// <summary>The inline elements a browser renders with no whitespace of their own.</summary>
    /// <remarks>
    /// <para>
    /// The HTML inline set, not a list chosen for this corpus. A block element - a paragraph, a
    /// table cell, a division - separates text and is replaced by a space; an inline element styles
    /// text that is already contiguous and must not.
    /// </para>
    /// <para>
    /// <strong>Superscript and subscript are deliberately excluded</strong>, although HTML counts
    /// them as inline. In a filing a superscript is a footnote marker or a trademark symbol far
    /// more often than it is part of a word, and joining it to the preceding word corrupts the
    /// word: removing it without a space turned "AMENDED AND RESTATED CODE OF REGULATIONS" - whose
    /// footnote marker is a superscript 1 - into "... REGULATIONS1", which the document classifier
    /// then failed to recognise. Separating them costs an ordinal suffix its adjacency and nothing
    /// else.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"</?(span|b|i|em|strong|font|u|s|small|big|a|label|abbr|cite|code|q|var|ins|del|mark|time|bdi|bdo|wbr|ix:[a-zA-Z]+)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineTag();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    /// <summary>"Item 1." followed by "Business". The 10-K heading, in the forms filers write it.</summary>
    [GeneratedRegex(@"Item\s*1\s*[.:\-–—]?\s*Business\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BusinessHeading();

    /// <summary>Any later 10-K item heading, which is where Item 1 ends.</summary>
    [GeneratedRegex(@"Item\s*(1A|1B|1C|2)\s*[.:\-–—]?\s*(Risk\s+Factors|Unresolved|Cybersecurity|Propert)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyItemHeading();

    /// <summary>
    /// "Item 4." followed by Form 20-F's own phrase, with the entity noun left free.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Measured, not guessed.</strong> Form 20-F prints the heading as "Information on the
    /// Company", and SHAR-DATA-1A's extractor required that word. Scanning the 51 foreign annual
    /// reports this platform holds found 337 occurrences of "information on the company" and
    /// <strong>39 of "information on the partnership"</strong> - filers substitute their own
    /// entity noun, and a partnership's Item 4 was being missed entirely.
    /// </para>
    /// <para>
    /// The fix frees the noun and nothing else. It stays anchored on "Item 4" and on the form's
    /// own phrase "Information on the", which is the structural invariant; widening it to any
    /// heading containing "business" would match prose and defeat the point of reading the form's
    /// structure rather than guessing at it.
    /// </para>
    /// </remarks>
    [GeneratedRegex(@"Item\s*4\s*[.:\-–—]?\s*Information\s+on\s+the\s+[A-Za-z][A-Za-z'-]{2,24}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForeignBusinessHeading();

    /// <summary>
    /// Any later 20-F item heading, which is where Item 4 ends.
    /// </summary>
    /// <remarks>
    /// Item 4A and Item 5 are both accepted because a filer may omit 4A. The headings are the ones
    /// the held filings actually print: "Item 4A. Unresolved Staff Comments" and "Item 5.
    /// Operating and Financial Review and Prospects".
    /// </remarks>
    [GeneratedRegex(@"Item\s*(4A|5)\s*[.:\-–—]?\s*(Unresolved|Operating\s+and\s+Financial)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyForeignItemHeading();
}
