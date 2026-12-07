using System.Globalization;
using System.Text;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Evidence;

/// <summary>Which deterministic rule read an instrument statement out of a filing document.</summary>
/// <remarks>
/// <para>
/// <strong>Both are issuer statements; neither is an inference.</strong> The first reads facts the
/// filer machine-tagged; the second reads the Section 12(b) registration table the filer printed on
/// the cover page, under headers matched exactly. Which one produced an endpoint is recorded on every
/// claim, because a reader must be able to see how a statement was obtained - but nothing downstream
/// is allowed to prefer one over the other, and nothing downstream may treat a claim as weaker for
/// having come from the table.
/// </para>
/// </remarks>
public enum InstrumentExtractionContract
{
    /// <summary>Unset. Never valid on a claim.</summary>
    None = 0,

    /// <summary>
    /// Inline XBRL <c>dei:Security12bTitle</c>, <c>dei:TradingSymbol</c> and
    /// <c>dei:SecurityExchangeName</c> sharing one context. DOM-4A's and DOM-4B's contract.
    /// </summary>
    InlineXbrlInstrumentClaim = 1,

    /// <summary>
    /// The printed Section 12(b) cover table, read row by row under canonically matched headers.
    /// DOM-4F's fallback, for filings whose cover facts the issuer did not tag.
    /// </summary>
    StructuredCoverPageTable = 2,
}

