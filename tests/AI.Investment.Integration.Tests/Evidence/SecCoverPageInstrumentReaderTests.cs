using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// The two contracts composing into one claim shape, and refusing when they disagree.
/// </summary>
/// <remarks>
/// <para>
/// <strong>An interval may legitimately mix contracts.</strong> A tagged anchor before an event and a
/// printed-table anchor after it bound the same interval, provided both state the same instrument.
/// What must not happen is a preference: if one document's tagged facts and its own printed table say
/// different things about one symbol, neither is chosen and the document produces nothing.
/// </para>
/// <para>
/// <strong>And a table is never continuity evidence.</strong> Two cover pages naming two different
/// symbols are two statements about two symbols. That they belong to one issuer says nothing about
/// whether they are one instrument, which is the question DOM-4C's contract answers and this one
/// does not.
/// </para>
/// </remarks>
public sealed class SecCoverPageInstrumentReaderTests
{
    private static readonly DateTime Observed = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    private const string Cik = "0000000001";

    private static string Tagged(string title, string symbol, string exchange, string member = "us-gaap:CommonStockMember") =>
        $"""
        <xbrli:context id="C1">
          <xbrli:entity>
            <xbrli:segment>
              <xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">{member}</xbrldi:explicitMember>
            </xbrli:segment>
          </xbrli:entity>
        </xbrli:context>
        <ix:nonNumeric contextRef="C1" name="dei:Security12bTitle">{title}</ix:nonNumeric>
        <ix:nonNumeric contextRef="C1" name="dei:TradingSymbol">{symbol}</ix:nonNumeric>
        <ix:nonNumeric contextRef="C1" name="dei:SecurityExchangeName">{exchange}</ix:nonNumeric>
        """;

    private static string Printed(string title, string symbol, string exchange) =>
        "<table>"
        + "<tr><td>Title of each class</td><td>&#160;</td><td>Trading Symbol(s)</td><td>&#160;</td>"
        + "<td>Name of each exchange on which registered</td></tr>"
        + $"<tr><td>{title}</td><td>&#160;</td><td>{symbol}</td><td>&#160;</td><td>{exchange}</td></tr>"
        + "</table>";

    private static SecCoverPageInstrumentReader.Reading Read(string body, DateOnly? filingDate = null)
    {
        var bytes = Encoding.UTF8.GetBytes(
            "<html xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
            + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\"><body>" + body + "</body></html>");

        return SecCoverPageInstrumentReader.Read(
            bytes,
            ContentHash.Compute(bytes),
            Cik,
            filingDate ?? new DateOnly(2024, 1, 1),
            "0000000001-24-000001",
            "form8-k.htm",
            Observed);
    }

    // ---- cross-contract --------------------------------------------------------------------------

    /// <summary>Tagged facts are primary, and a table that agrees is recorded as agreement.</summary>
    [Fact]
    public void Tagged_facts_and_an_agreeing_table_compose()
    {
        var reading = Read(
            Tagged("Common Stock, par value $0.01 per share", "ABC", "NASDAQ")
            + Printed("Common Stock, par value $0.01 per share", "ABC", "The Nasdaq Stock Market LLC"));

        Assert.False(reading.Conflicted);
        Assert.Equal(InstrumentExtractionContract.InlineXbrlInstrumentClaim, reading.Contract);

        var claim = Assert.Single(reading.Claims);

        Assert.Equal("ABC", claim.TradingSymbol);
        Assert.Equal("us-gaap:CommonStockMember", claim.ClassMember);
        Assert.Contains("the printed table agrees", reading.Detail, StringComparison.Ordinal);
    }

    /// <summary>A document with no tagged cover facts falls back to the table it printed.</summary>
    [Fact]
    public void An_untagged_document_falls_back_to_the_printed_table()
    {
        var reading = Read(Printed("Common Stock, $0.001 par value", "XYZ", "NYSE American"));

        Assert.Equal(InstrumentExtractionContract.StructuredCoverPageTable, reading.Contract);

        var claim = Assert.Single(reading.Claims);

        Assert.Equal("XYZ", claim.TradingSymbol);
        Assert.Equal("Common Stock, $0.001 par value", claim.SecurityTitle);
        Assert.Null(claim.ClassMember);
        Assert.Equal(SecCoverPageTableParser.ContractId, claim.RuleVersion);
    }

    /// <summary>One document, two contracts, one symbol, two class titles: neither is chosen.</summary>
    [Fact]
    public void A_disagreement_within_one_document_is_a_conflict()
    {
        var reading = Read(
            Tagged("Common Stock, par value $0.01 per share", "ABC", "NASDAQ")
            + Printed("Series A Preferred Stock", "ABC", "NASDAQ"));

        Assert.True(reading.Conflicted);
        Assert.Empty(reading.Claims);
        Assert.Equal(InstrumentExtractionContract.None, reading.Contract);
    }

