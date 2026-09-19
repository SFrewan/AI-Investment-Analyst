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
}
