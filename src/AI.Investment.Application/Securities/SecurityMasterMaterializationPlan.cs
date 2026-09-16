using System.Globalization;
using System.Text;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Securities;

/// <summary>How far the held evidence supports materialising one symbol's identity.</summary>
/// <remarks>
/// The categories are the ones DOM-3A's brief names, and each is decided by the sealed identity
/// declaration rather than by this code's judgement.
/// </remarks>
public enum IdentityEvidenceCategory
{
    Unknown = 0,

    /// <summary>
    /// An issuer stated a SECURITY identity, and a vendor series bounds an identifier assertion.
    /// Security and VendorSymbol identifier are both materialisable, and the symbol can resolve.
    /// </summary>
    SufficientForSecurityAndIdentifier = 1,

    /// <summary>
    /// An issuer stated a security identity, but no vendor series exists under this key, so no
    /// identifier assertion can be bounded. The Security is materialisable; the symbol cannot
    /// resolve against a vendor key.
    /// </summary>
    SecurityOnlyIntervalMissing = 2,

    /// <summary>More than one candidate, refused by the declaration.</summary>
    Ambiguous = 3,

    /// <summary>
    /// The evidence identifies an ISSUER and is silent about which security. A Security may not be
    /// created from it.
    /// </summary>
    InsufficientIssuerOnly = 4,

    /// <summary>No identity evidence is held for this symbol at all.</summary>
    InsufficientNoEvidence = 5,
}

/// <summary>One row the plan proposes, with the evidence that supports it.</summary>
public sealed record MaterializationRow(
    string EntityType,
    string ProposedIdentity,
    string EvidenceReference,
    string Source,
    string Reason,
    string Dependencies);

/// <summary>One symbol's classification and the rows it contributes.</summary>
public sealed record SymbolMaterialization(
    string VendorSymbol,
    string Cik,
    IdentityEvidenceCategory Category,
    string Reason,
    DateOnly? SeriesFirstBarDate,
    DateOnly? SeriesLastBarDate,
    int SplitObservationCount);

/// <summary>
/// The deterministic plan for materialising held identity evidence, and its digest.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing here decides what the evidence proves.</strong> The sealed identity declaration
/// already states, per member, which identity class it falls in and what its evidence does and does
/// not prove; this type reads those statements and turns the ones that support materialisation into
/// rows. Where the declaration refuses a step, the plan refuses it too, with the declaration's own
/// reason.
/// </para>
/// <para>
/// <strong>The three refusals that shape the outcome</strong>, quoted from the declaration's
/// <c>BoundariesThatEvidenceCannotCross</c>:
/// </para>
/// <list type="bullet">
/// <item><description><c>CikToSecurityIdentity</c> - <em>"REFUSED. One company may issue several
/// securities."</em> So a member whose class is <c>issuer-identity-only</c> yields no Security,
/// however confident the CIK is.</description></item>
/// <item><description><c>VendorSymbolToSecurityIdentity</c> - <em>"REFUSED automatically. A vendor
/// series may be attached to a Security only through an identifier assertion whose source is the
/// vendor and whose interval is the series extent."</em> So a vendor key alone creates
/// nothing.</description></item>
/// <item><description><c>AnythingToListingOrVenue</c> - <em>"REFUSED. No listing evidence is
/// held."</em> So the plan proposes no Listing and no Venue, ever.</description></item>
/// </list>
/// <para>
/// <strong>No Ticker assertion is ever proposed.</strong> The declaration is explicit that ticker
/// validity is <em>"NOT EVIDENCED for any member"</em> and that <c>ValidFrom</c> is required by the
/// type, so <em>"no Ticker assertion may be persisted from this declaration until an interval is
/// evidenced"</em>. A VendorSymbol assertion is different: its interval is the extent of the series
/// actually held, which is evidence about the feed and is recorded as such.
/// </para>
/// <para>
/// <strong>The interval is never the acquisition window.</strong> Each assertion is bounded by that
/// member's own <c>SeriesFirstBarDate</c> and <c>SeriesLastBarDate</c>. The end dates differ across
/// members - one series stops in December 2021, another in 2026 - which is what makes them evidence
/// rather than a restatement of the window everything was requested over.
/// </para>
/// </remarks>
public sealed record SecurityMasterMaterializationPlan
{
    /// <summary>The source whose assertion a vendor symbol resolution relies on.</summary>
    /// <remarks>
    /// <c>eodhd-eod</c>, not <c>eodhd-splits</c>. The declaration states both that they are distinct
    /// registered sources and that the end-of-day feed is what supplies the bars bounding every
    /// vendor interval. Getting this wrong is the historical bug the F1a correction exists to fix.
    /// </remarks>
    public const string VendorSymbolAssertionSource = "eodhd-eod";

