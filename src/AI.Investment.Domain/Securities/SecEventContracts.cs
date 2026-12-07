using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace AI.Investment.Domain.Securities;

/// <summary>Where a statement came from and when it was public and held. Nothing unverified, quarantined or untimed is usable.</summary>
public sealed record SecEvidence(string Reference, string Sha256, bool DigestVerified, DateTime PublishedAtUtc, DateTime AvailableAtUtc)
{
    public const string Untrusted = "EvidenceUntrusted";
    public const string Untimed = "EvidenceUntimed";
    public const string NotYetKnowable = "NotYetKnowable";

    /// <summary>Null when usable at the cut-off; otherwise the refusal.</summary>
    public string? Refusal(DateTime cutoffUtc) =>
        !DigestVerified || !ListingStatusProjector.IsDigest(Sha256) || EvidenceQuarantine.Contains(Sha256) || string.IsNullOrWhiteSpace(Reference) ? Untrusted
        : PublishedAtUtc.Kind != DateTimeKind.Utc || AvailableAtUtc.Kind != DateTimeKind.Utc || PublishedAtUtc == default || AvailableAtUtc < PublishedAtUtc ? Untimed
        : AvailableAtUtc > cutoffUtc ? NotYetKnowable
        : null;
}

public enum CorporateActionKind
{
    /// <summary>Not established. Always a barrier.</summary>
    Unresolved = 0,
    MergerAnnounced = 1,
    MergerCompleted = 2,
    ShareCancellation = 3,
    Acquisition = 4,
    Disposition = 5,
    ForwardSplit = 6,
    ReverseSplit = 7,
    SpinOff = 8,
    ShareClassConversion = 9,
    MaterialRightsModification = 10,
    ChangeOfControl = 11,
    TickerChange = 12,
    VenueTransfer = 13,

    /// <summary>A bylaw, director or officer provision. The shares themselves are not touched.</summary>
    GovernanceAmendment = 14,

    /// <summary>The number of shares the company may issue changed. Outstanding shares are not touched.</summary>
    AuthorizedCapitalChange = 15,
}

public enum CorporateActionStage
{
    Unresolved = 0,
    Proposed = 1,
    Conditional = 2,
    Approved = 3,
    Completed = 4,
    Cancelled = 5,
}

/// <summary>What the issuer says happened to the shares of the exact class.</summary>
public enum InstrumentEffect
{
    Unresolved = 0,
    None = 1,
    QuantityOnly = 2,
    RightsChanged = 3,
    Extinguished = 4,
}

/// <summary>One event as an issuer states it.</summary>
/// <param name="ClassTitle">The class the statement names. Only a company-wide amendment that leaves the shares alone may omit it.</param>
/// <param name="IssuerStatement">The issuer's words. A Form 8-K item number routes a filing; it proves nothing.</param>
/// <param name="EffectiveDate">The stated effective date. Never taken from the filing date.</param>
/// <param name="ContinuitySha256">For a split: the held document in which the issuer states the same class continues.</param>
public sealed record CorporateActionStatement(
    SecurityId SecurityId, CorporateActionKind Kind, CorporateActionStage Stage, InstrumentEffect Effect, string? ClassTitle,
    string? IssuerStatement, DateOnly? EffectiveDate, SecEvidence Evidence, string? ContinuitySha256 = null);

public enum CorporateActionOutcome
{
    /// <summary>The event may have changed the security. The barrier stays.</summary>
    BarrierRetained = 0,

    /// <summary>The event is complete and left the exact class the same instrument. Says nothing about any other event.</summary>
    InstrumentUnchanged = 1,

    /// <summary>The exact class ceased to exist. No successor is bound.</summary>
    Terminated = 2,
}

public sealed record CorporateActionAssessment(CorporateActionOutcome Outcome, string Reason);

/// <summary>SEC-EVENT-AND-STATUS-CONTRACTS-1 §5-6: reads one stated corporate action. Pure; refuses by default.</summary>
public static class CorporateActionContract
{
    public const string ContractId = "corporate-action@1";

