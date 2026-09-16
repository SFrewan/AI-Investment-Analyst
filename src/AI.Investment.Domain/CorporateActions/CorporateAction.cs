using System.Globalization;
using System.Text;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Domain.CorporateActions;

/// <summary>
/// One immutable claim that a corporate action affected one security, made by one source.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A claim, not a verdict.</strong> This records that a named source, reading named archived
/// bytes, said a particular event took effect on a particular date for a particular security. It
/// does not assert that the event happened - two sources may disagree and both rows will exist. What
/// the platform concludes from these claims is a <c>Determination</c>, which is a different table on
/// purpose: a fact cannot be confused with a conclusion when the two cannot occupy the same shape.
/// </para>
/// <para>
/// <strong>A price discontinuity is not one of these, ever.</strong> The coverage rule refuses a
/// series when a step larger than the threshold survives the splits already held, and its own
/// wording is careful: it says only that a step this large remains unexplained. It is not a claim
/// about splits, mergers, delistings or bad vendor data. Nothing may read a refusal and write a
/// corporate action from it - the arrow runs the other way, from acquired evidence into this table
/// and then into the adjustment, and a fault that manufactured its own explanation would be a
/// machine for confirming itself.
/// </para>
/// <para>
/// <strong>Identity, source identity and sameness are three things.</strong> <see cref="Id"/> is a
/// meaningless surrogate. <see cref="SourceId"/> and <see cref="SourceRecordId"/> carry the source's
/// own identifiers. <see cref="DeduplicationFingerprint"/> answers "is this the same claim we
/// already hold?" - and it deliberately includes the source, so that re-reading the same vendor row
/// is idempotent while a second vendor making the same claim is stored alongside rather than
/// swallowed.
/// </para>
/// <para>
/// <strong>Append-only.</strong> There is no mutator, no settable property and no status field. A
/// correction is a new row whose supersession names its predecessor; the predecessor is never
/// touched. The persistence guard refuses an update or a delete of this table, so the rule is
/// enforced rather than remembered.
/// </para>
/// <para>
/// <strong>The columns are flat, and the value objects are the way in.</strong>
/// <see cref="CorporateActionDates"/>, <see cref="CorporateActionEvidence"/> and
/// <see cref="CorporateActionSupersession"/> carry the validation and are what
/// <see cref="Record"/> takes; the entity stores their fields directly, exactly as
/// <c>ListingEvent</c> does. That is not duplication for its own sake - a composite index over a
/// security and an effective date cannot be declared across an owned type, and that index is the
/// one this model exists to serve.
/// </para>
/// </remarks>
public sealed class CorporateAction
{
    private CorporateAction(
        CorporateActionId id,
        SecurityId securityId,
        CorporateActionType type,
        decimal? splitNewShares,
        decimal? splitOldShares,
        DateOnly effectiveDate,
        DateTime publishedAtUtc,
        DateTime recordedAtUtc,
        DateTime? announcedAtUtc,
        DateOnly? exDate,
        DateOnly? recordDate,
        DateOnly? payableDate,
        SourceId sourceId,
        string sourceRecordId,
        ContentHash evidenceContentHash,
        string normalizationRule,
        CorporateActionId? supersedesId,
        CorporateActionSupersessionKind supersessionKind,
        string? supersessionReason,
        string deduplicationFingerprint)
    {
        Id = id;
        SecurityId = securityId;
        Type = type;
        SplitNewShares = splitNewShares;
        SplitOldShares = splitOldShares;
        EffectiveDate = effectiveDate;
        PublishedAtUtc = publishedAtUtc;
        RecordedAtUtc = recordedAtUtc;
        AnnouncedAtUtc = announcedAtUtc;
        ExDate = exDate;
        RecordDate = recordDate;
        PayableDate = payableDate;
        SourceId = sourceId;
        SourceRecordId = sourceRecordId;
        EvidenceContentHash = evidenceContentHash;
        NormalizationRule = normalizationRule;
        SupersedesId = supersedesId;
        SupersessionKind = supersessionKind;
        SupersessionReason = supersessionReason;
        DeduplicationFingerprint = deduplicationFingerprint;
    }

    /// <summary>Required by the persistence provider. Not for application use.</summary>
    private CorporateAction()
    {
        SourceId = null!;
        SourceRecordId = string.Empty;
        EvidenceContentHash = null!;
        NormalizationRule = string.Empty;
        DeduplicationFingerprint = string.Empty;
    }

    /// <summary>The surrogate identity of this claim.</summary>
    public CorporateActionId Id { get; private set; }

    /// <summary>
    /// The security this claim is about. The authoritative attachment, and the only one.
    /// </summary>
    /// <remarks>
    /// Never a ticker and never a company. A ticker is rewritten by the very events recorded here; a
    /// company is a legal entity and is not tradable. A ticker may reach this type only by being
    /// resolved to a <see cref="Securities.SecurityId"/> first, through the point-in-time resolution
    /// the reference model provides.
    /// </remarks>
    public SecurityId SecurityId { get; private set; }

