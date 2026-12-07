using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Domain.Securities;

/// <summary>
/// LISTING-FOUNDATION-OFFLINE-1: what one piece of listing evidence is. Only <see cref="VenueStatusStatement"/> can
/// ever decide a status; the others are recorded and never decide.
/// </summary>
public enum ListingEvidenceKind
{
    /// <summary>Unset. Refused.</summary>
    Unknown = 0,

    /// <summary>
    /// A venue-qualified statement that the listing took a status (admission, halt with the listing intact, removal) on a
    /// stated effective date. The only kind that can decide, and only from an approved source.
    /// </summary>
    VenueStatusStatement = 1,

    /// <summary>
    /// An issuer's registration statement (for example a Section 12(b) cover-page row) naming an exchange. It proves the
    /// issuer said the class was registered there on that filing; it does NOT prove the security is listed today, and it
    /// states no effective date. Never decides.
    /// </summary>
    RegistrationObservation = 2,

    /// <summary>
    /// Presence in, or absence from, a vendor's symbol list. Never decides; in particular absence is never a removal.
    /// </summary>
    VendorListObservation = 3,

    /// <summary>
    /// A source statement that its source contract or its nature keeps from deciding (pending, withdrawn, an unverified
    /// source). Set by <see cref="ListingSourceEvaluator"/>. Never decides.
    /// </summary>
    NonDecidingStatement = 4,
}

/// <summary>How the evidence was tied to the security. Only a persisted, interval-bound identifier binds.</summary>
public enum ListingIdentityBasis
{
    /// <summary>Unset. Refused.</summary>
    Unknown = 0,

    /// <summary>A persisted identifier assertion of THIS security whose interval covers the evidence date.</summary>
    PersistedIdentifierInterval = 1,

    /// <summary>A symbol match alone. Never binds: symbols are reused.</summary>
    SymbolOnly = 2,

    /// <summary>A company-name match. Never binds.</summary>
    CompanyNameOnly = 3,

    /// <summary>The issuer's CIK alone. Never binds: the CIK identifies the company, not the class.</summary>
    CikOnly = 4,

    /// <summary>A vendor symbol suffix or exchange code. Never binds.</summary>
    VendorSuffix = 5,

    /// <summary>The output of a model. Never binds.</summary>
    ModelOutput = 6,
}

