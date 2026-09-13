using System.Globalization;
using System.Text.RegularExpressions;
using DomainCik = AI.Investment.Domain.Companies.Cik;

namespace AI.Investment.Application.Evidence;

/// <summary>
/// One filing document, named by the three things the held filing pointers already name it by.
/// </summary>
/// <remarks>
/// <para>
/// <strong>CIK + accession + primary document, and nothing else.</strong> No URL, ticker, company
/// name, filename alone or accession alone is an identity - the sealed pilot declaration's
/// <c>TargetIdentity</c> rule, restated as a type. <see cref="Identifier"/> is the same
/// <c>CIK|accession|primaryDocument</c> form the connector's subject parser accepts.
/// </para>
/// <para>
/// <strong>The CIK here names the filer, not an instrument.</strong> One CIK issues several
/// securities, which is why the domain keeps CIK on <c>Company</c> alone. A filing document is filed
/// by a legal entity, so carrying the filer's CIK is the document's own provenance; binding it to a
/// company is <see cref="CompanyCikLinkage"/>'s job, and binding it to a security is never done by CIK.
/// </para>
/// </remarks>
public sealed partial record FilingDocumentKey
{
    /// <summary>The separator between the three parts of <see cref="Identifier"/>.</summary>
    public const char Separator = '|';

    private FilingDocumentKey(string cik, string accessionNumber, string primaryDocument)
    {
        Cik = cik;
        AccessionNumber = accessionNumber;
        PrimaryDocument = primaryDocument;
    }

    /// <summary>The filer, ten digits, zero-padded.</summary>
    public string Cik { get; }

    /// <summary>EDGAR's accession number, dashed form.</summary>
    public string AccessionNumber { get; }

    /// <summary>The primary document's filename, exactly as the index states it.</summary>
    public string PrimaryDocument { get; }

    /// <summary>The <c>CIK|accession|primaryDocument</c> identifier.</summary>
    public string Identifier => string.Concat(Cik, Separator.ToString(), AccessionNumber, Separator.ToString(), PrimaryDocument);

    /// <summary>
    /// Builds a key, or names every part of the sealed eligibility rule the parts fail.
    /// </summary>
    /// <remarks>
    /// The rule is the sealed pilot declaration's <c>EligibilityRule</c>, applied literally: "a ten-digit
    /// CIK, an accession number in EDGAR's dashed form, a non-empty primary document that is
    /// addressable by FilingDocumentSubject (no path separator, no dot-segment, no query or fragment
    /// character)". Nothing is repaired: a short CIK is not padded, and a viewer path is not stripped.
    /// </remarks>
    public static FilingKeyParse Parse(string? cik, string? accessionNumber, string? primaryDocument)
    {
        var refusals = new List<FilingEligibilityRefusal>();

        if (!DomainCik.TryCreate(cik, out var parsedCik))
        {
            refusals.Add(FilingEligibilityRefusal.CikNotTenDigits);
        }

        var accession = accessionNumber?.Trim() ?? string.Empty;

        if (!AccessionPattern().IsMatch(accession))
        {
            refusals.Add(FilingEligibilityRefusal.AccessionNotDashedForm);
        }

        var document = primaryDocument?.Trim() ?? string.Empty;

        if (document.Length == 0)
        {
            refusals.Add(FilingEligibilityRefusal.PrimaryDocumentMissing);
        }
        else if (document.Contains('/', StringComparison.Ordinal)
            || document.Contains('\\', StringComparison.Ordinal)
            || document.Contains("..", StringComparison.Ordinal)
            || document.Contains('?', StringComparison.Ordinal)
            || document.Contains('#', StringComparison.Ordinal))
        {
            refusals.Add(FilingEligibilityRefusal.PrimaryDocumentNotAddressable);
        }

        return refusals.Count == 0
            ? FilingKeyParse.Accepted(new FilingDocumentKey(parsedCik!.Value, accession, document))
            : FilingKeyParse.Refused(refusals);
    }

    public override string ToString() => Identifier;

