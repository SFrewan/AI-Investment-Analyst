using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;

namespace AI.Investment.Application.Observability;

/// <summary>The paper account a dashboard may observe, with the mode it runs under.</summary>
public sealed record PaperExecutionState(PaperAccount Account, ExecutionMode Mode);

/// <summary>
/// Where the operations dashboard reads paper state from. Read only: it hands out the current account, and
/// the observatory only projects it.
/// </summary>
/// <remarks>
/// Paper persistence is deferred (PAPER-FOUNDATION-1-R), so the only shipping implementation is
/// <see cref="PaperExecutionStateNotConfigured"/>. A test or a future governed persistence stage supplies a
/// real one; nothing creates persistence to make the dashboard look populated.
/// </remarks>
public interface IPaperExecutionStateSource
{
    /// <summary>The current paper state, or null when none is configured.</summary>
    PaperExecutionState? Current();
}

/// <summary>Paper persistence is not configured. Answers null, which every panel renders as "not configured".</summary>
public sealed class PaperExecutionStateNotConfigured : IPaperExecutionStateSource
{
    public PaperExecutionState? Current() => null;
}

/// <summary>A recorded RK-1 assessment, with its sizing analysis when one was made.</summary>
public sealed record RecordedRiskAssessment(RiskAssessment Assessment, RiskSizingResult? Sizing);

/// <summary>Where the dashboard reads recorded risk assessments from.</summary>
public interface IRiskAssessmentSource
{
    /// <summary>False when no assessment store exists; the panel then says the results are unavailable.</summary>
    bool IsConfigured { get; }

    /// <summary>The most recent assessments, newest first, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<RecordedRiskAssessment> Recent(int limit);
}

/// <summary>RK-1 assessments are not persisted. Unavailable, never a pass.</summary>
public sealed class RiskAssessmentsNotRecorded : IRiskAssessmentSource
{
    public bool IsConfigured => false;

    public IReadOnlyList<RecordedRiskAssessment> Recent(int limit) => [];
}
