using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>Why a cover page's Section 12(b) table could not be read as instrument evidence.</summary>
public enum CoverPageTableRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>Zero bytes. A zero-byte response is not a document and states nothing.</summary>
    EmptyPayload = 1,

    /// <summary>The bytes' SHA-256 is not the hash the caller named them by.</summary>
    DocumentHashMismatch = 2,

    /// <summary>No table carries all three canonical headers. The document may simply not have one.</summary>
    NoCanonicalHeaderRow = 3,

    /// <summary>Two tables carry the headers and state different rows. Neither is chosen.</summary>
    ConflictingTables = 4,

    /// <summary>A row's cell count differs from the header's, or a cell spans rows or columns.</summary>
    MalformedRowStructure = 5,

    /// <summary>A row states a class with no symbol.</summary>
    BlankTradingSymbol = 6,

    /// <summary>A row states a symbol with no class title.</summary>
    BlankSecurityTitle = 7,

    /// <summary>One symbol appears against two different class titles, with nothing to separate them.</summary>
    AmbiguousSymbolAcrossClasses = 8,

    /// <summary>
    /// The table is present and canonical, and the issuer states that nothing is registered under
    /// Section 12(b).
    /// </summary>
    /// <remarks>
    /// A fact, not a gap. An issuer whose securities are quoted over the counter has no Section 12(b)
    /// class, so no SEC cover page will ever carry its trading symbol - and no number of further
    /// filings will change that. Recorded separately from <see cref="NoCanonicalHeaderRow"/> precisely
    /// so a stage can stop asking.
    /// </remarks>
    NoSecuritiesRegistered = 9,

    /// <summary>The table has canonical headers and no data rows at all.</summary>
    NoDataRows = 10,
}

/// <summary>One Section 12(b) row exactly as the cover page prints it.</summary>
/// <param name="SecurityTitle">The "Title of each class" cell.</param>
/// <param name="TradingSymbol">The "Trading Symbol(s)" cell in the SAME row.</param>
/// <param name="Exchange">The "Name of each exchange on which registered" cell in the same row, when printed.</param>
public sealed record CoverPageTableRow(string SecurityTitle, string TradingSymbol, string? Exchange);

/// <summary>The rows, or the reason there are none.</summary>
public sealed record CoverPageTableParseResult(
    IReadOnlyList<CoverPageTableRow> Rows,
    CoverPageTableRefusal Refusal,
    string Detail)
{
    public bool IsParsed => Refusal == CoverPageTableRefusal.None;
}

/// <summary>
/// Reads the printed Section 12(b) registration table from an SEC cover page. Deterministic, or it refuses.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why a second contract exists at all.</strong> Inline-XBRL cover facts are the primary
/// identity evidence and remain so. But a filer may print the standard cover table and tag nothing in
/// it, and when that happens the issuer has still said, on a dated filing, which class trades under
/// which symbol on which exchange. Refusing to read a table the issuer printed is not caution; it is
/// discarding issuer evidence because of how the filer's software was configured.
/// </para>
/// <para>
/// <strong>This is not rendered-page interpretation.</strong> A table is used only when a row's cells
/// match three canonical headers exactly, after four declared normalisations: HTML entity decode, trim,
/// whitespace collapse and case folding. There is no similarity score, no nearest header, no embedding,
/// no model and no prose regex. A header the list does not contain is a header this rule does not know,
/// and the document is refused rather than guessed at. Adding a variant means adding it to
/// <see cref="TitleHeaders"/>, <see cref="SymbolHeaders"/> or <see cref="ExchangeHeaders"/> and moving
/// the contract version.
/// </para>
/// <para>
/// <strong>The row is the unit.</strong> Column positions are fixed by the header row, and every data
/// row is read at those same positions. A title from one row is never paired with a symbol from
/// another, so a cover page registering common stock and warrants produces two separate instrument
/// statements - which is the difference between instrument-level evidence and issuer-level evidence.
/// </para>
/// <para>
/// <strong>Malformed HTML is refused, never salvaged.</strong> A cell that spans rows or columns makes
/// the row-to-column association ambiguous, and a data row whose cell count differs from the header's
/// cannot be read at fixed positions. Both refuse the table outright.
/// </para>
/// <para>
/// <strong>Source authority is the caller's.</strong> This rule reads bytes. The CIK, accession, document
/// and filing date come from the held filing pointer, never from the document's own prose, so a table
/// cannot promote a document into being about an issuer it is not filed under.
/// </para>
/// <para>
/// No network, no clock, no culture and no state: the output is a pure function of the bytes.
/// </para>
/// </remarks>
public static class SecCoverPageTableParser
{
    /// <summary>The contract and its version, carried onto every claim this rule produces.</summary>
    public const string ContractId = "StructuredCoverPageTable@1";

