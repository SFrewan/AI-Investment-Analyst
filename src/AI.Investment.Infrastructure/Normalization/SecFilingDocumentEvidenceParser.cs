using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Why a filing document could not be parsed at all.</summary>
public enum FilingDocumentParseRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>
    /// Zero bytes. The sealed pilot declaration's <c>EmptyPayloadRule</c>: a zero-byte response is not a
    /// document and must never be read as evidence that a filing states nothing.
    /// </summary>
    EmptyPayload = 1,

    /// <summary>The bytes' SHA-256 is not the hash the caller named them by.</summary>
    DocumentHashMismatch = 2,

    /// <summary>
    /// A cover fact, a registered-class fact or an XBRL context is stated more than once with different values.
    /// </summary>
    /// <remarks>
    /// F8. Choosing the first, the last or any one of them would decide which of two statements in one document is
    /// true, and would hide the other from every rule downstream - a second CIK from company linkage, a second
    /// symbol from the class it was stated for. Identical repetitions are one statement and are accepted.
    /// </remarks>
    ConflictingStatements = 3,
}

/// <summary>Parsed evidence, or the reason there is none.</summary>
/// <param name="Evidence">The evidence, when the document was read.</param>
/// <param name="Refusal">Why it was not.</param>
/// <param name="Conflicts">
/// For <see cref="FilingDocumentParseRefusal.ConflictingStatements"/>, which statements conflict, ordinally sorted -
/// element names and context ids only, never the conflicting values.
/// </param>
public sealed record FilingDocumentParseResult(
    FilingDocumentEvidence? Evidence,
    FilingDocumentParseRefusal Refusal,
    IReadOnlyList<string>? Conflicts = null)
{
    public bool IsParsed => Evidence is not null;

    public IReadOnlyList<string> ConflictingStatements => Conflicts ?? [];
}

/// <summary>
/// Reads what an SEC Form 8-K document explicitly states. Local, deterministic, and silent where unsure.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Three kinds of explicit statement, and only those.</strong>
/// </para>
/// <list type="number">
/// <item><strong>Tagged cover facts.</strong> Inline XBRL <c>dei:</c> elements the filer tagged -
/// registrant name, CIK, document type, date of report, file number, and each Section 12(b) row's title,
/// symbol and exchange, paired by their shared <c>contextRef</c>. Machine-tagged, so no prose is
/// interpreted to find them.</item>
/// <item><strong>Item headings.</strong> "Item <em>n.nn</em>" counts as a heading only when the item's own
/// title follows it, which is what separates a heading from "the disclosures under Item 2.01 are
/// incorporated herein". The section runs to the next heading.</item>
/// <item><strong>Named phrase rules inside a section.</strong> A sentence beginning "On <em>date</em>";
/// "effective <em>date</em>"; "after the close of trading on <em>date</em>"; and six fixed phrases -
/// "ceased operations", "voluntary petition", a delinquency phrase, "subject to delisting", "no immediate
/// effect on the listing", and "Form 25" with "suspended from listing".</item>
/// </list>
/// <para>
/// <strong>Nothing is inferred.</strong> No symbol validity, transition, trading cessation, suspension,
/// delisting, venue completeness or cause. An event date is set only when a section states exactly one
/// distinct "On <em>date</em>"; with several, every date is kept as stated and none is chosen.
/// </para>
/// <para>
/// <strong>No network, no clock, no culture, no state.</strong> The input is bytes and a held filing; the
/// output is a pure function of them. Not an <c>INormalizer</c> and not registered anywhere, so it is on no
/// ingestion path and writes nothing.
/// </para>
/// </remarks>
public static partial class SecFilingDocumentEvidenceParser
{
    /// <summary>This parser and its version, carried into every fact set it produces.</summary>
    public const string ParserId = "sec-8k-document-evidence@1";

    private const int MaxExcerptLength = 600;

    private static readonly string[] MonthNames =
    [
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December",
    ];

