namespace AI.Investment.Dashboard.Services;

/*
    DASHBOARD-OPS-1: the shapes api/observability/* answers with, transcribed from the Application's
    OperationsObservatory views.

    Transport only. Codes travel as strings and are rendered through localized labels; nothing here
    decides, computes a risk number, sums a fill or infers eligibility. Nullable wherever the platform can
    decline to know something, so an absence reaches the screen as an absence rather than a zero.
    No field here may carry a credential, connection string, key, token or contact detail - a test
    enforces it.
*/

/// <summary>GET api/observability/status</summary>
public sealed record OperationalStatusDto(
    DateTime AsOfUtc,
    string SystemMode,
    string ExecutionMode,
    string ExecutionAccountState,
    string KillSwitchState,
    string PaperReadiness,
    string RealSecurityPaperEligibility,
    string LiveReadiness,
    string FinalShariahExecutionEligibility,
    string SemanticReplayHealth,
    string RiskFoundationHealth,
    string SecurityBaselineHealth,
    string ProductionWriteState,
    string PaperPersistence,
    bool ReadyToTrade,
    ResearchOverviewDto? Research,
    ShariahStatusDto? Shariah,
    SystemHealthDto? Health,
    IReadOnlyList<FreshnessItemDto>? Freshness,
    IReadOnlyList<BlockerDto>? Blockers,
    RuntimeEnvironmentDto? Environment = null);

/// <summary>PAPER-ENV-1: the environment class, migration state and fixed execution switches, as the platform reports them.</summary>
public sealed record RuntimeEnvironmentDto(string EnvironmentClass, string MigrationState, string PaperRuntimeWriter, string LiveExecution, string RealSecurityPaper, string? PaperInstrumentScope = null);

public sealed record ResearchOverviewDto(
    bool ResearchOnly,
    int SealedUniverseMembers,
    int UniverseAtCanonicalCutoff,
    int RankingEligibleAtCanonicalCutoff,
    string ScoreId,
    string ScoreVersion,
    string ScoreStatus,
    DateTime CanonicalCutoffUtc,
    DateTime LatestHistoricalRankingCutoffUtc,
    int HistoricalRankingDates,
    string PredictiveValidation,
    IReadOnlyList<string>? Limitations,
    string Source);

public sealed record ShariahStatusDto(
    IReadOnlyList<ShariahDimensionDto>? Dimensions,
    bool FinalExecutionEligible,
    string FinalExecutionEligibility,
    string FinalExecutionBasis);

public sealed record ShariahDimensionDto(
    string Dimension,
    string State,
    string PolicyVersion,
    int? Pass,
    int? Fail,
    int? Refused,
    string ResultDigest,
    string Source);

public sealed record SystemHealthDto(
    string SemanticReplay,
    string SemanticReplaySealedBy,
    IReadOnlyList<DigestDto>? SemanticReceipts,
    bool Rule344V3Created,
    int CriticalVulnerabilities,
    int HighVulnerabilities,
    IReadOnlyList<string>? TrackedModerateAdvisories,
    string SecurityAuditCommand,
    string Gate6Counts,
    string Gate6State,
    string PaperPersistence,
    string ProductionWrite,
    string Provenance,
    IReadOnlyList<string>? ExternalReviewBlockers);

public sealed record DigestDto(string Name, string Digest);

public sealed record FreshnessItemDto(string Input, string State, DateTime? AtUtc, string Detail);

public sealed record BlockerDto(string Code, string Detail, string Source);

/// <summary>GET api/observability/risk</summary>
public sealed record RiskPanelDto(string State, bool AuthorizesExecution, IReadOnlyList<RiskAssessmentDto>? Assessments)
{
    /// <summary>PAPER-HARDENING-1A: Healthy, GapDetected or Unavailable; absent from an older API reads as Unavailable.</summary>
    public RiskProjectionConsistencyDto? Consistency { get; init; }
}

public sealed record RiskProjectionConsistencyDto(
    string State,
    string Scope,
    long AuthoritativeAssessmentCount,
    long ProjectionAssessmentCount,
    long MissingAssessmentRows,
    long UnexpectedAssessmentRows,
    long AssessmentDigestMismatches,
    long MissingLimitResults,
    long UnexpectedLimitResults,
    string RepairStatus);

