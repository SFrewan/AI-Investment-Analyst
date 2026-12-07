using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Evidence;

/// <summary>Whether a later claim names the anchored instrument although its title is formatted differently, and why.</summary>
public sealed record InstrumentTitleIdentityResult(bool Accepted, string Reason, IdentityTitleComparison Titles);

/// <summary>
/// SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §4: <see cref="InstrumentEvidenceClaim.SameInstrument"/> with
/// <see cref="IdentityTitleEquivalence"/> in place of the exact title, plus two checks the exact rule does not need: the same
/// XBRL class member, and no corporate action after the anchored interval. An accepted claim is a fact about its own filing
/// date; it never makes or extends an interval.
/// </summary>
public static class InstrumentTitleIdentityRule
{
    public const string RuleId = "instrument-title-identity@1";

    public const string Accepted = "SameInstrumentTitleEquivalent";
    public const string EvidenceQuarantined = "EvidenceQuarantined";
    public const string IssuerDiffers = "IssuerDiffers";
    public const string SymbolDiffers = "SymbolDiffers";
    public const string ClassMemberDiffers = "ClassMemberDiffers";
    public const string CorporateActionUnknown = "CorporateActionRecordMissing";
    public const string CorporateActionAmbiguity = "CorporateActionAmbiguity";

    /// <param name="anchor">A claim inside the persisted identifier interval.</param>
    /// <param name="later">The claim being assessed.</param>
    /// <param name="anchoredThrough">The last day of the persisted interval. Actions up to it are already resolved to the security.</param>
    /// <param name="corporateActions">The security's held corporate-action dates, or null when no record is held.</param>
    public static InstrumentTitleIdentityResult Assess(
        InstrumentEvidenceClaim anchor, InstrumentEvidenceClaim later, DateOnly anchoredThrough, IReadOnlyCollection<DateOnly>? corporateActions)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(later);
        var titles = IdentityTitleEquivalence.Compare(anchor.SecurityTitle, later.SecurityTitle);

        var refusal =
            EvidenceQuarantine.Contains(anchor.RawEvidenceHash.Value) || EvidenceQuarantine.Contains(later.RawEvidenceHash.Value) ? EvidenceQuarantined
            : !string.Equals(anchor.Cik, later.Cik, StringComparison.Ordinal) ? IssuerDiffers
            : !string.Equals(InstrumentEvidenceClaim.Canonical(anchor.TradingSymbol), InstrumentEvidenceClaim.Canonical(later.TradingSymbol), StringComparison.Ordinal) ? SymbolDiffers
            : !titles.Equivalent ? titles.Reason
            : !string.Equals(anchor.ClassMember, later.ClassMember, StringComparison.Ordinal) ? ClassMemberDiffers
            : corporateActions is null ? CorporateActionUnknown
            : corporateActions.Any(d => d > anchoredThrough && d <= later.FilingDate) ? CorporateActionAmbiguity
            : null;

        return new(refusal is null, refusal ?? Accepted, titles);
    }
}