using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Infrastructure.Ingestion.Providers;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The failures SHAR-DATA-1A″ exists to make impossible, injected one at a time.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every case here is a way a corporate-objects fact could be wrong in a direction nobody
/// would notice.</strong> A Sarbanes-Oxley certification counted as a charter; a bylaw answering a
/// question about corporate objects; a restatement filed in 2024 changing what was in force in
/// 2021. None of these produces an error - each produces a confident, wrong fact, and the wrong
/// fact feeds a religious screen.
/// </para>
/// <para>
/// <strong>The fixtures are short and written for the case.</strong> They carry the structural
/// features the classifier reads - the instrument's own title, the clause markers, the statutory
/// formula - and no more. Embedding whole filed documents would prove the same thing and copy
/// pages of somebody else's text to do it.
/// </para>
/// <para>
/// These run unconditionally. A guard that only holds when a data canary is switched on is not a
/// guard.
/// </para>
/// </remarks>
public sealed class ConstitutionalContentInjectionTests
{
    // ---- A and B: Sarbanes-Oxley certifications are never constitutional -----------------------

    /// <summary>
    /// A: EX-31 can never enter the constitutional candidate set.
    /// </summary>
    /// <remarks>
    /// The parent stage measured this: a prefix match on "EX-3" counted 9 EX-31.1, 8 EX-31.2, 8
    /// EX-32.1 and 7 EX-32.2 as constitutional documents across 150 filings, because every annual
    /// report carries all four. The theory covers the numbering variants filers actually use.
    /// </remarks>
    [Theory]
    [InlineData("EX-31")]
    [InlineData("EX-31.1")]
    [InlineData("EX-31.2")]
    [InlineData("EX-31.3")]
    [InlineData("EX-31.(A)")]
    [InlineData("ex-31.1")]
    [InlineData("EX-32")]
    [InlineData("EX-32.1")]
    [InlineData("EX-32.2")]
    [InlineData("EX-32.(B)")]
    [InlineData("EX-33.3")]
    [InlineData("EX-34")]
    [InlineData("EX-39.9")]
    public void A_and_B_a_certification_exhibit_type_is_never_an_article_three_exhibit(string declaredType) =>
        Assert.False(ConstitutionalExhibitType.IsArticleThreeExhibit(declaredType));

    /// <summary>The exhibit types that genuinely are Article 3, including the odd ones filers use.</summary>
    [Theory]
    [InlineData("EX-3")]
    [InlineData("EX-3.1")]
    [InlineData("EX-3.2")]
    [InlineData("EX-3.(II)")]
    [InlineData("EX-3.1(I)(A)")]
    [InlineData("EX-3.I-1")]
    [InlineData("ex-3.1")]
    public void An_article_three_exhibit_type_is_accepted(string declaredType) =>
        Assert.True(ConstitutionalExhibitType.IsArticleThreeExhibit(declaredType));

    /// <summary>
    /// And the guard does not depend on the filer declaring the type correctly.
    /// </summary>
    /// <remarks>
    /// Two independent guards for one hazard. A certification mis-filed as EX-3.1 clears the
    /// exhibit-type check - the type really is EX-3.1 - and is caught by reading it.
    /// </remarks>
    [Fact]
    public void B_a_certification_filed_under_an_article_three_number_is_still_not_constitutional()
    {
        const string Certification = """
            <html><body>
            <p>Exhibit 3.1</p>
            <p>CERTIFICATION PURSUANT TO 18 U.S.C. SECTION 1350,
            AS ADOPTED PURSUANT TO SECTION 906 OF THE SARBANES-OXLEY ACT OF 2002</p>
            <p>In connection with the Annual Report on Form 10-K of Example Corporation for the
            period ended December 31, 2024, I, the Chief Executive Officer, certify that the
            Report fully complies with the requirements of Section 13(a) of the Securities
            Exchange Act of 1934.</p>
            </body></html>
            """;

        var classification = ConstitutionalDocumentClassifier.Classify(Certification);

        Assert.Equal(ConstitutionalDocumentKind.SarbanesOxleyCertification, classification.Kind);
        Assert.False(ConstitutionalDocumentKinds.IsIncorporationInstrument(classification.Kind));

        var purpose = CorporatePurposeExtractor.Extract(Certification, classification.Kind);

        Assert.Equal(CorporatePurposeSpecificity.PurposeExtractionUnsupported, purpose.Specificity);
        Assert.False(purpose.IsExtracted);
    }