/// <summary>
/// LISTING-FOUNDATION-OFFLINE-1 §5A: one piece of listing evidence, before any projection. Every field is the
/// caller's statement of what was held; nothing here is fetched or inferred.
/// </summary>
/// <param name="SecurityId">The internal security the caller presents this evidence for.</param>
/// <param name="VenueId">The venue, ONLY when a sealed venue mapping bound it. Null means the venue identity is not established.</param>
/// <param name="SourceVenueName">The venue name exactly as the source printed it. Recorded, never matched.</param>
/// <param name="Kind">What the evidence is.</param>
/// <param name="StatedStatus">The status the statement states. <see cref="ListingStatus.Unknown"/> for observations.</param>
/// <param name="SourceDocumentReference">The document (for example an accession) the evidence was read from.</param>
/// <param name="EvidenceSha256">The SHA-256 of the held bytes.</param>
/// <param name="DigestVerified">The caller re-hashed the held bytes and they matched <paramref name="EvidenceSha256"/>.</param>
/// <param name="SourceId">Who said it.</param>
/// <param name="Authority">How much the source's claim weighs on its own.</param>
/// <param name="PublishedAtUtc">When it became knowable. Null: untimed (it can never decide).</param>
/// <param name="IngestedAtUtc">When it was ingested here. Null: not recorded (it can never decide).</param>
/// <param name="EffectiveDate">The effective date the source stated. Never derived from a filing date.</param>
/// <param name="ProvenanceVersion">The evidence contract version: <see cref="ListingStatusProjector.EvidenceContract"/> or <see cref="ListingStatusProjector.EvidenceContractV2"/>.</param>
/// <param name="IdentityBasis">How the evidence was tied to the security.</param>
/// <param name="IdentityValidFrom">The persisted identifier interval start the binding used.</param>
/// <param name="IdentityValidTo">The interval end, or null when no end has been observed.</param>
/// <param name="ReasonCode">The reason in the source's own terms.</param>
/// <param name="VerifiedAvailableAtUtc">
/// Contract @2 only: when the held bytes were re-verified, for evidence whose original ingestion is unknown. Usable from
/// that instant on and never before; it never stands in for <paramref name="IngestedAtUtc"/>.
/// </param>
public sealed record ListingEvidence(
    SecurityId SecurityId,
    VenueId? VenueId,
    string? SourceVenueName,
    ListingEvidenceKind Kind,
    ListingStatus StatedStatus,
    string? SourceDocumentReference,
    string? EvidenceSha256,
    bool DigestVerified,
    SourceId? SourceId,
    SourceAuthority Authority,
    DateTime? PublishedAtUtc,
    DateTime? IngestedAtUtc,
    DateOnly? EffectiveDate,
    string ProvenanceVersion,
    ListingIdentityBasis IdentityBasis,
    DateOnly? IdentityValidFrom,
    DateOnly? IdentityValidTo,
    string? ReasonCode,
    DateTime? VerifiedAvailableAtUtc = null)
{
    /// <summary>When the evidence became available here: its ingestion, or under @2 its prospective re-verification.</summary>
    internal DateTime? AvailableAtUtc => IngestedAtUtc ?? (IsV2 ? VerifiedAvailableAtUtc : null);

    internal bool IsV2 => string.Equals(ProvenanceVersion, ListingStatusProjector.EvidenceContractV2, StringComparison.Ordinal);

    /// <summary>The evidence as one canonical line: its identity in projections and digests. An @1 line is unchanged by @2.</summary>
    public string CanonicalLine() => string.Join('|',
        SecurityId.Value.ToString("D"), VenueId?.Value ?? "-", Escape(SourceVenueName), Kind, StatedStatus, Escape(SourceDocumentReference),
        EvidenceSha256 ?? "-", DigestVerified ? "verified" : "unverified", SourceId?.Value ?? "-", Authority,
        Instant(PublishedAtUtc), Instant(IngestedAtUtc), Date(EffectiveDate), Escape(ProvenanceVersion), IdentityBasis,
        Date(IdentityValidFrom), Date(IdentityValidTo), Escape(ReasonCode))
        + (IsV2 || VerifiedAvailableAtUtc is not null ? "|verified-available=" + Instant(VerifiedAvailableAtUtc) : string.Empty);

    internal static string Instant(DateTime? value) => value?.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture) ?? "-";

    internal static string Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-";

    internal static string Escape(string? value) => value is null ? "-" : value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal);
}

/// <summary>
/// An owner approval of one source as authoritative for listing statements about one venue, over an interval.
/// <paramref name="ContinuityBasis"/> states that the source publishes every status transition of listings on that venue,
/// which is what allows a status to be carried forward between statements. Nothing in the shipping code creates one.
/// </summary>
public sealed record ListingSourceApproval(SourceId SourceId, VenueId VenueId, bool ContinuityBasis, DateOnly ApprovedFrom, DateOnly? ApprovedTo, string ApprovalReference)
{
    public bool Covers(DateOnly date) => date >= ApprovedFrom && (ApprovedTo is null || date <= ApprovedTo);
}

/// <summary>
/// The set of approved listing sources. <see cref="None"/> is the only policy the shipping code uses: no listing source
/// has been approved by the owner, so no listing status can be determined.
/// </summary>
public sealed class ListingSourcePolicy
{
    private readonly IReadOnlyList<ListingSourceApproval> _approvals;

    public ListingSourcePolicy(IEnumerable<ListingSourceApproval> approvals)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        _approvals = approvals.ToList().AsReadOnly();
    }

    /// <summary>No approved listing source. The shipping state.</summary>
    public static ListingSourcePolicy None { get; } = new([]);

    public IReadOnlyList<ListingSourceApproval> Approvals => _approvals;

    /// <summary>The approval covering this source, venue and date, if any. Exact identifiers only.</summary>
    public ListingSourceApproval? ApprovalFor(SourceId source, VenueId venue, DateOnly date) =>
        _approvals.Where(a => a.SourceId == source && a.VenueId == venue && a.Covers(date))
            .OrderBy(a => a.ApprovalReference, StringComparer.Ordinal).FirstOrDefault();
}

