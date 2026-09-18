using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// The deterministic Section 12(b) cover-table contract, asserted against markup rather than against prose.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What these guard is the line between reading and interpreting.</strong> The contract exists
/// because a filer can print the standard registration table and tag nothing in it, and refusing to
/// read a table the issuer printed discards issuer evidence over a filing-software setting. It stops
/// being defensible the moment it starts guessing - at a header it does not know, at a row whose cells
/// do not line up, at a symbol it cannot associate with a class. Each of those is a test here.
/// </para>
/// <para>
/// <strong>The row is the unit.</strong> A cover page registering common stock and warrants states two
/// instruments, and a title from one row paired with a symbol from another would be a claim nobody
/// made. That is the difference between instrument-level evidence and issuer-level evidence, and it is
/// the first thing these tests check.
/// </para>
/// </remarks>
public sealed class SecCoverPageTableParserTests
{
    private const string Header =
        """
        <tr>
          <td><b>Title of each class</b></td>
          <td>&#160;</td>
          <td><b>Trading Symbol(s)</b></td>
          <td>&#160;</td>
          <td><b>Name of each exchange on which registered</b></td>
        </tr>
        """;

    private static byte[] Document(string body) => Encoding.UTF8.GetBytes(
        $"<html><body><p>Securities registered pursuant to Section 12(b) of the Act:</p><table>{body}</table></body></html>");

    private static CoverPageTableParseResult Parse(string body)
    {
        var bytes = Document(body);

        return SecCoverPageTableParser.Parse(bytes, ContentHash.Compute(bytes));
    }

    private static string Row(string title, string symbol, string exchange) =>
        $"<tr><td>{title}</td><td>&#160;</td><td>{symbol}</td><td>&#160;</td><td>{exchange}</td></tr>";

    // ---- acceptance ------------------------------------------------------------------------------

    /// <summary>A canonical header row and one data row is one instrument statement.</summary>
    [Fact]
    public void A_canonical_header_table_is_accepted()
    {
        var result = Parse(Header + Row("Common Stock, par value $0.0001", "ABC", "The Nasdaq Stock Market LLC"));

        Assert.True(result.IsParsed);

        var row = Assert.Single(result.Rows);

        Assert.Equal("Common Stock, par value $0.0001", row.SecurityTitle);
        Assert.Equal("ABC", row.TradingSymbol);
        Assert.Equal("The Nasdaq Stock Market LLC", row.Exchange);
    }

    /// <summary>Entity decoding, whitespace collapse and trimming happen; nothing else does.</summary>
    [Fact]
    public void Whitespace_and_entities_are_normalized()
    {
        var result = Parse(
            """
            <tr>
              <td>&#160;&#160;Title&#160;of   each
              class&#160;</td><td>&#160;</td><td>  Trading&#160;Symbol(s)  </td><td>&#160;</td>
              <td>Name of each   exchange&#160;on which registered</td>
            </tr>
            """
            + "<tr><td>  Common&#160;Stock,&#160;$0.01&#160;par&#160;value  </td><td>&#160;</td>"
            + "<td> <span>ABC</span> </td><td>&#160;</td><td>  NYSE </td></tr>");

        Assert.True(result.IsParsed);

        var row = Assert.Single(result.Rows);

        Assert.Equal("Common Stock, $0.01 par value", row.SecurityTitle);
        Assert.Equal("ABC", row.TradingSymbol);
        Assert.Equal("NYSE", row.Exchange);
    }

    /// <summary>Two registered classes are two statements, and never one recombined.</summary>
    [Fact]
    public void Multiple_instrument_rows_stay_separate()
    {
        var result = Parse(
            Header
            + Row("Common Stock, $0.0001 par value per share", "ABC", "NYSE")
            + Row("Warrants to purchase Common Stock", "ABCW", "NYSE"));

        Assert.True(result.IsParsed);
        Assert.Equal(2, result.Rows.Count);

        Assert.Equal("ABC", result.Rows[0].TradingSymbol);
        Assert.Equal("Common Stock, $0.0001 par value per share", result.Rows[0].SecurityTitle);
        Assert.Equal("ABCW", result.Rows[1].TradingSymbol);
        Assert.Equal("Warrants to purchase Common Stock", result.Rows[1].SecurityTitle);
    }