    [GeneratedRegex(@"^[0-9]{10}-[0-9]{2}-[0-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccessionPattern();
}

/// <summary>Why a held filing filing is not eligible under the sealed rule. Never a default.</summary>
public enum FilingEligibilityRefusal
{
    /// <summary>Not a refusal. Present so the default value is obviously wrong.</summary>
    None = 0,

    /// <summary>The CIK is not ten digits.</summary>
    CikNotTenDigits = 1,

    /// <summary>The accession number is not EDGAR's dashed form.</summary>
    AccessionNotDashedForm = 2,

    /// <summary>No primary document.</summary>
    PrimaryDocumentMissing = 3,

    /// <summary>A path separator, dot-segment, query or fragment character.</summary>
    PrimaryDocumentNotAddressable = 4,

    /// <summary>The form is not exactly <c>8-K</c>. An amendment is a different form.</summary>
    FormNotExactlyEightK = 5,

    /// <summary>The filing date is not an ISO <c>yyyy-MM-dd</c> date.</summary>
    FilingDateNotIso = 6,
}

/// <summary>A key, or the eligibility refusals that prevented one.</summary>
public sealed record FilingKeyParse
{
    private FilingKeyParse(FilingDocumentKey? key, IReadOnlyList<FilingEligibilityRefusal> refusals)
    {
        Key = key;
        Refusals = refusals;
    }

    public FilingDocumentKey? Key { get; }

    public IReadOnlyList<FilingEligibilityRefusal> Refusals { get; }

    internal static FilingKeyParse Accepted(FilingDocumentKey key) => new(key, []);

    internal static FilingKeyParse Refused(List<FilingEligibilityRefusal> refusals) => new(null, refusals.AsReadOnly());
}

/// <summary>
/// One held filing filing from the submissions index: the metadata, never the document.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Five dates, and none of them stands in for another.</strong> <see cref="FilingDate"/> is
/// the date EDGAR assigned; <see cref="AcceptedAtUtc"/> is the acceptance instant, which the
/// repository's normaliser reads as UTC and records as publication; <see cref="ReportDate"/> is, for
/// an 8-K, the cover's date of the earliest event reported. An event date and an effective date are
/// stated inside the document and are not on a filing at all. F6v §5 decides which of these may be
/// used for what, and <see cref="TemporalLinkEvaluator"/> enforces it.
/// </para>
/// <para>
/// <strong>Eligibility is the sealed pilot rule.</strong> <see cref="Parse"/> refuses anything the
/// declaration's <c>EligibilityRule</c> refuses, and records every reason rather than the first.
/// </para>
/// </remarks>
public sealed record FilingPointer
{
    /// <summary>The only form the sealed eligibility rule admits.</summary>
    public const string EligibleForm = "8-K";

    private FilingPointer(
        FilingDocumentKey key,
        string form,
        DateOnly filingDate,
        DateOnly? reportDate,
        DateTime? acceptedAtUtc,
        IReadOnlyList<string> items)
    {
        Key = key;
        Form = form;
        FilingDate = filingDate;
        ReportDate = reportDate;
        AcceptedAtUtc = acceptedAtUtc;
        Items = items;
    }

    public FilingDocumentKey Key { get; }

    /// <summary>The form exactly as the index states it.</summary>
    public string Form { get; }

    /// <summary>The date EDGAR assigned the filing. Never an event date.</summary>
    public DateOnly FilingDate { get; }

    /// <summary>For an 8-K, the date of the earliest event reported. Absent when the index states none.</summary>
    public DateOnly? ReportDate { get; }

    /// <summary>The acceptance instant, read as UTC as the repository's normaliser reads it.</summary>
    public DateTime? AcceptedAtUtc { get; }

    /// <summary>The item codes the index lists, in index order.</summary>
    public IReadOnlyList<string> Items { get; }

    /// <summary>
    /// Parses a held filing row, applying the sealed eligibility rule in full.
    /// </summary>
    public static FilingPointerParse Parse(
        string? cik,
        string? accessionNumber,
        string? primaryDocument,
        string? form,
        string? filingDate,
        string? reportDate,
        string? acceptanceDateTime,
        string? items)
    {
        var key = FilingDocumentKey.Parse(cik, accessionNumber, primaryDocument);
        var refusals = new List<FilingEligibilityRefusal>(key.Refusals);

        var trimmedForm = form?.Trim() ?? string.Empty;

        if (!string.Equals(trimmedForm, EligibleForm, StringComparison.Ordinal))
        {
            refusals.Add(FilingEligibilityRefusal.FormNotExactlyEightK);
        }

        if (!TryParseIsoDate(filingDate, out var parsedFilingDate))
        {
            refusals.Add(FilingEligibilityRefusal.FilingDateNotIso);
        }

        if (refusals.Count > 0)
        {
            return FilingPointerParse.Refused(refusals);
        }

        DateOnly? parsedReportDate = TryParseIsoDate(reportDate, out var report) ? report : null;

        DateTime? accepted = DateTime.TryParse(
            acceptanceDateTime,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var instant)
            ? DateTime.SpecifyKind(instant, DateTimeKind.Utc)
            : null;

        var itemCodes = (items ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList()
            .AsReadOnly();

        return FilingPointerParse.Accepted(new FilingPointer(
            key.Key!,
            trimmedForm,
            parsedFilingDate,
            parsedReportDate,
            accepted,
            itemCodes));
    }

    private static bool TryParseIsoDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(
            value?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
}

/// <summary>A filing, or every eligibility refusal that prevented one.</summary>
public sealed record FilingPointerParse
{
    private FilingPointerParse(FilingPointer? filing, IReadOnlyList<FilingEligibilityRefusal> refusals)
    {
        Filing = filing;
        Refusals = refusals;
    }

    public FilingPointer? Filing { get; }

    public IReadOnlyList<FilingEligibilityRefusal> Refusals { get; }

    public bool IsEligible => Filing is not null;

    internal static FilingPointerParse Accepted(FilingPointer filing) => new(filing, []);

    internal static FilingPointerParse Refused(List<FilingEligibilityRefusal> refusals) => new(null, refusals.AsReadOnly());
}
