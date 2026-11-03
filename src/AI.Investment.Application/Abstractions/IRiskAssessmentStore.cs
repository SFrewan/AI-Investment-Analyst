using AI.Investment.Application.Observability;

namespace AI.Investment.Application.Abstractions;

/// <summary>
/// PAPER-PERSISTENCE-1: append-only storage of RK-1 assessments. An assessment is a decision record, writable whether or
/// not anything was authorised (a refusal must be recordable); it is never modified, and storing one authorises nothing.
/// </summary>
public interface IRiskAssessmentStore
{
    /// <summary>Appends one assessment. Returns false when an assessment with the same deterministic id is already stored.</summary>
    Task<bool> AppendAsync(RecordedRiskAssessment recorded, CancellationToken cancellationToken = default);
}
