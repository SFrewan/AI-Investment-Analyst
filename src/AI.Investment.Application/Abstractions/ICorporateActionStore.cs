using AI.Investment.Domain.CorporateActions;

namespace AI.Investment.Application.Abstractions;

/// <summary>Appends corporate actions, and answers whether one is already held.</summary>
/// <remarks>
/// <para>
/// <strong>Append-only, and there is no update or delete method to leave off by mistake.</strong> The
/// persistence guard refuses both at <c>SaveChanges</c> anyway; this interface simply does not offer
/// them, so the refusal is never reached by a caller who thought the operation existed.
/// </para>
/// <para>
/// <strong>This is not a way around the safety seam.</strong> <see cref="AppendAsync"/> writes, so it
/// is only ever called from inside the effect the action gateway invokes after policy has permitted
/// the proposal - the write still needs an authorisation window and would be refused without one. An
/// architecture test asserts that the landing service is the only caller.
/// </para>
/// </remarks>
public interface ICorporateActionStore
{
    /// <summary>Appends one action. Must be called inside an authorised window.</summary>
    Task AppendAsync(CorporateAction action, CancellationToken cancellationToken = default);

    /// <summary>
    /// The action already held under <paramref name="deduplicationFingerprint"/>, if any.
    /// </summary>
    Task<CorporateAction?> FindByFingerprintAsync(
        string deduplicationFingerprint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Everything this source has already landed under <paramref name="sourceRecordId"/> for a
    /// security, whatever its content.
    /// </summary>
    /// <remarks>
    /// Distinct from the fingerprint lookup, and the distinction is the source-conflict rule: the
    /// fingerprint answers "the same claim?", this answers "the same source record?". A source that
    /// re-states one of its own records with different immutable content is a conflict, not a
    /// duplicate, and must be refused rather than appended beside the original as though the two
    /// were independent evidence.
    /// </remarks>
    Task<IReadOnlyList<CorporateAction>> FindBySourceRecordAsync(
        Domain.Securities.SecurityId securityId,
        Domain.Sources.SourceId sourceId,
        string sourceRecordId,
        CancellationToken cancellationToken = default);
}