    /// <summary>Items whose effect on the shares is in the body of the 8-K, not in a charter exhibit.</summary>
    private static readonly FrozenSet<string> BodyItems = new[] { "1.01", "2.01", "3.01", "3.03", "5.01" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Items that cannot themselves change a share: results, officers, votes, nominations, disclosure, exhibits.</summary>
    private static readonly FrozenSet<string> InertItems = new[] { "2.02", "5.02", "5.07", "5.08", "7.01", "9.01" }.ToFrozenSet(StringComparer.Ordinal);

    public static CorporateActionAssessment Assess(CorporateActionStatement s, SecurityId security, string boundClassTitle, DateOnly asOf, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(s);
        var refusal =
            s.SecurityId != security ? "WrongSecurity"
            : s.Evidence.Refusal(cutoffUtc) is { } e ? e
            : string.IsNullOrWhiteSpace(s.IssuerStatement) ? "IssuerStatementMissing"
            : s.ClassTitle is null
                ? s.Effect == InstrumentEffect.None && s.Kind is (CorporateActionKind.GovernanceAmendment or CorporateActionKind.AuthorizedCapitalChange) ? null : "ExactClassNotBound"
            : !IdentityTitleEquivalence.Compare(s.ClassTitle, boundClassTitle).Equivalent ? "ExactClassNotBound"
            : null;

        refusal ??=
            s.Stage == CorporateActionStage.Cancelled ? "EventCancelled"
            : s.Stage != CorporateActionStage.Completed ? "EventNotCompleted"
            : s.EffectiveDate is null ? "EffectiveDateMissing"
            : s.EffectiveDate > asOf ? "NotYetEffective"
            : null;

        if (refusal is not null)
        {
            return new(CorporateActionOutcome.BarrierRetained, refusal);
        }

        return (s.Kind, s.Effect) switch
        {
            (CorporateActionKind.ShareCancellation, InstrumentEffect.Extinguished) => new(CorporateActionOutcome.Terminated, "ExactClassCancelled"),
            (CorporateActionKind.ForwardSplit or CorporateActionKind.ReverseSplit, InstrumentEffect.QuantityOnly) =>
                ListingStatusProjector.IsDigest(s.ContinuitySha256) && !EvidenceQuarantine.Contains(s.ContinuitySha256)
                    ? new(CorporateActionOutcome.InstrumentUnchanged, "SplitOfTheSameClass")
                    : new(CorporateActionOutcome.BarrierRetained, "ContinuityNotEstablished"),
            (CorporateActionKind.GovernanceAmendment or CorporateActionKind.AuthorizedCapitalChange or CorporateActionKind.Acquisition or CorporateActionKind.Disposition
                or CorporateActionKind.MergerCompleted or CorporateActionKind.ChangeOfControl or CorporateActionKind.VenueTransfer, InstrumentEffect.None) =>
                new(CorporateActionOutcome.InstrumentUnchanged, "ClassNotAffected"),
            (_, InstrumentEffect.RightsChanged) => new(CorporateActionOutcome.BarrierRetained, "RightsChanged"),
            _ => new(CorporateActionOutcome.BarrierRetained, "EffectNotResolved"),
        };
    }

    /// <summary>
    /// Whether the charter exhibits alone can explain a filing. Null when they can: the only open item is 5.03 and the
    /// filing's own document list names exactly the exhibits held. Any other open item needs the body of the 8-K.
    /// </summary>
    public static string? FilingRefusal(IReadOnlyCollection<string> items, IReadOnlyCollection<string> exhibitsListed, IReadOnlyCollection<string> exhibitsHeld)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items.Any(BodyItems.Contains) ? "FilingBodyNotHeld"
            : !items.Contains("5.03") || items.Any(i => i != "5.03" && !InertItems.Contains(i)) ? "ItemNotInterpreted"
            : exhibitsListed.Count == 0 || !exhibitsListed.ToHashSet(StringComparer.Ordinal).SetEquals(exhibitsHeld) ? "CharterExhibitsIncomplete"
            : null;
    }
}

