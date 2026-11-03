namespace AI.Investment.Application.Observability;

/*
    DASHBOARD-OPS-1: the read-only shapes the operations dashboard is served.

    Every member is a primitive, a string, an instant, an identifier or a list of these records - never a
    domain type - so nothing behind the wire (an aggregate, a venue, a store, a secret) can be reached by
    serialising one. Enum values travel as their stable names; the dashboard maps them to localized labels
    and never parses them into decisions. A missing fact is null or an explicit "NotConfigured" /
    "Unavailable" code, never a zero and never a pass.
*/

/// <summary>The top-level operational status. Nothing in it can read as "ready to trade".</summary>
public sealed record OperationalStatusView(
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
    ResearchOverviewView Research,
    ShariahStatusView Shariah,
    SystemHealthView Health,
    IReadOnlyList<FreshnessItemView> Freshness,
    IReadOnlyList<BlockerView> Blockers,
    RuntimeEnvironmentView Environment);

/// <summary>The research state. Research only: no score here is an execution recommendation.</summary>
public sealed record ResearchOverviewView(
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
    IReadOnlyList<string> Limitations,
    string Source);

/// <summary>Each Shari'ah dimension separately, and the final execution-grade answer apart from them.</summary>
public sealed record ShariahStatusView(
    IReadOnlyList<ShariahDimensionView> Dimensions,
    bool FinalExecutionEligible,
    string FinalExecutionEligibility,
    string FinalExecutionBasis);

/// <summary>One dimension: its state, and its research counts when the dimension has them.</summary>
public sealed record ShariahDimensionView(
    string Dimension,
    string State,
    string PolicyVersion,
    int? Pass,
    int? Fail,
    int? Refused,
    string ResultDigest,
    string Source);

/// <summary>Operational health as recorded by the sealed baselines, stated with where each figure comes from.</summary>
public sealed record SystemHealthView(
    string SemanticReplay,
    string SemanticReplaySealedBy,
    IReadOnlyList<DigestView> SemanticReceipts,
    bool Rule344V3Created,
    int CriticalVulnerabilities,
    int HighVulnerabilities,
    IReadOnlyList<string> TrackedModerateAdvisories,
    string SecurityAuditCommand,
    string Gate6Counts,
    string Gate6State,
    string PaperPersistence,
    string ProductionWrite,
    string Provenance,
    IReadOnlyList<string> ExternalReviewBlockers);

public sealed record DigestView(string Name, string Digest);

/// <summary>How current one input is. A stale or unrecorded input is said to be so; nothing is refreshed.</summary>
public sealed record FreshnessItemView(string Input, string State, DateTime? AtUtc, string Detail);

/// <summary>One standing blocker. Blockers are listed even when every other module is green.</summary>
public sealed record BlockerView(string Code, string Detail, string Source);

/// <summary>RK-1 risk assessments. Acceptance authorises nothing; sizing is analysis.</summary>
public sealed record RiskPanelView(
    string State,
    bool AuthorizesExecution,
    IReadOnlyList<RiskAssessmentView> Assessments);

public sealed record RiskAssessmentView(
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
    IReadOnlyList<LimitResultView> Limits,
    RiskSizingView? Sizing);

public sealed record LimitResultView(string LimitKind, string Status, decimal? ObservedValue, decimal? LimitValue, string Unit, string ReasonCode);

/// <summary>Sizing, classified as analysis. It is never an executable quantity.</summary>
public sealed record RiskSizingView(
    string Classification,
    string Status,
    decimal? MaximumAllowedQuantity,
    decimal? MaximumAllowedNotional,
    string? Currency,
    string? BindingConstraint,
    string ReasonCode);

/// <summary>Paper operations, or a plain statement that paper state is not configured.</summary>
public sealed record PaperOperationsView(
    DateTime ProjectedAtUtc,
    string PersistenceState,
    bool Configured,
    string ExecutionMode,
    string ExecutionAccountState,
    string KillSwitchState,
    PaperAccountView? Account,
    IReadOnlyList<PaperOrderView> Orders,
    IReadOnlyList<PaperPositionView> Positions,
    IReadOnlyList<UnresolvedIdentityView> UnresolvedIdentities,
    IReadOnlyList<PaperFillView> Fills,
    PaperReconciliationView Reconciliation,
    IReadOnlyList<PaperAuditView> Audit,
    string? StateDigest,
    string? AuditDigest);

public sealed record PaperAccountView(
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

public sealed record PaperOrderView(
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
    IReadOnlyList<PaperTransitionView> Transitions);

public sealed record PaperTransitionView(long Sequence, string From, string To, DateTime AtUtc, string Reason);

/// <summary>A position, keyed by SecurityId. The display instrument is a label only.</summary>
public sealed record PaperPositionView(
    Guid SecurityId,
    string DisplayInstrument,
    decimal Quantity,
    decimal? AverageCost,
    decimal CostBasis,
    decimal RealisedPnL,
    decimal? UnrealisedPnL,
    string IdentityState);

/// <summary>A legacy position event with no SecurityId. Shown, never merged into a position by its label.</summary>
public sealed record UnresolvedIdentityView(string DisplayInstrument, string Change, decimal Quantity, DateTime OccurredAtUtc, string IdentityState);

/// <summary>One fill. Multiple fills per order are normal; each is its own row, keyed by FillId.</summary>
public sealed record PaperFillView(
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

public sealed record PaperReconciliationView(
    string State,
    bool AccountReconciliationRequired,
    int OrdersAwaitingReconciliation,
    DateTime? LastReconciledAtUtc,
    IReadOnlyList<ReconciliationItemView> Items);

public sealed record ReconciliationItemView(string Subject, string Status);

public sealed record PaperAuditView(long Sequence, DateTime AtUtc, string Kind, string Subject, string Detail);