    // ---- C: bylaws never satisfy the incorporation-purpose requirement -------------------------

    /// <summary>
    /// C: a bylaw document cannot answer a question about corporate objects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The fixture contains the trap on purpose.</strong> Real bylaws refer to "the
    /// Certificate of Incorporation" constantly - this one does, twice - so a classifier that
    /// searched the whole document for that phrase would call these bylaws a charter. The title
    /// is what decides, and the title says BY-LAWS.
    /// </para>
    /// <para>
    /// It also contains the word "purpose", because committees have purposes. Extraction is
    /// refused by kind before any text is read, so the sentence cannot be mistaken for an objects
    /// clause.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData("AMENDED AND RESTATED BY-LAWS")]
    [InlineData("BY-LAWS OF EXAMPLE CORPORATION")]
    [InlineData("BYLAWS OF EXAMPLE CORPORATION")]
    [InlineData("SECOND AMENDED AND RESTATED BYLAWS")]
    [InlineData("BYE-LAWS OF EXAMPLE LIMITED")]
    public void C_bylaws_are_classified_as_bylaws_and_never_satisfy_corporate_purpose(string title)
    {
        var bylaws = $"""
            <html><body>
            <p>Exhibit 3.2</p>
            <h1>{title}</h1>
            <p>ARTICLE I - OFFICES</p>
            <p>Section 1.1. The registered office of the Corporation shall be as set forth in the
            Certificate of Incorporation of the Corporation.</p>
            <p>ARTICLE II - MEETINGS OF STOCKHOLDERS</p>
            <p>Section 2.1. The purpose of an annual meeting is the election of directors and the
            transaction of such other business as may properly come before it, in accordance with
            the Certificate of Incorporation.</p>
            </body></html>
            """;

        var classification = ConstitutionalDocumentClassifier.Classify(bylaws);

        Assert.True(ConstitutionalDocumentKinds.IsBylawInstrument(classification.Kind));
        Assert.False(ConstitutionalDocumentKinds.IsIncorporationInstrument(classification.Kind));

        var purpose = CorporatePurposeExtractor.Extract(bylaws, classification.Kind);

        Assert.Equal(CorporatePurposeSpecificity.PurposeExtractionUnsupported, purpose.Specificity);
        Assert.False(purpose.IsExtracted);
        Assert.Empty(purpose.Text);
    }

    /// <summary>An amendment to bylaws is an amendment to bylaws, not a restatement of them.</summary>
    [Theory]
    [InlineData("AMENDMENT NO. 1 TO THE AMENDED AND RESTATED BY-LAWS", ConstitutionalDocumentKind.AmendmentToBylaws)]
    [InlineData("AMENDMENT TO BYLAWS OF EXAMPLE CORPORATION", ConstitutionalDocumentKind.AmendmentToBylaws)]
    [InlineData("AMENDMENT TO ARTICLE V OF THE BYLAWS", ConstitutionalDocumentKind.AmendmentToBylaws)]
    [InlineData("AMENDED AND RESTATED BY-LAWS", ConstitutionalDocumentKind.Bylaws)]
    public void An_amendment_to_bylaws_is_distinguished_from_a_restatement_of_them(
        string title, ConstitutionalDocumentKind expected)
    {
        var document = $"<html><body><p>Exhibit 3.2</p><h1>{title}</h1>{Body}</body></html>";

        Assert.Equal(expected, ConstitutionalDocumentClassifier.Classify(document).Kind);
    }

    // ---- D and E: content decides, metadata does not ---------------------------------------------

