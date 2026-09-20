using System.Text;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// What the business-disclosure extractor refuses, which is most of what matters about it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The dangerous output is not a missing section, it is a wrong one.</strong> A refusal
/// routes a company to review and costs coverage. A table of contents mistaken for Item 1 produces
/// a confident, well-provenanced business description that is actually a list of page numbers, and
/// every screen downstream of it would be answering a question about the wrong text.
/// </para>
/// <para>
/// So the tests below are mostly adversarial: contents tables, empty sections, image scans,
/// competing candidates, and text that a keyword matcher would happily classify and this extractor
/// must not.
/// </para>
/// </remarks>
public sealed class BusinessDisclosureSectionExtractorTests
{
    private static string Body(int length, string word = "operations ") =>
        new StringBuilder().Insert(0, word, (length / word.Length) + 1).ToString();

    // ---- extraction ---------------------------------------------------------------------------

    [Fact]
    public void A_real_item_1_is_extracted_with_its_heading_and_offsets()
    {
        var document =
            "<html><body><p>Item 1. Business</p><p>" + Body(4000)
            + "</p><p>Item 1A. Risk Factors</p><p>" + Body(2000) + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.None, section.Refusal);
        Assert.Contains("operations", section.Text, StringComparison.Ordinal);
        Assert.True(section.Length >= BusinessDisclosureSectionExtractor.MinimumSectionLength);
        Assert.Contains("Business", section.HeadingExcerpt, StringComparison.OrdinalIgnoreCase);

