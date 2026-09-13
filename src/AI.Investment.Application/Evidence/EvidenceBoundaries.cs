using System.Globalization;
using System.Text;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Application.Evidence;

// ------------------------------------------------------------------------------------------------
// Security binding
// ------------------------------------------------------------------------------------------------

/// <summary>A security a registered-class statement might bind to, as the caller holds it.</summary>
/// <remarks>
/// <strong>There is no symbol on this type, deliberately.</strong> A binding rule that cannot see a ticker
/// cannot bind by one. The class title is the discriminator F6v names; <see cref="RecordedClassTitle"/> is
/// null where no class is recorded for the security, which today is everywhere - <c>Security</c> holds no
/// class attribute - so the honest result of binding held evidence is unresolved.
/// </remarks>
/// <param name="SecurityId">The security's surrogate identity.</param>
/// <param name="CompanyId">Its issuer.</param>
/// <param name="RecordedClassTitle">The class title recorded for this security, when one is.</param>
/// <param name="IdentifierAssertionResolvedAtStatementDate">
/// Whether a point-in-time resolution under a named identifier assertion resolved to this security at the
/// statement's date. Supplied by the caller from the existing resolver; never inferred here.
/// </param>
public sealed record SecurityBindingCandidate(
    SecurityId SecurityId,
    CompanyId CompanyId,
    string? RecordedClassTitle,
    bool IdentifierAssertionResolvedAtStatementDate);

/// <summary>Why a statement did not bind to a security. Exactly one reason.</summary>
public enum SecurityBindingFailure
{
    /// <summary>Not a failure.</summary>
    None = 0,

    /// <summary>The company did not bind, so no security of it can.</summary>
    CompanyUnresolved = 1,

    /// <summary>No security of that company is held.</summary>
    NoCandidateSecurity = 2,

    /// <summary>No candidate has a recorded class title to compare the statement's title with.</summary>
    NoRecordedClass = 3,

    /// <summary>No candidate resolved under a named identifier assertion at the statement date.</summary>
    NoResolvedIdentifierAssertion = 4,

    /// <summary>Candidates exist, but none records the statement's class.</summary>
    NoMatchingClass = 5,
}

/// <summary>Exactly one security, none with a reason, or several - never a best guess.</summary>
public sealed record SecurityBindingResult
{
    private SecurityBindingResult(SecurityId? securityId, SecurityBindingFailure failure, IReadOnlyList<SecurityId> ambiguous)
    {
        SecurityId = securityId;
        Failure = failure;
        AmbiguousCandidates = ambiguous;
    }

    public SecurityId? SecurityId { get; }

    public SecurityBindingFailure Failure { get; }

    public IReadOnlyList<SecurityId> AmbiguousCandidates { get; }

    public bool IsResolved => SecurityId is not null;

    public bool IsAmbiguous => AmbiguousCandidates.Count > 1;

    internal static SecurityBindingResult Resolved(SecurityId id) => new(id, SecurityBindingFailure.None, []);

    internal static SecurityBindingResult Unresolved(SecurityBindingFailure failure) => new(null, failure, []);

    internal static SecurityBindingResult Ambiguous(IReadOnlyList<SecurityId> ids) => new(null, SecurityBindingFailure.None, ids);
}

/// <summary>
/// Binds one registered-class statement to one security, by company, identifier resolution and class title.
/// </summary>
/// <remarks>
/// <para>
/// <strong>F6v §6.1, all four conditions.</strong> The company is bound; a candidate security of that
/// company resolved under a named identifier assertion at the statement date; its recorded class title
/// equals the statement's title; and exactly one candidate satisfies all three.
/// </para>
/// <para>
/// <strong>The symbol is never read.</strong> <see cref="RegisteredClassStatement.TradingSymbol"/> takes
/// no part in the comparison. Two statements naming <c>SHPW</c> and <c>SHPWW</c> bind - when they bind at
/// all - to two securities because their titles differ, and would bind the same way if the symbols were
/// swapped, recycled or absent.
/// </para>
/// <para><strong>It creates nothing.</strong> An unbound statement stays unbound.</para>
/// </remarks>
public static class SecurityBindingRule
{
    public static SecurityBindingResult Bind(
        CompanyLinkResult company,
        RegisteredClassStatement statement,
        IEnumerable<SecurityBindingCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(company);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(candidates);

        if (!company.IsResolved)
        {
            return SecurityBindingResult.Unresolved(SecurityBindingFailure.CompanyUnresolved);
        }

        var ofCompany = candidates.Where(c => c.CompanyId == company.CompanyId).ToList();

        if (ofCompany.Count == 0)
        {
            return SecurityBindingResult.Unresolved(SecurityBindingFailure.NoCandidateSecurity);
        }

        var resolved = ofCompany.Where(c => c.IdentifierAssertionResolvedAtStatementDate).ToList();

        if (resolved.Count == 0)
        {
            return SecurityBindingResult.Unresolved(SecurityBindingFailure.NoResolvedIdentifierAssertion);
        }

        var withClass = resolved.Where(c => !string.IsNullOrWhiteSpace(c.RecordedClassTitle)).ToList();

        if (withClass.Count == 0)
        {
            return SecurityBindingResult.Unresolved(SecurityBindingFailure.NoRecordedClass);
        }

        var title = TitleKey(statement.Title);

        var matches = withClass
            .Where(c => string.Equals(TitleKey(c.RecordedClassTitle!), title, StringComparison.Ordinal))
            .Select(c => c.SecurityId)
            .Distinct()
            .ToList();

        return matches.Count switch
        {
            0 => SecurityBindingResult.Unresolved(SecurityBindingFailure.NoMatchingClass),
            1 => SecurityBindingResult.Resolved(matches[0]),
            _ => SecurityBindingResult.Ambiguous(matches.AsReadOnly()),
        };
    }