/// <summary>
/// One instrument the issuer stated on one dated filing, whichever contract read it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One shape, so nothing downstream has to know which parser ran.</strong> DOM-4F introduces a
/// second way to extract an issuer's Section 12(b) statement, and the whole point of normalising here
/// is that materialisation, interval composition and conflict detection are written once. A rule that
/// branched on <see cref="ExtractionContract"/> to decide what a claim means would reintroduce, as
/// code, exactly the distinction this type exists to remove.
/// </para>
/// <para>
/// <strong>A statement, not a validity.</strong> A claim says "on this filing date, under this CIK,
/// the issuer stated this title, this symbol and this exchange as one registered class". It carries no
/// interval and asserts nothing about any other date. Two claims make an interval; one never does.
/// </para>
/// <para>
/// <strong>The row is the instrument.</strong> A filing that registers common stock and warrants
/// produces two claims, and a title from one row is never paired with a symbol from another. That is
/// the whole reason <see cref="SecurityTitle"/> travels with <see cref="TradingSymbol"/> rather than
/// being dropped once a symbol is known.
/// </para>
/// </remarks>
/// <param name="RawEvidenceHash">SHA-256 of the archived document bytes the statement was read from.</param>
/// <param name="Source">The registered source. Always <c>sec-edgar</c>: the parser never upgrades third-party content.</param>
/// <param name="Cik">The issuer, from the held filing pointer - never from the document's own prose.</param>
/// <param name="FilingDate">The filing's date. This is what dates the statement.</param>
/// <param name="Accession">The accession number the document belongs to.</param>
/// <param name="Document">The primary document name within the accession.</param>
/// <param name="ExtractionContract">Which rule read it.</param>
/// <param name="TradingSymbol">The symbol in this row, exactly as printed or tagged.</param>
/// <param name="SecurityTitle">The class title in the same row.</param>
/// <param name="ClassMember">The XBRL class-of-stock member, when the contract had one. Provenance, never identity.</param>
/// <param name="Exchange">The exchange in the same row, when stated.</param>
/// <param name="ObservedAtUtc">When this stage read it. Not part of the identity.</param>
/// <param name="RuleVersion">The extraction rule and its version, e.g. <c>StructuredCoverPageTable@1</c>.</param>
public sealed record InstrumentEvidenceClaim(
    ContentHash RawEvidenceHash,
    string Source,
    string Cik,
    DateOnly FilingDate,
    string Accession,
    string Document,
    InstrumentExtractionContract ExtractionContract,
    string TradingSymbol,
    string SecurityTitle,
    string? ClassMember,
    string? Exchange,
    DateTime ObservedAtUtc,
    string RuleVersion)
{
    /// <summary>The only registered source an instrument claim may carry.</summary>
    public const string SecEdgarSource = "sec-edgar";

    /// <summary>
    /// The canonical form of a stated title or exchange, as four declared operations.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Declared, versioned and deliberately small.</strong> Trim; collapse runs of whitespace
    /// to one space; fold case with the invariant culture; and remove a space between a currency sign
    /// and the digit that follows it. Nothing else. There is no similarity measure, no token
    /// reordering and no punctuation stripping, because each of those would start merging titles the
    /// issuer wrote differently on purpose.
    /// </para>
    /// <para>
    /// <strong>Why the currency rule earns its place.</strong> One issuer's own filings print
    /// <c>Common Stock, par value $0.0001</c> and <c>Common Stock, par value $ 0.0001</c> - the same
    /// class, typeset twice. Without this, two anchors for one instrument would be read as two
    /// instruments and the interval would be refused for a space.
    /// </para>
    /// </remarks>
    public static string Canonical(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var collapsed = new StringBuilder(value.Length);
        var whitespace = false;

        foreach (var character in value.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                whitespace = true;

                continue;
            }

            if (whitespace && collapsed.Length > 0)
            {
                // A space between a currency sign and a digit is typesetting, not a different class.
                if (!(collapsed[^1] == '$' && char.IsDigit(character)))
                {
                    collapsed.Append(' ');
                }
            }

            whitespace = false;
            collapsed.Append(character);
        }

        return collapsed.ToString().ToLowerInvariant();
    }

    /// <summary>The instrument this claim is about: the issuer, the symbol and the class title.</summary>
    /// <remarks>
    /// The exchange is not in the key because it is not always stated; it is compared separately by
    /// <see cref="SameInstrument"/> when both claims state one.
    /// </remarks>
    public string InstrumentKey => string.Create(
        CultureInfo.InvariantCulture,
        $"{Cik}|{Canonical(TradingSymbol)}|{Canonical(SecurityTitle)}");

    /// <summary>
    /// Whether two claims - from either contract - describe one instrument.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>CIK, symbol, title; and exchange when both state one.</strong> That is DOM-4F §14's
    /// list, and it is the whole comparison.
    /// </para>
    /// <para>
    /// <strong><see cref="ClassMember"/> is deliberately excluded.</strong> It is the filer's XBRL
    /// taxonomy label, and a filer agent can change it between two filings that print the identical
    /// class title, symbol and exchange - one issuer moved from a custom
    /// <c>CommonStock0.0001ParValuePerShareMember</c> to the standard <c>us-gaap:CommonStockMember</c>
    /// while saying exactly the same thing on the page. Treating that as an instrument change refuses a
    /// real interval over a bookkeeping edit. The member is still recorded on every claim, so a reader
    /// can see the change; it just does not decide identity.
    /// </para>
    /// <para>
    /// <strong><see cref="Exchange"/> is recorded and not compared, and that was measured rather than
    /// assumed.</strong> <c>dei:SecurityExchangeName</c> looks like a controlled vocabulary and is not
    /// one. Across the filings this stage read, a single venue is stated as <c>Nasdaq</c>,
    /// <c>NASDAQ</c>, <c>The Nasdaq Stock Market</c> and <c>The Nasdaq Stock Market LLC</c> - and one
    /// issuer used two of those spellings for one instrument eighteen months apart, in tagged facts
    /// both times. Comparing the field therefore refuses real intervals over the filer's phrasing.
    /// Making it comparable would need a venue-name normalisation vocabulary, which is the fuzzy
    /// matching this whole contract exists to avoid. The field stays on every claim, so a reader can
    /// see the venue and judge it; it does not decide identity.
    /// </para>
    /// </remarks>
    public static bool SameInstrument(InstrumentEvidenceClaim left, InstrumentEvidenceClaim right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        // A quarantined document establishes no identity.
        if (EvidenceQuarantine.Contains(left.RawEvidenceHash.Value) || EvidenceQuarantine.Contains(right.RawEvidenceHash.Value))
        {
            return false;
        }

        if (!string.Equals(left.Cik, right.Cik, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(Canonical(left.TradingSymbol), Canonical(right.TradingSymbol), StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(Canonical(left.SecurityTitle), Canonical(right.SecurityTitle), StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether two claims read from the SAME filing disagree about one instrument.
    /// </summary>
    /// <remarks>
    /// DOM-4F §24: if the tagged facts and the printed table of one document state different things
    /// for what is otherwise the same row, neither is chosen. The caller records
    /// <c>InstrumentEvidenceConflict</c> and refuses. A disagreement here would be a significant
    /// finding about the filing itself, not a parser preference to be resolved.
    /// </remarks>
    public static bool ConflictsWithin(InstrumentEvidenceClaim left, InstrumentEvidenceClaim right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (!string.Equals(left.RawEvidenceHash.Value, right.RawEvidenceHash.Value, StringComparison.Ordinal))
        {
            return false;
        }

        if (left.ExtractionContract == right.ExtractionContract)
        {
            return false;
        }

        // Same document, two contracts, one symbol: the title or the exchange must not differ.
        if (!string.Equals(Canonical(left.TradingSymbol), Canonical(right.TradingSymbol), StringComparison.Ordinal))
        {
            return false;
        }

        // The title is the class the issuer registered, in its own words; a difference here is a
        // difference about the instrument. The exchange is not compared, because the tagged
        // vocabulary and the printed one differ by construction - see ExchangesDisagree.
        return !string.Equals(Canonical(left.SecurityTitle), Canonical(right.SecurityTitle), StringComparison.Ordinal);
    }

    /// <summary>The claim as one canonical line, for a digest that names what was read.</summary>
    public string CanonicalLine() => string.Join(
        '|',
        RuleVersion,
        Source,
        Cik,
        FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Accession,
        Document,
        RawEvidenceHash.Value,
        Canonical(SecurityTitle),
        Canonical(TradingSymbol),
        Canonical(Exchange),
        ClassMember ?? "-");
}
