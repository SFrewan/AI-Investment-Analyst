using AI.Investment.Application.Evidence;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;
using DomainKind = AI.Investment.Domain.CorporateActions.CorporateActionType;

namespace AI.Investment.Application.CorporateActions;

/// <summary>Why a landing attempt ended the way it did. One value, always reported.</summary>
/// <remarks>
/// Deliberately a closed set rather than free text: the audit trail is read by a person asking "why
/// is this split not in the platform?", and a sentence that varies by call site cannot be counted.
/// </remarks>
public enum CorporateActionLandingOutcome
{
    /// <summary>Unset. Never returned.</summary>
    Unknown = 0,

    /// <summary>Validated, translated, authorised and appended.</summary>
    Accepted = 1,

    /// <summary>The policy engine refused the proposal.</summary>
    DeniedByPolicy = 2,

    /// <summary>The platform already holds this exact claim from this source. Nothing was written.</summary>
    Duplicate = 3,

    /// <summary>No security could be resolved for the identifier at the stated instant.</summary>
    IdentityUnresolved = 4,

    /// <summary>More than one security matched. Refused rather than guessed.</summary>
    IdentityAmbiguous = 5,

    /// <summary>The sealed candidate contract refused the evidence.</summary>
    InvalidEvidence = 6,

    /// <summary>The claim is not a recordable action - unknown kind, bad ratio, impossible times.</summary>
    InvalidAction = 7,

    /// <summary>
    /// The same source record already landed with different immutable content. Refused, never
    /// overwritten.
    /// </summary>
    SourceConflict = 8,

    /// <summary>The kill switch was engaged.</summary>
    KillSwitch = 9,
}

/// <summary>What one landing attempt did, and why.</summary>
/// <param name="Outcome">The closed-set reason.</param>
/// <param name="Action">The appended action, when one was appended.</param>
/// <param name="ExistingId">The claim already held, for a duplicate or a source conflict.</param>
/// <param name="Detail">Operator-facing explanation. Never contains a credential.</param>
public sealed record CorporateActionLandingResult(
    CorporateActionLandingOutcome Outcome,
    CorporateAction? Action,
    CorporateActionId? ExistingId,
    string Detail)
{
    public bool IsAccepted => Outcome == CorporateActionLandingOutcome.Accepted;

    public static CorporateActionLandingResult Refused(
        CorporateActionLandingOutcome outcome,
        string detail) => new(outcome, null, null, detail);
}

/// <summary>
/// The one translation from the sealed evidence taxonomy to the domain taxonomy.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two enums exist on purpose, and this is the boundary between them.</strong> DOM-1 recorded
/// the duplication as a LOW and deferred the decision; the decision is that the wire enum stays
/// exactly as it is. <c>CorporateActionCandidateRule</c> folds the action type into the
/// <c>corporate-action@1</c> content hash, so renumbering or renaming a member would change the hash
/// of evidence already validated under it - and a content hash that moves is not a content hash.
/// The domain enum is free to differ in future without touching the wire.
/// </para>
/// <para>
/// <strong>Exhaustive and fail-closed.</strong> Every wire member maps to exactly one domain member;
/// <c>Unknown</c> and any value outside the sealed set refuse. There is no default arm that maps an
/// unrecognised kind onto something plausible, because the plausible choice would be a guess wearing
/// a type.
/// </para>
/// </remarks>
public static class CorporateActionKindMap
{
    /// <summary>Maps a wire kind to its domain kind, or returns false.</summary>
    public static bool TryToDomain(WireKind wire, out DomainKind domain)
    {
        switch (wire)
        {
            case WireKind.Split:
                domain = DomainKind.Split;
                return true;
            case WireKind.ReverseSplit:
                domain = DomainKind.ReverseSplit;
                return true;
            case WireKind.CashDistribution:
                domain = DomainKind.CashDistribution;
                return true;
            case WireKind.StockDistribution:
                domain = DomainKind.StockDistribution;
                return true;
            case WireKind.SpinOff:
                domain = DomainKind.SpinOff;
                return true;
            case WireKind.MergerConversion:
                domain = DomainKind.MergerConversion;
                return true;
            case WireKind.SecurityCancellation:
                domain = DomainKind.SecurityCancellation;
                return true;
            case WireKind.Unknown:
            default:
                domain = DomainKind.Unknown;
                return false;
        }
    }

