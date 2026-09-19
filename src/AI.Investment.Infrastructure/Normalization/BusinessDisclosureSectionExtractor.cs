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
public sealed record BusinessDisclosureSection(
    BusinessDisclosureKind Kind,
    SectionExtractionRefusal Refusal,
    string Text,
    int StartOffset,
    int Length,
    string HeadingExcerpt,
    int CandidateHeadings)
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
    /// filer; generation 2 frees the entity noun.
    /// </para>
    /// <para>
    /// The version is bound into each evidence locator, so two generations of pointer for the same
    /// filing are distinguishable without re-deriving either. Nothing from generation 1 was
    /// persisted to production, so generation 2 supersedes it outright rather than accumulating
    /// beside it - which is the concrete return on deferring that ingestion.
    /// </para>
    /// </remarks>
    public const int Version = 2;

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

        if (tight.Count > 0)
        {
            candidates = tight;
        }

        var ordered = candidates.OrderByDescending(candidate => candidate.Length).ToList();
        var best = ordered[0];

        if (best.Length < MinimumSectionLength)
        {
            return Refused(kind, SectionExtractionRefusal.ImplausiblyShort, headings.Count);
        }

        // Two comparable candidates are two readings of the document. Refuse rather than choose.
        if (ordered.Count > 1 && ordered[1].Length * AmbiguityFactor > best.Length)
        {
            return Refused(kind, SectionExtractionRefusal.Ambiguous, headings.Count);
        }

        var text = plain.Substring(best.Start, Math.Min(best.Length, MaximumSectionLength)).Trim();

        return new BusinessDisclosureSection(
            kind, SectionExtractionRefusal.None, text, best.Start, text.Length,
            best.Heading, headings.Count);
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
        BusinessDisclosureKind kind, SectionExtractionRefusal refusal, int candidates) =>
        new(kind, refusal, string.Empty, 0, 0, string.Empty, candidates);

    /// <summary>Every heading that opens the sought section.</summary>
    private static List<(int End, string Text)> Headings(string plain, BusinessDisclosureKind kind)
    {
        var pattern = kind == BusinessDisclosureKind.ForeignAnnualReportBusiness
            ? ForeignBusinessHeading()
            : BusinessHeading();

        var found = new List<(int, string)>();

        foreach (Match match in pattern.Matches(plain))
        {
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

        var match = pattern.Match(plain, from);

        return match.Success ? match.Index : -1;
    }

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
        var withoutTags = Tag().Replace(withoutScripts, " ");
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
                "rsquo" or "#8217" => "'",
                "lsquo" or "#8216" => "'",
                "rdquo" or "#8221" => "\"",
                "ldquo" or "#8220" => "\"",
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

            if (parsed is > 0 and <= 0x10FFFF)
            {
                return char.ConvertFromUtf32(parsed);
            }
        }

        return " ";
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptOrStyle();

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