/// <summary>
/// A corporate action (merger conversion, cancellation, exchange of shares...) after which a listing statement about the
/// old instrument may or may not still describe this security. Unless continuity was established, it breaks continuity.
/// </summary>
public sealed record ListingContinuityBreak(SecurityId SecurityId, DateOnly EffectiveDate, string Reference, bool ContinuityEstablished);

/// <summary>The outcome of a listing projection.</summary>
public enum ListingProjectionOutcome
{
    Unknown = 0,

    /// <summary>An approved source states the security is listed on at least one bound venue at the as-of date.</summary>
    Listed = 1,

    /// <summary>Every venue evidenced for the security is authoritatively removed or suspended. Never a cessation.</summary>
    NotListed = 2,

    /// <summary>Not enough admissible evidence. Never a pass.</summary>
    NotEvaluable = 3,

    /// <summary>Admissible evidence is conflicting or untrusted. Fails closed.</summary>
    Refused = 4,
}

/// <summary>What the projection did with one piece of evidence.</summary>
public sealed record ListingEvidenceAssessment(string EvidenceLine, string Disposition);

/// <summary>The status of the listing on one bound venue at the as-of date.</summary>
public sealed record VenueListingState(VenueId VenueId, ListingStatus Status, string Reason, DateOnly? DecidingEffectiveDate, string? DecidingEvidenceSha256);

/// <summary>
/// The result of one point-in-time listing projection. Venue-qualified: <see cref="Venues"/> holds one state per bound
/// venue. <see cref="VenueSetComplete"/> is always false: a completeness assertion over the venue set is not represented
/// (master architecture §6.3), so no result here is ever a statement about the whole market.
/// </summary>
public sealed record ListingStatusProjection(
    SecurityId SecurityId,
    DateOnly AsOf,
    DateTime KnowledgeCutoffUtc,
    ListingProjectionOutcome Outcome,
    ListingStatus Status,
    string Reason,
    bool Conflicted,
    IReadOnlyList<VenueListingState> Venues,
    IReadOnlyList<ListingEvidenceAssessment> Evidence,
    string Digest)
{
    /// <summary>Always false: the venue set's completeness is not representable.</summary>
    public static bool VenueSetComplete => false;

    /// <summary>Always false: a projection reports; it authorises nothing.</summary>
    public static bool AuthorizesExecution => false;

    /// <summary>Whether <see cref="Digest"/> still matches every other field (a modified copy does not).</summary>
    public bool DigestMatches() => string.Equals(Digest, ListingStatusProjector.ComputeDigest(this), StringComparison.Ordinal);
}

/// <summary>
/// LISTING-FOUNDATION-OFFLINE-1: the pure, deterministic listing projection. No network, no clock, no database, no
/// fuzzy venue matching, no symbol or name identity, no inference from absence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A projection, not a second determination model.</strong> The master architecture makes current state "a
/// projection of history, never the record"; this is that projection over <see cref="ListingEvent"/>s, computed in memory
/// and never stored. It is deliberately not named or shaped as the evidence spine's single
/// <c>AI.Investment.Domain.Evidence.Determination</c>, which stays the only determination type.
/// </para>
/// <para>
/// Every piece of evidence is screened, in order: the security, the identity binding, the source and its digest, the two
/// knowledge instants (publication and ingestion, both at or before the cut-off), the contract version, and the kind.
/// Only a <see cref="ListingEvidenceKind.VenueStatusStatement"/> with a stated status, a stated effective date, a bound
/// venue valid on that date, and an approval of its source for that venue can decide.
/// </para>
/// <para>
/// Decided statements are recorded as <see cref="ListingEvent"/>s on a <see cref="Listing"/> per venue and read with
/// <see cref="Listing.StatusAsAt"/>. Two admissible statements about one venue and one effective date with different
/// statuses are a conflict and refuse; they are never resolved by preference. A status is carried forward from its
/// effective date to the as-of date only when the source is approved with a continuity basis over that whole interval,
/// and no unresolved corporate action lies in between.
/// </para>
/// </remarks>
public static class ListingStatusProjector
{
    public const string Schema = "listing-projection@1";
    public const string EvidenceContract = "listing-evidence@1";
    public const string EvidenceContractV2 = "listing-evidence@2";