public sealed record RiskAssessmentDto(
    Guid AssessmentId,
    Guid ProposalId,
    Guid SecurityId,
    DateTime EvaluatedAtUtc,
    string Decision,
    string PolicyVersion,
    string PolicyDigest,
    string AssessmentDigest,
    string InputDigest,
    string PortfolioDigest,
    string MarketSnapshotDigest,
    IReadOnlyList<LimitResultDto>? Limits,
    RiskSizingDto? Sizing);

public sealed record LimitResultDto(string LimitKind, string Status, decimal? ObservedValue, decimal? LimitValue, string Unit, string ReasonCode);

public sealed record RiskSizingDto(
    string Classification,
    string Status,
    decimal? MaximumAllowedQuantity,
    decimal? MaximumAllowedNotional,
    string? Currency,
    string? BindingConstraint,
    string ReasonCode);

/// <summary>GET api/observability/paper</summary>
public sealed record PaperOperationsDto(
    DateTime ProjectedAtUtc,
    string PersistenceState,
    bool Configured,
    string ExecutionMode,
    string ExecutionAccountState,
    string KillSwitchState,
    PaperAccountDto? Account,
    IReadOnlyList<PaperOrderDto>? Orders,
    IReadOnlyList<PaperPositionDto>? Positions,
    IReadOnlyList<UnresolvedIdentityDto>? UnresolvedIdentities,
    IReadOnlyList<PaperFillDto>? Fills,
    PaperReconciliationDto? Reconciliation,
    IReadOnlyList<PaperAuditDto>? Audit,
    string? StateDigest,
    string? AuditDigest);

public sealed record PaperAccountDto(
    string AccountId,
    string Currency,
    decimal Cash,
    decimal ReservedCash,
    decimal PositionsAtCost,
    decimal Equity,
    decimal RealisedPnLBeforeFees,
    decimal Fees,
    decimal RealisedPnLNetOfFees,
    string State,
    bool ReconciliationRequired);

public sealed record PaperOrderDto(
    Guid OrderIntentId,
    Guid ProposalId,
    Guid SecurityId,
    string DisplayInstrument,
    string Side,
    decimal Quantity,
    decimal FilledQuantity,
    decimal RemainingQuantity,
    string OrderType,
    decimal? LimitPrice,
    string TimeInForce,
    string State,
    DateTime CreatedAtUtc,
    Guid RiskAssessmentId,
    Guid PolicyDecisionId,
    string ExecutionMode,
    string IdempotencyKeyDigest,
    string ReconciliationState,
    int FillCount,
    IReadOnlyList<PaperTransitionDto>? Transitions);

public sealed record PaperTransitionDto(long Sequence, string From, string To, DateTime AtUtc, string Reason);

public sealed record PaperPositionDto(
    Guid SecurityId,
    string DisplayInstrument,
    decimal Quantity,
    decimal? AverageCost,
    decimal CostBasis,
    decimal RealisedPnL,
    decimal? UnrealisedPnL,
    string IdentityState);

public sealed record UnresolvedIdentityDto(string DisplayInstrument, string Change, decimal Quantity, DateTime OccurredAtUtc, string IdentityState);

public sealed record PaperFillDto(
    string FillId,
    Guid OrderIntentId,
    Guid SecurityId,
    string Side,
    decimal Quantity,
    decimal? ReferencePrice,
    decimal FillPrice,
    string SlippageModel,
    decimal Fees,
    string FeeModel,
    DateTime FilledAtUtc,
    int Sequence,
    string FillPolicyVersion,
    string MarketSnapshotDigest);

public sealed record PaperReconciliationDto(
    string State,
    bool AccountReconciliationRequired,
    int OrdersAwaitingReconciliation,
    DateTime? LastReconciledAtUtc,
    IReadOnlyList<ReconciliationItemDto>? Items)
{
    /// <summary>PAPER-HARDENING-1A: the last reconciliation's summary and the successful watermark.</summary>
    public PaperReconciliationSummaryDto? Summary { get; init; }

    public IReadOnlyList<ReconciliationExceptionDto>? Exceptions { get; init; }
}

