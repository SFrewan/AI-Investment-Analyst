using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AI.Investment.Domain.Securities;

/// <summary>Which rule of the closed grammar <c>icf-title-rule@1</c> a raw 12(b) title matched.</summary>
public enum IcfTitleRule
{
    /// <summary>ICF-X: anything outside the grammar. Never a structure.</summary>
    Refused = 0,

    /// <summary>ICF-T1@1 "Common Stock".</summary>
    CommonStock = 1,

    /// <summary>ICF-T2@1 "Common Shares".</summary>
    CommonShares = 2,
}

/// <summary>The parse of one raw title: rule, optional class letter, optional exact par value (USD), refusal reason.</summary>
public sealed record IcfTitleParse(IcfTitleRule Rule, char? ClassLetter, decimal? ParValue, string? ParForm, string? RefusalReason);

/// <summary>
/// INSTRUMENT-CLASS-FOUNDATION (D-ICF-1): the closed, anchored title grammar <c>icf-title-rule@1</c>. Only whitespace is
/// normalised; keywords compare case-insensitively; the class letter is one upper-case A-Z. No substring search, no fuzzy
/// match, no abbreviation expansion, no score.
/// </summary>
public static partial class IcfTitleGrammar
{
    public const string RuleSetId = "icf-title-rule@1";
    public const string AttachedRights = "AttachedRightsRequiresReview";
    public const string Unrecognised = "UnrecognisedTitleWording";

    private const string Num = @"[0-9]*\.?[0-9]+";

