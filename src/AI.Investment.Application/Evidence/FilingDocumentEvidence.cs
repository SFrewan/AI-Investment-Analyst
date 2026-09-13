using System.Globalization;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Application.Evidence;

/// <summary>
/// What one filing document explicitly states, as a deterministic parser read it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Statements, not conclusions.</strong> Every field here is something the document says in a
/// form a named rule can find without judgement: a tagged cover fact, an item heading, a sentence that
/// begins "On <em>date</em>". Nothing here says a symbol was valid, a security stopped trading, a
/// listing ended, or a move was explained. A field the parser could not read reliably is absent, and
/// absent means "not read", never "the document says no".
/// </para>
/// <para>
/// <strong>Two hashes that are never one.</strong> <see cref="DocumentHash"/> names the archived bytes;
/// <see cref="FactSetDigest"/> names the statements read from them. A byte-level change that alters no
/// statement leaves the digest alone, and a parser change that reads the same bytes differently moves
/// the digest while the document hash stays put. Collapsing them would make either change invisible.
/// </para>
/// <para>
/// <strong>Not a claim.</strong> Nothing here is recorded anywhere. <see cref="FilingEvidenceFacts"/>
/// can express these statements as facts in the existing evidence model when a later stage decides to
/// record them; this stage records nothing.
/// </para>
/// </remarks>
public sealed record FilingDocumentEvidence
{
    /// <summary>The only registered source filing documents come from.</summary>
    public const string SourceIdValue = "sec-edgar";

    public FilingDocumentEvidence(
        FilingPointer filing,
        ContentHash documentHash,
        CoverStatement cover,
        IReadOnlyList<RegisteredClassStatement> registeredClasses,
        IReadOnlyList<ItemEvidence> items,
        string parserId)
    {
        ArgumentNullException.ThrowIfNull(filing);
        ArgumentNullException.ThrowIfNull(documentHash);
        ArgumentNullException.ThrowIfNull(cover);
        ArgumentNullException.ThrowIfNull(registeredClasses);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentException.ThrowIfNullOrWhiteSpace(parserId);

        Filing = filing;
        DocumentHash = documentHash;
        Cover = cover;
        RegisteredClasses = registeredClasses;
        Items = items;
        ParserId = parserId;
        Facts = FilingEvidenceFacts.From(this);
        FactSetDigest = FilingFactDigest.Compute(Facts);
    }

    /// <summary>The held filing the document was named by: form, dates, index items.</summary>
    public FilingPointer Filing { get; }

    /// <summary>The registered source. Always <c>sec-edgar</c>.</summary>
    public static string SourceId => SourceIdValue;

    public FilingDocumentKey Key => Filing.Key;

    /// <summary>SHA-256 of the archived bytes. Not part of <see cref="FactSetDigest"/>.</summary>
    public ContentHash DocumentHash { get; }

    public CoverStatement Cover { get; }

    /// <summary>The Section 12(b) rows the cover tags, in document order.</summary>
    public IReadOnlyList<RegisteredClassStatement> RegisteredClasses { get; }

    /// <summary>The items whose headings the parser found, in document order.</summary>
    public IReadOnlyList<ItemEvidence> Items { get; }

    /// <summary>The parser and its version, so a digest can be traced to the rule that read it.</summary>
    public string ParserId { get; }

    /// <summary>The statements as canonical facts, in canonical order.</summary>
    public IReadOnlyList<FilingFact> Facts { get; }

    /// <summary>SHA-256 over <see cref="Facts"/>. Distinct from <see cref="DocumentHash"/> by construction.</summary>
    public ContentHash FactSetDigest { get; }
}

/// <summary>The cover page's tagged identity facts. Each is absent unless the document tags it.</summary>
/// <param name="RegistrantName"><c>dei:EntityRegistrantName</c>.</param>
/// <param name="CentralIndexKey"><c>dei:EntityCentralIndexKey</c>, as tagged. Compared, never trusted over the subject.</param>
/// <param name="DocumentType"><c>dei:DocumentType</c>.</param>
/// <param name="DocumentPeriodEndDate"><c>dei:DocumentPeriodEndDate</c> - on an 8-K, the date of report.</param>
/// <param name="FileNumber"><c>dei:EntityFileNumber</c>.</param>
/// <param name="IncorporationStateCountryCode"><c>dei:EntityIncorporationStateCountryCode</c>.</param>
/// <param name="TaxIdentificationNumber"><c>dei:EntityTaxIdentificationNumber</c>.</param>
public sealed record CoverStatement(
    string? RegistrantName,
    string? CentralIndexKey,
    string? DocumentType,
    DateOnly? DocumentPeriodEndDate,
    string? FileNumber,
    string? IncorporationStateCountryCode,
    string? TaxIdentificationNumber);