    /// <summary>The provenance of the split events themselves. Never a resolution argument.</summary>
    public const string CorporateActionProvenanceSource = "eodhd-splits";

    private SecurityMasterMaterializationPlan(
        string declarationId,
        string identityDigest,
        IReadOnlyList<SymbolMaterialization> symbols,
        IReadOnlyList<MaterializationRow> rows)
    {
        DeclarationId = declarationId;
        IdentityDigest = identityDigest;
        Symbols = symbols;
        Rows = rows;
    }

    /// <summary>The declaration this plan was derived from.</summary>
    public string DeclarationId { get; }

    /// <summary>That declaration's own sealed digest, bound into this plan's digest.</summary>
    public string IdentityDigest { get; }

    public IReadOnlyList<SymbolMaterialization> Symbols { get; }

    public IReadOnlyList<MaterializationRow> Rows { get; }

    public IEnumerable<SymbolMaterialization> Materialisable =>
        Symbols.Where(s => s.Category
            is IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
            or IdentityEvidenceCategory.SecurityOnlyIntervalMissing);

    /// <summary>
    /// Builds the plan. Pure: every input is an argument, and the same inputs always produce the
    /// same rows in the same order.
    /// </summary>
    public static SecurityMasterMaterializationPlan Build(
        string declarationId,
        string identityDigest,
        IReadOnlyList<SymbolMaterialization> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);

        // Ordered by symbol so the plan and its digest do not depend on how the caller enumerated
        // the declaration.
        var ordered = symbols.OrderBy(s => s.VendorSymbol, StringComparer.Ordinal).ToList();
        var rows = new List<MaterializationRow>();

        foreach (var symbol in ordered)
        {
            if (symbol.Category is not (IdentityEvidenceCategory.SufficientForSecurityAndIdentifier
                or IdentityEvidenceCategory.SecurityOnlyIntervalMissing))
            {
                continue;
            }

            rows.Add(new MaterializationRow(
                "Company",
                $"cik:{symbol.Cik}",
                $"{declarationId}#{symbol.Cik}",
                "sec-edgar",
                "The declaration proves which CIK each member is.",
                string.Empty));

            rows.Add(new MaterializationRow(
                "Security",
                $"security-for:{symbol.Cik}",
                $"{declarationId}#{symbol.Cik}",
                "sec-edgar",
                "The issuer stated a security identity for this member.",
                $"cik:{symbol.Cik}"));

            if (symbol.Category == IdentityEvidenceCategory.SufficientForSecurityAndIdentifier)
            {
                rows.Add(new MaterializationRow(
                    "SecurityIdentifier",
                    $"VendorSymbol:{symbol.VendorSymbol}",
                    $"{declarationId}#{symbol.Cik}#series",
                    VendorSymbolAssertionSource,
                    $"Bounded by the held series extent {symbol.SeriesFirstBarDate:yyyy-MM-dd}.."
                    + $"{symbol.SeriesLastBarDate:yyyy-MM-dd}, which is evidence about the feed and "
                    + "not a claim that the instrument traded under this symbol on those dates.",
                    $"security-for:{symbol.Cik}"));
            }
        }

        return new SecurityMasterMaterializationPlan(declarationId, identityDigest, ordered, rows);
    }

    /// <summary>The canonical text the digest is taken over.</summary>
    /// <remarks>
    /// Includes the declaration's own digest, so a plan derived from a different sealing of the
    /// evidence cannot collide with this one.
    /// </remarks>
    public string Canonical()
    {
        var builder = new StringBuilder();

        builder.Append("security-master-materialization@1").Append('\n');
        builder.Append(DeclarationId).Append('\n');
        builder.Append(IdentityDigest).Append('\n');

        foreach (var symbol in Symbols)
        {
            builder
                .Append(symbol.VendorSymbol).Append('')
                .Append(symbol.Cik).Append('')
                .Append(symbol.Category.ToString()).Append('')
                .Append(symbol.SeriesFirstBarDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty)
                .Append('')
                .Append(symbol.SeriesLastBarDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty)
                .Append('')
                .Append(symbol.SplitObservationCount.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        foreach (var row in Rows)
        {
            builder
                .Append(row.EntityType).Append('')
                .Append(row.ProposedIdentity).Append('')
                .Append(row.EvidenceReference).Append('')
                .Append(row.Source).Append('')
                .Append(row.Dependencies)
                .Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>The plan's digest, over <see cref="Canonical"/>.</summary>
    public ContentHash Digest() => ContentHash.Compute(Encoding.UTF8.GetBytes(Canonical()));

    /// <summary>Row counts by entity type, for the report and for an idempotency comparison.</summary>
    public IReadOnlyDictionary<string, int> RowCounts() =>
        Rows.GroupBy(r => r.EntityType).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
}
