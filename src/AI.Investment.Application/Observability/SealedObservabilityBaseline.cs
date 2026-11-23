namespace AI.Investment.Application.Observability;

/// <summary>
/// The sealed stage facts the operations dashboard reports, each copied from the declaration or verified
/// report that seals it and named with that source.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Recorded, not re-measured.</strong> These figures are what the named stages measured and sealed.
/// The API does not recompute them (that is <c>scripts/run-semantic-replay.ps1</c>'s job, against the
/// evidence database), and it does not read the repository at runtime. Every view that carries one says so
/// through its <c>Provenance</c> or <c>Source</c>.
/// </para>
/// <para>
/// <strong>Pinned against the declarations.</strong> <c>DashboardOpsRuleTests</c> parses the sealed JSON
/// under <c>declarations/</c> and fails if any figure here drifts from it, so this file cannot quietly
/// become a second, stale copy of a sealed result.
/// </para>
/// <para>
/// No value here is a threshold or a rule. Nothing decides on them; they are displayed.
/// </para>
/// </remarks>
public static class SealedObservabilityBaseline
{
    // ---- semantic replay (REPRO-SEAL-1) -------------------------------------------------------------------

    public const string SemanticReplayDeclaration = "declarations/reproducibility/post-security-semantic-replay.json";

    public const string SemanticReplaySealedBy = "REPRO-SEAL-1";

    public const string MarketCapReceipt = "e09f9c846806720b39e796d7f0d43cf35e4fea854bfbca77877cb931aae76ed2";

    public const string DebtV1Result = "7794d25181574d743df6047a639463f72b9e5685ba2e6408fcf75a9879be4281";

    public const string DebtV2Result = "b25121c557b0cd863f05d4489822079b82d0511dcb74cfe1ac8b74e44e0d5b9c";

    public const string DebtV3Result = "778e6430dd7e78e6e296e67ce77865b4e15f03495720fb5609bcec0e9c6f6a5b";

    public const string Rule344V1Result = "5f27079795bcfb7e583554cf07a1a44d8b0dd8dc479882c4a2a80989a3ec3ff2";

    public const string Rule344V2Result = "241dd8e129180de197111989e503732cee9234e98c7acfddf7e166dd48e798a3";

    public const bool Rule344V3Created = false;

    // ---- Shari'ah research results ------------------------------------------------------------------------

    /// <summary>Rule 3/4/2 under Total Debt V3 (research policy result).</summary>
    public const int Rule342Pass = 794;

    public const int Rule342Fail = 554;

    public const int Rule342Refused = 728;

    /// <summary>Rule 3/4/4 V2 (research policy result).</summary>
    public const int Rule344V2Pass = 0;

    public const int Rule344V2Fail = 55;

    public const int Rule344V2Refused = 4525;

    public const string ActivityInterpretationDeclaration = "declarations/shariah-review/owner-activity-npi-research-interpretation.json";

    public const string ActivityInterpretationDigest = "2cd8d039f8dc68396e4ff94029b0ec0635cea9ba0f50a39651420542d88dd5c1";

    public const string OwnershipReviewPackageDeclaration = "declarations/shariah-review/npi-ownership-external-review-package.json";

    public const string OwnershipReviewPackageDigest = "75d25e5a338a8ffb1e63bc24d6f31a9a0b29a4547f260bc8dc14bda6fdb4c2bc";

    // ---- research (INT-1C / INT-1D) -----------------------------------------------------------------------

    public const string ResearchValidationReport = "artifacts/verify/int-1d-historical-ranking-validation.md";

    public const int SealedUniverseMembers = 400;

    public const int UniverseAtCanonicalCutoff = 308;

    public const int RankingEligibleAtCanonicalCutoff = 282;

    public static readonly DateTime CanonicalCutoffUtc = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    public static readonly DateTime LatestHistoricalRankingCutoffUtc = new(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);

    public const int HistoricalRankingDates = 57;

    /// <summary>INT-1D's predictive-value verdict: a signal was observed, and it is not validated.</summary>
    public const string PredictiveValidation = "SignalObservedNotValidated";

    public static IReadOnlyList<string> ResearchLimitations { get; } =
    [
        "ResearchOrderingNotRecommendation",
        "WeightsUnvalidated",
        "QuintileOrderingNonMonotone",
        "HoldoutMagnitudeBelowDevelopment",
        "OutcomeCoverageVariesByQuintile",
        "SingleUniverseMarketAndWindow",
    ];

    // ---- security and production (SEC-HOTFIX-1-R, DOM-6A) -------------------------------------------------

    public const int CriticalVulnerabilities = 0;

    public const int HighVulnerabilities = 0;

    public static IReadOnlyList<string> TrackedModerateAdvisories { get; } = ["AngleSharp"];

    public const string SecurityAuditCommand = "dotnet list package --vulnerable --include-transitive";

    public const string Gate6Declaration = "declarations/production-baseline-dom6a.json";

    public const string Gate6Counts = "400/350/108/109/102/5/0";

    // ---- standing blockers --------------------------------------------------------------------------------

    public const string OwnershipShariahReviewPending = "OwnershipShariahReviewPending";

    public const string FinalShariahExecutionGateBlocked = "FinalShariahExecutionGateBlocked";

    public const string RealSecurityPaperEligibilityBlocked = "RealSecurityPaperEligibilityBlocked";

    public const string PaperPersistenceDeferred = "PaperPersistenceDeferred";

    /// <summary>PAPER-REAL-READINESS-1: strategy identity and per-strategy limits exist; real-security strategy cap VALUES are an owner decision.</summary>
    public const string StrategyCapValuesOwnerDecisionPending = "StrategyCapValuesOwnerDecisionPending";

    /// <summary>PAPER-REAL-READINESS-1: the outbound provider network stays disabled until a deployment supplies a non-personal project contact.</summary>
    public const string ProjectContactDeploymentValuePending = "ProjectContactDeploymentValuePending";

    public const string KillSwitchNotDisengaged = "KillSwitchNotDisengaged";

    public const string PaperReconciliationRequired = "PaperReconciliationRequired";
}