    private static string TitleKey(string title) => CanonicalValue.Normalise(title).ToUpperInvariant();
}

// ------------------------------------------------------------------------------------------------
// Listing event boundary
// ------------------------------------------------------------------------------------------------

/// <summary>What a proposed listing event rests on. Only three members describe a status transition.</summary>
public enum ListingEvidenceBasis
{
    /// <summary>Unset.</summary>
    Unknown = 0,

    /// <summary>A stated admission to trading on a named venue. Transition basis for Listed.</summary>
    VenueAdmissionStatement = 1,

    /// <summary>A stated trading halt with the listing intact. Transition basis for Suspended.</summary>
    VenueTradingHaltStatement = 2,

    /// <summary>A stated removal from a named venue with a stated removal date. Transition basis for Removed.</summary>
    VenueRemovalStatement = 3,

    /// <summary>A listing-standard deficiency notice. Evidence only.</summary>
    ListingDelinquencyNotice = 4,

    /// <summary>A conditional future delisting consequence. Evidence only.</summary>
    ConditionalDelistingConsequence = 5,

    /// <summary>A statement that a notice has no immediate effect on the listing. Evidence only.</summary>
    NoImmediateEffectOnListing = 6,

    /// <summary>Removal initiated (Form 25, suspended from listing) without a removal effective date. Evidence only.</summary>
    ListingRemovalInitiated = 7,

    /// <summary>The issuer ceased operations. A business fact; never a listing fact.</summary>
    CessationOfOperations = 8,

    /// <summary>The issuer filed a bankruptcy petition. A legal fact; never a listing fact.</summary>
    BankruptcyPetition = 9,
}

/// <summary>Why a listing-event candidate was refused. Every applicable reason is reported.</summary>
public enum ListingEventRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>No bound security.</summary>
    MissingSecurityId = 1,

    /// <summary>No bound venue. Venue mapping is not sealed, so this is the state of every held statement.</summary>
    MissingVenueId = 2,

    /// <summary>No status, or Unknown.</summary>
    MissingStatus = 3,

    /// <summary>The basis does not describe a status transition at all.</summary>
    NotAStatusTransition = 4,

    /// <summary>The basis describes a transition to a different status than the one proposed.</summary>
    BasisDoesNotMatchStatus = 5,

    /// <summary>No effective date stated by the source.</summary>
    MissingStatedEffectiveDate = 6,

    /// <summary>The source is not primary.</summary>
    NotAuthoritative = 7,

    /// <summary>No archived evidence bytes behind the statement.</summary>
    MissingEvidenceContentHash = 8,
}

/// <summary>A proposed listing event, before any record exists.</summary>
public sealed record ListingEventCandidate(
    SecurityId? SecurityId,
    VenueId? VenueId,
    ListingStatus ProposedStatus,
    DateOnly? StatedEffectiveDate,
    ListingEvidenceBasis Basis,
    SourceAuthority Authority,
    ContentHash? EvidenceContentHash);

/// <summary>Accepted as a candidate, or refused with every reason.</summary>
public sealed record ListingEventCandidateVerdict(bool IsAccepted, IReadOnlyList<ListingEventRefusal> Refusals);