    /// <summary>A spacer row between the header rule and the first class is not a statement.</summary>
    [Fact]
    public void A_blank_spacer_row_is_skipped()
    {
        var result = Parse(
            Header
            + "<tr><td>&#160;</td><td>&#160;</td><td>&#160;</td><td>&#160;</td><td>&#160;</td></tr>"
            + Row("Common Stock", "ABC", "NYSE"));

        Assert.True(result.IsParsed);
        Assert.Single(result.Rows);
    }

    /// <summary>An issuer stating that nothing is registered has answered, not failed.</summary>
    [Fact]
    public void An_explicit_none_row_is_a_statement_that_nothing_is_registered()
    {
        foreach (var placeholder in new[] { "None", "N/A", "Not applicable." })
        {
            var result = Parse(Header + Row(placeholder, "N/A", "N/A"));

            Assert.Equal(CoverPageTableRefusal.NoSecuritiesRegistered, result.Refusal);
            Assert.Empty(result.Rows);
        }
    }

    // ---- refusals --------------------------------------------------------------------------------

    /// <summary>A class with no symbol is refused, never paired with a neighbour's.</summary>
    [Fact]
    public void A_blank_trading_symbol_is_refused()
    {
        var result = Parse(Header + Row("Common Stock, $0.01 par value", "&#160;", "NYSE"));

        Assert.Equal(CoverPageTableRefusal.BlankTradingSymbol, result.Refusal);
        Assert.Empty(result.Rows);
    }

    /// <summary>A symbol with no class is refused: an instrument claim needs the class.</summary>
    [Fact]
    public void A_blank_security_title_is_refused()
    {
        var result = Parse(Header + Row("&#160;", "ABC", "NYSE"));

        Assert.Equal(CoverPageTableRefusal.BlankSecurityTitle, result.Refusal);
        Assert.Empty(result.Rows);
    }

    /// <summary>A cell that spans makes the row-to-column association ambiguous, so the table is refused.</summary>
    [Fact]
    public void A_spanning_cell_refuses_the_table()
    {
        var colspan = Parse(
            Header
            + "<tr><td colspan=\"2\">Common Stock</td><td>ABC</td><td>&#160;</td><td>NYSE</td></tr>");

        Assert.Equal(CoverPageTableRefusal.MalformedRowStructure, colspan.Refusal);

        var rowspan = Parse(
            Header
            + "<tr><td rowspan='3'>Common Stock</td><td>&#160;</td><td>ABC</td><td>&#160;</td><td>NYSE</td></tr>");

        Assert.Equal(CoverPageTableRefusal.MalformedRowStructure, rowspan.Refusal);
    }

    /// <summary>A data row with a different cell count cannot be read at fixed positions.</summary>
    [Fact]
    public void A_row_whose_cell_count_differs_refuses_the_table()
    {
        var result = Parse(Header + "<tr><td>Common Stock</td><td>ABC</td><td>NYSE</td></tr>");

        Assert.Equal(CoverPageTableRefusal.MalformedRowStructure, result.Refusal);
    }

    /// <summary>Headers the contract does not know are headers it refuses, never approximates.</summary>
    [Fact]
    public void Unknown_headers_are_refused()
    {
        var result = Parse(
            "<tr><td>Security</td><td>&#160;</td><td>Ticker</td><td>&#160;</td><td>Listed on</td></tr>"
            + Row("Common Stock", "ABC", "NYSE"));

        Assert.Equal(CoverPageTableRefusal.NoCanonicalHeaderRow, result.Refusal);
    }

    /// <summary>
    /// A header that is nearly right is still wrong.
    /// </summary>
    /// <remarks>
    /// The single most important refusal here. "Title of each class of stock" is one word away from a
    /// canonical header and would be accepted by any similarity measure. There is no similarity measure:
    /// a variant is added to the list and the contract version moves, or the document is refused.
    /// </remarks>
    [Fact]
    public void A_nearly_right_header_is_refused()
    {
        var result = Parse(
            "<tr><td>Title of each class of stock</td><td>&#160;</td><td>Trading Symbol(s)</td>"
            + "<td>&#160;</td><td>Name of each exchange on which registered</td></tr>"
            + Row("Common Stock", "ABC", "NYSE"));

        Assert.Equal(CoverPageTableRefusal.NoCanonicalHeaderRow, result.Refusal);
    }