    /// <summary>Parses a document the caller names by filing and expected hash.</summary>
    public static FilingDocumentParseResult Parse(FilingPointer filing, ContentHash expectedHash, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(filing);
        ArgumentNullException.ThrowIfNull(expectedHash);
        ArgumentNullException.ThrowIfNull(payload);

        if (payload.Length == 0)
        {
            return new FilingDocumentParseResult(null, FilingDocumentParseRefusal.EmptyPayload);
        }

        var documentHash = ContentHash.Compute(payload);

        if (documentHash != expectedHash)
        {
            return new FilingDocumentParseResult(null, FilingDocumentParseRefusal.DocumentHashMismatch);
        }

        var html = Encoding.UTF8.GetString(payload);
        var conflicts = new SortedSet<string>(StringComparer.Ordinal);

        var cover = ReadCover(html, conflicts);
        var classes = ReadRegisteredClasses(html, conflicts);

        if (conflicts.Count > 0)
        {
            return new FilingDocumentParseResult(null, FilingDocumentParseRefusal.ConflictingStatements, [.. conflicts]);
        }

        var items = ReadItems(BodyText(html));

        return new FilingDocumentParseResult(
            new FilingDocumentEvidence(filing, documentHash, cover, classes, items, ParserId),
            FilingDocumentParseRefusal.None);
    }

    // ---------- cover ----------

    /// <summary>
    /// The tagged cover facts. Each is stated once, or repeated with one value; any other repetition is a conflict.
    /// </summary>
    /// <remarks>
    /// Values compare as cleaned text - tags removed, entities decoded, whitespace collapsed - so the same statement
    /// tagged twice is one statement. The date of report compares as the date it states, because the date is the
    /// value the cover carries.
    /// </remarks>
    private static CoverStatement ReadCover(string html, SortedSet<string> conflicts)
    {
        var tagged = TaggedFacts(html);

        string? Single(string name) => SingleValue(Named(tagged, name), name, conflicts);

        return new CoverStatement(
            Single("dei:EntityRegistrantName"),
            Single("dei:EntityCentralIndexKey"),
            Single("dei:DocumentType"),
            SingleDate(Named(tagged, "dei:DocumentPeriodEndDate"), "dei:DocumentPeriodEndDate", conflicts),
            Single("dei:EntityFileNumber"),
            Single("dei:EntityIncorporationStateCountryCode"),
            Single("dei:EntityTaxIdentificationNumber"));
    }

    /// <summary>
    /// One Section 12(b) row per context. Within a context each of title, symbol and exchange is stated once or
    /// repeated with one value.
    /// </summary>
    /// <remarks>
    /// A context naming two different titles, symbols or exchanges cannot be paired into rows without guessing which
    /// symbol belongs to which title, so it is a conflict rather than rows paired by position. Rows in different
    /// contexts are different classes - SHPW's common stock and SHPWW's warrants each have their own.
    /// </remarks>
    private static List<RegisteredClassStatement> ReadRegisteredClasses(string html, SortedSet<string> conflicts)
    {
        var tagged = TaggedFacts(html);
        var members = ContextClassMembers(html, conflicts);

        var rows = new List<RegisteredClassStatement>();

        foreach (var context in tagged.Select(t => t.ContextRef).Distinct(StringComparer.Ordinal))
        {
            var inContext = tagged.Where(t => string.Equals(t.ContextRef, context, StringComparison.Ordinal)).ToList();
            var label = "context " + context + ": ";

            var title = SingleValue(Named(inContext, "dei:Security12bTitle"), label + "dei:Security12bTitle", conflicts);
            var symbol = SingleValue(Named(inContext, "dei:TradingSymbol"), label + "dei:TradingSymbol", conflicts);
            var exchange = SingleValue(Named(inContext, "dei:SecurityExchangeName"), label + "dei:SecurityExchangeName", conflicts);

            members.TryGetValue(context, out var member);

            if (title is not null)
            {
                rows.Add(new RegisteredClassStatement(title, symbol, exchange, member));
            }
        }

        return rows;
    }

    private static List<string> Named(List<(string Name, string ContextRef, string Value)> facts, string name) =>
        facts.Where(f => string.Equals(f.Name, name, StringComparison.Ordinal)).Select(f => f.Value).ToList();

    /// <summary>
    /// The one value a repeated statement has, or null with the statement recorded as a conflict. Never a first.
    /// </summary>
    private static string? SingleValue(List<string> values, string name, SortedSet<string> conflicts)
    {
        var distinct = values.Distinct(StringComparer.Ordinal).ToList();

        if (distinct.Count > 1)
        {
            conflicts.Add(name);
            return null;
        }

        return distinct.Count == 1 ? distinct[0] : null;
    }

    /// <summary>
    /// The one date a repeated date statement states. Two spellings of one date are one statement; two dates, or a
    /// date beside text that states none, are a conflict.
    /// </summary>
    private static DateOnly? SingleDate(List<string> values, string name, SortedSet<string> conflicts)
    {
        var stated = values
            .Select(v => ParseStatedDate(v) is { } date ? "date:" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "text:" + v)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (stated.Count > 1)
        {
            conflicts.Add(name);
            return null;
        }

        return values.Count == 0 ? null : ParseStatedDate(values[0]);
    }