        // The risk factors are not the business description.
        Assert.DoesNotContain("Risk Factors", section.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The contents table does not win.
    /// </summary>
    /// <remarks>
    /// The single most likely extraction defect in a 10-K, and the reason the rule is "most text
    /// before the next item heading" rather than "first match".
    /// </remarks>
    [Fact]
    public void A_table_of_contents_entry_does_not_become_the_business_section()
    {
        var document =
            "<html><body>"
            + "<p>Item 1. Business .......... 3</p>"
            + "<p>Item 1A. Risk Factors .......... 15</p>"
            + "<p>Item 1. Business</p><p>" + Body(6000) + "</p>"
            + "<p>Item 1A. Risk Factors</p><p>" + Body(2000) + "</p>"
            + "</body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(2, section.CandidateHeadings);
        Assert.True(section.Length > 5000);

        // The page number is not the disclosure.
        Assert.DoesNotContain("..........", section.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_twenty_f_uses_its_own_item_and_not_the_ten_k_one()
    {
        var document =
            "<html><body><p>Item 4. Information on the Company</p><p>" + Body(5000)
            + "</p><p>Item 4A. Unresolved Staff Comments</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);

        // The same document read as a 10-K has no Item 1 at all, and says so rather than guessing.
        var asDomestic = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.False(asDomestic.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.HeadingNotFound, asDomestic.Refusal);
    }

    [Fact]
    public void The_form_decides_the_disclosure_kind_and_an_unknown_form_yields_unknown()
    {
        Assert.Equal(BusinessDisclosureKind.AnnualReportBusiness, BusinessDisclosureSectionExtractor.KindFor("10-K"));
        Assert.Equal(BusinessDisclosureKind.AnnualReportBusiness, BusinessDisclosureSectionExtractor.KindFor("10-K/A"));
        Assert.Equal(BusinessDisclosureKind.ForeignAnnualReportBusiness, BusinessDisclosureSectionExtractor.KindFor("20-F"));
        Assert.Equal(BusinessDisclosureKind.ForeignAnnualReportBusiness, BusinessDisclosureSectionExtractor.KindFor("40-F"));

        // A 10-Q has no business description and is not treated as though it might.
        Assert.Equal(BusinessDisclosureKind.Unknown, BusinessDisclosureSectionExtractor.KindFor("10-Q"));
        Assert.Equal(BusinessDisclosureKind.Unknown, BusinessDisclosureSectionExtractor.KindFor("8-K"));
    }

    // ---- refusals -----------------------------------------------------------------------------

    [Fact]
    public void A_document_with_no_item_1_heading_is_refused_rather_than_approximated()
    {
        var document = "<html><body><p>" + Body(8000) + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.False(section.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.HeadingNotFound, section.Refusal);
        Assert.Empty(section.Text);
    }

    /// <summary>An image-only filing has no text, and no text is not a short description.</summary>
    [Fact]
    public void A_document_with_no_machine_readable_text_is_refused()
    {
        var section = BusinessDisclosureSectionExtractor.Extract(
            "<html><body><img src=\"scan.tif\"/></body></html>",
            BusinessDisclosureKind.AnnualReportBusiness);

        Assert.False(section.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.NoMachineReadableText, section.Refusal);
    }

    [Fact]
    public void A_contents_only_document_is_refused_as_implausibly_short()
    {
        var document =
            "<html><body><p>Item 1. Business .......... 3</p>"
            + "<p>Item 1A. Risk Factors .......... 15</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.False(section.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.ImplausiblyShort, section.Refusal);
    }

    /// <summary>
    /// Two comparable candidates are ambiguous, not a coin toss.
    /// </summary>
    /// <remarks>
    /// This is the case where choosing would be choosing which description of the business to
    /// believe, which is exactly the judgement the extractor is forbidden to make.
    /// </remarks>
    [Fact]
    public void Two_comparable_candidate_sections_are_ambiguous_rather_than_resolved()
    {
        var document =
            "<html><body>"
            + "<p>Item 1. Business</p><p>" + Body(5000) + "</p>"
            + "<p>Item 1A. Risk Factors</p><p>short</p>"
            + "<p>Item 1. Business</p><p>" + Body(5000, "activities ") + "</p>"
            + "<p>Item 1A. Risk Factors</p>"
            + "</body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.False(section.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.Ambiguous, section.Refusal);
        Assert.Equal(2, section.CandidateHeadings);
    }

    [Fact]
    public void A_heading_with_nothing_after_it_is_refused()
    {
        var section = BusinessDisclosureSectionExtractor.Extract(
            "<html><body><p>Item 1. Business</p></body></html>",
            BusinessDisclosureKind.AnnualReportBusiness);

        Assert.False(section.IsExtracted);

        Assert.True(
            section.Refusal is SectionExtractionRefusal.SectionEmpty
                or SectionExtractionRefusal.ImplausiblyShort,
            $"expected an empty-or-short refusal, got {section.Refusal}");
    }

    // ---- no interpretation, ever ---------------------------------------------------------------

    /// <summary>
    /// The extractor classifies nothing, however suggestive the text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A filing that plainly describes an interest-bearing lending business comes back as text,
    /// with no category attached and no flag set. Turning that text into an activity category is
    /// the sealed methodology's job, and turning it into a religious conclusion is nobody's job in
    /// software.
    /// </para>
    /// <para>
    /// Asserted over the returned type's own shape: there is nowhere to put a classification, so
    /// no future edit can quietly start emitting one without changing the record.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_extractor_returns_text_and_never_a_classification()
    {
        var document =
            "<html><body><p>Item 1. Business</p><p>"
            + "The Company originates consumer loans bearing interest at rates between 12% and 29%. "
            + Body(4000)
            + "</p><p>Item 1A. Risk Factors</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Contains("interest", section.Text, StringComparison.OrdinalIgnoreCase);

        // The result carries text, offsets and a refusal reason - and no verdict of any kind.
        var properties = typeof(BusinessDisclosureSection)
            .GetProperties()
            .Select(property => property.Name)
            .ToList();

        var banned = new[]
        {
            "Halal", "Haram", "Compliant", "Permissible", "Prohibited", "Eligible", "Category",
            "Classification", "Verdict", "Score",
        };

        Assert.DoesNotContain(
            properties,
            name => banned.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    // ---- determinism ----------------------------------------------------------------------------

    [Fact]
    public void Extraction_is_deterministic_across_repeated_calls()
    {
        var document =
            "<html><body><p>Item 1. Business</p><p>" + Body(7000)
            + "</p><p>Item 2. Properties</p></body></html>";

        var first = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        var second = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.Equal(first, second);
    }

    /// <summary>Markup that differs but reads the same produces the same text.</summary>
    /// <remarks>
    /// Filers change their HTML generator between years without changing a word of the disclosure.
    /// An extractor sensitive to that would report a business change that never happened.
    /// </remarks>
    [Fact]
    public void Equivalent_markup_produces_identical_text()
    {
        var body = Body(3000);

        var first = BusinessDisclosureSectionExtractor.Extract(
            "<html><body><p>Item 1. Business</p><div><p>" + body + "</p></div><p>Item 2. Properties</p></body></html>",
            BusinessDisclosureKind.AnnualReportBusiness);

        var second = BusinessDisclosureSectionExtractor.Extract(
            "<HTML><BODY><span>Item&nbsp;1.&nbsp;Business</span><table><tr><td>" + body
            + "</td></tr></table><span>Item 2. Properties</span></BODY></HTML>",
            BusinessDisclosureKind.AnnualReportBusiness);

        Assert.True(first.IsExtracted);
        Assert.True(second.IsExtracted);
        Assert.Equal(first.Text, second.Text);
    }

    [Fact]
    public void Script_and_style_content_is_not_read_as_disclosure()
    {
        var document =
            "<html><head><style>.x{content:\"Item 1. Business\"}</style>"
            + "<script>var s = \"Item 1. Business\";</script></head>"
            + "<body><p>Item 1. Business</p><p>" + Body(4000)
            + "</p><p>Item 2. Properties</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.True(section.IsExtracted);

        // One heading, not three: the script and style copies never became text.
        Assert.Equal(1, section.CandidateHeadings);
        Assert.DoesNotContain("var s", section.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_disclosure_kind_is_refused_at_the_boundary()
    {
        Assert.Throws<ArgumentException>(() =>
            BusinessDisclosureSectionExtractor.Extract("<html/>", BusinessDisclosureKind.Unknown));
    }
    // ---- foreign issuers: the measured generation-1 gap ----------------------------------------

    /// <summary>
    /// A partnership's Item 4, which generation 1 could not see.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The concrete defect this fixture pins. Form 20-F prints the heading as "Information on the
    /// Company"; filers substitute their own entity noun, and a scan of the 51 foreign annual
    /// reports this platform holds found 39 occurrences of "Information on the Partnership".
    /// Generation 1 required the word "Company" and returned HeadingNotFound for every one.
    /// </para>
    /// <para>
    /// The fixture is synthetic. The measurement that motivated it came from real held filings,
    /// but a test does not need a copyrighted 8 MB filing to prove a heading is matched.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData("Company")]
    [InlineData("Partnership")]
    [InlineData("Group")]
    [InlineData("Trust")]
    [InlineData("Registrant")]
    public void A_twenty_f_item_four_is_found_whatever_entity_noun_the_filer_uses(string noun)
    {
        var document =
            "<html><body><p>Item 4. Information on the " + noun + "</p><p>" + Body(5000)
            + "</p><p>Item 4A. Unresolved Staff Comments</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted, $"Item 4 was not found for entity noun '{noun}'");
        Assert.Contains("operations", section.Text, StringComparison.Ordinal);
    }

    /// <summary>Item 4 ends at Item 5 when the filer omits Item 4A.</summary>
    [Fact]
    public void A_twenty_f_without_item_four_a_ends_at_item_five()
    {
        var document =
            "<html><body><p>Item 4. Information on the Company</p><p>" + Body(4000)
            + "</p><p>Item 5. Operating and Financial Review and Prospects</p><p>"
            + Body(3000, "liquidity ") + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.DoesNotContain("liquidity", section.Text, StringComparison.Ordinal);
    }

    /// <summary>A contents table in a 20-F loses to the real section, as in a 10-K.</summary>
    [Fact]
    public void A_twenty_f_contents_entry_does_not_become_the_section()
    {
        var document =
            "<html><body>"
            + "<p>Item 4. Information on the Partnership .......... 22</p>"
            + "<p>Item 4A. Unresolved Staff Comments .......... 48</p>"
            + "<p>Item 4. Information on the Partnership</p><p>" + Body(6000) + "</p>"
            + "<p>Item 4A. Unresolved Staff Comments</p>"
            + "</body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.DoesNotContain("..........", section.Text, StringComparison.Ordinal);
    }

    /// <summary>An amendment with no business section is a legitimate refusal, not a bug.</summary>
    /// <remarks>
    /// A 20-F/A commonly restates one exhibit or one financial statement and carries no Item 4 at
    /// all. Refusing it is correct, and the extraction rate for that form should not be read as a
    /// parser failure without checking which of the two this is.
    /// </remarks>
    [Fact]
    public void A_twenty_f_amendment_with_no_business_section_is_refused()
    {
        var document =
            "<html><body><p>This Amendment No. 1 on Form 20-F/A is filed solely to furnish "
            + "Exhibit 15.1.</p><p>" + Body(2000, "exhibit ") + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.False(section.IsExtracted);
        Assert.Equal(SectionExtractionRefusal.HeadingNotFound, section.Refusal);
    }

    /// <summary>Heading punctuation and casing vary between filers and must not decide the answer.</summary>
    [Theory]
    [InlineData("Item 4. Information on the Company")]
    [InlineData("ITEM 4: INFORMATION ON THE COMPANY")]
    [InlineData("Item 4 - Information on the Company")]
    [InlineData("Item&nbsp;4.&nbsp;Information on the Company")]
    [InlineData("item 4 information on the company")]
    public void Twenty_f_heading_punctuation_and_casing_do_not_change_the_result(string heading)
    {
        var document =
            "<html><body><p>" + heading + "</p><p>" + Body(4000)
            + "</p><p>Item 5. Operating and Financial Review and Prospects</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted, $"heading not matched: {heading}");
    }

    /// <summary>An HTML anchor carrying the heading text is not itself a heading.</summary>
    /// <remarks>
    /// Real 20-F filings carry anchors such as <c>name="informationonthecompany"</c>. They are
    /// attribute values inside tags, they are stripped with the markup, and counting them as
    /// headings would inflate the candidate count and push a document into Ambiguous.
    /// </remarks>
    [Fact]
    public void An_anchor_name_is_not_counted_as_a_heading()
    {
        var document =
            "<html><body><a name=\"item4informationonthecompany\"></a>"
            + "<p>Item 4. Information on the Company</p><p>" + Body(4000)
            + "</p><p>Item 4A. Unresolved Staff Comments</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
    }

    /// <summary>A plain-text filing with no markup at all still parses.</summary>
    [Fact]
    public void A_plain_text_filing_is_extracted_without_markup()
    {
        var document =
            "ANNUAL REPORT\n\nItem 4. Information on the Company\n\n" + Body(4000)
            + "\n\nItem 4A. Unresolved Staff Comments\n";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
    }

    /// <summary>The parser generation is stated, and bumping it is what a semantic change looks like.</summary>
    [Fact]
    public void The_parser_states_its_generation()
    {
        Assert.Equal(3, BusinessDisclosureSectionExtractor.Version);
        Assert.Equal("BusinessDisclosureSectionExtractor@3", BusinessDisclosureSectionExtractor.ParserId);
    }

    // ---- generation 3: a quoted cross-reference is not a heading --------------------------------

    /// <summary>
    /// A quoted reference to Item 5 inside Item 4 does not end Item 4.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This is the defect that held the foreign extraction rate at 52.5%.</strong> Every
    /// one of the 21 foreign annual reports generation 2 refused as <c>Ambiguous</c> fails exactly
    /// this way. In Flex LNG's Form 20-F the real Item 4 section runs about 110,000 characters;
    /// the first textual occurrence of "Item 5. Operating and Financial Review and Prospects" after
    /// its heading is a quoted cross-reference 14,000 characters in, so generation 2 cut the
    /// section there, and the 14,000-character stub was close enough in length to another stub to
    /// come out ambiguous rather than wrong.
    /// </para>
    /// <para>
    /// The fixture reproduces the shape and not the filing: heading, body, a quoted reference,
    /// more body, then the real next item.
    /// </para>
    /// </remarks>
    [Fact]
    public void A_quoted_cross_reference_does_not_end_the_section()
    {
        var document =
            "<html><body><p>Item 4. Information on the Company</p>"
            + "<p>A. History and Development of the Company. " + Body(3000) + "</p>"
            + "<p>For further information about our financing agreements, see &#8220;Item 5. "
            + "Operating and Financial Review and Prospects - B. Liquidity and Capital "
            + "Resources.&#8221; " + Body(3000) + "</p>"
            + "<p>Item 4A. Unresolved Staff Comments</p><p>None.</p>"
            + "<p>Item 5. Operating and Financial Review and Prospects</p><p>" + Body(2000)
            + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);

        // The whole section, not the 3,000 characters before the cross-reference.
        Assert.True(
            section.Length > 6000,
            $"the section was cut at the cross-reference: {section.Length} characters");

        Assert.Contains("Liquidity and Capital Resources", section.Text, StringComparison.Ordinal);
    }

    /// <summary>A quoted reference to Item 4 inside Item 3 is not an Item 4 heading.</summary>
    /// <remarks>
    /// The other half of the same convention. Flex LNG's Form 20-F states the phrase eleven times
    /// and nine of them are inside Item 3's risk factors, in quotation marks. Counting those as
    /// headings produces candidate sections that begin in the middle of the risk factors.
    /// </remarks>
    [Fact]
    public void A_quoted_cross_reference_is_not_a_heading()
    {
        var document =
            "<html><body><p>Item 3. Key Information</p>"
            + "<p>Please see &#8220;Item 4. Information on the Company - B. Business Overview&#8221; "
            + "for a discussion of the regulations applicable to us. " + Body(2000) + "</p>"
            + "<p>Item 4. Information on the Company</p><p>" + Body(5000) + "</p>"
            + "<p>Item 5. Operating and Financial Review and Prospects</p><p>" + Body(2000)
            + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
    }

    /// <summary>An unquoted "see Item 4" is a reference too, and is not a heading.</summary>
    [Theory]
    [InlineData("see ")]
    [InlineData("under ")]
    [InlineData("described in ")]
    [InlineData("pursuant to ")]
    [InlineData("refer to ")]
    public void An_introduced_reference_is_not_a_heading(string introduction)
    {
        var document =
            "<html><body><p>Item 3. Key Information</p>"
            + $"<p>Please {introduction}Item 4. Information on the Company for details. "
            + Body(2000) + "</p>"
            + "<p>Item 4. Information on the Company</p><p>" + Body(5000) + "</p>"
            + "<p>Item 5. Operating and Financial Review and Prospects</p><p>" + Body(2000)
            + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
    }

    /// <summary>The same convention holds for domestic filings, and is applied there too.</summary>
    [Fact]
    public void A_quoted_cross_reference_does_not_end_a_domestic_item_one()
    {
        var document =
            "<html><body><p>Item 1. Business</p><p>" + Body(3000) + "</p>"
            + "<p>For the risks associated with these operations, see &#8220;Item 1A. Risk "
            + "Factors&#8221; below. " + Body(3000) + "</p>"
            + "<p>Item 1A. Risk Factors</p><p>" + Body(2000) + "</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.AnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.True(section.Length > 6000, $"cut at the cross-reference: {section.Length}");
    }

    /// <summary>A real heading preceded by a page number is still a heading.</summary>
    /// <remarks>
    /// The guard against over-correcting. A 20-F prints the page number immediately before the
    /// item heading - "31 ITEM 4. INFORMATION ON THE COMPANY" - and a rule that refused anything
    /// with text in front of it would refuse every real heading in the corpus.
    /// </remarks>
    [Fact]
    public void A_heading_preceded_by_a_page_number_is_still_a_heading()
    {
        var document =
            "<html><body><p>holding period of our ordinary shares. 31</p>"
            + "<p>ITEM 4. INFORMATION ON THE COMPANY</p><p>" + Body(5000) + "</p>"
            + "<p>ITEM 4A. UNRESOLVED STAFF COMMENTS</p><p>None.</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
    }

    /// <summary>
    /// A heading that follows the closing quote of the previous sentence is still a heading.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The over-correction, caught by measuring it.</strong> The first version of the
    /// cross-reference rule treated any quotation mark before a heading as the opening of a
    /// reference. Seven real Form 20-F filings write the sentence before Item 4 as
    /// <c>... Passive Foreign Investment Company.&#8221;</c> and the rule refused every one of
    /// their headings, taking the 20-F rate from 82.5% back down rather than up.
    /// </para>
    /// <para>
    /// The fixture uses the directional entities EDGAR actually files, because flattening them is
    /// what made the two cases indistinguishable in the first place.
    /// </para>
    /// </remarks>
    [Fact]
    public void A_heading_after_a_closing_quotation_mark_is_still_a_heading()
    {
        var document =
            "<html><body><p>Item 3. Key Information</p>"
            + "<p>" + Body(2000) + " See &#8220;Item 10. Additional Information - Taxation - "
            + "Passive Foreign Investment Company.&#8221;</p>"
            + "<p>Item 4. INFORMATION ON THE COMPANY</p><p>" + Body(5000) + "</p>"
            + "<p>Item 4A. Unresolved Staff Comments</p><p>None.</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
        Assert.True(section.Length > 4000, $"the heading was refused: {section.Length}");
    }

    /// <summary>Directional quotation marks survive decoding, because the direction is evidence.</summary>
    [Fact]
    public void Directional_quotation_marks_are_not_flattened()
    {
        var plain = BusinessDisclosureSectionExtractor.PlainText(
            "<p>He said &#8220;hello&#8221; and &#8216;goodbye&#8217;.</p>");

        Assert.Equal("He said “hello” and ‘goodbye’.", plain);
    }

    /// <summary>
    /// The second reference in a comma-separated list of cited items is still a reference.
    /// </summary>
    /// <remarks>
    /// The last of the three corrections this rule needed, and the one that cost six filings from
    /// a single issuer. A filing cites several items in one sentence - <c>see "Item 3. Key
    /// Information - D. Risk Factors," "Item 4. Information on the Company - B. Business
    /// Overview"</c> - and the second citation is preceded by a closing quote and a comma. A comma
    /// does not end a sentence, so the quote that follows it opens a reference rather than
    /// beginning a heading.
    /// </remarks>
    [Fact]
    public void A_second_reference_in_a_cited_list_is_not_a_heading()
    {
        var document =
            "<html><body><p>Item 3. Key Information</p>"
            + "<p>" + Body(2000)
            + " For a description of our fleet, see \"Item 3. Key Information - D. Risk Factors,\" "
            + "\"Item 4. Information on the Company - B. Business Overview\" and our filings.</p>"
            + "<p>ITEM 4. INFORMATION ON THE COMPANY</p><p>" + Body(5000) + "</p>"
            + "<p>ITEM 4A. UNRESOLVED STAFF COMMENTS</p><p>None.</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
    }

    /// <summary>
    /// An inline element splitting a word does not destroy the heading.
    /// </summary>
    /// <remarks>
    /// Two Form 20-F filings in this corpus style parts of their Item 4 heading separately and the
    /// element boundary falls inside a word:
    /// <c>&lt;span&gt;Item 4. Informatio&lt;/span&gt;&lt;span&gt;n on the Partnership&lt;/span&gt;</c>.
    /// Replacing every tag with a space renders that as "Informatio n on the Partnership", which no
    /// heading expression can match. A browser renders inline elements with no whitespace of their
    /// own, and so does this.
    /// </remarks>
    [Fact]
    public void An_inline_element_splitting_a_word_does_not_break_the_heading()
    {
        Assert.Equal(
            "Item 4. Information on the Partnership",
            BusinessDisclosureSectionExtractor.PlainText(
                "<span style=\"font-weight:bold\">Item 4. Informatio</span>"
                + "<span style=\"font-weight:bold\">n on the Partnership</span>"));

        // A block element still separates, so two paragraphs do not run together.
        Assert.Equal(
            "one two",
            BusinessDisclosureSectionExtractor.PlainText("<p>one</p><p>two</p>"));

        var document =
            "<html><body><p>Table of contents. Item 4. Information on the Partnership 32 "
            + "Item 4A. Unresolved Staff Comments 52</p>"
            + "<p><span>Item 4. Informatio</span><span>n on the Partnership</span></p>"
            + "<p>" + Body(5000) + "</p>"
            + "<p>Item 4A. Unresolved Staff Comments</p><p>None.</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
    }

    /// <summary>
    /// A numeric reference naming a Windows-1252 byte is remapped, as HTML requires.
    /// </summary>
    /// <remarks>
    /// Filers write curly quotes as <c>&amp;#147;</c> and <c>&amp;#148;</c> - the Windows-1252
    /// byte values - about as often as they write <c>&amp;#8220;</c> and <c>&amp;#8221;</c>.
    /// Taken at face value those name C1 control characters, and a quote that decodes to a control
    /// character is not a quote: one Form 20-F in this corpus states twenty-six cross-references
    /// that way, and every one of them was read as a heading.
    /// </remarks>
    [Fact]
    public void A_windows_1252_numeric_reference_is_remapped()
    {
        Assert.Equal(
            "See “Item 4. Information on the Company”",
            BusinessDisclosureSectionExtractor.PlainText(
                "<p>See &#147;Item 4. Information on the Company&#148;</p>"));

        // And the same document then reads that reference as a reference.
        var document =
            "<html><body><p>Item 3. Key Information</p>"
            + "<p>" + Body(2000) + " See &#147;Item 4. Information on the Company - B. Business "
            + "Overview&#148; for details.</p>"
            + "<p>ITEM 4. INFORMATION ON THE COMPANY</p><p>" + Body(5000) + "</p>"
            + "<p>ITEM 4A. UNRESOLVED STAFF COMMENTS</p><p>None.</p></body></html>";

        var section = BusinessDisclosureSectionExtractor.Extract(
            document, BusinessDisclosureKind.ForeignAnnualReportBusiness);

        Assert.True(section.IsExtracted);
        Assert.Equal(1, section.CandidateHeadings);
    }
}