/// <summary>
/// The F6v §8 boundary: what must be true before a <c>ListingEvent</c> may ever be recorded.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A validator, not a writer.</strong> An accepted candidate is still not a listing event; this
/// stage records none, and nothing here calls <c>ListingEvent.Record</c>.
/// </para>
/// <para>
/// <strong>Evidence-only bases are refused whatever else is supplied.</strong> A delinquency notice, a
/// conditional delisting consequence, a "no immediate effect" statement, a removal initiated without a
/// removal date, a cessation of operations and a bankruptcy petition are refused as
/// <see cref="ListingEventRefusal.NotAStatusTransition"/> even with a security, a venue and a date: the
/// statement does not say the listing's status changed.
/// </para>
/// </remarks>
public static class ListingEventCandidateRule
{
    public static ListingEventCandidateVerdict Validate(ListingEventCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var refusals = new List<ListingEventRefusal>();

        if (candidate.SecurityId is null || candidate.SecurityId.Value.Value == Guid.Empty)
        {
            refusals.Add(ListingEventRefusal.MissingSecurityId);
        }

        if (candidate.VenueId is null)
        {
            refusals.Add(ListingEventRefusal.MissingVenueId);
        }

        if (candidate.ProposedStatus == ListingStatus.Unknown)
        {
            refusals.Add(ListingEventRefusal.MissingStatus);
        }

        var transitionStatus = TransitionStatusOf(candidate.Basis);

        if (transitionStatus is null)
        {
            refusals.Add(ListingEventRefusal.NotAStatusTransition);
        }
        else if (candidate.ProposedStatus != ListingStatus.Unknown && transitionStatus != candidate.ProposedStatus)
        {
            refusals.Add(ListingEventRefusal.BasisDoesNotMatchStatus);
        }

        if (candidate.StatedEffectiveDate is null)
        {
            refusals.Add(ListingEventRefusal.MissingStatedEffectiveDate);
        }

        if (candidate.Authority != SourceAuthority.Primary)
        {
            refusals.Add(ListingEventRefusal.NotAuthoritative);
        }

        if (candidate.EvidenceContentHash is null)
        {
            refusals.Add(ListingEventRefusal.MissingEvidenceContentHash);
        }

        return new ListingEventCandidateVerdict(refusals.Count == 0, refusals.AsReadOnly());
    }

    /// <summary>The listing basis a parsed statement classification can ever supply. Never a transition.</summary>
    public static ListingEvidenceBasis BasisOf(StatementClassification classification) => classification switch
    {
        StatementClassification.CessationOfOperations => ListingEvidenceBasis.CessationOfOperations,
        StatementClassification.BankruptcyPetition => ListingEvidenceBasis.BankruptcyPetition,
        StatementClassification.ListingDelinquencyNotice => ListingEvidenceBasis.ListingDelinquencyNotice,
        StatementClassification.ConditionalDelistingConsequence => ListingEvidenceBasis.ConditionalDelistingConsequence,
        StatementClassification.NoImmediateEffectOnListing => ListingEvidenceBasis.NoImmediateEffectOnListing,
        StatementClassification.ListingRemovalInitiated => ListingEvidenceBasis.ListingRemovalInitiated,
        _ => ListingEvidenceBasis.Unknown,
    };

    private static ListingStatus? TransitionStatusOf(ListingEvidenceBasis basis) => basis switch
    {
        ListingEvidenceBasis.VenueAdmissionStatement => ListingStatus.Listed,
        ListingEvidenceBasis.VenueTradingHaltStatement => ListingStatus.Suspended,
        ListingEvidenceBasis.VenueRemovalStatement => ListingStatus.Removed,
        _ => null,
    };
}

// ------------------------------------------------------------------------------------------------
// Corporate action boundary
// ------------------------------------------------------------------------------------------------

/// <summary>The closed set of security-level action types F6v names. Issuer events are not members.</summary>
/// <remarks>
/// Bankruptcy, cessation of operations, delinquency and symbol change are absent on purpose: the first
/// three are about the issuer or a venue, and a symbol change is an identifier event.
/// </remarks>
public enum CorporateActionType
{
    /// <summary>Unset. Refused.</summary>
    Unknown = 0,

    /// <summary>A forward split.</summary>
    Split = 1,

    /// <summary>A reverse split.</summary>
    ReverseSplit = 2,

    /// <summary>A cash distribution, including a special dividend.</summary>
    CashDistribution = 3,

    /// <summary>A stock distribution.</summary>
    StockDistribution = 4,

    /// <summary>A spin-off.</summary>
    SpinOff = 5,

    /// <summary>Conversion of the security in a merger.</summary>
    MergerConversion = 6,

    /// <summary>Cancellation of the security.</summary>
    SecurityCancellation = 7,
}