    private static List<(string Name, string ContextRef, string Value)> TaggedFacts(string html)
    {
        var facts = new List<(string Name, string ContextRef, string Value)>();

        foreach (Match match in NonNumericPattern().Matches(html))
        {
            var attributes = match.Groups["attrs"].Value;
            var name = AttributeValue(attributes, "name");

            if (name is null || !name.StartsWith("dei:", StringComparison.Ordinal))
            {
                continue;
            }

            var value = Clean(match.Groups["value"].Value);

            if (value.Length > 0)
            {
                facts.Add((name, AttributeValue(attributes, "contextRef") ?? string.Empty, value));
            }
        }

        return facts;
    }

    /// <summary>
    /// The class member each context names. A context id defined twice with different members is a conflict; defined
    /// twice identically it is one context.
    /// </summary>
    private static Dictionary<string, string> ContextClassMembers(string html, SortedSet<string> conflicts)
    {
        var stated = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        foreach (Match context in ContextPattern().Matches(html))
        {
            var member = ClassMemberPattern().Match(context.Groups["body"].Value);
            var id = context.Groups["id"].Value;

            if (!stated.TryGetValue(id, out var values))
            {
                values = new SortedSet<string>(StringComparer.Ordinal);
                stated.Add(id, values);
            }

            // "No member" is a statement too: a context defined once with a member and once without is two contexts.
            values.Add(member.Success ? "member:" + member.Groups["member"].Value.Trim() : "none");
        }

        var members = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (id, values) in stated)
        {
            if (values.Count > 1)
            {
                conflicts.Add("xbrli:context " + id);
                continue;
            }

            var only = values.Min!;

            if (only.StartsWith("member:", StringComparison.Ordinal))
            {
                members.Add(id, only["member:".Length..]);
            }
        }