    [GeneratedRegex(
        @"^(?:(?i:class) (?<L>[A-Z]) )?(?<B>(?i:common stock)|(?i:common shares))"
        + @"(?:(?<P1>, (?i:par value) \$(?<N1>" + Num + @")(?: (?i:per share))?)"
        + @"|(?<P2>, \$(?<N2>" + Num + @") (?i:par value)(?: (?i:per share))?)"
        + @"|(?<P3> \$(?<N3>" + Num + @") (?i:par value))"
        + @"|(?<P4> \((?i:par value) \$(?<N4>" + Num + @")\)))?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    /// <summary>The only permitted formatting normalisation: collapse Unicode whitespace runs to one space and trim.</summary>
    public static string Prepare(string raw) => Whitespace().Replace(raw ?? string.Empty, " ").Trim();

    public static IcfTitleParse Parse(string raw)
    {
        var t = Prepare(raw);
        var m = Title().Match(t);

        if (!m.Success)
        {
            return new(IcfTitleRule.Refused, null, null, null,
                t.Contains("rights", StringComparison.OrdinalIgnoreCase) ? AttachedRights : Unrecognised);
        }

        var rule = m.Groups["B"].Value.EndsWith("stock", StringComparison.OrdinalIgnoreCase) ? IcfTitleRule.CommonStock : IcfTitleRule.CommonShares;
        char? letter = m.Groups["L"].Success ? m.Groups["L"].Value[0] : null;
        decimal? par = null;
        string? form = null;

        for (var i = 1; i <= 4; i++)
        {
            if (m.Groups["N" + i.ToString(CultureInfo.InvariantCulture)] is { Success: true } n)
            {
                par = Normalise(decimal.Parse(n.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
                form = "P" + i.ToString(CultureInfo.InvariantCulture);
            }
        }

        return new(rule, letter, par, form, null);
    }

    /// <summary>Exact decimal without trailing zeros (0.10 == 0.1, rendered "0.1").</summary>
    public static decimal Normalise(decimal d) => d / 1.0000000000000000000000000000m;
}

/// <summary>
/// One persisted, issuer-stated, interval-bounded identifier of the security (D-ICF-8). Only these bind evidence.
/// <paramref name="RouteApproved"/> is false for the rejected undated sample400 route.
/// </summary>
public sealed record IcfBoundIdentifier(string Ticker, DateOnly ValidFrom, DateOnly? ValidTo, bool RouteApproved)
{
    public bool Covers(DateOnly d) => d >= ValidFrom && (ValidTo is null || d <= ValidTo);
}

/// <summary>
/// One 12(b) cover-page fact (already selected for the issuer by the caller; the CIK stays on Company): trading symbol, raw title, the SEC acceptance instant (null when only the filing
/// date is held), filing date, accession, evidence digest, whether the object re-hashed to it, and how many classes in the
/// same document carry the symbol.
/// </summary>
public sealed record IcfTitleFact(
    string TradingSymbol, string RawTitle, DateTime? AcceptedAtUtc, DateOnly FilingDate, string Accession,
    string EvidenceSha256, bool DigestVerified, int ClassesCarryingSymbol);

/// <summary>An issuer-stated status assertion (C8), e.g. a REIT election, with its acceptance instant and digest.</summary>
public sealed record IcfIssuerStatement(IssuerStatus Status, DateTime AcceptedAtUtc, string EvidenceSha256, bool DigestVerified);

/// <summary>A held cover-page document of the issuer that the extraction contract refused as internally conflicted.</summary>
public sealed record IcfDocumentRefusal(DateTime? AcceptedAtUtc, DateOnly FilingDate, string Accession, string EvidenceSha256);

/// <summary>Everything one decision reads. Nothing is fetched.</summary>
public sealed record IcfInput(
    Guid SecurityId, IReadOnlyList<IcfBoundIdentifier> Identifiers, IReadOnlyList<IcfTitleFact> Facts,
    IReadOnlyList<IcfIssuerStatement> IssuerStatements, bool SupportingSourceDisagrees, DateTime CutoffUtc,
    IReadOnlyList<IcfDocumentRefusal>? ConflictedDocuments = null);

/// <summary>
/// One <c>instrument-classification@1</c> record. <see cref="PersistedClass"/> is the only value an exporter may apply;
/// <see cref="IssuerStatus"/> stays Unknown (no approved status source), so the independent issuer-status gate keeps every
/// security NotEvaluable even when the structure is CommonEquity.
/// </summary>
public sealed record IcfDecision(
    Guid SecurityId, InstrumentClass StructureCandidate, char? ClassLetter, decimal? ParValue, IssuerStatus IssuerStatus,
    InstrumentClass PersistedClass, string Reason, bool TitleFormattingDrift, string? DecidingAccession, string? DecidingEvidenceSha256,
    DateTime? DecidingAcceptedAtUtc, int AdmissibleFacts, int InIntervalFacts)
{
    /// <summary>The canonical line of this record (fixed order, invariant formats) - the unit of the declaration digest.</summary>
    public string CanonicalLine() => string.Join('|',
        SecurityId.ToString("D"), StructureCandidate, ClassLetter?.ToString() ?? "-", ParValue?.ToString(CultureInfo.InvariantCulture) ?? "-",
        IssuerStatus, PersistedClass, Reason, TitleFormattingDrift ? "drift" : "-", DecidingAccession ?? "-", DecidingEvidenceSha256 ?? "-",
        DecidingAcceptedAtUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "-",
        AdmissibleFacts.ToString(CultureInfo.InvariantCulture), InIntervalFacts.ToString(CultureInfo.InvariantCulture));
}

/// <summary>
/// INSTRUMENT-CLASS-FOUNDATION: the pure, deterministic classification decision (decision-close §3, as amended by the
/// owner ratification). No LLM, no fuzzy match, no ticker-name or CIK-only inference, no network. Every path that is not
/// a clean CommonEquity structure ends Unknown with an explicit reason.
/// </summary>
public static class InstrumentClassificationEngine
{
    public const string Schema = "instrument-classification@1";

    // Reasons (stable strings).
    public const string BindingRouteNotApproved = "BindingRouteNotApproved";
    public const string NoInIntervalEvidence = "NoInIntervalEvidence";
    public const string InsufficientlyTimestampedEvidence = "InsufficientlyTimestampedEvidence";
    public const string EvidenceDigestMismatch = "EvidenceDigestMismatch";
    public const string AmbiguousSymbolInDocument = "AmbiguousSymbolInDocument";
    public const string ClassDesignationConflict = "ClassDesignationConflict";
    public const string ParValueConflict = "ParValueConflict";
    public const string BaseTermConflict = "BaseTermConflict";
    public const string SupportingSourceDisagreement = "SupportingSourceDisagreement";
    public const string IssuerStatusUnresolved = "IssuerStatusUnresolved";
    public const string CoverPageEvidenceConflicted = "CoverPageEvidenceConflicted";
    public const string StructureCommonEquity = "StructureCommonEquityIssuerStatusNotEvidenced";

    public static IcfDecision Decide(IcfInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        IcfDecision Unknown(string reason, int admissible = 0, int inInterval = 0) =>
            new(input.SecurityId, InstrumentClass.Unknown, null, null, IssuerStatus.Unknown, InstrumentClass.Unknown, reason, false, null, null, null, admissible, inInterval);

        var approved = input.Identifiers.Where(i => i.RouteApproved).ToList();

        if (approved.Count == 0)
        {
            return Unknown(BindingRouteNotApproved);
        }

        // Binding: the fact's own symbol must equal a persisted issuer-stated ticker of THIS security (ordinal).
        var bound = input.Facts
            .Where(f => approved.Any(i => string.Equals(i.Ticker, f.TradingSymbol, StringComparison.Ordinal)))
            .ToList();

        // Cut-off admissibility (D-ICF-1 amended, D-ICF-4): only facts with a held acceptance instant at or before the
        // cut-off exist for this decision. A later fact can neither accept nor refuse; a date-only fact is never used.
        var timed = bound.Where(f => f.AcceptedAtUtc is { } a && a <= input.CutoffUtc).ToList();
        bool InInterval(IcfTitleFact f) => approved.Any(i => string.Equals(i.Ticker, f.TradingSymbol, StringComparison.Ordinal) && i.Covers(f.FilingDate));
        var dateOnlyInInterval = bound.Count(f => f.AcceptedAtUtc is null && f.FilingDate <= DateOnly.FromDateTime(input.CutoffUtc) && InInterval(f));

        // Facts that may REFUSE: the timed ones, plus date-only facts whose filing date is at least two days before the
        // cut-off date (an SEC filing date is an Eastern date, so such a fact was certainly public by the cut-off). They
        // can refuse; they can never decide.
        var cutoffDate = DateOnly.FromDateTime(input.CutoffUtc);
        var refusing = timed.Concat(bound.Where(f => f.AcceptedAtUtc is null && f.FilingDate.AddDays(2) <= cutoffDate)).ToList();

        if (refusing.Any(f => !f.DigestVerified || EvidenceQuarantine.Contains(f.EvidenceSha256)))
        {
            return Unknown(EvidenceDigestMismatch, timed.Count);
        }

        if (refusing.Any(f => f.ClassesCarryingSymbol != 1))
        {
            return Unknown(AmbiguousSymbolInDocument, timed.Count);
        }

        var inInterval = timed.Where(InInterval).ToList();

        if (inInterval.Count == 0)
        {
            return Unknown(dateOnlyInInterval > 0 ? InsufficientlyTimestampedEvidence : NoInIntervalEvidence, timed.Count);
        }

        // An admissible issuer document whose tagged facts and printed table disagree is evidence the class cannot be read
        // cleanly: it refuses (never decides). Same admissibility as any refusing fact.
        if ((input.ConflictedDocuments ?? []).Any(d => (d.AcceptedAtUtc is { } a && a <= input.CutoffUtc) || (d.AcceptedAtUtc is null && d.FilingDate.AddDays(2) <= cutoffDate)))
        {
            return Unknown(CoverPageEvidenceConflicted, timed.Count, inInterval.Count);
        }

        // C1-C4 over every admissible bound fact, in or out of the interval.
        var parsed = refusing.Select(f => (Fact: f, Parse: IcfTitleGrammar.Parse(f.RawTitle))).ToList();

        if (parsed.FirstOrDefault(p => p.Parse.Rule == IcfTitleRule.Refused) is { Fact: not null } refused)
        {
            return Unknown(refused.Parse.RefusalReason!, timed.Count, inInterval.Count);
        }

        if (parsed.Select(p => p.Parse.ClassLetter).Distinct().Count() > 1)
        {
            return Unknown(ClassDesignationConflict, timed.Count, inInterval.Count);
        }

        if (parsed.Where(p => p.Parse.ParValue is not null).Select(p => p.Parse.ParValue).Distinct().Count() > 1)
        {
            return Unknown(ParValueConflict, timed.Count, inInterval.Count);
        }

        if (parsed.Select(p => p.Parse.Rule).Distinct().Count() > 1)
        {
            return Unknown(BaseTermConflict, timed.Count, inInterval.Count);
        }

        if (input.SupportingSourceDisagrees)
        {
            return Unknown(SupportingSourceDisagreement, timed.Count, inInterval.Count);
        }

        // C8: an admissible issuer statement of a status the enum treats separately (e.g. a REIT election) leaves the class
        // unresolved; an unverified statement refuses too. Statements after the cut-off are not admissible.
        if (input.IssuerStatements.Any(s => s.AcceptedAtUtc <= input.CutoffUtc && (!s.DigestVerified || EvidenceQuarantine.Contains(s.EvidenceSha256) || s.Status != IssuerStatus.OperatingCompany)))
        {
            return Unknown(IssuerStatusUnresolved, timed.Count, inInterval.Count);
        }

        // C5: formatting-only drift (P-form variants, keyword case, stated vs absent par) is harmless and recorded.
        var drift = parsed.Select(p => (p.Parse.ParForm ?? "-") + "|" + IcfTitleGrammar.Prepare(p.Fact.RawTitle)).Distinct(StringComparer.Ordinal).Count() > 1;
        var deciding = inInterval.OrderByDescending(f => f.AcceptedAtUtc).ThenBy(f => f.Accession, StringComparer.Ordinal).ThenBy(f => f.EvidenceSha256, StringComparer.Ordinal).First();
        var letter = parsed[0].Parse.ClassLetter;
        var par = parsed.Select(p => p.Parse.ParValue).FirstOrDefault(v => v is not null);

        // D-ICF-7A Option B: the structure is persisted; issuer status stays Unknown and is judged by its own gate.
        return new(input.SecurityId, InstrumentClass.CommonEquity, letter, par, IssuerStatus.Unknown, InstrumentClass.CommonEquity,
            StructureCommonEquity, drift, deciding.Accession, deciding.EvidenceSha256, deciding.AcceptedAtUtc, timed.Count, inInterval.Count);
    }

    /// <summary>
    /// The declaration digest: SHA-256 over the schema, rule set, cut-off and every record's canonical line in SecurityId
    /// order. Order-independent in its input; any change to any record changes it.
    /// </summary>
    public static string DeclarationDigest(DateTime cutoffUtc, IEnumerable<IcfDecision> decisions) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        [
            "schema|" + Schema, "rules|" + IcfTitleGrammar.RuleSetId, "cutoff|" + cutoffUtc.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture),
            .. decisions.OrderBy(d => d.SecurityId).Select(d => d.CanonicalLine()),
        ])))).ToLowerInvariant();

    /// <summary>The bounded source string recorded with a persisted class: rule set + declaration digest prefix (≤ 120).</summary>
    public static string SourceTag(string declarationDigest) => "icf@1|" + IcfTitleGrammar.RuleSetId + "|decl:" + declarationDigest;
}