    /// <summary>Prose naming the same words is not a table and is never read as one.</summary>
    [Fact]
    public void Prose_is_not_table_evidence()
    {
        var bytes = Encoding.UTF8.GetBytes(
            "<html><body><p>Securities registered pursuant to Section 12(b) of the Act: Title of each class, "
            + "Trading Symbol(s), Name of each exchange on which registered. The Common Stock trades under the "
            + "symbol ABC on the New York Stock Exchange.</p></body></html>");

        var result = SecCoverPageTableParser.Parse(bytes, ContentHash.Compute(bytes));

        Assert.Equal(CoverPageTableRefusal.NoCanonicalHeaderRow, result.Refusal);
        Assert.Empty(result.Rows);
    }

    /// <summary>One symbol against two different classes has nothing to separate them.</summary>
    [Fact]
    public void One_symbol_for_two_classes_is_refused()
    {
        var result = Parse(
            Header
            + Row("Common Stock", "ABC", "NYSE")
            + Row("Class B Common Stock", "ABC", "NYSE"));

        Assert.Equal(CoverPageTableRefusal.AmbiguousSymbolAcrossClasses, result.Refusal);
    }

    /// <summary>Two canonical tables stating different rows are two claims, and neither is chosen.</summary>
    [Fact]
    public void Conflicting_tables_are_refused()
    {
        var bytes = Encoding.UTF8.GetBytes(
            "<html><body>"
            + "<table>" + Header + Row("Common Stock", "ABC", "NYSE") + "</table>"
            + "<table>" + Header + Row("Common Stock", "XYZ", "NYSE") + "</table>"
            + "</body></html>");

        var result = SecCoverPageTableParser.Parse(bytes, ContentHash.Compute(bytes));

        Assert.Equal(CoverPageTableRefusal.ConflictingTables, result.Refusal);
    }

    /// <summary>Two canonical tables saying the same thing are one statement, not a conflict.</summary>
    [Fact]
    public void Identical_repeated_tables_are_one_statement()
    {
        var table = "<table>" + Header + Row("Common Stock", "ABC", "NYSE") + "</table>";
        var bytes = Encoding.UTF8.GetBytes("<html><body>" + table + table + "</body></html>");

        var result = SecCoverPageTableParser.Parse(bytes, ContentHash.Compute(bytes));

        Assert.True(result.IsParsed);
        Assert.Single(result.Rows);
    }

    /// <summary>Bytes that are not the document they were named by are refused before anything is read.</summary>
    [Fact]
    public void Bytes_that_do_not_match_their_hash_are_refused()
    {
        var bytes = Document(Header + Row("Common Stock", "ABC", "NYSE"));

        var result = SecCoverPageTableParser.Parse(bytes, ContentHash.Compute([1, 2, 3]));

        Assert.Equal(CoverPageTableRefusal.DocumentHashMismatch, result.Refusal);
        Assert.Empty(result.Rows);
    }

    /// <summary>A zero-byte response is not a document and states nothing.</summary>
    [Fact]
    public void An_empty_payload_is_refused()
    {
        var result = SecCoverPageTableParser.Parse([], ContentHash.Compute([1]));

        Assert.Equal(CoverPageTableRefusal.EmptyPayload, result.Refusal);
    }

    // ---- the common claim shape ------------------------------------------------------------------

    /// <summary>The contract's canonical form is four declared operations and no more.</summary>
    [Fact]
    public void The_canonical_form_is_exactly_the_declared_operations()
    {
        Assert.Equal("common stock, par value $0.0001", InstrumentEvidenceClaim.Canonical("  Common   Stock,  par value $0.0001 "));

        // The currency-spacing rule, and the reason it exists: one issuer typesets both.
        Assert.Equal(
            InstrumentEvidenceClaim.Canonical("Common Stock, par value $0.0001"),
            InstrumentEvidenceClaim.Canonical("Common Stock, par value $ 0.0001"));

        // Word order is not normalised: two orderings are two statements, and the contract says so.
        Assert.NotEqual(
            InstrumentEvidenceClaim.Canonical("Common Stock, par value $0.0001"),
            InstrumentEvidenceClaim.Canonical("Common Stock, $0.0001 par value"));

        // Nor is a trailing qualifier removed.
        Assert.NotEqual(
            InstrumentEvidenceClaim.Canonical("Common Stock, par value $0.0001"),
            InstrumentEvidenceClaim.Canonical("Common Stock, par value $0.0001 per share"));
    }
}