    // Evidence dispositions (stable strings).
    public const string Admitted = "Admitted";
    public const string Duplicate = "Duplicate";
    public const string WrongSecurity = "WrongSecurity";
    public const string KindUnknown = "EvidenceKindUnknown";
    public const string IdentityNotBound = "IdentityNotBound";
    public const string IdentityIntervalMismatch = "IdentityIntervalMismatch";
    public const string SourceMissing = "SourceMissing";
    public const string EvidenceDigestMissing = "EvidenceDigestMissing";
    public const string EvidenceUntrusted = "ListingEvidenceUntrusted";
    public const string IngestionUntimed = "IngestionUntimed";
    public const string NotYetIngested = "NotYetIngested";
    public const string NotYetAvailable = "NotYetVerifiedAvailable";
    public const string Untimed = "ListingEvidenceUntimed";
    public const string PublishedAfterIngestion = "PublishedAfterIngestion";
    public const string NotYetKnowable = "NotYetKnowable";
    public const string ProvenanceUnsupported = "ProvenanceUnsupported";
    public const string ObservationOnly = "ObservationOnly";
    public const string StatusMissing = "StatusMissing";
    public const string EffectiveDateMissing = "EffectiveDateMissing";
    public const string ReasonMissing = "ListingReasonMissing";
    public const string NotYetEffective = "NotYetEffective";
    public const string VenueIdentityNotEstablished = "VenueIdentityNotEstablished";
    public const string VenueNotInRegistry = "VenueNotInRegistry";
    public const string VenueNotValidAtEffectiveDate = "VenueNotValidAtEffectiveDate";
    public const string SourceNotApproved = "ListingSourceNotApproved";

    // Projection reasons (stable strings).
    public const string ListedOnBoundVenue = "Listed";
    public const string NotEvidenced = "ListingNotEvidenced";
    public const string Conflicting = "ListingEvidenceConflicted";
    public const string ContinuityBasisMissing = "ListingContinuityBasisMissing";
    public const string CorporateActionContinuityUnresolved = "CorporateActionContinuityUnresolved";
    public const string VenueCoverageIncomplete = "ListingVenueCoverageIncomplete";

    /// <summary>
    /// The NotEvaluable reason reported when several apply: the first in this list that occurred. Fixed order, so the
    /// reason never depends on input order.
    /// </summary>
    private static readonly string[] NotEvaluablePriority =
    [
        CorporateActionContinuityUnresolved, ContinuityBasisMissing, VenueCoverageIncomplete, SourceNotApproved,
        VenueIdentityNotEstablished, VenueNotInRegistry, VenueNotValidAtEffectiveDate, EffectiveDateMissing, ReasonMissing, StatusMissing,
        Untimed, IngestionUntimed, IdentityNotBound, IdentityIntervalMismatch, SourceMissing, EvidenceDigestMissing,
        ProvenanceUnsupported, KindUnknown, ObservationOnly, NotYetEffective, NotYetIngested, NotYetAvailable, NotYetKnowable,
    ];

