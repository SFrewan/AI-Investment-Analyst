using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;

namespace AI.Investment.Application.Observability;

/// <summary>The paper account a dashboard may observe, with the mode it runs under.</summary>
public sealed record PaperExecutionState(PaperAccount Account, ExecutionMode Mode);

/// <summary>Why paper state is, or is not, available to observe.</summary>
public enum PaperPersistenceState
{
    /// <summary>No paper store and no observed account are configured.</summary>
    NotConfigured = 0,

    /// <summary>A store is configured, but the paper schema is not deployed to this database (migration not applied).</summary>
    SchemaNotDeployed = 1,

    /// <summary>The schema is deployed and an account is named, but no such account has been persisted.</summary>
    NoAccount = 2,

    /// <summary>The account was reloaded from its persisted record and reproduced its stored digests.</summary>
    Persisted = 3,

    /// <summary>An in-memory account supplied directly (tests and future in-process hosts); nothing is persisted.</summary>
    InMemory = 4,

    /// <summary>The persisted history is larger than a dashboard read may load; it is refused, never truncated silently.</summary>
    TooLargeToProject = 5,

    /// <summary>
    /// PAPER-HARDENING-1B: the @2 account cannot be read safely (no snapshot validates, its tail is inconsistent, or the tail
    /// exceeds the active-tail guard). Refused, never repaired or guessed; the operator rebuild or an investigation is needed.
    /// </summary>
    HistoryUnavailable = 6,
}

/// <summary>One read of paper state: why it is or is not available, and the state when it is.</summary>
public sealed record PaperExecutionRead(PaperPersistenceState Persistence, PaperExecutionState? State)
{
    public static PaperExecutionRead NotConfigured { get; } = new(PaperPersistenceState.NotConfigured, null);
}