    /// <summary>What kind of action is claimed.</summary>
    public CorporateActionType Type { get; private set; }

    /// <summary>The ratio's new-share half, for a split. Null for every other kind.</summary>
    public decimal? SplitNewShares { get; private set; }

    /// <summary>The ratio's old-share half, for a split. Null for every other kind.</summary>
    public decimal? SplitOldShares { get; private set; }

    /// <summary>When the action takes effect, as the source stated it. Never inferred.</summary>
    public DateOnly EffectiveDate { get; private set; }

    /// <summary>When the claim became knowable. Point-in-time reads filter on this.</summary>
    public DateTime PublishedAtUtc { get; private set; }

    /// <summary>When this row was written here.</summary>
    public DateTime RecordedAtUtc { get; private set; }

    /// <summary>When the action was announced, when a source says so. Null means unstated.</summary>
    public DateTime? AnnouncedAtUtc { get; private set; }

    /// <summary>The first session trading without the entitlement, when stated.</summary>
    public DateOnly? ExDate { get; private set; }

    /// <summary>The date a holder of record qualifies for the entitlement, when stated.</summary>
    public DateOnly? RecordDate { get; private set; }

    /// <summary>When the entitlement is paid or delivered, when stated.</summary>
    public DateOnly? PayableDate { get; private set; }

    /// <summary>Who said so.</summary>
    public SourceId SourceId { get; private set; }

    /// <summary>Which of the source's own records said it.</summary>
    public string SourceRecordId { get; private set; }

    /// <summary>The archived bytes this claim was read from.</summary>
    public ContentHash EvidenceContentHash { get; private set; }

    /// <summary>The versioned rule that read those bytes.</summary>
    public string NormalizationRule { get; private set; }

    /// <summary>The earlier claim this one replaces, when it replaces one.</summary>
    public CorporateActionId? SupersedesId { get; private set; }

    /// <summary>Whether the earlier claim was restated or withdrawn.</summary>
    public CorporateActionSupersessionKind SupersessionKind { get; private set; }

    /// <summary>Why, in the source's terms.</summary>
    public string? SupersessionReason { get; private set; }

    /// <summary>
    /// The deterministic fingerprint of "the same claim", used to make re-ingestion idempotent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Folded from the security, the kind, the effective date, the source, the source's own record
    /// id and the canonical ratio. Deliberately <strong>excluded</strong>: the evidence content hash
    /// and every timestamp. Re-acquiring the same vendor document into a new archive entry, or
    /// re-normalising it on a later day, produces the same claim - and if the hash were folded in it
    /// would look like a new one and duplicate.
    /// </para>
    /// <para>
    /// Deliberately <strong>included</strong>: the source. Two vendors claiming the same split on
    /// the same day are two pieces of evidence, not one, and a fingerprint that ignored the source
    /// would let a unique index discard the second - which is the failure the conflicting-source
    /// rule exists to prevent.
    /// </para>
    /// </remarks>
    public string DeduplicationFingerprint { get; private set; }

    /// <summary>The exact ratio, rebuilt from its two halves. Null when this is not a split.</summary>
    /// <remarks>Not mapped; the two halves are the stored form.</remarks>
    public SplitRatio? SplitRatio =>
        SplitNewShares is { } newShares && SplitOldShares is { } oldShares
            ? CorporateActions.SplitRatio.Create(newShares, oldShares)
            : null;

    /// <summary>Whether this claim replaces an earlier one.</summary>
    public bool IsSuperseding => SupersedesId is not null;