    /// <summary>
    /// Determines the listing status of <paramref name="securityId"/> on <paramref name="asOf"/>, using only what was
    /// knowable (published AND ingested) by <paramref name="knowledgeCutoffUtc"/>.
    /// </summary>
    public static ListingStatusProjection Project(
        SecurityId securityId,
        DateOnly asOf,
        DateTime knowledgeCutoffUtc,
        IEnumerable<ListingEvidence> evidence,
        ListingSourcePolicy policy,
        IEnumerable<Venue> venues,
        IEnumerable<ListingContinuityBreak>? continuityBreaks = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(venues);

        if (knowledgeCutoffUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("The knowledge cut-off must be UTC.", nameof(knowledgeCutoffUtc));
        }

        var registry = venues.ToList();
        var breaks = (continuityBreaks ?? []).Where(b => b.SecurityId == securityId && !b.ContinuityEstablished).ToList();

        // Deterministic: every decision below reads the evidence in canonical order.
        var ordered = evidence.Select(e => (Evidence: e, Line: e.CanonicalLine()))
            .OrderBy(x => x.Line, StringComparer.Ordinal).ToList();

        var assessments = new List<ListingEvidenceAssessment>(ordered.Count);
        var admitted = new List<Statement>();
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var untrusted = false;
        var mentioned = new List<VenueId?>();

        foreach (var (e, line) in ordered)
        {
            var disposition = Screen(e, securityId, asOf, knowledgeCutoffUtc, policy, registry, out var approval);

            if (disposition is EvidenceUntrusted or PublishedAfterIngestion)
            {
                untrusted = true;
            }

            if (disposition == Admitted)
            {
                admitted.Add(new Statement(e, line, approval!, assessments.Count));
            }
            else if (disposition != WrongSecurity)
            {
                reasons.Add(disposition);
            }

            // Knowable, non-deciding evidence about this security that names a venue (bound, or by name only) is a venue the
            // projection may not have covered.
            if (disposition is not (Admitted or WrongSecurity or NotYetIngested or NotYetAvailable or NotYetKnowable) && (e.VenueId is not null || !string.IsNullOrWhiteSpace(e.SourceVenueName)))
            {
                mentioned.Add(e.VenueId);
            }

            assessments.Add(new ListingEvidenceAssessment(line, disposition));
        }

        // Duplicates: the same venue, status and effective date state the same thing once.
        var kept = new List<Statement>();
        foreach (var group in admitted.GroupBy(a => (a.Evidence.VenueId!, a.Evidence.StatedStatus, a.Evidence.EffectiveDate!.Value)))
        {
            var first = group.OrderBy(a => a.Evidence.PublishedAtUtc).ThenBy(a => a.Index).First();
            kept.Add(first);
            foreach (var dup in group.Where(a => a.Index != first.Index))
            {
                assessments[dup.Index] = assessments[dup.Index] with { Disposition = Duplicate };
            }
        }

        // Conflicts: one venue, one effective date, two statuses. Refused, never resolved.
        var conflicted = kept.GroupBy(a => (a.Evidence.VenueId!, a.Evidence.EffectiveDate!.Value)).Any(g => g.Select(a => a.Evidence.StatedStatus).Distinct().Count() > 1);

        var states = new List<VenueListingState>();
        if (!conflicted)
        {
            foreach (var venueGroup in kept.GroupBy(a => a.Evidence.VenueId!).OrderBy(g => g.Key.Value, StringComparer.Ordinal))
            {
                states.Add(VenueState(securityId, venueGroup.Key, venueGroup.ToList(), asOf, knowledgeCutoffUtc, policy, breaks));
            }
        }

        // A venue named by knowable evidence but not determined (or named only by an unmapped name) leaves the venue
        // coverage incomplete. Completeness itself is never asserted.
        var observedOtherVenue = mentioned.Any(m => m is null || states.All(s => s.VenueId != m));

        ListingProjectionOutcome outcome;
        ListingStatus status;
        string reason;

        if (untrusted)
        {
            (outcome, status, reason) = (ListingProjectionOutcome.Refused, ListingStatus.Unknown, EvidenceUntrusted);
        }
        else if (conflicted)
        {
            (outcome, status, reason) = (ListingProjectionOutcome.Refused, ListingStatus.Unknown, Conflicting);
        }
        else if (states.Any(s => s.Status == ListingStatus.Listed))
        {
            (outcome, status, reason) = (ListingProjectionOutcome.Listed, ListingStatus.Listed, ListedOnBoundVenue);
        }
        else if (states.Count > 0 && states.All(s => s.Status is ListingStatus.Removed or ListingStatus.Suspended) && !observedOtherVenue)
        {
            status = states.Any(s => s.Status == ListingStatus.Suspended) ? ListingStatus.Suspended : ListingStatus.Removed;
            (outcome, reason) = (ListingProjectionOutcome.NotListed, "Listing" + status);
        }
        else
        {
            foreach (var s in states.Where(s => s.Status == ListingStatus.Unknown))
            {
                reasons.Add(s.Reason);
            }

            if (states.Count > 0 && observedOtherVenue)
            {
                reasons.Add(VenueCoverageIncomplete);
            }

            (outcome, status) = (ListingProjectionOutcome.NotEvaluable, ListingStatus.Unknown);
            reason = NotEvaluablePriority.FirstOrDefault(reasons.Contains) ?? NotEvidenced;
        }

        var result = new ListingStatusProjection(securityId, asOf, knowledgeCutoffUtc, outcome, status, reason, conflicted,
            states.AsReadOnly(), assessments.OrderBy(a => a.EvidenceLine, StringComparer.Ordinal).ToList().AsReadOnly(), string.Empty);
        return result with { Digest = ComputeDigest(result) };
    }