/// <summary>
/// Where the operations dashboard reads paper state from. Read only: it hands out the current account, and the
/// observatory only projects it.
/// </summary>
/// <remarks>
/// The Application default is <see cref="PaperExecutionStateNotConfigured"/>. PAPER-PERSISTENCE-1's Infrastructure source
/// reads a persisted account through <c>IPaperAccountStore.LoadAsync</c>, which verifies the account reproduces its stored
/// digests. Reading never writes and never enables paper execution.
/// </remarks>
public interface IPaperExecutionStateSource
{
    Task<PaperExecutionRead> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>No paper state is configured. Every panel renders this as "not configured".</summary>
public sealed class PaperExecutionStateNotConfigured : IPaperExecutionStateSource
{
    public Task<PaperExecutionRead> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(PaperExecutionRead.NotConfigured);
}

/// <summary>PAPER-HARDENING-1B: one bounded read of the paper operations view, straight from persisted projections.</summary>
public sealed record PaperOperationsRead(PaperPersistenceState Persistence, PaperOperationsView? View)
{
    public static PaperOperationsRead NotConfigured { get; } = new(PaperPersistenceState.NotConfigured, null);
}

/// <summary>
/// PAPER-HARDENING-1B: the dashboard's bounded paper read. It builds the view from persisted, bounded queries - the account
/// summary from the newest snapshot plus its tail, the latest 200 orders, fills and audit rows, the latest reconciliation and
/// the watermark - and never rebuilds the account's full history. Read only; it has no commands.
/// </summary>
public interface IPaperOperationsReadSource
{
    Task<PaperOperationsRead> ReadAsync(KillSwitchState killSwitch, DateTime projectedAtUtc, CancellationToken cancellationToken = default);
}

/// <summary>No bounded source is configured; the observatory falls back to <see cref="IPaperExecutionStateSource"/>.</summary>
public sealed class PaperOperationsReadNotConfigured : IPaperOperationsReadSource
{
    public Task<PaperOperationsRead> ReadAsync(KillSwitchState killSwitch, DateTime projectedAtUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(PaperOperationsRead.NotConfigured);
}

/// <summary>A recorded RK-1 assessment, with its sizing analysis when one was made.</summary>
public sealed record RecordedRiskAssessment(RiskAssessment Assessment, RiskSizingResult? Sizing);

/// <summary>Why recorded risk assessments are, or are not, available.</summary>
public enum RiskRecordState
{
    NotConfigured = 0,
    SchemaNotDeployed = 1,
    Available = 2,
}

/// <summary>One bounded read of recorded assessments, newest first.</summary>
public sealed record RiskAssessmentRead(RiskRecordState State, IReadOnlyList<RecordedRiskAssessment> Assessments)
{
    public static RiskAssessmentRead NotConfigured { get; } = new(RiskRecordState.NotConfigured, []);
}

/// <summary>Where the dashboard reads recorded risk assessments from. Read only.</summary>
public interface IRiskAssessmentSource
{
    /// <summary>The most recent assessments, newest first, at most <paramref name="limit"/>.</summary>
    Task<RiskAssessmentRead> RecentAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// PAPER-HARDENING-1A: whether the risk read model agrees with the paper accounts' authoritative audit. Read only; nothing
    /// is repaired. A source that cannot check says Unavailable - never Healthy.
    /// </summary>
    Task<RiskProjectionConsistency> ConsistencyAsync(CancellationToken cancellationToken = default) => Task.FromResult(RiskProjectionConsistency.Unavailable);
}

/// <summary>
/// PAPER-HARDENING-1A: the risk projection consistency census. Authoritative: every RiskAssessed entry in a paper account's
/// audit (it names the assessment id and its digest). Projection: the risk_assessments and risk_limit_results rows.
/// </summary>
/// <param name="State">Healthy (every count zero), GapDetected, or Unavailable (not checked).</param>
/// <param name="MissingLimitResults">
/// Assessments whose stored limit results are missing or altered: with <paramref name="LimitResultsDigestVerified"/>, those
/// whose rows do not reproduce the assessment digest (which binds every limit result); otherwise those with no limit row.
/// </param>
/// <param name="RepairStatus">
/// None, or RiskProjectionRepairRequiresSourceEvidence: the audit names a missing assessment and its digest but not its limit
/// results, so it cannot be rebuilt - nothing is synthesised.
/// </param>
public sealed record RiskProjectionConsistency(
    string State,
    string Scope,
    long AuthoritativeAssessmentCount,
    long ProjectionAssessmentCount,
    long MissingAssessmentRows,
    long UnexpectedAssessmentRows,
    long AssessmentDigestMismatches,
    long MissingLimitResults,
    long UnexpectedLimitResults,
    bool LimitResultsDigestVerified,
    string RepairStatus,
    IReadOnlyList<Guid> MissingAssessmentIds)
{
    public const string Healthy = "Healthy";
    public const string GapDetected = "GapDetected";
    public const string NotChecked = "Unavailable";
    public const string RepairRequiresSourceEvidence = "RiskProjectionRepairRequiresSourceEvidence";

    public static RiskProjectionConsistency Unavailable { get; } = new(NotChecked, "none", 0, 0, 0, 0, 0, 0, 0, false, "None", []);

    public long Gaps => MissingAssessmentRows + UnexpectedAssessmentRows + AssessmentDigestMismatches + MissingLimitResults + UnexpectedLimitResults;
}

/// <summary>No assessment store is configured. Unavailable, never a pass.</summary>
public sealed class RiskAssessmentsNotRecorded : IRiskAssessmentSource
{
    public Task<RiskAssessmentRead> RecentAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult(RiskAssessmentRead.NotConfigured);
}

/// <summary>PAPER-ENV-1: what this host is and what its database holds, as the dashboard shows it.</summary>
public sealed record RuntimeEnvironmentView(
    string EnvironmentClass,
    string MigrationState,
    string PaperRuntimeWriter,
    string LiveExecution,
    string RealSecurityPaper,
    string PaperInstrumentScope = "None");

/// <summary>Describes the running environment. Read only.</summary>
public interface IRuntimeEnvironmentDescriptor
{
    Task<RuntimeEnvironmentView> DescribeAsync(CancellationToken cancellationToken = default);
}

/// <summary>No environment declared and nothing checked. The writer is not wired, Live is disabled and real-security paper is blocked regardless.</summary>
public sealed class RuntimeEnvironmentNotDeclared : IRuntimeEnvironmentDescriptor
{
    public Task<RuntimeEnvironmentView> DescribeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new RuntimeEnvironmentView("Unknown", "NotChecked", "NotWired", "Disabled", "Blocked"));
}