    /// <summary>
    /// Records a claim, or refuses. Every argument except the ratio and the supersession is
    /// required.
    /// </summary>
    public static CorporateAction Record(
        CorporateActionId id,
        SecurityId securityId,
        CorporateActionType type,
        CorporateActionDates dates,
        CorporateActionEvidence evidence,
        SplitRatio? splitRatio = null,
        CorporateActionSupersession? supersession = null)
    {
        ArgumentNullException.ThrowIfNull(dates);
        ArgumentNullException.ThrowIfNull(evidence);

        if (id.Value == Guid.Empty)
        {
            throw new DomainValidationException(nameof(id), "A corporate action id is required.");
        }

        if (securityId.Value == Guid.Empty)
        {
            throw new DomainValidationException(
                nameof(securityId),
                "A corporate action must name the security it is about. A ticker is not an "
                + "identity: it is rewritten by the very events recorded here.");
        }

        if (type == CorporateActionType.Unknown)
        {
            throw new DomainValidationException(
                nameof(type),
                "A corporate action must state its kind. Unknown is the absence of evidence, not an "
                + "event that can be recorded.");
        }

        if (!Enum.IsDefined(type))
        {
            throw new DomainValidationException(
                nameof(type),
                $"'{(int)type}' is not a corporate action kind this platform holds evidence for.");
        }

        splitRatio = ValidatePayload(type, splitRatio);

        if (supersession is not null && supersession.Supersedes == id)
        {
            throw new DomainRuleViolationException(
                "CorporateAction.SelfSupersession",
                "A corporate action cannot supersede itself.");
        }

        var fingerprint = ComputeFingerprint(
            securityId,
            type,
            dates.EffectiveDate,
            evidence.SourceId,
            evidence.SourceRecordId,
            splitRatio);

        return new CorporateAction(
            id,
            securityId,
            type,
            splitRatio?.NewShares,
            splitRatio?.OldShares,
            dates.EffectiveDate,
            dates.PublishedAtUtc,
            dates.RecordedAtUtc,
            dates.AnnouncedAtUtc,
            dates.ExDate,
            dates.RecordDate,
            dates.PayableDate,
            evidence.SourceId,
            evidence.SourceRecordId,
            evidence.EvidenceContentHash,
            evidence.NormalizationRule,
            supersession?.Supersedes,
            supersession?.Kind ?? CorporateActionSupersessionKind.None,
            supersession?.Reason,
            fingerprint);
    }

    /// <summary>
    /// Whether this claim and <paramref name="other"/> are the same claim from the same source.
    /// </summary>
    public bool IsSameClaimAs(CorporateAction? other) =>
        other is not null
        && string.Equals(DeduplicationFingerprint, other.DeduplicationFingerprint, StringComparison.Ordinal);

    /// <summary>
    /// Whether this claim had been published by <paramref name="knownAtUtc"/>.
    /// </summary>
    /// <remarks>
    /// The point-in-time predicate, and it filters on publication rather than on the effective date,
    /// so a split published after it took effect does not appear in a reconstruction of the days
    /// between.
    /// </remarks>
    public bool WasKnownAt(DateTime knownAtUtc) => PublishedAtUtc <= knownAtUtc;

    /// <summary>
    /// The fingerprint a claim with these attributes would carry. Pure, and public so a writer can
    /// ask "do we already hold this?" without constructing the row first.
    /// </summary>
    public static string ComputeFingerprint(
        SecurityId securityId,
        CorporateActionType type,
        DateOnly effectiveDate,
        SourceId sourceId,
        string sourceRecordId,
        SplitRatio? splitRatio)
    {
        ArgumentNullException.ThrowIfNull(sourceId);

        var builder = new StringBuilder();

        // Unit-separator delimited so that no field's content can imitate a delimiter and shift the
        // meaning of the fields after it.
        builder.Append(securityId.Value.ToString("D", CultureInfo.InvariantCulture)).Append('');
        builder.Append(type.ToString()).Append('');
        builder.Append(effectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('');
        builder.Append(sourceId.Value).Append('');
        builder.Append(sourceRecordId ?? string.Empty).Append('');
        builder.Append(splitRatio?.Canonical ?? string.Empty);

        return ContentHash.Compute(Encoding.UTF8.GetBytes(builder.ToString())).Value;
    }

    /// <summary>Whether a kind restates the price series by a ratio.</summary>
    public static bool IsSplit(CorporateActionType type) =>
        type is CorporateActionType.Split or CorporateActionType.ReverseSplit;

    private static SplitRatio? ValidatePayload(CorporateActionType type, SplitRatio? splitRatio)
    {
        if (!IsSplit(type))
        {
            if (splitRatio is not null)
            {
                throw new DomainRuleViolationException(
                    "CorporateAction.RatioOnNonSplit",
                    $"A {type} does not carry a split ratio.");
            }

            return null;
        }

        if (splitRatio is null)
        {
            throw new DomainValidationException(
                nameof(splitRatio),
                "A split must carry the ratio it restates the series by. A split without a ratio "
                + "cannot restate anything, so it is not evidence of a split.");
        }

        // The one risk a separate ReverseSplit member introduces, closed here: a label that
        // disagrees with the ratio it labels. The ratio is the evidence; the member must match it,
        // so a contradiction is refused rather than stored for something later to trip over.
        if (type == CorporateActionType.ReverseSplit && !splitRatio.IsReverse)
        {
            throw new DomainRuleViolationException(
                "CorporateAction.ReverseSplitWithForwardRatio",
                $"A reverse split must reduce the share count, and {splitRatio.Canonical} increases "
                + "it. A reverse split is the smaller numerator, never a negative or a label.");
        }

        if (type == CorporateActionType.Split && splitRatio.IsReverse)
        {
            throw new DomainRuleViolationException(
                "CorporateAction.SplitWithReverseRatio",
                $"A forward split must increase the share count, and {splitRatio.Canonical} reduces "
                + "it. Record it as a ReverseSplit.");
        }

        return splitRatio;
    }
}
