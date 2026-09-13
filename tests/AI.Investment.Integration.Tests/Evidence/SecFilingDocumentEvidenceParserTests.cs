using System.Text;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// The filing-document parser on small synthetic documents shaped like the held 8-Ks.
/// </summary>
/// <remarks>
/// No database, no network and no archive: the parser is a pure function of bytes and a pointer, and
/// these facts pin what it reads, what it refuses to guess, and that it reads the same way twice. The
/// real ten documents are replayed separately, behind a gate, because they live in the archive.
/// </remarks>
public sealed class SecFilingDocumentEvidenceParserTests
{
    private const string Cik = "0001784851";

    private static FilingPointer Filing(string items = "1.03,3.01") =>
        FilingPointer.Parse(Cik, "0001628280-24-030980", "shpw-20240702.htm", "8-K", "2024-07-03", "2024-07-02", "2024-07-02T21:45:28.000Z", items).Filing!;

    private const string Cover =
        """
        <html><body>
        <ix:header><ix:hidden><ix:nonNumeric contextRef="c-1" name="dei:AmendmentFlag">false</ix:nonNumeric></ix:hidden>
        <ix:resources>
        <xbrli:context id="c-1"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier></xbrli:entity></xbrli:context>
        <xbrli:context id="c-2"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:CommonStockMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>
        <xbrli:context id="c-3"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0001784851</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="us-gaap:StatementClassOfStockAxis">us-gaap:WarrantMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity></xbrli:context>
        </ix:resources></ix:header>
        <p>Date of Report (Date Earliest Event Reported): <ix:nonNumeric contextRef="c-1" name="dei:DocumentPeriodEndDate" format="ixt:date-monthname-day-year-en">July&#160;2, 2024</ix:nonNumeric></p>
        <p><ix:nonNumeric contextRef="c-1" name="dei:EntityRegistrantName">SHAPEWAYS <span>HOLDINGS</span>, INC.</ix:nonNumeric></p>
        <p><ix:nonNumeric contextRef="c-1" name="dei:EntityCentralIndexKey">0001784851</ix:nonNumeric>
        <ix:nonNumeric contextRef="c-1" name="dei:DocumentType">8-K</ix:nonNumeric>
        <ix:nonNumeric contextRef="c-1" name="dei:EntityFileNumber">001-39092</ix:nonNumeric></p>
        <table>
        <tr><td><ix:nonNumeric contextRef="c-2" name="dei:Security12bTitle">Common stock, par value $0.0001</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-2" name="dei:TradingSymbol">SHPW</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-2" name="dei:SecurityExchangeName" format="ixt-sec:exchnameen">The NASDAQ Stock Market LLC</ix:nonNumeric></td></tr>
        <tr><td><ix:nonNumeric contextRef="c-3" name="dei:Security12bTitle">Warrants to purchase Common Stock</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-3" name="dei:TradingSymbol">SHPWW</ix:nonNumeric></td>
        <td><ix:nonNumeric contextRef="c-3" name="dei:SecurityExchangeName" format="ixt-sec:exchnameen">The NASDAQ Stock Market LLC</ix:nonNumeric></td></tr>
        </table>
        """;

    private static string Document(string body) => Cover + body + "</body></html>";

    private static FilingDocumentEvidence Parse(string html, string items = "1.03,3.01")
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        var result = SecFilingDocumentEvidenceParser.Parse(Filing(items), ContentHash.Compute(bytes), bytes);

        Assert.True(result.IsParsed, $"refused: {result.Refusal}");