    /// <summary>SHA-256 over every field but the digest, in canonical order.</summary>
    public static string ComputeDigest(ListingStatusProjection d)
    {
        ArgumentNullException.ThrowIfNull(d);
        var lines = new List<string>
        {
            "schema|" + Schema,
            "security|" + d.SecurityId.Value.ToString("D"),
            "asof|" + ListingEvidence.Date(d.AsOf),
            "cutoff|" + ListingEvidence.Instant(d.KnowledgeCutoffUtc),
            "outcome|" + d.Outcome + "|" + d.Status + "|" + d.Reason + "|" + (d.Conflicted ? "conflicted" : "-"),
        };
        lines.AddRange(d.Venues.OrderBy(v => v.VenueId.Value, StringComparer.Ordinal)
            .Select(v => "venue|" + v.VenueId.Value + "|" + v.Status + "|" + v.Reason + "|" + ListingEvidence.Date(v.DecidingEffectiveDate) + "|" + (v.DecidingEvidenceSha256 ?? "-")));
        lines.AddRange(d.Evidence.OrderBy(a => a.EvidenceLine, StringComparer.Ordinal).Select(a => "evidence|" + a.Disposition + "|" + a.EvidenceLine));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();
    }

    private static string Screen(
        ListingEvidence e, SecurityId securityId, DateOnly asOf, DateTime cutoff, ListingSourcePolicy policy, List<Venue> registry, out ListingSourceApproval? approval)
    {
        approval = null;

        if (ScreenKnowledgeAndIdentity(e, securityId, cutoff) is { } refusal)
        {
            return refusal;
        }

        if (e.Kind != ListingEvidenceKind.VenueStatusStatement)
        {
            return ObservationOnly;
        }

        if (e.StatedStatus == ListingStatus.Unknown)
        {
            return StatusMissing;
        }

        if (e.EffectiveDate is not { } effective)
        {
            return EffectiveDateMissing;
        }

        // A transition without the source's reason is not evidence (ListingEvent's own rule), so it is refused here rather
        // than given a reason it did not state.
        if (string.IsNullOrWhiteSpace(e.ReasonCode) || e.ReasonCode.Trim().Length > ListingEvent.MaxReasonCodeLength)
        {
            return ReasonMissing;
        }

        if (e.VenueId is null)
        {
            return VenueIdentityNotEstablished;
        }

        var known = registry.Where(v => v.Id == e.VenueId).ToList();
        if (known.Count == 0)
        {
            return VenueNotInRegistry;
        }

        if (!known.Any(v => v.CoversDate(effective)))
        {
            return VenueNotValidAtEffectiveDate;
        }

        if (e.Authority != SourceAuthority.Primary || policy.ApprovalFor(e.SourceId!, e.VenueId, effective) is not { } granted)
        {
            return SourceNotApproved;
        }

        if (effective > asOf)
        {
            return NotYetEffective;
        }

        approval = granted;
        return Admitted;
    }