        return members;
    }

    private static string? AttributeValue(string attributes, string attribute)
    {
        var match = attribute switch
        {
            "name" => NameAttributePattern().Match(attributes),
            "contextRef" => ContextRefAttributePattern().Match(attributes),
            _ => throw new ArgumentOutOfRangeException(nameof(attribute), attribute, "Only name and contextRef are read."),
        };

        return match.Success ? match.Groups["v"].Value : null;
    }

    // ---------- body ----------

    /// <summary>The visible text: hidden XBRL header, scripts and styles removed; tags to spaces; entities decoded.</summary>
    private static string BodyText(string html)
    {
        var withoutHeader = HiddenHeaderPattern().Replace(html, " ");
        var withoutScripts = ScriptStylePattern().Replace(withoutHeader, " ");

        return Clean(withoutScripts);
    }

    private static List<ItemEvidence> ReadItems(string text)
    {
        var headings = new List<(int Start, int BodyStart, string Code)>();

        foreach (Match match in ItemHeadingPattern().Matches(text))
        {
            var code = match.Groups["code"].Value;
            var prefix = FilingItemCatalogue.HeadingPrefix(code);

            if (prefix is null)
            {
                continue;
            }

            var after = match.Index + match.Length;

            if (after + prefix.Length <= text.Length
                && string.Compare(text, after, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                headings.Add((match.Index, after + prefix.Length, code));
            }
        }

        var items = new List<ItemEvidence>();

        for (var i = 0; i < headings.Count; i++)
        {
            var end = i + 1 < headings.Count ? headings[i + 1].Start : text.Length;
            var section = text[headings[i].BodyStart..end];
            var code = headings[i].Code;

            var stated = OnDatePattern().Matches(section)
                .Select(m => DateFrom(m.Groups["month"].Value, m.Groups["day"].Value, m.Groups["year"].Value))
                .Where(d => d is not null)
                .Select(d => d!.Value)
                .Distinct()
                .Order()
                .ToList()
                .AsReadOnly();

            items.Add(new ItemEvidence(
                code,
                FilingItemCatalogue.CategoryOf(code),
                stated.Count == 1 ? stated[0] : null,
                stated,
                EffectiveDates(section),
                Statements(section, code)));
        }

        return items;
    }

    private static System.Collections.ObjectModel.ReadOnlyCollection<EffectiveDateStatement> EffectiveDates(string section)
    {
        var found = new List<EffectiveDateStatement>();

        foreach (Match match in EffectivePattern().Matches(section))
        {
            if (DateFrom(match.Groups["month"].Value, match.Groups["day"].Value, match.Groups["year"].Value) is { } date)
            {
                found.Add(new EffectiveDateStatement(date, EffectiveDateQualifier.Effective, Excerpt(section, match.Index)));
            }
        }

        foreach (Match match in AfterClosePattern().Matches(section))
        {
            if (DateFrom(match.Groups["month"].Value, match.Groups["day"].Value, match.Groups["year"].Value) is { } date)
            {
                found.Add(new EffectiveDateStatement(date, EffectiveDateQualifier.AfterCloseOfTrading, Excerpt(section, match.Index)));
            }
        }

        return found
            .DistinctBy(e => (e.Date, e.Qualifier))
            .OrderBy(e => e.Date)
            .ThenBy(e => e.Qualifier)
            .ToList()
            .AsReadOnly();
    }

    private static System.Collections.ObjectModel.ReadOnlyCollection<StatementEvidence> Statements(string section, string code)
    {
        var found = new List<StatementEvidence>();

        void Rule(StatementClassification classification, string ruleId, Regex pattern)
        {
            var match = pattern.Match(section);

            if (match.Success)
            {
                found.Add(new StatementEvidence(classification, ruleId, Excerpt(section, match.Index)));
            }
        }

        Rule(StatementClassification.CessationOfOperations, "phrase.ceased-operations@1", CeasedOperationsPattern());
        Rule(StatementClassification.BankruptcyPetition, "phrase.voluntary-petition@1", VoluntaryPetitionPattern());

        // The listing phrases are read only inside a listing-standard item. A "delisting" word elsewhere is
        // not a venue's notice.
        if (string.Equals(code, "3.01", StringComparison.Ordinal))
        {
            Rule(StatementClassification.ListingDelinquencyNotice, "phrase.listing-delinquency@1", DelinquencyPattern());
            Rule(StatementClassification.ConditionalDelistingConsequence, "phrase.subject-to-delisting@1", SubjectToDelistingPattern());
            Rule(StatementClassification.NoImmediateEffectOnListing, "phrase.no-immediate-effect@1", NoImmediateEffectPattern());

            var form25 = Form25Pattern().Match(section);
            var suspended = SuspendedFromListingPattern().Match(section);

            if (form25.Success && suspended.Success)
            {
                found.Add(new StatementEvidence(
                    StatementClassification.ListingRemovalInitiated,
                    "phrase.form-25-suspended-from-listing@1",
                    Excerpt(section, suspended.Index)));
            }
        }

        return found.AsReadOnly();
    }

    // ---------- text helpers ----------

    /// <summary>
    /// Inline tags removed, other tags to spaces, entities decoded, whitespace collapsed. No culture.
    /// </summary>
    /// <remarks>
    /// An inline element sits inside a word or beside its punctuation - <c>HOLDINGS&lt;/span&gt;, INC.</c> -
    /// so replacing it with a space would put a space before the comma and change the statement's text. A
    /// block element separates words, so it becomes a space.
    /// </remarks>
    private static string Clean(string fragment)
    {
        var withoutTags = TagPattern().Replace(
            fragment,
            tag => InlineTagPattern().IsMatch(tag.Value) ? string.Empty : " ");
        var decoded = EntityPattern().Replace(withoutTags, DecodeEntity);

        return WhitespacePattern().Replace(decoded, " ").Trim();
    }

    private static string DecodeEntity(Match match)
    {
        var body = match.Groups["body"].Value;

        if (body.StartsWith("#x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(body.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            return CodePoint(hex, match.Value);
        }

        if (body.StartsWith('#')
            && int.TryParse(body.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var dec))
        {
            return CodePoint(dec, match.Value);
        }

        return body switch
        {
            "nbsp" => " ",
            "amp" => "&",
            "lt" => "<",
            "gt" => ">",
            "quot" => "\"",
            "apos" => "'",
            "rsquo" or "lsquo" => "'",
            "ldquo" or "rdquo" => "\"",
            "ndash" or "mdash" => "-",
            _ => match.Value,
        };
    }

    private static string CodePoint(int value, string original)
    {
        if (value is 160 or 8201 or 8239)
        {
            return " ";
        }

        if (value is 8216 or 8217)
        {
            return "'";
        }

        if (value is 8220 or 8221)
        {
            return "\"";
        }

        if (value is 8211 or 8212)
        {
            return "-";
        }

        return value is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
            ? char.ConvertFromUtf32(value)
            : original;
    }

    private static string Excerpt(string section, int index)
    {
        var start = section.LastIndexOf(". ", Math.Max(0, index), StringComparison.Ordinal);
        start = start < 0 ? 0 : start + 2;

        var end = section.IndexOf(". ", index, StringComparison.Ordinal);
        end = end < 0 ? section.Length : end + 1;

        var sentence = section[start..end].Trim();

        return sentence.Length <= MaxExcerptLength ? sentence : sentence[..MaxExcerptLength];
    }

    private static DateOnly? ParseStatedDate(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var match = StatedDatePattern().Match(text);

        return match.Success
            ? DateFrom(match.Groups["month"].Value, match.Groups["day"].Value, match.Groups["year"].Value)
            : null;
    }

    private static DateOnly? DateFrom(string month, string day, string year)
    {
        var monthIndex = Array.FindIndex(MonthNames, m => string.Equals(m, month, StringComparison.OrdinalIgnoreCase));

        if (monthIndex < 0
            || !int.TryParse(day, NumberStyles.None, CultureInfo.InvariantCulture, out var d)
            || !int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out var y)
            || d < 1 || d > 31 || y < 1900 || y > 2100
            || d > DateTime.DaysInMonth(y, monthIndex + 1))
        {
            return null;
        }

        return new DateOnly(y, monthIndex + 1, d);
    }

    // ---------- patterns ----------

    private const string DateGroups =
        @"(?<month>January|February|March|April|May|June|July|August|September|October|November|December)\s+(?<day>\d{1,2})\s*,\s*(?<year>\d{4})";

    [GeneratedRegex(@"<ix:nonNumeric\b(?<attrs>[^>]*)>(?<value>.*?)</ix:nonNumeric>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex NonNumericPattern();

    [GeneratedRegex(@"(?<![A-Za-z:])name\s*=\s*""(?<v>[^""]*)""", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex NameAttributePattern();

    [GeneratedRegex(@"(?<![A-Za-z:])contextRef\s*=\s*""(?<v>[^""]*)""", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex ContextRefAttributePattern();

    [GeneratedRegex(@"<xbrli:context\b[^>]*\bid\s*=\s*""(?<id>[^""]+)""[^>]*>(?<body>.*?)</xbrli:context>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex ContextPattern();

    [GeneratedRegex(@"<xbrldi:explicitMember\b[^>]*dimension\s*=\s*""us-gaap:StatementClassOfStockAxis""[^>]*>(?<member>[^<]+)</xbrldi:explicitMember>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex ClassMemberPattern();

    [GeneratedRegex(@"<ix:header\b.*?</ix:header>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex HiddenHeaderPattern();

    [GeneratedRegex(@"<(script|style)\b.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex ScriptStylePattern();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^</?(span|font|b|i|u|em|strong|a|sup|sub|ix:[a-z]+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex InlineTagPattern();

    [GeneratedRegex(@"&(?<body>#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[a-zA-Z]{2,8});", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex EntityPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"\bItem\s+(?<code>\d\.\d{2})\s*\.?\s*[-:]?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex ItemHeadingPattern();

    [GeneratedRegex(@"\bOn\s+" + DateGroups, RegexOptions.CultureInvariant, 5000)]
    private static partial Regex OnDatePattern();

    [GeneratedRegex(@"\beffective\s+(?:as\s+of\s+)?" + DateGroups, RegexOptions.CultureInvariant, 5000)]
    private static partial Regex EffectivePattern();

    [GeneratedRegex(@"\bafter\s+the\s+close\s+of\s+trading\s+on\s+" + DateGroups, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex AfterClosePattern();

    [GeneratedRegex(@"^\s*" + DateGroups + @"\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex StatedDatePattern();

    [GeneratedRegex(@"\bceased\s+operations\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex CeasedOperationsPattern();

    [GeneratedRegex(@"\bvoluntary\s+petition\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex VoluntaryPetitionPattern();

    [GeneratedRegex(@"\bdelinquency\s+notification\b|\bnot\s+in\s+compliance\s+with\b|\bhad\s+not\s+regained\s+compliance\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex DelinquencyPattern();

    [GeneratedRegex(@"\bsubject\s+to\s+delisting\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex SubjectToDelistingPattern();

    [GeneratedRegex(@"\bno\s+immediate\s+effect\s+on\s+the\s+listing\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex NoImmediateEffectPattern();

    [GeneratedRegex(@"\bForm\s+25\b", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Form25Pattern();

    [GeneratedRegex(@"\bsuspended\s+from\s+listing\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex SuspendedFromListingPattern();
}