    /// <summary>Two contracts describing two different symbols are two statements, not a conflict.</summary>
    [Fact]
    public void Two_symbols_in_one_document_are_two_statements()
    {
        var reading = Read(
            Tagged("Common Stock", "ABC", "NASDAQ")
            + Printed("Warrants to purchase Common Stock", "ABCW", "NASDAQ"));

        Assert.False(reading.Conflicted);
        Assert.Single(reading.Claims);
    }

    // ---- the common claim shape ------------------------------------------------------------------

    /// <summary>Claims from the two contracts compose when they state one instrument.</summary>
    [Fact]
    public void An_interval_may_mix_contracts()
    {
        var earlier = Read(Tagged("Common Stock, par value $0.01 per share", "ABC", "NASDAQ"),
            new DateOnly(2023, 1, 1)).Claims[0];

        var later = Read(Printed("Common Stock, par value $0.01 per share", "ABC", "The Nasdaq Stock Market LLC"),
            new DateOnly(2024, 6, 1)).Claims[0];

        Assert.NotEqual(earlier.ExtractionContract, later.ExtractionContract);
        Assert.True(InstrumentEvidenceClaim.SameInstrument(earlier, later));
    }

    /// <summary>A different class title is a different instrument, whichever contract read it.</summary>
    [Fact]
    public void A_different_class_title_is_a_different_instrument()
    {
        var common = Read(Tagged("Common Stock", "ABC", "NASDAQ")).Claims[0];
        var warrants = Read(Printed("Warrants to purchase Common Stock", "ABC", "NASDAQ")).Claims[0];

        Assert.False(InstrumentEvidenceClaim.SameInstrument(common, warrants));
    }

    /// <summary>
    /// The XBRL class member is provenance and never identity.
    /// </summary>
    /// <remarks>
    /// One issuer moved from a custom member to the standard <c>us-gaap:CommonStockMember</c> between
    /// two filings that printed an identical class title, symbol and exchange. DOM-4B refused the
    /// interval for it; DOM-4F records the change and composes the interval.
    /// </remarks>
    [Fact]
    public void A_changed_class_member_does_not_change_the_instrument()
    {
        var earlier = Read(
            Tagged("Common stock, $0.0001 par value per share", "HIPO", "New York Stock Exchange",
                "hippo:CommonStock0.0001ParValuePerShareMember"),
            new DateOnly(2022, 9, 29)).Claims[0];

        var later = Read(
            Tagged("Common stock, $0.0001 par value per share", "HIPO", "New York Stock Exchange",
                "us-gaap:CommonStockMember"),
            new DateOnly(2022, 11, 10)).Claims[0];

        Assert.NotEqual(earlier.ClassMember, later.ClassMember);
        Assert.True(InstrumentEvidenceClaim.SameInstrument(earlier, later));
    }

    /// <summary>
    /// A different issuer is a different instrument, however identical the row.
    /// </summary>
    /// <remarks>
    /// The CIK identifies a Company. It never identifies a Security - but two rows under two different
    /// CIKs are certainly not one instrument, and that direction is safe and load-bearing.
    /// </remarks>
    [Fact]
    public void A_different_cik_is_never_the_same_instrument()
    {
        var claim = Read(Tagged("Common Stock", "ABC", "NASDAQ")).Claims[0];
        var other = claim with { Cik = "0000000002" };

        Assert.False(InstrumentEvidenceClaim.SameInstrument(claim, other));
    }

    /// <summary>A claim carries a filing date and no interval; one claim never bounds anything.</summary>
    [Fact]
    public void A_claim_is_a_dated_statement_and_not_a_validity()
    {
        var claim = Read(Tagged("Common Stock", "ABC", "NASDAQ"), new DateOnly(2024, 3, 7)).Claims[0];

        Assert.Equal(new DateOnly(2024, 3, 7), claim.FilingDate);
        Assert.Equal(InstrumentEvidenceClaim.SecEdgarSource, claim.Source);

        // Everything the claim names is on the claim; nothing about any other date is.
        Assert.Contains("0000000001-24-000001", claim.CanonicalLine(), StringComparison.Ordinal);
        Assert.Contains("2024-03-07", claim.CanonicalLine(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Two cover pages naming two symbols are not continuity evidence.
    /// </summary>
    /// <remarks>
    /// DOM-4F §15. The issuer said <c>WISA</c> then, and the vendor says <c>DVLT</c> now; that they are
    /// one Security is a claim neither page makes. It needs an explicit same-Security statement, which
    /// is DOM-4C's contract.
    /// </remarks>
    [Fact]
    public void A_changed_symbol_across_two_tables_is_not_continuity()
    {
        var earlier = Read(Printed("Common Stock, $0.0001 par value per share", "WISA", "The Nasdaq Capital Market"),
            new DateOnly(2023, 1, 25)).Claims[0];

        var later = Read(Printed("Common Stock, $0.0001 par value per share", "DVLT", "The Nasdaq Capital Market"),
            new DateOnly(2024, 4, 18)).Claims[0];

        Assert.False(InstrumentEvidenceClaim.SameInstrument(earlier, later));
    }
}