/// <summary>
/// One Section 12(b) row as the issuer tagged it: a class title, and a symbol and exchange when stated.
/// </summary>
/// <remarks>
/// A statement made on the document's date, and nothing more. The symbol is not an identifier
/// assertion, carries no validity interval, and is never a key: two rows naming <c>SHPW</c> and
/// <c>SHPWW</c> are two statements about two classes, which is exactly why the title is kept.
/// </remarks>
/// <param name="Title"><c>dei:Security12bTitle</c>.</param>
/// <param name="TradingSymbol"><c>dei:TradingSymbol</c> in the same context, when tagged.</param>
/// <param name="ExchangeName"><c>dei:SecurityExchangeName</c> in the same context, when tagged.</param>
/// <param name="ClassMember">The XBRL class-of-stock member of that context, when the context states one.</param>
public sealed record RegisteredClassStatement(
    string Title,
    string? TradingSymbol,
    string? ExchangeName,
    string? ClassMember);

/// <summary>One item the document states, with only what the item's own text makes explicit.</summary>
/// <param name="Code">The item number, e.g. <c>1.03</c>.</param>
/// <param name="Category">The item's category, read from its number and heading. Never inferred from prose.</param>
/// <param name="EventDate">
/// Present only when the item's text states exactly one distinct "On <em>date</em>". Several distinct
/// dates leave it absent: which of them is the event is a judgement, and none is made.
/// </param>
/// <param name="StatedDates">Every distinct "On <em>date</em>" the item states, ascending. Not event dates.</param>
/// <param name="EffectiveDates">Dates the item states something takes effect on, with the stated qualifier.</param>
/// <param name="Statements">Classified statements found by named phrase rules, each with its excerpt.</param>
public sealed record ItemEvidence(
    string Code,
    FilingItemCategory Category,
    DateOnly? EventDate,
    IReadOnlyList<DateOnly> StatedDates,
    IReadOnlyList<EffectiveDateStatement> EffectiveDates,
    IReadOnlyList<StatementEvidence> Statements);

/// <summary>A date the document states something became or becomes effective on.</summary>
/// <param name="Date">The stated date. Never moved to the next session.</param>
/// <param name="Qualifier">How the document qualifies it - "effective", "after the close of trading on".</param>
/// <param name="Excerpt">The sentence it was read from, whitespace-normalised. Audit text; not digested.</param>
public sealed record EffectiveDateStatement(DateOnly Date, EffectiveDateQualifier Qualifier, string Excerpt);

/// <summary>A classified statement, the rule that found it, and the sentence it was found in.</summary>
/// <param name="Classification">What kind of statement it is. Evidence, never an event.</param>
/// <param name="RuleId">The named phrase rule that matched.</param>
/// <param name="Excerpt">The sentence it was read from, whitespace-normalised. Audit text; not digested.</param>
public sealed record StatementEvidence(StatementClassification Classification, string RuleId, string Excerpt);

/// <summary>How a stated effective date is qualified.</summary>
public enum EffectiveDateQualifier
{
    /// <summary>Unset.</summary>
    None = 0,

    /// <summary>"effective <em>date</em>" or "effective as of <em>date</em>".</summary>
    Effective = 1,

    /// <summary>"after the close of trading on <em>date</em>". The date is not shifted.</summary>
    AfterCloseOfTrading = 2,
}

/// <summary>A Form 8-K item's category, keyed by its item number. Unknown numbers stay unknown.</summary>
public enum FilingItemCategory
{
    /// <summary>An item number this parser has no heading rule for.</summary>
    Unknown = 0,

    /// <summary>Item 1.01.</summary>
    MaterialDefinitiveAgreement = 1,

    /// <summary>Item 1.02.</summary>
    TerminationOfMaterialDefinitiveAgreement = 2,

    /// <summary>Item 1.03.</summary>
    BankruptcyOrReceivership = 3,

    /// <summary>Item 2.01.</summary>
    CompletionOfAcquisitionOrDisposition = 4,

    /// <summary>Item 2.02.</summary>
    ResultsOfOperations = 5,

    /// <summary>Item 2.03.</summary>
    DirectFinancialObligation = 6,

    /// <summary>Item 2.04.</summary>
    TriggeringEvents = 7,

    /// <summary>Item 3.01.</summary>
    ListingStandardNotice = 8,

    /// <summary>Item 3.03.</summary>
    ModificationOfSecurityHolderRights = 9,

    /// <summary>Item 5.01.</summary>
    ChangeInControl = 10,

    /// <summary>Item 5.02.</summary>
    OfficerOrDirectorChange = 11,

    /// <summary>Item 5.03.</summary>
    ArticlesOrBylawsAmendment = 12,

    /// <summary>Item 7.01.</summary>
    RegulationFdDisclosure = 13,

    /// <summary>Item 8.01.</summary>
    OtherEvents = 14,

    /// <summary>Item 9.01.</summary>
    FinancialStatementsAndExhibits = 15,
}

/// <summary>
/// The level an item's evidence is about. F6v §9: issuer events attach to a company, never a security.
/// </summary>
public enum EvidenceScope
{
    /// <summary>Unset or unknown item.</summary>
    Unknown = 0,