    /// <summary>Canonical forms of the "Title of each class" header. Exact match, nothing else.</summary>
    public static readonly string[] TitleHeaders =
    [
        "title of each class",
        "title of each class:",
        "title of class",
        "title of each class of securities",
    ];

    /// <summary>Canonical forms of the "Trading Symbol(s)" header.</summary>
    public static readonly string[] SymbolHeaders =
    [
        "trading symbol(s)",
        "trading symbol",
        "trading symbol(s):",
        "trading symbol:",
        "trading symbols",
        "symbol(s)",
    ];

    /// <summary>Canonical forms of the "Name of each exchange on which registered" header.</summary>
    public static readonly string[] ExchangeHeaders =
    [
        "name of each exchange on which registered",
        "name of each exchange on which registered:",
        "name of exchange on which registered",
        "name of each exchange on which registered.",
    ];

    /// <summary>
    /// Cell texts that state "nothing is registered", rather than naming an instrument.
    /// </summary>
    /// <remarks>
    /// Exact canonical matches, listed rather than pattern-matched. An issuer writing anything outside
    /// this list is not silently read as a placeholder: the row is treated as a class with a blank
    /// counterpart and refused, which is the safe direction.
    /// </remarks>
    public static readonly string[] NoneTokens =
    [
        "none",
        "none.",
        "n/a",
        "n/a.",
        "n.a.",
        "na",
        "not applicable",
        "not applicable.",
        "not registered",
        "-",
        "--",
        "—",
        "–",
    ];

    /// <summary>Reads the table, or says why it did not.</summary>
    /// <param name="bytes">The archived document bytes.</param>
    /// <param name="expectedHash">The hash the caller names the bytes by. Verified before anything is read.</param>
    public static CoverPageTableParseResult Parse(byte[] bytes, ContentHash expectedHash)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(expectedHash);

        if (bytes.Length == 0)
        {
            return Refuse(CoverPageTableRefusal.EmptyPayload, "the payload is zero bytes");
        }

        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        if (!string.Equals(actual, expectedHash.Value, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(
                CoverPageTableRefusal.DocumentHashMismatch,
                "the bytes are not the document they were named by");
        }

        var text = Encoding.UTF8.GetString(bytes);

        var candidates = new List<CoverPageTableParseResult>();
        var structural = (CoverPageTableRefusal?)null;
        var structuralDetail = string.Empty;

        foreach (var table in Tables(text))
        {
            var result = ReadTable(table);

            if (result is null)
            {
                continue;
            }

            if (result.Refusal is CoverPageTableRefusal.MalformedRowStructure
                or CoverPageTableRefusal.BlankTradingSymbol
                or CoverPageTableRefusal.BlankSecurityTitle
                or CoverPageTableRefusal.AmbiguousSymbolAcrossClasses)
            {
                // A canonical table that cannot be read is a refusal of the document, not a table to skip.
                structural ??= result.Refusal;
                structuralDetail = structuralDetail.Length == 0 ? result.Detail : structuralDetail;

                continue;
            }

            candidates.Add(result);
        }

        if (structural is { } refusal)
        {
            return Refuse(refusal, structuralDetail);
        }

        if (candidates.Count == 0)
        {
            return Refuse(
                CoverPageTableRefusal.NoCanonicalHeaderRow,
                "no table carries all three canonical Section 12(b) headers");
        }

        var distinct = candidates
            .Select(candidate => Signature(candidate))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinct.Count > 1)
        {
            return Refuse(
                CoverPageTableRefusal.ConflictingTables,
                $"{distinct.Count} canonical tables state different rows; neither is chosen");
        }