public sealed record PaperReconciliationSummaryDto(
    int PersistenceVersion,
    string Kind,
    string Status,
    long? SuccessfulWatermarkSequence,
    long? PreviousSuccessfulWatermarkSequence,
    long ComparedThroughSequence,
    int RelevantOrderCount,
    int MatchedCount,
    int MismatchCount,
    string? StatementDigest);

public sealed record ReconciliationExceptionDto(string Subject, string Status, string Detail);

public sealed record ReconciliationItemDto(string Subject, string Status);

public sealed record PaperAuditDto(long Sequence, DateTime AtUtc, string Kind, string Subject, string Detail);

/// <summary>
/// Which presentation tone a platform status code gets. Presentation only: it colours a chip and decides
/// nothing.
/// </summary>
/// <remarks>
/// Deliberately few codes are positive, and none of them is "ready" or "eligible": an operations page in
/// which everything glows green hides the blocked states it exists to show. An unrecognised code is
/// <c>warn</c>, never <c>ok</c>, so a new backend state can never render as healthy by accident.
/// </remarks>
public static class StatusTone
{
    private static readonly HashSet<string> Positive = new(StringComparer.Ordinal)
    {
        "Matched", "Pass", "Resolved", "NoCriticalOrHigh", "GreenAtLastSeal", "None", "UnchangedAtLastVerification", "Within",
    };

    private static readonly HashSet<string> Negative = new(StringComparer.Ordinal)
    {
        "Blocked", "Killed", "Engaged", "Unknown", "Fail", "Refused", "ReconciliationRequired", "Ambiguous", "Stale",
        "QuantityMismatch", "CashMismatch", "MissingInternal", "MissingExternal", "IdentityUnresolved", "Unavailable",
        "Rejected", "AttentionRequired", "Overdue", "TooLargeToProject", "HistoryUnavailable", "GapDetected", "Mismatched", "RiskProjectionRepairRequiresSourceEvidence",
        "Exceeded", "PendingExternalShariahReview", "NotARealSecurityShariahBasis",
    };

    private static readonly HashSet<string> Neutral = new(StringComparer.Ordinal)
    {
        "Disengaged", "Normal", "Recorded", "RecordedAtSeal", "InMemoryReadModel", "Submitted", "Filled", "PartiallyFilled",
        "Cancelled", "Expired", "Created", "RiskAccepted", "PolicyAccepted", "Buy", "Sell", "ResearchAndObservation", "Persisted", "ControlledPaperEnvironment", "NotWired", "Enabled", "DeclaredControlledInstrumentsOnly",
    };

    public static string For(string? code) =>
        code is null ? "warn"
        : Positive.Contains(code) ? "ok"
        : Negative.Contains(code) ? "bad"
        : Neutral.Contains(code) ? "idle"
        : "warn";
}

/// <summary>PAPER-REAL-READINESS-1: one strategy limit, as the API reports it. Read only.</summary>
public sealed record StrategyLimitDto(string Kind, decimal? Ceiling, decimal? Observed, string Status);

/// <summary>PAPER-REAL-READINESS-1: one registered strategy and its measured exposure. Read only.</summary>
public sealed record StrategyDto(
    Guid StrategyId,
    string StrategyKey,
    int Version,
    string DisplayNameKey,
    bool Enabled,
    bool PaperEligible,
    bool LiveEligible,
    string RiskPolicyReference,
    string Currency,
    string ExposureState,
    decimal? GrossNotional,
    decimal? NetNotional,
    int? OpenPositions,
    int? OpenOrders,
    decimal? DailyNewNotional,
    IReadOnlyList<StrategyLimitDto>? Limits,
    string? LatestRiskDecision,
    DateTime? LatestRiskAtUtc);

public sealed record StrategyPanelDto(string State, string? ObservedAccountId, bool AuthorizesExecution, IReadOnlyList<StrategyDto>? Strategies);

public sealed record EligibilityGateDto(string Gate, string Status, string Reason);

/// <summary>PAPER-REAL-READINESS-1: the real-security eligibility breakdown, gate by gate. It authorises nothing.</summary>
public sealed record EligibilityBreakdownDto(Guid SecurityId, string Decision, bool AuthorizesExecution, string ShariahState, IReadOnlyList<EligibilityGateDto>? Gates);