        return result.Evidence!;
    }

    [Fact]
    public void Tagged_cover_facts_are_read_and_the_two_registered_classes_stay_two_rows()
    {
        var evidence = Parse(Document("<p>Item 1.03 Bankruptcy or Receivership.</p><p>On July 2, 2024, the Company ceased operations.</p>"));

        Assert.Equal("SHAPEWAYS HOLDINGS, INC.", evidence.Cover.RegistrantName);
        Assert.Equal(Cik, evidence.Cover.CentralIndexKey);
        Assert.Equal("8-K", evidence.Cover.DocumentType);
        Assert.Equal(new DateOnly(2024, 7, 2), evidence.Cover.DocumentPeriodEndDate);
        Assert.Equal("001-39092", evidence.Cover.FileNumber);

        Assert.Equal(
            [
                new RegisteredClassStatement("Common stock, par value $0.0001", "SHPW", "The NASDAQ Stock Market LLC", "us-gaap:CommonStockMember"),
                new RegisteredClassStatement("Warrants to purchase Common Stock", "SHPWW", "The NASDAQ Stock Market LLC", "us-gaap:WarrantMember"),
            ],
            evidence.RegisteredClasses);
    }

    [Fact]
    public void A_hidden_header_fact_is_not_read_as_body_text()
    {
        var evidence = Parse(Document("<p>Item 1.03 Bankruptcy or Receivership.</p>"));

        Assert.DoesNotContain(evidence.Facts, f => f.Value.Contains("false", StringComparison.Ordinal) && f.Attribute.StartsWith("filing-document.item", StringComparison.Ordinal));
    }

    [Fact]
    public void Bankruptcy_and_cessation_are_classified_with_a_single_stated_event_date()
    {
        var evidence = Parse(Document(
            "<p>Item 1.03 Bankruptcy or Receivership.</p><p>On July&#160;2, 2024, after considering all strategic alternatives, the Company ceased operations and filed a voluntary petition for relief under Chapter 7.</p>"));

        var item = Assert.Single(evidence.Items);
        Assert.Equal("1.03", item.Code);
        Assert.Equal(FilingItemCategory.BankruptcyOrReceivership, item.Category);
        Assert.Equal(new DateOnly(2024, 7, 2), item.EventDate);
        Assert.Equal(
            [StatementClassification.CessationOfOperations, StatementClassification.BankruptcyPetition],
            item.Statements.Select(s => s.Classification));
    }

    [Fact]
    public void Several_distinct_stated_dates_leave_the_event_date_absent_and_keep_every_date()
    {
        var evidence = Parse(Document(
            "<p>Item 1.01 Entry Into a Material Definitive Agreement.</p><p>On December 17, 2022, the Company entered into an agreement. On December 19, 2022, the Company issued a press release.</p>"),
            "1.01");

        var item = Assert.Single(evidence.Items);
        Assert.Null(item.EventDate);
        Assert.Equal([new DateOnly(2022, 12, 17), new DateOnly(2022, 12, 19)], item.StatedDates);
    }

    [Fact]
    public void An_inline_item_reference_is_not_a_heading()
    {
        var evidence = Parse(Document(
            "<p>Item 3.03 Material Modification to Rights of Security Holders.</p><p>The disclosures under Item 2.01 and Item 5.03 are incorporated herein by reference.</p>"),
            "3.03");

        Assert.Equal(["3.03"], evidence.Items.Select(i => i.Code));
    }

    [Fact]
    public void Heading_punctuation_and_case_variants_are_recognised()
    {
        var evidence = Parse(Document(
            "<p>ITEM 2.02 RESULTS OF OPERATIONS AND FINANCIAL CONDITION.</p><p>Item 2.03. Creation of a Direct Financial Obligation.</p><p>Item 9.01 - Financial Statements and Exhibits</p>"),
            "2.02,2.03,9.01");

        Assert.Equal(["2.02", "2.03", "9.01"], evidence.Items.Select(i => i.Code));
    }

    [Fact]
    public void A_delinquency_notice_with_a_conditional_consequence_and_a_no_effect_statement_is_evidence_only()
    {
        var evidence = Parse(Document(
            "<p>Item 3.01 Notice of Delisting or Failure to Satisfy a Continued Listing Rule or Standard; Transfer of Listing.</p>"
            + "<p>On May 22, 2024, the Company received a delinquency notification letter from Nasdaq. If the plan is not accepted, Nasdaq will issue a determination that the Company is subject to delisting. The Notice has no immediate effect on the listing or trading of the Company's common stock.</p>"),
            "3.01");

        var item = Assert.Single(evidence.Items);

        Assert.Equal(
            [
                StatementClassification.ListingDelinquencyNotice,
                StatementClassification.ConditionalDelistingConsequence,
                StatementClassification.NoImmediateEffectOnListing,
            ],
            item.Statements.Select(s => s.Classification));

        Assert.All(item.Statements, s => Assert.False(
            ListingEventCandidateRule.Validate(new ListingEventCandidate(
                AI.Investment.Domain.Securities.SecurityId.New(),
                AI.Investment.Domain.Securities.VenueId.Create("XNAS"),
                AI.Investment.Domain.Securities.ListingStatus.Removed,
                new DateOnly(2024, 5, 22),
                ListingEventCandidateRule.BasisOf(s.Classification),
                AI.Investment.Domain.Sources.SourceAuthority.Primary,
                evidence.DocumentHash)).IsAccepted));
    }

    [Fact]
    public void A_form_25_suspension_is_removal_initiated_with_its_after_close_date_kept_unshifted()
    {
        var evidence = Parse(Document(
            "<p>Item 3.01 Notice of Delisting or Failure to Satisfy a Continued Listing Rule or Standard; Transfer of Listing.</p>"
            + "<p>On February 8, 2023, the Company notified Nasdaq. Nasdaq filed the Form 25 with the SEC on February 8, 2023. The Common Stock was suspended from listing on the Nasdaq Stock Market after the close of trading on February 8, 2023.</p>"),
            "3.01");

        var item = Assert.Single(evidence.Items);

        Assert.Contains(item.Statements, s => s.Classification == StatementClassification.ListingRemovalInitiated);
        var effective = Assert.Single(item.EffectiveDates);
        Assert.Equal(new DateOnly(2023, 2, 8), effective.Date);
        Assert.Equal(EffectiveDateQualifier.AfterCloseOfTrading, effective.Qualifier);
    }

    [Fact]
    public void Listing_phrases_outside_a_listing_standard_item_are_not_classified()
    {
        var evidence = Parse(Document(
            "<p>Item 8.01 Other Events</p><p>The Company may be subject to delisting in the future and has no immediate effect on the listing.</p>"),
            "8.01");

        Assert.Empty(Assert.Single(evidence.Items).Statements);
    }

    [Fact]
    public void Nothing_is_inferred_about_symbols_trading_or_delisting()
    {
        var evidence = Parse(Document("<p>Item 1.03 Bankruptcy or Receivership.</p><p>On July 2, 2024, the Company ceased operations.</p>"));

        Assert.DoesNotContain(evidence.Facts, f =>
            f.Attribute.Contains("valid", StringComparison.OrdinalIgnoreCase)
            || f.Attribute.Contains("transition", StringComparison.OrdinalIgnoreCase)
            || f.Value.Contains("TradingCessation", StringComparison.Ordinal)
            || f.Value.Contains("TradingSuspension", StringComparison.Ordinal)
            || f.Value.Contains("Delisted", StringComparison.Ordinal)
            || f.Value.Contains("Resolved", StringComparison.Ordinal));
    }

    [Fact]
    public void An_untagged_cover_leaves_every_cover_field_absent_rather_than_guessed()
    {
        var html = "<html><body><p>SHAPEWAYS HOLDINGS, INC. Date of Report: July 2, 2024 Common stock SHPW Nasdaq</p><p>Item 8.01 Other Events</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);

        var evidence = SecFilingDocumentEvidenceParser.Parse(Filing("8.01"), ContentHash.Compute(bytes), bytes).Evidence!;

        Assert.Equal(new CoverStatement(null, null, null, null, null, null, null), evidence.Cover);
        Assert.Empty(evidence.RegisteredClasses);
    }

    [Fact]
    public void Parsing_is_deterministic_and_formatting_noise_does_not_move_the_fact_digest()
    {
        var body = "<p>Item 1.03 Bankruptcy or Receivership.</p><p>On July 2, 2024, the Company ceased operations.</p>";
        var once = Parse(Document(body));
        var twice = Parse(Document(body));
        var noisy = Parse(Document(body.Replace("<p>", "<p class=\"x\">\n   ", StringComparison.Ordinal).Replace(" the ", "  the&#160;", StringComparison.Ordinal)));

        Assert.Equal(once.FactSetDigest, twice.FactSetDigest);
        Assert.Equal(once.Facts, twice.Facts);
        Assert.Equal(once.FactSetDigest, noisy.FactSetDigest);
        Assert.NotEqual(once.DocumentHash, noisy.DocumentHash);
    }

    [Fact]
    public void An_empty_payload_and_a_hash_mismatch_are_refused_not_parsed()
    {
        Assert.Equal(
            FilingDocumentParseRefusal.EmptyPayload,
            SecFilingDocumentEvidenceParser.Parse(Filing(), ContentHash.Compute([]), []).Refusal);

        var bytes = Encoding.UTF8.GetBytes(Document(string.Empty));

        Assert.Equal(
            FilingDocumentParseRefusal.DocumentHashMismatch,
            SecFilingDocumentEvidenceParser.Parse(Filing(), ContentHash.Create(new string('0', 64)), bytes).Refusal);
    }

    [Fact]
    public void The_sealed_eligibility_rule_agrees_with_the_connectors_subject_parser_on_every_held_pointer()
    {
        foreach (var row in HeldPointerRows())
        {
            var key = FilingDocumentKey.Parse(row.Cik, row.Accession, row.Document);
            var subject = AI.Investment.Infrastructure.Ingestion.Providers.FilingDocumentSubject.Parse($"{row.Cik}|{row.Accession}|{row.Document}");

            Assert.Equal(subject.Subject is not null, key.Key is not null);
        }
    }

    [Fact]
    public void The_parser_is_a_static_function_and_not_a_pipeline_normaliser()
    {
        var parser = typeof(SecFilingDocumentEvidenceParser);

        // A static class cannot be registered as an INormalizer, so it is on no ingestion path.
        Assert.True(parser.IsAbstract && parser.IsSealed, "The parser must be a static class.");
        Assert.Empty(parser.GetInterfaces());
    }

    private static List<(string Cik, string Accession, string Document)> HeldPointerRows()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);

        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AI-Investment-Analyst.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);

        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(
            root!.FullName, "tests", "AI.Investment.Application.UnitTests", "Evidence", "Data", "sec-8k-pointers-six-members.json")));

        return json.RootElement.GetProperty("Pointers").EnumerateArray()
            .Select(p => (p.GetProperty("Cik").GetString()!, p.GetProperty("AccessionNumber").GetString()!, p.GetProperty("PrimaryDocument").GetString()!))
            .ToList();
    }
}