    /// <summary>The reverse direction, for a caller holding a domain kind.</summary>
    public static bool TryToWire(DomainKind domain, out WireKind wire)
    {
        switch (domain)
        {
            case DomainKind.Split:
                wire = WireKind.Split;
                return true;
            case DomainKind.ReverseSplit:
                wire = WireKind.ReverseSplit;
                return true;
            case DomainKind.CashDistribution:
                wire = WireKind.CashDistribution;
                return true;
            case DomainKind.StockDistribution:
                wire = WireKind.StockDistribution;
                return true;
            case DomainKind.SpinOff:
                wire = WireKind.SpinOff;
                return true;
            case DomainKind.MergerConversion:
                wire = WireKind.MergerConversion;
                return true;
            case DomainKind.SecurityCancellation:
                wire = WireKind.SecurityCancellation;
                return true;
            case DomainKind.Unknown:
            default:
                wire = WireKind.Unknown;
                return false;
        }
    }
}

/// <summary>
/// Turns a validated <see cref="CorporateActionCandidate"/> into a <see cref="CorporateAction"/>, or
/// refuses with a reason.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A candidate is not an entity, and this is the only place one becomes the other.</strong>
/// A candidate is proposed, nullable-everywhere, evidence-bound information that the sealed F6v rule
/// has validated and hashed. An entity is accepted, fully-populated, immutable domain evidence.
/// There is no implicit mapping, no convention-based copying and no path from a candidate to
/// <c>DbSet.Add</c> that does not pass through here.
/// </para>
/// <para>
/// <strong>The ratio conversion is the one lossy step, and it is stated rather than hidden.</strong>
/// The sealed candidate carries <c>decimal? RatioNewSharesPerOldShare</c> - a quotient - while the
/// domain holds two exact halves. A quotient of 4 becomes 4/1 exactly; a quotient of 0.125 becomes
/// 0.125/1, which is the same number but no longer spells "one for eight". Nothing is rounded here
/// and orientation is preserved, but the vendor's original spelling cannot be recovered from a
/// quotient that has already been divided. Carrying both halves on the candidate would fix it, and
/// that means changing a sealed contract - a DOM-3 decision, not one to take silently here.
/// </para>
/// </remarks>
public static class CorporateActionTranslation
{
    /// <summary>The rule version recorded on every action this translator produces.</summary>
    public const string NormalizationRule = CorporateActionCandidateRule.ContentHashHeader;

    /// <summary>The rule version recorded on an action translated from a @2 candidate.</summary>
    public const string NormalizationRuleV2 = CorporateActionV2Rule.ContentHashHeader;

