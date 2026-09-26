using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// The versioned semantic definitions of canonical <c>TotalDebt</c> evidence, each with its digest.
/// </summary>
/// <remarks>
/// <para>
/// <strong>V1 is historical truth and is restated here, not redefined.</strong> Its lines are the
/// exact lines SHAR-DATA-1C hashed, in the same order, under the same schema, and a test pins the
/// result to the digest that stage sealed. Nothing in V1 is edited: <see cref="TotalDebtExtractor"/>
/// still reads the two sealed tags and nothing else, so every V1 result stays reproducible.
/// </para>
/// <para>
/// <strong>V2 is a successor, not a replacement.</strong> It binds the V1 digest as its
/// predecessor and declares its one semantic delta: where a filing reports neither sealed tag as a
/// consolidated balance, <c>us-gaap:LongTermDebtCurrent</c> plus <c>us-gaap:LongTermDebtNoncurrent</c>
/// on the same undimensioned instant is admitted as a calculated figure for the V1 fallback concept
/// <c>us-gaap:LongTermDebt</c>. No new direct alias was accepted. The authority is SEC's own published
/// definition of each concept, read from companyfacts payloads already held, and sealed by the
/// digest of those definition texts.
/// </para>
/// </remarks>
public static class TotalDebtDefinition
{
    /// <summary>The schema SHAR-DATA-1C hashed its definition under.</summary>
    public const string V1Schema = "shar-data-1c-total-debt-definition@1";

    /// <summary>The V1 definition digest SHAR-DATA-1C sealed.</summary>
    public const string V1SealedDigest = "3d33651d121359e08ae6b43856ce113b170f91be90f74e72869f44a51b66d791";

    /// <summary>The schema the V2 definition is hashed under.</summary>
    public const string V2Schema = "shar-data-1c-r-total-debt-definition@2";

    /// <summary>The schema the V2 authority texts are hashed under.</summary>
    public const string AuthoritySchema = "shar-data-1c-r-total-debt-authority@1";

    /// <summary>
    /// SEC's published definitions of the three concepts the calculated rule depends on, verbatim.
    /// </summary>
    /// <remarks>
    /// Read from the <c>description</c> field of SEC companyfacts payloads held in the durable store.
    /// Every held payload that carries these concepts carries exactly this text. The three share one
    /// measurement basis ("after unamortized (discount) premium and debt issuance costs"), one
    /// inclusion list, and one exclusion ("Excludes capital lease obligations"); they differ only in
    /// the balance-sheet classification, current or noncurrent, and that classification partitions
    /// long-term debt without overlap.
    /// </remarks>
    public static IReadOnlyList<string> AuthorityLines { get; } =
    [
        "us-gaap:LongTermDebt|Long-term Debt|Amount, after unamortized (discount) premium and debt issuance costs, of long-term debt. Includes, but not limited to, notes payable, bonds payable, debentures, mortgage loans and commercial paper. Excludes capital lease obligations.",
        "us-gaap:LongTermDebtCurrent|Long-term Debt, Current Maturities|Amount, after unamortized (discount) premium and debt issuance costs, of long-term debt, classified as current. Includes, but not limited to, notes payable, bonds payable, debentures, mortgage loans and commercial paper. Excludes capital lease obligations.",
        "us-gaap:LongTermDebtNoncurrent|Long-term Debt, Excluding Current Maturities|Amount after unamortized (discount) premium and debt issuance costs of long-term debt classified as noncurrent and excluding amounts to be repaid within one year or the normal operating cycle, if longer. Includes, but not limited to, notes payable, bonds payable, debentures, mortgage loans and commercial paper. Excludes capital lease obligations.",
        "us-gaap:DebtLongtermAndShorttermCombinedAmount|Debt, Long-term and Short-term, Combined Amount|Represents the aggregate of total long-term debt, including current maturities and short-term debt.",
    ];

