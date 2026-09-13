using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// F8 S2: a statement repeated with one value is accepted; repeated with different values it is an explicit parse
/// conflict. Never the first, never the last, never merged. No database, no network, no archive.
/// </summary>
public sealed class SecFilingDocumentStatementConflictTests
{
    private const string Cik = "0001784851";

    private static readonly FilingPointer Filing =
        FilingPointer.Parse(Cik, "0001628280-24-030980", "shpw-20240702.htm", "8-K", "2024-07-03", "2024-07-02", "2024-07-02T21:45:28.000Z", "1.03").Filing!;

    private const string Contexts =
        """
        <ix:header><ix:resources>
        <xbrli:context id="c-1"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier></xbrli:entity></xbrli:context>
        <xbrli:context id="c-2"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:CommonStockMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>
        <xbrli:context id="c-3"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:WarrantMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>
        {extra}
        </ix:resources></ix:header>
        """;

    private const string Body = "<p>Item 1.03 Bankruptcy or Receivership.</p><p>On July 2, 2024, the Company ceased operations.</p>";

    private static string Tag(string context, string name, string value) =>
        $"<ix:nonNumeric contextRef=\"{context}\" name=\"{name}\">{value}</ix:nonNumeric>";

    private static string Common(string title = "Common stock, par value $0.0001", string symbol = "SHPW") =>
        Tag("c-2", "dei:Security12bTitle", title) + Tag("c-2", "dei:TradingSymbol", symbol) + Tag("c-2", "dei:SecurityExchangeName", "The NASDAQ Stock Market LLC");

    private static string Warrants() =>
        Tag("c-3", "dei:Security12bTitle", "Warrants to purchase Common Stock") + Tag("c-3", "dei:TradingSymbol", "SHPWW") + Tag("c-3", "dei:SecurityExchangeName", "The NASDAQ Stock Market LLC");

    private static string Document(string statements, string extraContexts = "") =>
        "<html><body>" + Contexts.Replace("{extra}", extraContexts, StringComparison.Ordinal)
        + "<p>" + Tag("c-1", "dei:EntityRegistrantName", "SHAPEWAYS HOLDINGS, INC.") + Tag("c-1", "dei:DocumentType", "8-K") + statements + "</p>"
        + Body + "</body></html>";

    private static FilingDocumentParseResult Parse(string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);