    /// <summary>
    /// Translates a <c>corporate-action@2</c> candidate, whose ratio is exact.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same boundary as the <c>@1</c> overload and deliberately not a second pipeline: it
    /// produces the same <see cref="CorporateAction"/>, through the same landing service, into the
    /// same append-only table. Only the ratio's provenance differs.
    /// </para>
    /// <para>
    /// <strong>There is no lossy step here.</strong> The <c>@1</c> overload has to re-express a
    /// quotient as <c>q/1</c>, which is faithful to the number it was given but has already lost the
    /// vendor's spelling. <c>@2</c> carries both halves from the archived document, so the domain's
    /// <c>SplitRatio</c> receives exactly what the source stated - and when both are available,
    /// this is the one to use.
    /// </para>
    /// </remarks>
    public static CorporateActionLandingResult TranslateV2(
        CorporateActionCandidateV2 candidate,
        DateTime publishedAtUtc,
        DateTime recordedAtUtc,
        CorporateActionSupersession? supersession = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.SecurityId is not { } securityId || securityId.Value == Guid.Empty)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.IdentityUnresolved,
                "The candidate names no security.");
        }

        if (!CorporateActionKindMap.TryToDomain(candidate.ActionType, out var kind))
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                $"'{candidate.ActionType}' is not a corporate action kind this platform records.");
        }

        if (candidate.EffectiveDate is not { } effectiveDate)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                "The candidate states no effective date, and an effective date is never inferred.");
        }

        if (candidate.SourceId is not { } sourceId || candidate.EvidenceContentHash is not { } evidenceHash)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidEvidence,
                "The candidate names no source or references no archived evidence.");
        }

        SplitRatio? ratio = null;

        if (CorporateAction.IsSplit(kind))
        {
            if (candidate.Ratio is not { } halves)
            {
                return CorporateActionLandingResult.Refused(
                    CorporateActionLandingOutcome.InvalidAction,
                    "A split must carry exact halves. They are read from the archived document and "
                    + "never reconstructed from a quotient.");
            }

            // Exactly as stated. No division, no rounding, no re-expression.
            ratio = SplitRatio.Create(halves.Numerator, halves.Denominator);
        }
        else if (candidate.Ratio is not null)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                $"A {kind} does not carry a split ratio.");
        }

        try
        {
            var action = CorporateAction.Record(
                CorporateActionId.New(),
                securityId,
                kind,
                CorporateActionDates.Create(
                    effectiveDate,
                    publishedAtUtc,
                    recordedAtUtc,
                    announcedAtUtc: ToInstant(candidate.AnnouncedDate),
                    exDate: null,
                    recordDate: candidate.RecordDate,
                    payableDate: candidate.PayableDate),
                CorporateActionEvidence.Create(
                    sourceId,
                    candidate.SourceRecordId ?? string.Empty,
                    evidenceHash,
                    NormalizationRuleV2),
                ratio,
                supersession);

            return new CorporateActionLandingResult(
                CorporateActionLandingOutcome.Accepted,
                action,
                null,
                $"{kind} for {securityId} effective {effectiveDate:yyyy-MM-dd} "
                + $"ratio {ratio?.Canonical ?? "-"}.");
        }
        catch (Exception error) when (error is Domain.Exceptions.DomainValidationException
            or Domain.Exceptions.DomainRuleViolationException or ArgumentException)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                error.Message);
        }
    }

    /// <summary>
    /// Translates, or refuses. <paramref name="candidate"/> must already have been accepted by
    /// <see cref="CorporateActionCandidateRule.Validate"/>.
    /// </summary>
    public static CorporateActionLandingResult Translate(
        CorporateActionCandidate candidate,
        string sourceRecordId,
        DateTime publishedAtUtc,
        DateTime recordedAtUtc,
        CorporateActionSupersession? supersession = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.SecurityId is not { } securityId || securityId.Value == Guid.Empty)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.IdentityUnresolved,
                "The candidate names no security. A corporate action is attached to a SecurityId and "
                + "a ticker is never a substitute.");
        }

        if (!CorporateActionKindMap.TryToDomain(candidate.ActionType, out var kind))
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                $"'{candidate.ActionType}' is not a corporate action kind this platform records.");
        }

        if (candidate.EffectiveDate is not { } effectiveDate)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                "The candidate states no effective date, and an effective date is never inferred.");
        }

        if (candidate.SourceId is not { } sourceId)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidEvidence,
                "The candidate names no source.");
        }

        if (candidate.EvidenceContentHash is not { } evidenceHash)
        {
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidEvidence,
                "The candidate references no archived evidence.");
        }

        var ratioResult = BuildRatio(kind, candidate.RatioNewSharesPerOldShare);

        if (ratioResult.Refusal is { } refusal)
        {
            return refusal;
        }

        try
        {
            var action = CorporateAction.Record(
                CorporateActionId.New(),
                securityId,
                kind,
                CorporateActionDates.Create(
                    effectiveDate,
                    publishedAtUtc,
                    recordedAtUtc,
                    announcedAtUtc: ToInstant(candidate.AnnouncedDate),
                    exDate: null,
                    recordDate: candidate.RecordDate,
                    payableDate: candidate.PayableDate),
                CorporateActionEvidence.Create(
                    sourceId,
                    sourceRecordId,
                    evidenceHash,
                    NormalizationRule),
                ratioResult.Ratio,
                supersession);

            return new CorporateActionLandingResult(
                CorporateActionLandingOutcome.Accepted,
                action,
                null,
                $"{kind} for {securityId} effective {effectiveDate:yyyy-MM-dd}.");
        }
        catch (Exception error) when (error is Domain.Exceptions.DomainValidationException
            or Domain.Exceptions.DomainRuleViolationException or ArgumentException)
        {
            // The domain refused. Reported rather than thrown onward: a candidate the boundary
            // accepted and the domain rejects is a finding about the boundary, and the caller needs
            // to record it beside the others rather than take an exception path.
            return CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                error.Message);
        }
    }

    /// <summary>
    /// The candidate's announcement is a date; the domain records an instant. Midnight UTC, and the
    /// widening is stated: no source states a time, so inventing one would be inventing evidence.
    /// </summary>
    private static DateTime? ToInstant(DateOnly? date) =>
        date is { } value
            ? DateTime.SpecifyKind(value.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc)
            : null;

    private static (SplitRatio? Ratio, CorporateActionLandingResult? Refusal) BuildRatio(
        DomainKind kind,
        decimal? quotient)
    {
        if (!CorporateAction.IsSplit(kind))
        {
            return quotient is null
                ? (null, null)
                : (null, CorporateActionLandingResult.Refused(
                    CorporateActionLandingOutcome.InvalidAction,
                    $"A {kind} carries no split ratio."));
        }

        if (quotient is not { } value)
        {
            return (null, CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                "A split must state the ratio it restates the series by."));
        }

        if (value <= 0m || value == 1m)
        {
            return (null, CorporateActionLandingResult.Refused(
                CorporateActionLandingOutcome.InvalidAction,
                $"'{value}' cannot restate a price. A ratio the platform cannot read is not a ratio "
                + "of one."));
        }

        // New shares per old share, with the old half exactly one: the quotient IS new-per-old, so
        // this is a faithful re-expression rather than a reconstruction of the vendor's spelling.
        return (SplitRatio.Create(value, 1m), null);
    }
}