        return candidates[0];
    }

    private static string Signature(CoverPageTableParseResult result) => string.Join(
        '\n',
        result.Refusal.ToString(),
        string.Join('\n', result.Rows.Select(row => string.Join(
            '|',
            InstrumentEvidenceClaim.Canonical(row.SecurityTitle),
            InstrumentEvidenceClaim.Canonical(row.TradingSymbol),
            InstrumentEvidenceClaim.Canonical(row.Exchange)))));

    private static CoverPageTableParseResult Refuse(CoverPageTableRefusal refusal, string detail) =>
        new([], refusal, detail);

    // ---- table reading -------------------------------------------------------------------------------------------

    /// <summary>Every table in the document, outermost and nested alike, each as its own candidate.</summary>
    private static IEnumerable<string> Tables(string text)
    {
        var index = 0;

        while (true)
        {
            var open = IndexOfTag(text, "table", index);

            if (open < 0)
            {
                yield break;
            }

            var close = MatchingClose(text, "table", open);

            if (close < 0)
            {
                yield break;
            }

            yield return text[open..close];

            index = open + 6;
        }
    }

    /// <summary>The index of the next <c>&lt;name</c> open tag at or after <paramref name="from"/>.</summary>
    private static int IndexOfTag(string text, string name, int from)
    {
        for (var index = from; index >= 0 && index < text.Length;)
        {
            var found = text.IndexOf('<', index);

            if (found < 0 || found + 1 + name.Length > text.Length)
            {
                return -1;
            }

            if (string.Compare(text, found + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                var next = found + 1 + name.Length;

                if (next >= text.Length || char.IsWhiteSpace(text[next]) || text[next] == '>' || text[next] == '/')
                {
                    return found;
                }
            }

            index = found + 1;
        }

        return -1;
    }

    /// <summary>The index just past the <c>&lt;/name&gt;</c> that closes the tag opened at <paramref name="open"/>.</summary>
    private static int MatchingClose(string text, string name, int open)
    {
        var depth = 0;
        var index = open;

        while (index >= 0 && index < text.Length)
        {
            var nextOpen = IndexOfTag(text, name, index);
            var nextClose = text.IndexOf("</" + name, index, StringComparison.OrdinalIgnoreCase);

            if (nextClose < 0)
            {
                return -1;
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                index = nextOpen + 1;

                continue;
            }

            depth--;

            var end = text.IndexOf('>', nextClose);

            if (end < 0)
            {
                return -1;
            }

            if (depth == 0)
            {
                return end + 1;
            }

            index = end + 1;
        }

        return -1;
    }

    /// <summary>One cell: its text and whether it spans.</summary>
    private sealed record Cell(string Text, bool Spans);

    /// <summary>The rows of this table only - a nested table's rows belong to that table's candidate.</summary>
    private static List<List<Cell>> Rows(string table)
    {
        var rows = new List<List<Cell>>();
        var index = 6;

        while (index < table.Length)
        {
            var open = IndexOfTag(table, "tr", index);

            if (open < 0)
            {
                break;
            }

            // A <tr> inside a nested <table> is not this table's row.
            var nested = IndexOfTag(table, "table", index);

            if (nested >= 0 && nested < open)
            {
                var skip = MatchingClose(table, "table", nested);

                index = skip < 0 ? table.Length : skip;

                continue;
            }

            var close = MatchingClose(table, "tr", open);

            if (close < 0)
            {
                break;
            }

            rows.Add(Cells(table[open..close]));
            index = close;
        }

        return rows;
    }

    private static List<Cell> Cells(string row)
    {
        var cells = new List<Cell>();
        var index = 0;

        while (index < row.Length)
        {
            var td = IndexOfTag(row, "td", index);
            var th = IndexOfTag(row, "th", index);

            var open = td < 0 ? th : th < 0 ? td : Math.Min(td, th);

            if (open < 0)
            {
                break;
            }

            var nested = IndexOfTag(row, "table", index);

            if (nested >= 0 && nested < open)
            {
                var skip = MatchingClose(row, "table", nested);

                index = skip < 0 ? row.Length : skip;

                continue;
            }

            var name = open == td && td >= 0 ? "td" : "th";
            var close = MatchingClose(row, name, open);

            if (close < 0)
            {
                break;
            }

            var tagEnd = row.IndexOf('>', open);

            if (tagEnd < 0 || tagEnd > close)
            {
                break;
            }

            var tag = row[open..(tagEnd + 1)];
            var inner = row[(tagEnd + 1)..close];

            cells.Add(new Cell(Flatten(inner), Spans(tag)));
            index = close;
        }

        return cells;
    }

    /// <summary>Whether a cell tag declares a row or column span other than one.</summary>
    private static bool Spans(string tag)
    {
        foreach (var attribute in new[] { "colspan", "rowspan" })
        {
            var at = tag.IndexOf(attribute, StringComparison.OrdinalIgnoreCase);

            if (at < 0)
            {
                continue;
            }

            var equals = tag.IndexOf('=', at);

            if (equals < 0)
            {
                return true;
            }

            var value = new string([.. tag[(equals + 1)..].TrimStart(' ', '"', '\'').TakeWhile(char.IsDigit)]);

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var span) || span != 1)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A cell's text: tags removed, entities decoded, whitespace collapsed, trimmed.</summary>
    private static string Flatten(string html)
    {
        var text = new StringBuilder(html.Length);
        var depth = 0;

        foreach (var character in html)
        {
            if (character == '<')
            {
                depth++;

                continue;
            }

            if (character == '>')
            {
                if (depth > 0)
                {
                    depth--;
                    text.Append(' ');
                }

                continue;
            }

            if (depth == 0)
            {
                text.Append(character);
            }
        }

        var decoded = WebUtility.HtmlDecode(text.ToString()).Replace(' ', ' ');

        var collapsed = new StringBuilder(decoded.Length);
        var whitespace = false;

        foreach (var character in decoded.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                whitespace = true;

                continue;
            }

            if (whitespace && collapsed.Length > 0)
            {
                collapsed.Append(' ');
            }

            whitespace = false;
            collapsed.Append(character);
        }

        return collapsed.ToString();
    }

    /// <summary>Reads one table, or returns null when it carries no canonical header row.</summary>
    private static CoverPageTableParseResult? ReadTable(string table)
    {
        var rows = Rows(table);

        var headerIndex = -1;
        var titleColumn = -1;
        var symbolColumn = -1;
        var exchangeColumn = -1;

        for (var index = 0; index < rows.Count && headerIndex < 0; index++)
        {
            var cells = rows[index];

            var title = Column(cells, TitleHeaders, 0);

            if (title < 0)
            {
                continue;
            }

            var symbol = Column(cells, SymbolHeaders, title + 1);

            if (symbol < 0)
            {
                continue;
            }

            var exchange = Column(cells, ExchangeHeaders, symbol + 1);

            if (exchange < 0)
            {
                continue;
            }

            headerIndex = index;
            titleColumn = title;
            symbolColumn = symbol;
            exchangeColumn = exchange;
        }

        if (headerIndex < 0)
        {
            return null;
        }

        var width = rows[headerIndex].Count;

        if (rows[headerIndex].Any(cell => cell.Spans))
        {
            return Refuse(
                CoverPageTableRefusal.MalformedRowStructure,
                "the canonical header row contains a cell that spans rows or columns");
        }

        var instruments = new List<CoverPageTableRow>();
        var declaredNone = false;

        for (var index = headerIndex + 1; index < rows.Count; index++)
        {
            var cells = rows[index];

            if (cells.Count == 0)
            {
                continue;
            }

            if (cells.Any(cell => cell.Spans))
            {
                return Refuse(
                    CoverPageTableRefusal.MalformedRowStructure,
                    "a data row contains a cell that spans rows or columns, so its association is ambiguous");
            }

            if (cells.Count != width)
            {
                return Refuse(
                    CoverPageTableRefusal.MalformedRowStructure,
                    $"a data row has {cells.Count} cells where the header has {width}");
            }

            var title = cells[titleColumn].Text;
            var symbol = cells[symbolColumn].Text;
            var exchange = cells[exchangeColumn].Text;

            if (title.Length == 0 && symbol.Length == 0 && exchange.Length == 0)
            {
                // A spacer row between the header rule and the first class.
                continue;
            }

            var titleIsNone = IsNone(title);
            var symbolIsNone = symbol.Length == 0 || IsNone(symbol);

            if (titleIsNone && symbolIsNone)
            {
                declaredNone = true;

                continue;
            }

            if (title.Length == 0 || titleIsNone)
            {
                return Refuse(
                    CoverPageTableRefusal.BlankSecurityTitle,
                    "a row states a symbol with no class title");
            }

            if (symbol.Length == 0 || IsNone(symbol))
            {
                return Refuse(
                    CoverPageTableRefusal.BlankTradingSymbol,
                    "a row states a class with no trading symbol");
            }

            instruments.Add(new CoverPageTableRow(
                title,
                symbol,
                exchange.Length == 0 || IsNone(exchange) ? null : exchange));
        }

        var ambiguous = instruments
            .GroupBy(row => InstrumentEvidenceClaim.Canonical(row.TradingSymbol), StringComparer.Ordinal)
            .FirstOrDefault(group => group
                .Select(row => InstrumentEvidenceClaim.Canonical(row.SecurityTitle))
                .Distinct(StringComparer.Ordinal)
                .Count() > 1);

        if (ambiguous is not null)
        {
            return Refuse(
                CoverPageTableRefusal.AmbiguousSymbolAcrossClasses,
                $"the symbol {ambiguous.Key} is stated for more than one class with nothing to separate them");
        }

        if (instruments.Count > 0)
        {
            return new CoverPageTableParseResult(instruments, CoverPageTableRefusal.None, $"{instruments.Count} row(s)");
        }

        return declaredNone
            ? Refuse(
                CoverPageTableRefusal.NoSecuritiesRegistered,
                "the issuer states that no securities are registered under Section 12(b)")
            : Refuse(CoverPageTableRefusal.NoDataRows, "the canonical table has no data rows");
    }

    /// <summary>The index of the first cell at or after <paramref name="from"/> matching one of the headers.</summary>
    private static int Column(List<Cell> cells, string[] headers, int from)
    {
        for (var index = from; index < cells.Count; index++)
        {
            var text = InstrumentEvidenceClaim.Canonical(cells[index].Text);

            if (headers.Contains(text, StringComparer.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsNone(string text) =>
        NoneTokens.Contains(InstrumentEvidenceClaim.Canonical(text), StringComparer.Ordinal);
}