/// <summary>
/// Reads the text of one charter or bylaw amendment. It recognises a closed list of amendments that leave outstanding shares
/// alone. Any wording that could split, reclassify, convert, exchange or cancel shares is unresolved.
/// </summary>
public static partial class CharterAmendmentReader
{
    public static (CorporateActionKind Kind, string Reason) Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var t = Space().Replace(text, " ");

        // Section 245 lets a board restate a certificate without amending it, and the certificate must say so.
        if (t.Contains("RESTATED CERTIFICATE OF INCORPORATION", StringComparison.Ordinal) && t.Contains("merely restates and integrates and does not further amend", StringComparison.Ordinal))
        {
            return (CorporateActionKind.GovernanceAmendment, "RestatementWithoutAmendment");
        }

        if (Blank().IsMatch(t)) { return (CorporateActionKind.Unresolved, "UnexecutedForm"); }
        if (ShareChange().Match(t) is { Success: true } m) { return (CorporateActionKind.Unresolved, "ShareChangeWording:" + m.Value.ToLowerInvariant()); }
        if (BylawAmendment().IsMatch(t)) { return (CorporateActionKind.GovernanceAmendment, "BylawAmendment"); }
        if (!CertificateAmendment().IsMatch(t)) { return (CorporateActionKind.Unresolved, "InstrumentNotRecognised"); }
        if (AuthorizedShares().IsMatch(t)) { return (CorporateActionKind.AuthorizedCapitalChange, "AuthorizedShares"); }
        return Governance().IsMatch(t) ? (CorporateActionKind.GovernanceAmendment, "DirectorOrOfficerProvision") : (CorporateActionKind.Unresolved, "ProvisionNotRecognised");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@"_{4,}|\[●\]|\bFORM OF (?:CERTIFICATE|AMENDMENT)")]
    private static partial Regex Blank();

    [GeneratedRegex(@"\b(?:reclassif\w*|reverse|split\w*|subdivi\w*|combin(?:ed|ation|ing)|cancel\w*|conver(?:t\w*|sion)|exchanged|exchange (?:of|for)|exchangeable|extinguish\w*|redeem\w*|redemption|merge[rd]?|dividend\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ShareChange();

    [GeneratedRegex(@"\b(?:AMENDE?MENT (?:NO\. ?\d+ )?TO (?:THE )?(?:(?:FIRST |SECOND |THIRD )?AMENDED AND RESTATED )?BY-?LAWS)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BylawAmendment();

    [GeneratedRegex(@"CERTIFICATE OF AMENDMENT (?:TO|OF) (?:THE )?(?:AMENDED AND )?(?:RESTATED )?CERTIFICATE OF INCORPORATION")]
    private static partial Regex CertificateAmendment();

    [GeneratedRegex(@"total number of shares of (?:stock of )?all classes .{0,60}shall have authority to issue", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizedShares();

    [GeneratedRegex(@"Removals and Resignations of Directors|a director or officer of this Corporation shall not be liable")]
    private static partial Regex Governance();
}

/// <summary>A Form 25 as filed.</summary>
/// <param name="Classes">Each class the form names, as printed.</param>
/// <param name="Provision">The paragraph of 17 CFR 240.12d2-2 relied on, such as "(b)" or "(a)(3)".</param>
/// <param name="FiledOn">The EDGAR filing date, which starts the rule's clock. Not the acceptance instant.</param>
/// <param name="Filer">The issuer or exchange the form is for, as printed.</param>
/// <param name="CertifiedBy">Who the form says certifies it.</param>
public sealed record Form25Filing(
    SecurityId SecurityId, IReadOnlyList<string> Classes, string Exchange, string Provision, DateOnly FiledOn, string Filer, string CertifiedBy, SecEvidence Evidence);

public enum Form25NoticeKind
{
    /// <summary>Unset. Leaves the filing unresolved.</summary>
    Unknown = 0,

    /// <summary>An amended Form 25. Both periods restart from it.</summary>
    Amendment = 1,
    Withdrawal = 2,

    /// <summary>A Commission postponement under paragraph (d)(3).</summary>
    Postponement = 3,

    /// <summary>A Commission proceeding under paragraph (d)(4). The class stays registered.</summary>
    Proceeding = 4,

    /// <summary>The Commission set an earlier deregistration date.</summary>
    ShorterDeregistration = 5,
}

/// <summary>An official notice about an earlier Form 25.</summary>
public sealed record Form25Notice(string Form25Reference, Form25NoticeKind Kind, DateOnly Date, SecEvidence Evidence);

/// <summary>An issuer's later Section 12(b) cover table: every exchange it names for the exact class. Empty means none.</summary>
public sealed record RegistrationCover(SecurityId SecurityId, DateOnly On, IReadOnlyList<string> Exchanges, SecEvidence Evidence);

public enum Form25Outcome
{
    /// <summary>The filing cannot be relied on.</summary>
    Refused = 0,

    /// <summary>The form is about another class. It says nothing about this one.</summary>
    OtherClass = 1,

    /// <summary>The ordinary date has not arrived.</summary>
    Pending = 2,

    /// <summary>The ordinary date has passed, but nothing held rules out a postponement.</summary>
    ScheduledUnconfirmed = 3,

    /// <summary>A later official cover no longer names the exchange, so the removal took effect by that cover's date.</summary>
    RemovedBy = 4,
}

/// <summary>
/// What one Form 25 establishes on one exchange. It never means the shares were cancelled, or cannot trade elsewhere.
/// <paramref name="ScheduledRemoval"/> and <paramref name="ScheduledDeregistration"/> are the rule's defaults, as calendar dates.
/// </summary>
public sealed record Form25Assessment(
    Form25Outcome Outcome, string Reason, DateOnly? ScheduledRemoval = null, DateOnly? ScheduledDeregistration = null, DateOnly? RemovedBy = null, DateOnly? DeregisteredBy = null,
    IReadOnlyList<string>? LaterExchanges = null);

/// <summary>
/// SEC-EVENT-AND-STATUS-CONTRACTS-1 §7: 17 CFR 240.12d2-2 as adopted in Release 34-52029 (effective 2005-08-22) and restated in
/// the current Form 25. Delisting is effective 10 days, and Section 12(b) deregistration 90 days, after filing. The Commission
/// postpones by written notice to the exchange and issuer, so a computed date alone never proves the removal happened.
/// </summary>
public static class Form25Contract
{
    public const string ContractId = "form-25@1";
    public const string ReleaseSha256 = "9e3d0372d18df4dd0463de24b0aaedf8baf5d3b97f84254833b92edf46494ba0";
    public const int RemovalDays = 10;
    public const int DeregistrationDays = 90;

    /// <summary>The first filing date the contract covers: exchanges had to comply with the rule from this date.</summary>
    public static readonly DateOnly CoveredFrom = new(2006, 4, 24);

    /// <summary>Printed exchange names that mean the same exchange. Only tells exchanges apart; never a MIC or a venue binding.</summary>
    private static readonly FrozenDictionary<string, string> Exchanges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["New York Stock Exchange"] = "nyse", ["New York Stock Exchange LLC"] = "nyse", ["NYSE"] = "nyse",
        ["NYSE American"] = "nyse-american",
        ["The Nasdaq Stock Market LLC"] = "nasdaq", ["Nasdaq Stock Market LLC"] = "nasdaq", ["Nasdaq"] = "nasdaq",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <param name="soleCommonClass">The issuer has one common class, so "Common Stock" with no par value can only mean that one. It selects a class; it is not an identity.</param>
    public static Form25Assessment Assess(
        Form25Filing filing, SecurityId security, string boundClassTitle, bool soleCommonClass, DateOnly asOf, DateTime cutoffUtc,
        IEnumerable<Form25Notice> notices, IEnumerable<RegistrationCover> covers)
    {
        ArgumentNullException.ThrowIfNull(filing);
        Form25Assessment Refuse(string reason) => new(Form25Outcome.Refused, reason);

        if (filing.SecurityId != security) { return Refuse("WrongSecurity"); }
        if (filing.Evidence.Refusal(cutoffUtc) is { } untrusted) { return Refuse(untrusted); }
        if (filing.FiledOn < CoveredFrom) { return Refuse("RuleVersionNotCovered"); }
        if (filing.Classes.Count == 0) { return Refuse("ClassMissing"); }
        if (!filing.Classes.Any(c => Covers(c, boundClassTitle, soleCommonClass)))
        {
            // An unreadable common-stock description might be this class, so only a clearly different one is set aside.
            return filing.Classes.Any(MayBeCommon) ? Refuse("ClassAmbiguous") : new(Form25Outcome.OtherClass, "OtherClass");
        }

        if (!string.Equals(filing.Filer, filing.CertifiedBy, StringComparison.OrdinalIgnoreCase)) { return Refuse("CertificationNamesAnotherParty"); }
        if (!Exchanges.TryGetValue(filing.Exchange, out var exchange)) { return Refuse("ExchangeNotRecognised"); }
        if (filing.Provision == "(a)(3)") { return Refuse("SuccessorSecurityException"); }
        if (filing.Provision is not ("(a)(1)" or "(a)(2)" or "(a)(4)" or "(b)" or "(c)")) { return Refuse("ProvisionNotRecognised"); }

        var about = notices.Where(n => n.Form25Reference == filing.Evidence.Reference && n.Evidence.Refusal(cutoffUtc) != SecEvidence.NotYetKnowable).ToList();
        if (about.Any(n => n.Evidence.Refusal(cutoffUtc) is not null || n.Kind == Form25NoticeKind.Unknown)) { return Refuse("NoticeUnresolved"); }
        if (about.Any(n => n.Kind == Form25NoticeKind.Withdrawal)) { return Refuse("Withdrawn"); }
        if (about.Any(n => n.Kind == Form25NoticeKind.Postponement)) { return Refuse("Postponed"); }

        var start = about.Where(n => n.Kind == Form25NoticeKind.Amendment).Select(n => n.Date).Append(filing.FiledOn).Max();
        var removal = start.AddDays(RemovalDays);
        var shorter = about.Where(n => n.Kind == Form25NoticeKind.ShorterDeregistration).Select(n => n.Date).Distinct().ToList();
        if (shorter.Count > 1) { return Refuse("NoticeUnresolved"); }
        DateOnly? deregistration = about.Any(n => n.Kind == Form25NoticeKind.Proceeding) ? null : shorter.Count == 1 ? shorter[0] : start.AddDays(DeregistrationDays);

        if (asOf < removal) { return new(Form25Outcome.Pending, "Pending", removal, deregistration); }

        var usable = covers.Where(c => c.SecurityId == security && c.On <= asOf && c.Evidence.Refusal(cutoffUtc) is null).OrderBy(c => c.On).ThenBy(c => c.Evidence.Sha256, StringComparer.Ordinal).ToList();
        if (usable.Any(c => c.On >= removal && c.Exchanges.Any(x => !Exchanges.ContainsKey(x)))) { return Refuse("ExchangeNotRecognised"); }

        // An issuer that had already dropped the exchange before filing shows nothing by leaving it out afterwards.
        var later = usable.Where(c => c.On >= removal).ToList();
        var baseline = usable.LastOrDefault(c => c.On < filing.FiledOn);
        if (later.Any(c => c.Exchanges.Any(x => Exchanges[x] == exchange))) { return Refuse("LaterCoverStillNamesExchange"); }
        if (later.Count == 0 || baseline is null || !baseline.Exchanges.Any(x => Exchanges.TryGetValue(x, out var before) && before == exchange))
        {
            return new(Form25Outcome.ScheduledUnconfirmed, "PostponementNotExcluded", removal, deregistration);
        }

        return new(Form25Outcome.RemovedBy, "LaterCoverOmitsExchange", removal, deregistration, later[0].On,
            later.Where(c => deregistration is not null && c.On >= deregistration).Select(c => (DateOnly?)c.On).FirstOrDefault(), later[0].Exchanges);
    }

    private static bool Covers(string printed, string bound, bool soleCommonClass) =>
        IdentityTitleEquivalence.Compare(printed, bound).Equivalent
        || (soleCommonClass && IcfTitleGrammar.Parse(printed) is { ClassLetter: null } p && IcfTitleGrammar.Parse(bound) is { ClassLetter: null } b
            && p.Rule != IcfTitleRule.Refused && p.Rule == b.Rule && (p.ParValue is null || b.ParValue is null || p.ParValue == b.ParValue));

    private static bool MayBeCommon(string printed) =>
        (printed.Contains("common", StringComparison.OrdinalIgnoreCase) || printed.Contains("ordinary", StringComparison.OrdinalIgnoreCase))
        && !printed.Contains("warrant", StringComparison.OrdinalIgnoreCase) && !printed.Contains("notes", StringComparison.OrdinalIgnoreCase);
}

public enum IssuerStatusBasis
{
    Unknown = 0,

    /// <summary>The issuer describes its own legal status, in the present tense, in a periodic report.</summary>
    SelfDescription = 1,

    /// <summary>The issuer says it does NOT have this status.</summary>
    ExplicitExclusion = 2,

    /// <summary>An SEC registration or election record: Form N-8A, or Form N-54A.</summary>
    RegistrationRecord = 3,

    /// <summary>The record that ends one: a deregistration order, or Form N-54C.</summary>
    RegistrationEnded = 4,
}

/// <summary>One statement about what kind of issuer this is. <paramref name="Wording"/> is quoted from the document.</summary>
public sealed record IssuerStatusStatement(IssuerStatus Status, IssuerStatusBasis Basis, string Form, string Wording, SecEvidence Evidence);

/// <summary>
/// SEC-EVENT-AND-STATUS-CONTRACTS-1 §9: turns statements into facts for the existing <see cref="IssuerStatusPolicy"/>, which is
/// unchanged and still passes only an operating company. A bank holding company is <see cref="IssuerStatus.Other"/>.
/// </summary>
/// <remarks>
/// Absence proves nothing. An operating company needs its own present-tense statement AND an explicit exclusion of every
/// restricted status. Ending a fund registration or BDC election leaves the status unknown; it never makes an operating company.
/// </remarks>
public static partial class IssuerStatusContract
{
    public const string ContractId = "issuer-status@1";

    private static readonly IssuerStatus[] Restricted =
        [IssuerStatus.Reit, IssuerStatus.Fund, IssuerStatus.BusinessDevelopmentCompany, IssuerStatus.DepositaryVehicle, IssuerStatus.Other];

    public static (IReadOnlyList<IssuerStatusFact> Facts, string Reason) Assess(IEnumerable<IssuerStatusStatement> statements, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(statements);
        var known = statements.Where(s => s.Evidence.Refusal(cutoffUtc) != SecEvidence.NotYetKnowable).OrderBy(s => s.Evidence.PublishedAtUtc).ThenBy(s => s.Evidence.Sha256, StringComparer.Ordinal).ToList();

        if (known.FirstOrDefault(s => s.Evidence.Refusal(cutoffUtc) is not null) is { } bad) { return ([], bad.Evidence.Refusal(cutoffUtc)!); }
        if (known.FirstOrDefault(s => !Affirms(s)) is not null) { return ([], "WordingDoesNotEstablishStatus"); }

        // A registration counts until a later record ends it.
        var ended = known.Where(s => s.Basis == IssuerStatusBasis.RegistrationEnded).ToList();
        var positive = known.Where(s => s.Basis is IssuerStatusBasis.SelfDescription or IssuerStatusBasis.RegistrationRecord
            && !ended.Any(x => x.Status == s.Status && x.Evidence.PublishedAtUtc > s.Evidence.PublishedAtUtc)).ToList();
        var restricted = positive.Where(s => s.Status != IssuerStatus.OperatingCompany).ToList();
        var excluded = known.Where(s => s.Basis == IssuerStatusBasis.ExplicitExclusion).Select(s => s.Status).ToHashSet();

        if (positive.Count == 0) { return ([], ended.Count > 0 ? "RegistrationEndedStatusUnknown" : "NotEvidenced"); }
        if (restricted.Count == 0 && !Restricted.All(excluded.Contains)) { return ([], "RestrictedStatusesNotExcluded"); }

        var facts = positive.Select(s => new IssuerStatusFact(s.Status, s.Evidence.PublishedAtUtc, s.Evidence.Sha256, true)).ToList();

        // An exclusion of a status that is also stated is a conflict, shown to the policy as one.
        return restricted.Any(s => excluded.Contains(s.Status))
            ? ([.. facts, .. facts.Select(f => f with { Status = IssuerStatus.Unknown })], "Conflicted")
            : (facts, positive.Select(s => s.Status).Distinct().Count() > 1 ? "Conflicted" : "Established");
    }

    private static bool Affirms(IssuerStatusStatement s)
    {
        var periodic = s.Form is "10-K" or "10-K/A" or "10-Q" or "10-Q/A";
        return s.Basis switch
        {
            IssuerStatusBasis.RegistrationRecord => (s.Status, s.Form) is (IssuerStatus.Fund, "N-8A") or (IssuerStatus.BusinessDevelopmentCompany, "N-54A"),
            IssuerStatusBasis.RegistrationEnded => (s.Status, s.Form) is (IssuerStatus.Fund, "N-8F ORDR") or (IssuerStatus.BusinessDevelopmentCompany, "N-54C"),
            IssuerStatusBasis.ExplicitExclusion => periodic && !Hedged().IsMatch(s.Wording) && Exclusion().IsMatch(s.Wording) && s.Status switch
            {
                IssuerStatus.Reit => "real estate investment trust",
                IssuerStatus.Fund => "investment company",
                IssuerStatus.BusinessDevelopmentCompany => "business development company",
                IssuerStatus.DepositaryVehicle => "depositary",
                IssuerStatus.Other => "bank holding company",
                _ => null,
            } is { } term && s.Wording.Contains(term, StringComparison.OrdinalIgnoreCase),
            IssuerStatusBasis.SelfDescription => periodic && !Hedged().IsMatch(s.Wording) && !Exclusion().IsMatch(s.Wording) && s.Status switch
            {
                IssuerStatus.Reit => ReitWording().IsMatch(s.Wording),
                IssuerStatus.Other => BankWording().IsMatch(s.Wording),
                IssuerStatus.OperatingCompany => OperatingWording().IsMatch(s.Wording),
                _ => false,
            },
            _ => false,
        };
    }

    [GeneratedRegex(@"\b(?:if|may|might|could|would|were|intends?|believes?|deemed|no longer|formerly|previously)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Hedged();

    [GeneratedRegex(@"\b(?:is|are|am) not\b", RegexOptions.IgnoreCase)]
    private static partial Regex Exclusion();

    [GeneratedRegex(@"^The Company has qualified, and expects to qualify in the current fiscal year, as a real estate investment trust\b|^(?:The Company has|We have) elected to be taxed as a real estate investment trust\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReitWording();

    [GeneratedRegex(@"^(?:As a bank holding company, we are subject to|The Company is a (?:registered )?bank holding company\b|We are a (?:registered )?bank holding company\b)", RegexOptions.IgnoreCase)]
    private static partial Regex BankWording();

    [GeneratedRegex(@"^(?:The Company is|We are) an operating company\b", RegexOptions.IgnoreCase)]
    private static partial Regex OperatingWording();
}