    /// <summary>The first half of the screen: security, knowledge time, trust and identity. Null when all of them hold.</summary>
    internal static string? ScreenKnowledgeAndIdentity(ListingEvidence e, SecurityId securityId, DateTime cutoff)
    {
        if (e.SecurityId != securityId)
        {
            return WrongSecurity;
        }

        if (e.Kind == ListingEvidenceKind.Unknown)
        {
            return KindUnknown;
        }

        // Knowledge time first: evidence ingested after the cut-off did not exist for this projection at all.
        if (e.IngestedAtUtc is { } ingestedAt && ingestedAt > cutoff)
        {
            return NotYetIngested;
        }

        if (e.IngestedAtUtc is null && e.AvailableAtUtc > cutoff)
        {
            return NotYetAvailable;
        }

        if (string.IsNullOrWhiteSpace(e.EvidenceSha256))
        {
            return EvidenceDigestMissing;
        }

        if (!e.DigestVerified || !IsDigest(e.EvidenceSha256))
        {
            return EvidenceUntrusted;
        }

        if (e.SourceId is null || string.IsNullOrWhiteSpace(e.SourceDocumentReference))
        {
            return SourceMissing;
        }

        if (e.AvailableAtUtc is not { Kind: DateTimeKind.Utc } available)
        {
            return IngestionUntimed;
        }

        // Re-verified before it was ingested: one of the two instants is false.
        if (e.IsV2 && e.VerifiedAvailableAtUtc < e.IngestedAtUtc)
        {
            return EvidenceUntrusted;
        }

        if (e.PublishedAtUtc is null || e.PublishedAtUtc.Value.Kind != DateTimeKind.Utc)
        {
            return Untimed;
        }

        if (e.PublishedAtUtc > available)
        {
            return PublishedAfterIngestion;
        }

        if (e.PublishedAtUtc > cutoff)
        {
            return NotYetKnowable;
        }

        if (!e.IsV2 && (!string.Equals(e.ProvenanceVersion, EvidenceContract, StringComparison.Ordinal) || e.VerifiedAvailableAtUtc is not null))
        {
            return ProvenanceUnsupported;
        }

        if (e.IdentityBasis != ListingIdentityBasis.PersistedIdentifierInterval || e.IdentityValidFrom is null)
        {
            return IdentityNotBound;
        }

        var identityDate = e.EffectiveDate ?? DateOnly.FromDateTime(e.PublishedAtUtc.Value);
        if (identityDate < e.IdentityValidFrom || (e.IdentityValidTo is { } to && identityDate > to))
        {
            return IdentityIntervalMismatch;
        }

        return null;
    }

    private static VenueListingState VenueState(
        SecurityId securityId, VenueId venue, List<Statement> statements,
        DateOnly asOf, DateTime cutoff, ListingSourcePolicy policy, List<ListingContinuityBreak> breaks)
    {
        // Reuse the Security Master's own point-in-time read: append each decided statement as a ListingEvent.
        var listing = Listing.Open(securityId, venue, statements.Min(s => s.Evidence.AvailableAtUtc!.Value));
        foreach (var s in statements)
        {
            listing.Append(ListingEvent.Record(
                DeterministicId(s.Line), securityId, venue, s.Evidence.StatedStatus, s.Evidence.EffectiveDate!.Value, s.Evidence.ReasonCode!.Trim(),
                s.Evidence.SourceId!, s.Evidence.PublishedAtUtc!.Value, s.Evidence.AvailableAtUtc!.Value, Ingestion.ContentHash.Create(s.Evidence.EvidenceSha256!)));
        }

        var status = listing.StatusAsAt(asOf, cutoff);

        if (status == ListingStatus.Unknown)
        {
            return new(venue, ListingStatus.Unknown, NotEvidenced, null, null);
        }

        // The same ordering Listing.StatusAsAt applies: effective date, then publication, then the recording instant.
        var deciding = statements
            .OrderBy(s => s.Evidence.EffectiveDate).ThenBy(s => s.Evidence.PublishedAtUtc).ThenBy(s => s.Evidence.AvailableAtUtc).ThenBy(s => s.Index).Last();
        var from = deciding.Evidence.EffectiveDate!.Value;

        // Carrying a status forward from its effective date needs ONE approval of the deciding source for this venue, with a
        // continuity basis, covering every day from the statement to the as-of date.
        if (from != asOf && !policy.Approvals.Any(a => a.SourceId == deciding.Evidence.SourceId && a.VenueId == venue && a.ContinuityBasis && a.Covers(from) && a.Covers(asOf)))
        {
            return new(venue, ListingStatus.Unknown, ContinuityBasisMissing, from, deciding.Evidence.EvidenceSha256);
        }

        if (breaks.Any(b => b.EffectiveDate > from && b.EffectiveDate <= asOf))
        {
            return new(venue, ListingStatus.Unknown, CorporateActionContinuityUnresolved, from, deciding.Evidence.EvidenceSha256);
        }

        return new(venue, status, "Listing" + status, from, deciding.Evidence.EvidenceSha256);
    }

    private sealed record Statement(ListingEvidence Evidence, string Line, ListingSourceApproval Approval, int Index);

    private static Guid DeterministicId(string line)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(line));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>A well-formed digest that is not quarantined.</summary>
    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && !EvidenceQuarantine.Contains(value);
}