    /// <summary>A company-level corporate event. Never a security-level action by classification alone.</summary>
    IssuerEvent = 1,

    /// <summary>A venue compliance statement. Evidence only; never a listing event by classification alone.</summary>
    ListingCompliance = 2,

    /// <summary>Officers and directors.</summary>
    Governance = 3,

    /// <summary>Results, Regulation FD, exhibits.</summary>
    Disclosure = 4,
}

/// <summary>What a classified statement is. Every member is evidence; none is an event, a transition or a cause.</summary>
public enum StatementClassification
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>"ceased operations". A business fact about the issuer, never a market fact.</summary>
    CessationOfOperations = 1,

    /// <summary>"voluntary petition". A legal fact about the issuer, never a market fact.</summary>
    BankruptcyPetition = 2,

    /// <summary>A venue's notice that a listing standard is not met. No effect is implied.</summary>
    ListingDelinquencyNotice = 3,

    /// <summary>"subject to delisting" - a conditional future consequence. Never an occurrence.</summary>
    ConditionalDelistingConsequence = 4,

    /// <summary>"no immediate effect on the listing". A negative statement that refuses an inferred suspension.</summary>
    NoImmediateEffectOnListing = 5,

    /// <summary>"Form 25" with "suspended from listing". Removal initiated, with no removal effective date stated.</summary>
    ListingRemovalInitiated = 6,
}

/// <summary>The closed item table: number, heading prefix, category, scope.</summary>
public static class FilingItemCatalogue
{
    private static readonly Dictionary<string, (string HeadingPrefix, FilingItemCategory Category, EvidenceScope Scope)> Items =
        new(StringComparer.Ordinal)
        {
            ["1.01"] = ("Entry into a Material Definitive Agreement", FilingItemCategory.MaterialDefinitiveAgreement, EvidenceScope.IssuerEvent),
            ["1.02"] = ("Termination of", FilingItemCategory.TerminationOfMaterialDefinitiveAgreement, EvidenceScope.IssuerEvent),
            ["1.03"] = ("Bankruptcy or Receivership", FilingItemCategory.BankruptcyOrReceivership, EvidenceScope.IssuerEvent),
            ["2.01"] = ("Completion of Acquisition or Disposition", FilingItemCategory.CompletionOfAcquisitionOrDisposition, EvidenceScope.IssuerEvent),
            ["2.02"] = ("Results of Operations", FilingItemCategory.ResultsOfOperations, EvidenceScope.Disclosure),
            ["2.03"] = ("Creation of a Direct Financial Obligation", FilingItemCategory.DirectFinancialObligation, EvidenceScope.IssuerEvent),
            ["2.04"] = ("Triggering Events", FilingItemCategory.TriggeringEvents, EvidenceScope.IssuerEvent),
            ["3.01"] = ("Notice of Delisting or Failure to Satisfy", FilingItemCategory.ListingStandardNotice, EvidenceScope.ListingCompliance),
            ["3.03"] = ("Material Modification to Rights of Security Holders", FilingItemCategory.ModificationOfSecurityHolderRights, EvidenceScope.IssuerEvent),
            ["5.01"] = ("Changes in Control of Registrant", FilingItemCategory.ChangeInControl, EvidenceScope.IssuerEvent),
            ["5.02"] = ("Departure of Directors or Certain Officers", FilingItemCategory.OfficerOrDirectorChange, EvidenceScope.Governance),
            ["5.03"] = ("Amendments to Articles of Incorporation or Bylaws", FilingItemCategory.ArticlesOrBylawsAmendment, EvidenceScope.IssuerEvent),
            ["7.01"] = ("Regulation FD Disclosure", FilingItemCategory.RegulationFdDisclosure, EvidenceScope.Disclosure),
            ["8.01"] = ("Other Events", FilingItemCategory.OtherEvents, EvidenceScope.IssuerEvent),
            ["9.01"] = ("Financial Statements and Exhibits", FilingItemCategory.FinancialStatementsAndExhibits, EvidenceScope.Disclosure),
        };

    /// <summary>The item numbers this catalogue can recognise a heading for, ascending.</summary>
    public static IReadOnlyList<string> Codes { get; } =
        Items.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList().AsReadOnly();

    /// <summary>The heading prefix that must follow "Item <em>code</em>" for a heading to count.</summary>
    public static string? HeadingPrefix(string code) => Items.TryGetValue(code, out var item) ? item.HeadingPrefix : null;

    public static FilingItemCategory CategoryOf(string code) =>
        Items.TryGetValue(code, out var item) ? item.Category : FilingItemCategory.Unknown;

    public static EvidenceScope ScopeOf(string code) =>
        Items.TryGetValue(code, out var item) ? item.Scope : EvidenceScope.Unknown;
}

/// <summary>Invariant date text, the one representation every canonical line uses.</summary>
internal static class CanonicalDate
{
    public static string Text(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
