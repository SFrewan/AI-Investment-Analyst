using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Evidence;

/// <summary>
/// How much derived evidence the platform holds about a subject.
/// </summary>
/// <remarks>
/// One of the two axes a coverage question has, and on its own it answers nothing about whether
/// the figures can still be justified. See <see cref="RawEvidenceDurabilityStatus"/>.
/// </remarks>
public enum ObservationCoverageStatus
{
    /// <summary>Not assessed. Refused wherever a decision depends on it.</summary>
    Unjudged = 0,

    /// <summary>No observation of the required family at all.</summary>
    None = 1,

    /// <summary>
    /// Some of the required family, but not enough for the features that read it.
    /// </summary>
    Partial = 2,

    /// <summary>Enough of the required family for the declared feature contract.</summary>
    Sufficient = 3,
}

/// <summary>
/// Whether the authoritative provider bytes behind a subject's evidence still exist.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The second axis, and the one this repository has already lost once.</strong> The DOM-3C
/// build-output wipe removed roughly 1,580 raw documents, 418 of them SEC CompanyFacts. Every
/// observation normalised from them survived, so coverage looked untouched; what vanished was the
/// ability to re-derive, re-check or re-normalise any of it. A subject in that state has figures
/// that can only be trusted, never verified.
/// </para>
/// <para>
/// <see cref="HeldUnverified"/> is deliberately distinct from <see cref="HeldAndVerified"/>. A
/// manifest entry claiming an object exists is not the object; the byte-level check is what closes
/// the gap, and a planner that treated the claim as the proof would rediscover DOM-3C the next time
/// a directory was cleaned.
/// </para>
/// </remarks>
public enum RawEvidenceDurabilityStatus
{
    /// <summary>Not assessed. Refused wherever a decision depends on it.</summary>
    Unjudged = 0,

    /// <summary>No durable authoritative object is held for this subject.</summary>
    Absent = 1,

    /// <summary>An object is declared or present, but its content has not been verified.</summary>
    HeldUnverified = 2,

    /// <summary>An object is present and its bytes hash to the address it is filed under.</summary>
    HeldAndVerified = 3,
}

/// <summary>
/// What acquiring evidence for a subject would actually require.
/// </summary>
/// <remarks>
/// The output of the two axes together, and the thing an acquisition planner orders work by.
/// Reaching for a provider when the bytes are already held is the waste this exists to prevent;
/// treating a subject as finished when its bytes are gone is the dishonesty it exists to prevent.
/// </remarks>
public enum EvidenceAcquisitionNeed
{
    /// <summary>Not assessed.</summary>
    Unjudged = 0,

    /// <summary>Nothing to do: the observations are sufficient and the bytes are verified.</summary>
    None = 1,

    /// <summary>
    /// The bytes are held and verified but the observations are not there. Re-derivable offline,
    /// with no provider request.
    /// </summary>
    DerivableFromHeldEvidence = 2,

    /// <summary>
    /// The observations exist and the bytes do not. The figures stand but cannot be re-derived, so
    /// the subject is not finished even though its coverage looks complete.
    /// </summary>
    DurabilityBackfillRequired = 3,

    /// <summary>Neither observations nor bytes. A provider request is the only route.</summary>
    ProviderAcquisitionRequired = 4,

    /// <summary>The subject cannot be targeted at all - no usable provider key.</summary>
    NotTargetable = 5,
}

/// <summary>
/// One subject's position on both evidence axes, and what that implies.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two statuses, never one boolean.</strong> INT-1C′ measured 37 sealed members with
/// financial observations, of which only 10 had the authoritative bytes behind them. A single
/// "covered" flag would have called all 37 finished and carried a 27-member durability debt
/// forward invisibly - which is exactly what happened before this type existed.
/// </para>
/// <para>
/// <see cref="IsFullySatisfied"/> therefore requires both axes, and the architecture tests assert
/// that observation coverage alone can never produce it.
/// </para>
/// </remarks>
/// <param name="SubjectKey">The subject's portable business identity - a CIK, never a ticker.</param>
/// <param name="Coverage">What derived evidence exists.</param>
/// <param name="Durability">Whether the authoritative bytes behind it exist and verify.</param>
/// <param name="IsTargetable">Whether a provider request could be made for this subject at all.</param>
public sealed record SubjectEvidenceState(
    string SubjectKey,
    ObservationCoverageStatus Coverage,
    RawEvidenceDurabilityStatus Durability,
    bool IsTargetable = true)
{
    /// <summary>
    /// Whether this subject needs nothing further.
    /// </summary>
    /// <remarks>
    /// Both axes, and the verified form of the second. Nothing about
    /// <see cref="ObservationCoverageStatus.Sufficient"/> on its own reaches this property.
    /// </remarks>
    public bool IsFullySatisfied =>
        Coverage == ObservationCoverageStatus.Sufficient
        && Durability == RawEvidenceDurabilityStatus.HeldAndVerified;

    /// <summary>What acquiring evidence for this subject would require.</summary>
    public EvidenceAcquisitionNeed Need
    {
        get
        {
            if (Coverage == ObservationCoverageStatus.Unjudged
                || Durability == RawEvidenceDurabilityStatus.Unjudged)
            {
                throw new DomainRuleViolationException(
                    "SubjectEvidenceState.Unjudged",
                    $"'{SubjectKey}' has an unassessed axis ({Coverage}/{Durability}). An acquisition "
                    + "plan built on an unassessed subject would silently decide for it, and the "
                    + "fail-open reading of either axis is the one that ships a gap as coverage.");
            }

            if (IsFullySatisfied)
            {
                return EvidenceAcquisitionNeed.None;
            }

            var hasBytes = Durability == RawEvidenceDurabilityStatus.HeldAndVerified;
            var hasFigures = Coverage != ObservationCoverageStatus.None;

            // Held bytes come first whatever else is true: a subject whose evidence is already on
            // disk must never cost a provider request, and that ordering is the whole reason the
            // planner exists.
            if (hasBytes)
            {
                return EvidenceAcquisitionNeed.DerivableFromHeldEvidence;
            }

            if (!IsTargetable)
            {
                return EvidenceAcquisitionNeed.NotTargetable;
            }

            return hasFigures
                ? EvidenceAcquisitionNeed.DurabilityBackfillRequired
                : EvidenceAcquisitionNeed.ProviderAcquisitionRequired;
        }
    }

    /// <summary>The canonical line this state contributes to a partition digest.</summary>
    public string Canonical() => $"{SubjectKey}|{Coverage}|{Durability}|{Need}";
}