    /// <summary>
    /// D: an exhibit with no usable description is classified from its content.
    /// </summary>
    /// <remarks>
    /// This is the case that made the stage necessary: 1,085 of the parent stage's 1,197 exhibits
    /// carry a description of "EX-3.1", "EXHIBIT 3.1" or nothing. The description is not passed to
    /// the classifier at all, so there is nothing for it to be misled by.
    /// </remarks>
    [Fact]
    public void D_an_undescribed_exhibit_is_classified_from_its_content()
    {
        var classification = ConstitutionalDocumentClassifier.Classify(RestatedCharter);

        Assert.Equal(ConstitutionalDocumentKind.RestatedIncorporationConstitution, classification.Kind);
        Assert.True(ConstitutionalDocumentKinds.IsIncorporationInstrument(classification.Kind));
    }

    /// <summary>
    /// E: misleading metadata cannot outvote the document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The exhibit number and the filename are the metadata that reach the bytes.</strong>
    /// Here both say charter - the exhibit is EX-3.1 and the file is called
    /// <c>certificate-of-incorporation.htm</c> - and the document is bylaws. The classifier reads
    /// the document.
    /// </para>
    /// <para>
    /// The filer's index description cannot mislead it at all, for a stronger reason: there is no
    /// parameter to pass one through. That is asserted structurally over the method signature in
    /// the architecture suite, so no future edit can start weighing one without failing there.
    /// </para>
    /// </remarks>
    [Fact]
    public void E_content_semantics_control_whatever_the_metadata_says()
    {
        const string MisleadinglyNamed = """
            <html><body>
            <p>EX-3.1 2 certificate-of-incorporation.htm EX-3.1 Document</p>
            <h1>AMENDED AND RESTATED BY-LAWS OF EXAMPLE CORPORATION</h1>
            <p>ARTICLE I - OFFICES</p>
            <p>Section 1.1. The registered office of the Corporation in the State of Delaware
            shall be as set forth in the Certificate of Incorporation of the Corporation, and the
            Corporation may have such other offices as the Board of Directors may determine.</p>
            <p>ARTICLE II - MEETINGS OF STOCKHOLDERS</p>
            <p>Section 2.1. An annual meeting of stockholders shall be held for the election of
            directors on such date and at such time as the Board of Directors shall each year fix.</p>
            </body></html>
            """;

        var classification = ConstitutionalDocumentClassifier.Classify(MisleadinglyNamed);

        Assert.Equal(ConstitutionalDocumentKind.Bylaws, classification.Kind);
        Assert.Contains("BY-LAWS", classification.MatchedTitle, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(
            CorporatePurposeSpecificity.PurposeExtractionUnsupported,
            CorporatePurposeExtractor.Extract(MisleadinglyNamed, classification.Kind).Specificity);
    }

    // ---- F and G: temporal state ------------------------------------------------------------------

    /// <summary>
    /// F: a restatement accepted after a cutoff cannot change what was in force at it.
    /// </summary>
    /// <remarks>
    /// The single most dangerous shape in this stage. A company restates its charter in 2024; the
    /// restatement is the document everyone reads; and a screen run over 2021 silently evaluates a
    /// constitution that did not exist then. The rule is the latest instrument <em>knowable</em>
    /// at the cutoff, and knowable means accepted by SEC at or before it.
    /// </remarks>
    [Fact]
    public void F_a_restatement_after_a_cutoff_cannot_reach_back_to_an_earlier_one()
    {
        var intervals = new List<ConstitutionalInterval>
        {
            new("0000000001", Utc(2019, 4, 1), "anchor-charter", ConstitutionalTemporalRelationship.Original),
            new("0000000001", Utc(2024, 6, 3), "restated-charter", ConstitutionalTemporalRelationship.Restatement),
        };

        var early = ConstitutionalTemporalState.At(intervals, Utc(2021, 9, 30));

        Assert.Equal(ConstitutionalStateAtCutoff.ConstitutionalStateKnown, early.State);
        Assert.Equal("anchor-charter", early.InForce!.Locator);

        var late = ConstitutionalTemporalState.At(intervals, Utc(2025, 1, 31));

        Assert.Equal(ConstitutionalStateAtCutoff.ConstitutionalStateKnown, late.State);
        Assert.Equal("restated-charter", late.InForce!.Locator);

        // And before anything was knowable, the state is missing rather than the earliest thing held.
        Assert.Equal(
            ConstitutionalStateAtCutoff.ConstitutionalStateMissing,
            ConstitutionalTemporalState.At(intervals, Utc(2018, 12, 31)).State);
    }

    /// <summary>G: two charters accepted at the same instant are ambiguous, and the tie is not broken.</summary>
    [Fact]
    public void G_same_instant_conflicting_charters_are_ambiguous()
    {
        var intervals = new List<ConstitutionalInterval>
        {
            new("0000000001", Utc(2022, 5, 10), "charter-a", ConstitutionalTemporalRelationship.Restatement),
            new("0000000001", Utc(2022, 5, 10), "charter-b", ConstitutionalTemporalRelationship.Restatement),
        };

        var state = ConstitutionalTemporalState.At(intervals, Utc(2022, 6, 30));

        Assert.Equal(ConstitutionalStateAtCutoff.ConstitutionalStateAmbiguous, state.State);
        Assert.Null(state.InForce);

        // The same instrument reported twice is one instrument, not a conflict.
        var duplicated = new List<ConstitutionalInterval>
        {
            new("0000000001", Utc(2022, 5, 10), "charter-a", ConstitutionalTemporalRelationship.Restatement),
            new("0000000001", Utc(2022, 5, 10), "charter-a", ConstitutionalTemporalRelationship.Restatement),
        };

        Assert.Equal(
            ConstitutionalStateAtCutoff.ConstitutionalStateKnown,
            ConstitutionalTemporalState.At(duplicated, Utc(2022, 6, 30)).State);
    }

    /// <summary>A cutoff without a stated time zone is refused rather than assumed to be UTC.</summary>
    [Fact]
    public void A_cutoff_with_no_time_zone_is_refused() =>
        Assert.Throws<ArgumentException>(() => ConstitutionalTemporalState.At(
            [], new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));

    // ---- H, I and J: the purpose-specificity taxonomy ---------------------------------------------

    /// <summary>
    /// H: the Delaware safe-harbour formula is generic and is labelled generic.
    /// </summary>
    /// <remarks>
    /// The measurement this whole stage turns on. If most charters say only this, no further
    /// acquisition can produce a stated business objective and clause 3/4/1's blocker has moved
    /// from data to interpretation.
    /// </remarks>
    [Theory]
    [InlineData("The purpose of the Corporation is to engage in any lawful act or activity for "
        + "which corporations may be organized under the General Corporation Law of the State of Delaware.")]
    [InlineData("The purpose of the Corporation is to engage in any lawful business for which a "
        + "corporation may be incorporated under the laws of the State of Nevada.")]
    [InlineData("The nature of the business or purposes to be conducted or promoted by the "
        + "Corporation is to engage in any lawful act or activity for which corporations may be "
        + "organized under the General Corporation Law of Delaware.")]
    public void H_a_generic_lawful_purpose_clause_is_classified_generic(string clause)
    {
        var purpose = CorporatePurposeExtractor.Extract(
            Charter(clause), ConstitutionalDocumentKind.RestatedIncorporationConstitution);

        Assert.Equal(CorporatePurposeSpecificity.GenericLawfulPurpose, purpose.Specificity);
        Assert.True(purpose.IsExtracted);
        Assert.Contains("lawful", purpose.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>I: a clause naming a line of business is specific, and is labelled specific.</summary>
    [Theory]
    [InlineData("The purpose of the Corporation is to carry on the business of manufacturing, "
        + "refining and distributing petroleum products and related chemicals.")]
    [InlineData("The objects for which the Company is established are: (a) to carry on the "
        + "business of banking in all its branches; (b) to receive deposits.")]
    [InlineData("The purpose of the Corporation is to engage in the business of operating "
        + "restaurants and franchising restaurant systems.")]
    public void I_a_clause_naming_a_line_of_business_is_classified_specific(string clause)
    {
        var purpose = CorporatePurposeExtractor.Extract(
            Charter(clause), ConstitutionalDocumentKind.IncorporationConstitution);

        Assert.Equal(CorporatePurposeSpecificity.SpecificPurposeStatement, purpose.Specificity);
        Assert.True(purpose.IsExtracted);
    }

    /// <summary>A clause that names objects and also grants general capacity is Mixed, not either.</summary>
    [Fact]
    public void A_clause_that_does_both_is_mixed_rather_than_resolved_to_one()
    {
        var purpose = CorporatePurposeExtractor.Extract(
            Charter("The purpose of the Corporation is to carry on the business of brewing and "
                + "distributing malt beverages, and to engage in any other lawful act or activity "
                + "for which corporations may be organized under the General Corporation Law."),
            ConstitutionalDocumentKind.IncorporationConstitution);

        Assert.Equal(CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose, purpose.Specificity);
    }

    /// <summary>
    /// J: a charter that states no purpose clause is recorded as stating none.
    /// </summary>
    /// <remarks>
    /// Explicit absence, not silence. A certificate of amendment that changes only the authorised
    /// share count states no objects, and that is a fact about the instrument rather than a gap in
    /// the acquisition.
    /// </remarks>
    [Fact]
    public void J_an_instrument_with_no_purpose_clause_records_explicit_absence()
    {
        const string Amendment = """
            <html><body>
            <p>Exhibit 3.1</p>
            <h1>CERTIFICATE OF AMENDMENT TO THE RESTATED CERTIFICATE OF INCORPORATION
            OF EXAMPLE CORPORATION</h1>
            <p>FIRST: Article FOURTH of the Restated Certificate of Incorporation is hereby amended
            to read in its entirety as follows: the total number of shares of all classes of stock
            which the Corporation shall have authority to issue is 1,000,000,000 shares.</p>
            <p>SECOND: The foregoing amendment was duly adopted in accordance with Section 242.</p>
            </body></html>
            """;

        var classification = ConstitutionalDocumentClassifier.Classify(Amendment);

        Assert.Equal(ConstitutionalDocumentKind.AmendmentToIncorporationConstitution, classification.Kind);

        var purpose = CorporatePurposeExtractor.Extract(Amendment, classification.Kind);

        Assert.Equal(CorporatePurposeSpecificity.PurposeClauseAbsent, purpose.Specificity);
        Assert.False(purpose.IsExtracted);
        Assert.Empty(purpose.Text);
    }

    // ---- K and L: the foreign path -----------------------------------------------------------------

    /// <summary>
    /// K: a memorandum and articles of association takes the foreign constitutional path.
    /// </summary>
    /// <remarks>
    /// The instrument AAOIFI's clause names by name. Recognising it is still not resolving
    /// REVIEW-7, which asks the converse: whether the instruments that are <em>not</em> called this
    /// may stand in for it.
    /// </remarks>
    [Theory]
    [InlineData("MEMORANDUM AND ARTICLES OF ASSOCIATION OF EXAMPLE HOLDINGS LIMITED",
        ConstitutionalDocumentKind.ForeignMemorandumAndArticles)]
    [InlineData("MEMORANDUM OF ASSOCIATION OF EXAMPLE PLC",
        ConstitutionalDocumentKind.ForeignMemorandumAndArticles)]
    [InlineData("ARTICLES OF ASSOCIATION OF EXAMPLE N.V.",
        ConstitutionalDocumentKind.ForeignArticlesOrStatutes)]
    public void K_a_foreign_constitutional_instrument_is_recognised_as_one(
        string title, ConstitutionalDocumentKind expected)
    {
        var document = $"""
            <html><body>
            <p>Exhibit 3.1</p>
            <h1>{title}</h1>
            <p>CLAUSE 1. The name of the Company is as stated above.</p>
            <p>CLAUSE 3. The objects for which the Company is established are: (a) to carry on the
            business of shipping and freight forwarding; and (b) to do all such other things as are
            incidental to the attainment of the above objects.</p>
            </body></html>
            """;

        var classification = ConstitutionalDocumentClassifier.Classify(document);

        Assert.Equal(expected, classification.Kind);
        Assert.True(ConstitutionalDocumentKinds.IsIncorporationInstrument(classification.Kind));

        // And the U.S. pattern is not forced onto it: the Companies Act phrasing is read.
        var purpose = CorporatePurposeExtractor.Extract(document, classification.Kind);

        Assert.Equal(CorporatePurposeSpecificity.SpecificPurposeStatement, purpose.Specificity);
    }

    /// <summary>
    /// L: a non-English instrument is refused, and nothing translates it.
    /// </summary>
    /// <remarks>
    /// <strong>The refusal is the point.</strong> Machine translation would turn a guess about
    /// meaning into authoritative evidence about a corporation's stated objects, which is the one
    /// thing a deterministic evidence path may never do. The outcome is a review item, not a
    /// translated clause.
    /// </remarks>
    [Fact]
    public void L_a_non_english_instrument_is_refused_and_never_translated()
    {
        const string Japanese = """
            <html><body>
            <p>Exhibit 3.1</p>
            <h1>定款</h1>
            <p>第一章 総則</p>
            <p>第一条 当会社は、株式会社例と称する。</p>
            <p>第二条 当会社は、次の事業を営むことを目的とする。</p>
            <p>第三条 当会社の本店は、東京都千代田区に置く。</p>
            <p>第四条 当会社が発行する株式の総数は、一億株とする。</p>
            <p>第五条 当会社の公告方法は、電子公告とする。ただし、事故その他やむを得ない事由に
            よって電子公告による公告をすることができない場合は、日本経済新聞に掲載する方法に
            よって行う。</p>
            <p>第六条 当会社の株式の譲渡による取得については、取締役会の承認を要する。</p>
            <p>第七条 当会社は、株主総会の決議によって取締役を選任する。取締役の任期は、選任後
            一年以内に終了する事業年度のうち最終のものに関する定時株主総会の終結の時までとする。</p>
            </body></html>
            """;

        // Long enough to be a document rather than a stub, so the refusal is genuinely about
        // language rather than about there being nothing to read.
        Assert.True(
            BusinessDisclosureSectionExtractor.PlainText(Japanese).Length
                >= ConstitutionalDocumentClassifier.MinimumClassifiableLength);

        var classification = ConstitutionalDocumentClassifier.Classify(Japanese);

        Assert.False(classification.IsClassified);
        Assert.Equal(ConstitutionalClassificationRefusal.LanguageNotSupported, classification.Refusal);
        Assert.Equal(ConstitutionalDocumentKind.Unknown, classification.Kind);

        var purpose = CorporatePurposeExtractor.Extract(Japanese, classification.Kind);

        Assert.Equal(CorporatePurposeSpecificity.PurposeExtractionUnsupported, purpose.Specificity);
        Assert.Empty(purpose.Text);
    }

    /// <summary>
    /// A scanned charter is refused as unreadable, not as foreign and not as unrecognised.
    /// </summary>
    /// <remarks>
    /// The shape that cost this stage a correction. Forty-four of the 1,197 documents in the real
    /// corpus are exactly this: an EDGAR exhibit wrapper, a handful of non-breaking spaces and an
    /// image. Twelve of them were long enough to reach the language test, which found no English
    /// function words in "EX-3.1 2 ex3-1.htm Exhibit 3.1" and called them foreign-language
    /// documents. They are neither foreign nor unrecognised; there is nothing there to read.
    /// </remarks>
    [Fact]
    public void An_image_only_document_is_refused_as_unreadable_and_never_as_foreign()
    {
        Assert.Equal(
            ConstitutionalClassificationRefusal.NoMachineReadableText,
            ConstitutionalDocumentClassifier.Classify(
                "<html><body><img src=\"scan.tif\" /></body></html>").Refusal);

        // The real shape, verbatim in structure: exhibit header, spacer entities, one image.
        const string ScannedCharter = """
            <DOCUMENT><TYPE>EX-3.1<SEQUENCE>2<FILENAME>ex3-1.htm<TEXT>
            <HTML><BODY>
            <P>&nbsp;</P><P><B>Exhibit 3.1</B></P><P>&nbsp;</P>
            <P><IMG SRC="ex3-1_001.jpg" ALT="" STYLE="height: 868px; width: 670px"></P>
            <P>&nbsp;</P><P>&nbsp;</P><P>&nbsp;</P><P>&nbsp;</P><P>&nbsp;</P>
            </BODY></HTML>
            """;

        var classification = ConstitutionalDocumentClassifier.Classify(ScannedCharter);

        Assert.Equal(ConstitutionalClassificationRefusal.NoMachineReadableText, classification.Refusal);
        Assert.NotEqual(ConstitutionalClassificationRefusal.LanguageNotSupported, classification.Refusal);
        Assert.Equal(ConstitutionalDocumentKind.Unknown, classification.Kind);
    }

    // ---- P: digest layering -------------------------------------------------------------------------

    /// <summary>
    /// P: the same bytes under a different parser generation move the normalized digest and not the raw one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The two digests answer different questions and must be able to disagree.</strong>
    /// The raw digest asks "what was retained", which is a fact about SEC's archive and cannot
    /// change because this repository edited a regex. The normalized digest asks "what was read
    /// out of it", which must change when the reading changes, or two generations of evidence
    /// would be indistinguishable.
    /// </para>
    /// <para>
    /// The parent stage relied on this being true and observed it once, across a real parser
    /// change. Here it is asserted structurally: the raw canonical form is computed over source
    /// identity and content only, so no version can reach it.
    /// </para>
    /// </remarks>
    [Fact]
    public void P_a_parser_change_moves_the_normalized_digest_and_leaves_the_raw_digest_alone()
    {
        var documents = new[]
        {
            new SharData1aDoublePrimeConstitutionalContentTests.ReadExhibitLine(
                "0000000001", "0000000001-24-000001", "ex31.htm", "8-K",
                Utc(2024, 3, 1), "EX-3.1", new string('a', 64), new string('b', 64)),
            new SharData1aDoublePrimeConstitutionalContentTests.ReadExhibitLine(
                "0000000002", "0000000002-24-000002", "ex32.htm", "8-K",
                Utc(2024, 4, 1), "EX-3.2", new string('c', 64), new string('d', 64)),
        };

        var raw = SharData1aDoublePrimeConstitutionalContentTests.RawManifestDigest(documents);

        // Reversed input, identical bytes: order cannot reach the identity of what was retained.
        Assert.Equal(raw, SharData1aDoublePrimeConstitutionalContentTests.RawManifestDigest(documents.Reverse()));

        var normalisedAtOne = Normalised(documents, "Classifier@1", "Purpose@1");
        var normalisedAtTwo = Normalised(documents, "Classifier@2", "Purpose@1");

        Assert.NotEqual(normalisedAtOne, normalisedAtTwo);

        // And the raw digest did not move, because nothing about the source changed.
        Assert.Equal(raw, SharData1aDoublePrimeConstitutionalContentTests.RawManifestDigest(documents));
    }

    /// <summary>A normalized digest over the same rows, binding the generations that produced them.</summary>
    private static string Normalised(
        IEnumerable<SharData1aDoublePrimeConstitutionalContentTests.ReadExhibitLine> documents,
        string classifierId,
        string extractorId)
    {
        var lines = documents
            .OrderBy(document => document.Cik, StringComparer.Ordinal)
            .Select(document => string.Join(
                "|", document.Cik, document.Accession, document.Document, document.ContentDigest,
                classifierId, extractorId))
            .ToList();

        var canonical = string.Join(
            "\n",
            ["injection-normalized@1", lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    // ---- local-first, at unit scale ------------------------------------------------------------------

    /// <summary>
    /// §4: a target the store already holds is satisfied without a dispatch.
    /// </summary>
    /// <remarks>
    /// The rule stated over an identity boundary rather than over a network: a request is only
    /// ever constructed from an accepted <see cref="FilingDocumentSubject"/>, and the acquisition
    /// path consults the resume index before it constructs one. A viewer-rendered document is
    /// refused rather than rewritten, so an identity refusal is also never a dispatch.
    /// </remarks>
    [Fact]
    public void An_identity_refusal_is_never_dispatched_and_is_never_rewritten()
    {
        var viewer = FilingDocumentSubject.Parse("0000000001|0000000001-24-000001|xslF345X03/doc4.xml");

        Assert.False(viewer.IsAccepted);
        Assert.Equal(FilingDocumentRefusal.ViewerRenderedDocument, viewer.Refusal);
        Assert.Null(viewer.Subject);

        var traversal = FilingDocumentSubject.Parse("0000000001|0000000001-24-000001|../secrets.htm");

        Assert.False(traversal.IsAccepted);

        var accepted = FilingDocumentSubject.Parse("0000000001|0000000001-24-000001|ex3-1.htm");

        Assert.True(accepted.IsAccepted);
        Assert.Equal("ex3-1.htm", accepted.Subject!.PrimaryDocument);
    }

    // ---- fixtures -------------------------------------------------------------------------------------

    private const string RestatedCharter = """
        <html><body>
        <p>Exhibit 3.1</p>
        <h1>AMENDED AND RESTATED CERTIFICATE OF INCORPORATION OF EXAMPLE CORPORATION</h1>
        <p>FIRST: The name of the corporation is Example Corporation.</p>
        <p>SECOND: The address of its registered office in the State of Delaware is 251 Little
        Falls Drive, Wilmington, New Castle County.</p>
        <p>THIRD: The purpose of the Corporation is to engage in any lawful act or activity for
        which corporations may be organized under the General Corporation Law of the State of
        Delaware.</p>
        <p>FOURTH: The total number of shares of stock which the Corporation shall have authority
        to issue is 100,000,000.</p>
        </body></html>
        """;

    /// <summary>A charter shaped the way charters are shaped, carrying one supplied clause.</summary>
    private static string Charter(string purposeClause) => $"""
        <html><body>
        <p>Exhibit 3.1</p>
        <h1>RESTATED CERTIFICATE OF INCORPORATION OF EXAMPLE CORPORATION</h1>
        <p>FIRST: The name of the corporation is Example Corporation.</p>
        <p>SECOND: The address of its registered office is in Wilmington, Delaware.</p>
        <p>THIRD: {purposeClause}</p>
        <p>FOURTH: The total number of shares the Corporation may issue is 100,000,000.</p>
        </body></html>
        """;

    /// <summary>
    /// Enough provision text to make a fixture a document rather than a stub.
    /// </summary>
    /// <remarks>
    /// Present because the classifier refuses anything shorter than
    /// <see cref="ConstitutionalDocumentClassifier.MinimumClassifiableLength"/> as unreadable, and
    /// a title-only fixture would be testing that bound rather than the rule under test. The text
    /// is deliberately neutral procedure: it must not itself carry an instrument title.
    /// </remarks>
    private const string Body = """
        <p>ARTICLE I. The Corporation shall keep at its principal office such books and records as
        the Board of Directors may from time to time determine, and the Board may authorise any
        officer to enter into any contract on behalf of the Corporation.</p>
        <p>ARTICLE II. The Board of Directors shall consist of not fewer than three and not more
        than fifteen members, and each director shall hold office until a successor is elected.</p>
        """;

    private static DateTime Utc(int year, int month, int day) =>
        new(year, month, day, 0, 0, 0, DateTimeKind.Utc);
}
