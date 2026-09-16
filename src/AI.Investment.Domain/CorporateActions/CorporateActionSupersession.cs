using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.CorporateActions;

/// <summary>How a later claim relates to the earlier one it names.</summary>
public enum CorporateActionSupersessionKind
{
    /// <summary>An original claim. It names no predecessor.</summary>
    None = 0,

    /// <summary>
    /// The named claim was about a real event, but stated it wrongly. This row states it correctly.
    /// </summary>
    Correction = 1,

    /// <summary>
    /// The named claim was withdrawn by its source: the event it described did not happen, or will
    /// not.
    /// </summary>
    /// <remarks>
    /// A cancellation is still an event in its own right. It does not remove the claim it names, and
    /// it does not pretend the claim was never made - for the whole interval between the two, the
    /// platform did believe the original, and a reconstruction of that interval must still say so.
    /// </remarks>
    Cancellation = 2,
}

/// <summary>
/// A later claim's relationship to the earlier claim it replaces.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is how a corrected corporate action is recorded, because the row cannot be
/// edited.</strong> The evidence base's rule is that a record of what happened is immutable, so a
/// vendor's correction arrives as a <em>new</em> row that names the one it supersedes. Nothing is
/// overwritten, and the superseded row is not touched - which is deliberate, and is the difference
/// between this design and a mutable status field.
/// </para>
/// <para>
/// <strong>Why the predecessor is not marked.</strong> Marking it would be an update to an
/// append-only row, and it would destroy the property that makes the whole model worth having: the
/// platform must be able to answer <em>"what did we believe on the 14th?"</em> as well as
/// <em>"what do we believe now?"</em>. If the original carried a <c>Superseded</c> flag, the first
/// question would be unanswerable, because the flag has no date. Instead "is this superseded, as at
/// T?" is a read: look for a row that names it and was published on or before T. Both states are
/// reconstructible, which is what the point-in-time contract requires.
/// </para>
/// <para>
/// <strong>What this deliberately does not decide.</strong> Which of two conflicting claims is
/// right. Two sources may both claim an action for the same security on the same date and disagree;
/// both are stored, both are readable, and neither supersedes the other unless a source says so.
/// Source precedence is a policy, the architecture does not define one, and inventing one here would
/// silently discard evidence.
/// </para>
/// </remarks>
public sealed record CorporateActionSupersession
{
    public const int MaxReasonLength = 200;

    private CorporateActionSupersession(
        CorporateActionId supersedes,
        CorporateActionSupersessionKind kind,
        string reason)
    {
        Supersedes = supersedes;
        Kind = kind;
        Reason = reason;
    }

    /// <summary>The earlier claim this one replaces.</summary>
    public CorporateActionId Supersedes { get; }

    /// <summary>Whether the earlier claim was restated or withdrawn.</summary>
    public CorporateActionSupersessionKind Kind { get; }

    /// <summary>Why, in the source's terms. A supersession without a reason is not evidence.</summary>
    public string Reason { get; }

    public static CorporateActionSupersession Create(
        CorporateActionId supersedes,
        CorporateActionSupersessionKind kind,
        string reason)
    {
        if (supersedes.Value == Guid.Empty)
        {
            throw new DomainValidationException(
                nameof(supersedes),
                "A supersession must name the corporate action it replaces.");
        }

        if (kind == CorporateActionSupersessionKind.None)
        {
            throw new DomainValidationException(
                nameof(kind),
                "A supersession must state whether it corrects or cancels the claim it names. "
                + "'None' describes an original claim, which carries no supersession at all.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainValidationException(
                nameof(reason),
                "A supersession must carry the reason the source gave for it.");
        }

        var trimmed = reason.Trim();

        if (trimmed.Length > MaxReasonLength)
        {
            throw new DomainValidationException(
                nameof(reason),
                $"A supersession reason may not exceed {MaxReasonLength} characters.");
        }

        return new CorporateActionSupersession(supersedes, kind, trimmed);
    }
}