        return SecFilingDocumentEvidenceParser.Parse(Filing, ContentHash.Compute(bytes), bytes);
    }

    private static void AssertConflict(FilingDocumentParseResult result, params string[] conflicts)
    {
        Assert.False(result.IsParsed);
        Assert.Null(result.Evidence);
        Assert.Equal(FilingDocumentParseRefusal.ConflictingStatements, result.Refusal);
        Assert.Equal(conflicts, result.ConflictingStatements);
    }

    private static string Cover(string cik, string date) =>
        Tag("c-1", "dei:EntityCentralIndexKey", cik) + Tag("c-1", "dei:DocumentPeriodEndDate", date);

    // ---------- CIK ----------

    [Fact]
    public void A_cik_repeated_with_the_same_value_is_one_statement()
    {
        var result = Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-1", "dei:EntityCentralIndexKey", Cik) + Common() + Warrants()));

        Assert.True(result.IsParsed);
        Assert.Equal(Cik, result.Evidence!.Cover.CentralIndexKey);
        Assert.Single(result.Evidence.Facts, f => f.Attribute == "filing-document.cover.cik");
    }

    [Fact]
    public void A_cik_repeated_with_a_different_value_is_a_conflict_in_either_order_and_no_cik_is_emitted()
    {
        var forward = Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-1", "dei:EntityCentralIndexKey", "0009999999") + Common()));
        var backward = Parse(Document(Tag("c-1", "dei:EntityCentralIndexKey", "0009999999") + Cover(Cik, "July 2, 2024") + Common()));

        AssertConflict(forward, "dei:EntityCentralIndexKey");
        AssertConflict(backward, "dei:EntityCentralIndexKey");
    }

    // ---------- report date ----------

    [Fact]
    public void A_report_date_repeated_with_the_same_date_is_one_statement_even_when_spelled_differently()
    {
        var result = Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-1", "dei:DocumentPeriodEndDate", "July&#160;2 , 2024") + Common()));

        Assert.True(result.IsParsed);
        Assert.Equal(new DateOnly(2024, 7, 2), result.Evidence!.Cover.DocumentPeriodEndDate);
    }

    [Fact]
    public void A_report_date_repeated_with_a_different_date_is_a_conflict_in_either_order()
    {
        AssertConflict(Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-1", "dei:DocumentPeriodEndDate", "July 3, 2024") + Common())), "dei:DocumentPeriodEndDate");
        AssertConflict(Parse(Document(Tag("c-1", "dei:DocumentPeriodEndDate", "July 3, 2024") + Cover(Cik, "July 2, 2024") + Common())), "dei:DocumentPeriodEndDate");
    }

    // ---------- class title ----------

    [Fact]
    public void A_class_title_repeated_with_the_same_value_is_one_class_row()
    {
        var result = Parse(Document(Cover(Cik, "July 2, 2024") + Common() + Tag("c-2", "dei:Security12bTitle", "Common stock, par value $0.0001") + Warrants()));

        Assert.True(result.IsParsed);
        Assert.Equal(
            [
                new RegisteredClassStatement("Common stock, par value $0.0001", "SHPW", "The NASDAQ Stock Market LLC", "us-gaap:CommonStockMember"),
                new RegisteredClassStatement("Warrants to purchase Common Stock", "SHPWW", "The NASDAQ Stock Market LLC", "us-gaap:WarrantMember"),
            ],
            result.Evidence!.RegisteredClasses);
    }

    [Fact]
    public void A_class_title_repeated_with_a_different_value_in_one_context_is_a_conflict_in_either_order()
    {
        AssertConflict(
            Parse(Document(Cover(Cik, "July 2, 2024") + Common() + Tag("c-2", "dei:Security12bTitle", "Class A common stock") + Warrants())),
            "context c-2: dei:Security12bTitle");

        AssertConflict(
            Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-2", "dei:Security12bTitle", "Class A common stock") + Common() + Warrants())),
            "context c-2: dei:Security12bTitle");
    }

    // ---------- symbol ----------

    [Fact]
    public void A_symbol_repeated_with_the_same_value_is_one_statement()
    {
        var result = Parse(Document(Cover(Cik, "July 2, 2024") + Common() + Tag("c-2", "dei:TradingSymbol", "SHPW") + Warrants()));

        Assert.True(result.IsParsed);
        Assert.Equal(["SHPW", "SHPWW"], result.Evidence!.RegisteredClasses.Select(c => c.TradingSymbol));
    }

    [Fact]
    public void A_symbol_repeated_with_a_different_value_in_one_context_is_a_conflict_and_no_row_is_paired_by_position()
    {
        AssertConflict(
            Parse(Document(Cover(Cik, "July 2, 2024") + Common() + Tag("c-2", "dei:TradingSymbol", "SHPWW") + Warrants())),
            "context c-2: dei:TradingSymbol");

        AssertConflict(
            Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-2", "dei:TradingSymbol", "SHPWW") + Common() + Warrants())),
            "context c-2: dei:TradingSymbol");
    }

    // ---------- contexts, several conflicts ----------

    [Fact]
    public void A_context_defined_twice_identically_is_one_context_and_with_another_member_is_a_conflict()
    {
        const string sameAgain = """<xbrli:context id="c-2"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:CommonStockMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>""";
        const string otherMember = """<xbrli:context id="c-2"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:PreferredStockMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>""";

        var same = Parse(Document(Cover(Cik, "July 2, 2024") + Common() + Warrants(), sameAgain));

        Assert.True(same.IsParsed);
        Assert.Equal("us-gaap:CommonStockMember", same.Evidence!.RegisteredClasses[0].ClassMember);

        AssertConflict(Parse(Document(Cover(Cik, "July 2, 2024") + Common() + Warrants(), otherMember)), "xbrli:context c-2");
    }

    [Fact]
    public void Several_conflicts_are_all_reported_in_one_order_whatever_the_document_order()
    {
        var first = Parse(Document(Cover(Cik, "July 2, 2024") + Tag("c-1", "dei:EntityCentralIndexKey", "0009999999") + Common() + Tag("c-2", "dei:TradingSymbol", "XX")));
        var second = Parse(Document(Common() + Tag("c-2", "dei:TradingSymbol", "XX") + Tag("c-1", "dei:EntityCentralIndexKey", "0009999999") + Cover(Cik, "July 2, 2024")));

        AssertConflict(first, "context c-2: dei:TradingSymbol", "dei:EntityCentralIndexKey");
        AssertConflict(second, "context c-2: dei:TradingSymbol", "dei:EntityCentralIndexKey");
    }

    [Fact]
    public void Shpw_and_shpww_in_their_own_contexts_are_two_classes_not_a_conflict()
    {
        var result = Parse(Document(Cover(Cik, "July 2, 2024") + Warrants() + Common()));

        Assert.True(result.IsParsed);
        Assert.Equal(2, result.Evidence!.RegisteredClasses.Count);
        Assert.Equal(2, result.Evidence.Facts.Count(f => f.Attribute == "filing-document.cover.registered-class"));
        Assert.Empty(result.ConflictingStatements);
    }
}