    /// <summary>
    /// The debt-like US-GAAP concepts observed in the held filings and rejected as TotalDebt, each
    /// with the semantic reason, in a fixed order.
    /// </summary>
    /// <remarks>
    /// A rejection is a statement about the concept's definition, not its name: each differs from V1's
    /// <c>LongTermDebt</c> in maturity scope, measurement basis, lease treatment, instrument coverage,
    /// or in not being a balance at all. The components of the one calculated rule appear here too,
    /// because standing alone each is only one side of the partition.
    /// </remarks>
    public static IReadOnlyList<string> RejectedConcepts { get; } =
    [
        "LongTermDebtNoncurrent|NoncurrentDebtOnly:excludes current maturities",
        "LongTermDebtCurrent|CurrentDebtOnly:current maturities only",
        "DebtInstrumentCarryingAmount|DebtInstrumentComponent:gross, before unamortized discount, premium and issuance costs",
        "DebtInstrumentFaceAmount|DebtInstrumentComponent:face amount at issuance, not a balance",
        "LongTermDebtFairValue|Ambiguous:fair value, not carrying amount",
        "DebtInstrumentFairValue|DebtInstrumentComponent:fair value, not carrying amount",
        "LongTermDebtAndCapitalLeaseObligationsIncludingCurrentMaturities|FinanceLeaseRelated:includes lease obligations",
        "DebtAndCapitalLeaseObligations|FinanceLeaseRelated:includes lease obligations",
        "LongTermDebtAndCapitalLeaseObligations|FinanceLeaseRelated:noncurrent, includes lease obligations",
        "LongTermDebtAndCapitalLeaseObligationsCurrent|FinanceLeaseRelated:current, includes lease obligations",
        "DebtCurrent|CurrentDebtOnly:current only, includes short-term debt and lease maturities",
        "ShortTermBorrowings|CurrentDebtOnly:short-term debt only",
        "LineOfCredit|CreditFacility:one instrument class",
        "LongTermLineOfCredit|CreditFacility:one instrument class, noncurrent",
        "LinesOfCreditCurrent|CreditFacility:one instrument class, current",
        "ConvertibleDebt|DebtInstrumentComponent:one instrument class",
        "ConvertibleDebtNoncurrent|DebtInstrumentComponent:one instrument class, noncurrent",
        "ConvertibleDebtCurrent|DebtInstrumentComponent:one instrument class, current",
        "ConvertibleNotesPayable|NotesPayable:one instrument class",
        "ConvertibleLongTermNotesPayable|NotesPayable:one instrument class, noncurrent",
        "SeniorNotes|NotesPayable:one instrument class",
        "SeniorLongTermNotes|NotesPayable:one instrument class, noncurrent",
        "NotesPayable|NotesPayable:one instrument class",
        "LongTermNotesPayable|NotesPayable:one instrument class, noncurrent",
        "NotesPayableCurrent|NotesPayable:one instrument class, current",
        "LoansPayable|DebtInstrumentComponent:one instrument class",
        "LongTermLoansPayable|DebtInstrumentComponent:one instrument class, noncurrent",
        "LoansPayableCurrent|DebtInstrumentComponent:one instrument class, current",
        "OtherLoansPayable|DebtInstrumentComponent:residual instrument class",
        "SecuredDebt|DebtInstrumentComponent:secured subset",
        "UnsecuredLongTermDebt|DebtInstrumentComponent:unsecured subset, noncurrent",
        "OtherLongTermDebt|DebtInstrumentComponent:residual instrument class",
        "OtherLongTermDebtNoncurrent|DebtInstrumentComponent:residual instrument class, noncurrent",
        "BridgeLoan|DebtInstrumentComponent:one instrument class",
        "CommercialPaper|CommercialPaper:one instrument class",
        "FinanceLeaseLiability|FinanceLeaseRelated:lease liability, excluded by V1",
        "FinanceLeaseLiabilityCurrent|FinanceLeaseRelated:lease liability, excluded by V1",
        "FinanceLeaseLiabilityNoncurrent|FinanceLeaseRelated:lease liability, excluded by V1",
        "CapitalLeaseObligations|FinanceLeaseRelated:lease liability, excluded by V1",
        "CapitalLeaseObligationsCurrent|FinanceLeaseRelated:lease liability, excluded by V1",
        "CapitalLeaseObligationsNoncurrent|FinanceLeaseRelated:lease liability, excluded by V1",
        "LongTermDebtMaturitiesRepaymentsOfPrincipalInNextTwelveMonths|Unrelated:principal schedule, not a balance",
        "LineOfCreditFacilityMaximumBorrowingCapacity|Unrelated:capacity, not a balance",
        "LineOfCreditFacilityRemainingBorrowingCapacity|Unrelated:capacity, not a balance",
    ];