/// <summary>Why a corporate-action candidate was refused. Every applicable reason is reported.</summary>
public enum CorporateActionRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>No security. A company, a CIK or a ticker is never a substitute.</summary>
    MissingSecurityId = 1,

    /// <summary>No action type.</summary>
    MissingActionType = 2,

    /// <summary>No effective date stated by the source.</summary>
    MissingStatedEffectiveDate = 3,

    /// <summary>No registered source.</summary>
    MissingSource = 4,

    /// <summary>No archived evidence bytes.</summary>
    MissingEvidenceContentHash = 5,

    /// <summary>A split type without a stated positive ratio of new shares per old share.</summary>
    MissingOrInvalidRatio = 6,
}

/// <summary>
/// A proposed corporate action - the future contract's shape, validated and hashed, never persisted.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Attached by <see cref="Domain.Securities.SecurityId"/> only.</strong> There is no ticker, CIK
/// or company field. A filing mentioning a company does not produce one of these.
/// </para>
/// <para>
/// <strong>Dates are stated or absent.</strong> Announcement, effective, record and payable dates are
/// distinct and none is derived from a filing, report or acceptance date.
/// </para>
/// </remarks>
public sealed record CorporateActionCandidate(
    SecurityId? SecurityId,
    CorporateActionType ActionType,
    decimal? RatioNewSharesPerOldShare,
    DateOnly? AnnouncedDate,
    DateOnly? EffectiveDate,
    DateOnly? RecordDate,
    DateOnly? PayableDate,
    SourceId? SourceId,
    ContentHash? EvidenceContentHash);

/// <summary>Accepted as a candidate with its content hash, or refused with every reason.</summary>
public sealed record CorporateActionCandidateVerdict(
    bool IsAccepted,
    IReadOnlyList<CorporateActionRefusal> Refusals,
    ContentHash? ContentHash);

/// <summary>The F6v §3 corporate-action contract, as validation and hashing only.</summary>
public static class CorporateActionCandidateRule
{
    /// <summary>The content-hash scheme's header line.</summary>
    public const string ContentHashHeader = "corporate-action@1";

    /// <summary>
    /// Whether the type can ever explain a Gate-6 step under the sealed Version 1 rule: splits only.
    /// </summary>
    /// <remarks>
    /// The sealed declaration says a large special dividend or a spin-off "does exactly that" - refuses a
    /// series - and that dividends are "diagnosis-only" and never adjust prices. A merger conversion and a
    /// cancellation are real repricings. Only a split changes the unit a price is quoted in.
    /// </remarks>
    public static bool IsPriceAdjustingUnderGateSixVersionOne(CorporateActionType type) =>
        type is CorporateActionType.Split or CorporateActionType.ReverseSplit;

    public static CorporateActionCandidateVerdict Validate(CorporateActionCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var refusals = new List<CorporateActionRefusal>();

        if (candidate.SecurityId is null || candidate.SecurityId.Value.Value == Guid.Empty)
        {
            refusals.Add(CorporateActionRefusal.MissingSecurityId);
        }

        if (candidate.ActionType == CorporateActionType.Unknown)
        {
            refusals.Add(CorporateActionRefusal.MissingActionType);
        }

        if (candidate.EffectiveDate is null)
        {
            refusals.Add(CorporateActionRefusal.MissingStatedEffectiveDate);
        }

        if (candidate.SourceId is null)
        {
            refusals.Add(CorporateActionRefusal.MissingSource);
        }

        if (candidate.EvidenceContentHash is null)
        {
            refusals.Add(CorporateActionRefusal.MissingEvidenceContentHash);
        }

        if (IsPriceAdjustingUnderGateSixVersionOne(candidate.ActionType)
            && candidate.RatioNewSharesPerOldShare is not > 0m)
        {
            refusals.Add(CorporateActionRefusal.MissingOrInvalidRatio);
        }

        return refusals.Count == 0
            ? new CorporateActionCandidateVerdict(true, [], ComputeContentHash(candidate))
            : new CorporateActionCandidateVerdict(false, refusals.AsReadOnly(), null);
    }

    private static ContentHash ComputeContentHash(CorporateActionCandidate candidate) =>
        Domain.Ingestion.ContentHash.Compute(Encoding.UTF8.GetBytes(string.Join(
            '\n',
            ContentHashHeader,
            "security=" + candidate.SecurityId!.Value,
            "type=" + candidate.ActionType,
            "ratio=" + (candidate.RatioNewSharesPerOldShare?.ToString("G29", CultureInfo.InvariantCulture) ?? string.Empty),
            "announced=" + Date(candidate.AnnouncedDate),
            "effective=" + Date(candidate.EffectiveDate),
            "record=" + Date(candidate.RecordDate),
            "payable=" + Date(candidate.PayableDate),
            "source=" + candidate.SourceId!.Value,
            "evidence-sha256=" + candidate.EvidenceContentHash!.Value)));

    private static string Date(DateOnly? date) => date is { } d ? CanonicalDate.Text(d) : string.Empty;
}