    /// <summary>The V1 definition, exactly as SHAR-DATA-1C hashed it.</summary>
    public static IReadOnlyList<string> V1Lines { get; } =
    [
        "attribute=" + TotalDebtExtractor.Attribute,
        "extractor=" + TotalDebtExtractor.ExtractorId,
        "concepts=" + string.Join(",", TotalDebtExtractor.Concepts),
        "scope=undimensioned-consolidated-only",
        "selector=LatestKnowablePeriod",
        "publication=accession-acceptance-instant",
        "synthesis=none",
    ];

    /// <summary>The V1 definition digest, recomputed from <see cref="V1Lines"/>.</summary>
    public static string V1Digest => Digest(V1Schema, V1Lines);

    /// <summary>The digest of the authority texts V2 relies on.</summary>
    public static string AuthorityDigest => Digest(AuthoritySchema, AuthorityLines);

    /// <summary>The V2 definition.</summary>
    public static IReadOnlyList<string> V2Lines =>
    [
        "version=2",
        "predecessor=" + V1SealedDigest,
        "attribute=" + TotalDebtExtractor.Attribute,
        "extractor=" + TotalDebtExtractorV2.ExtractorId,
        "direct-concepts=" + string.Join(",", TotalDebtExtractor.Concepts),
        "direct-concept-selection=v1-unchanged:first-present-wins,latest-instant,never-summed",
        "direct-equivalent-aliases=none",
        "rejected-concepts=" + string.Join(";", RejectedConcepts),
        "calculated=" + TotalDebtExtractorV2.CurrentComponent + "+" + TotalDebtExtractorV2.NoncurrentComponent
            + "=>LongTermDebt",
        "calculated-admitted-only-when=v1-reading-yields-no-consolidated-fact-and-no-conflict",
        "calculated-namespace=" + TotalDebtExtractorV2.UsGaapNamespacePrefix + "*",
        "calculated-context=same-document,same-instant,no-explicit-or-typed-dimension",
        "calculated-instant=latest-instant-carrying-both-components",
        "calculated-values=each-component-single-valued,each>=0,sum>0",
        "calculated-currency=identical-iso4217-on-both-components,never-converted",
        "calculated-finance-leases=excluded-as-in-v1-LongTermDebt",
        "authority=sec-companyfacts-concept-descriptions:" + AuthorityDigest,
        "provenance=DirectReportedTotalDebt|DirectEquivalentAlias|CalculatedTotalDebtFromComponents",
        "scope=undimensioned-consolidated-only",
        "selector=LatestKnowablePeriod",
        "publication=accession-acceptance-instant",
    ];

    /// <summary>The V2 definition digest.</summary>
    public static string V2Digest => Digest(V2Schema, V2Lines);

    /// <summary>
    /// The repository's universal semantic-identity rule: schema, the line count, then the lines,
    /// joined by LF and hashed.
    /// </summary>
    /// <remarks>
    /// Restated because the Domain helper that owns the rule is internal to that assembly. That this
    /// copy is the same rule is proven, not asserted: <see cref="V1Digest"/> must reproduce the
    /// digest SHAR-DATA-1C sealed with its own copy, and a test holds it to that.
    /// </remarks>
    public static string Digest(string schema, IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines)
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }
}
