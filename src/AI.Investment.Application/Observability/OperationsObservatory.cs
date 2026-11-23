using System.Security.Cryptography;
using System.Text;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Domain.Securities;

namespace AI.Investment.Application.Observability;

/// <summary>
/// DASHBOARD-OPS-1: the Application query facade the operations dashboard reads through.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It reads.</strong> Its dependencies are a kill-switch <em>reader</em>, a paper-state source, a
/// risk-assessment source and a clock. It holds no gateway, venue, unit of work, write authorisation,
/// kill-switch administration or provider, and <c>DashboardOpsRuleTests</c> keeps it that way. It cannot
/// propose, approve, submit, cancel, enable, fund or reset anything.
/// </para>
/// <para>
/// <strong>Missing is never green.</strong> No paper state is "NotConfigured", no risk store is
/// "Unavailable", an unreadable kill switch is "Unknown", and the final Shari'ah execution answer comes from
/// the one shipping eligibility gate, which blocks every security.
/// </para>
/// <para>
/// <strong>Bounded.</strong> Every list is capped. Nothing here touches observations or evidence payloads;
/// the status view is built from the sealed baseline and two in-memory reads.
/// </para>
/// </remarks>
public sealed class OperationsObservatory
{
    public const int MaxRows = 200;

    /// <summary>A fixed identifier used only to ask the eligibility gate its standing answer.</summary>
    private static readonly SecurityId EligibilityProbe = new(Guid.Parse("00000000-0000-4000-8000-0000000000d1"));

    private readonly IKillSwitch _killSwitch;
    private readonly IPaperExecutionStateSource _paper;
    private readonly IRiskAssessmentSource _risk;
    private readonly IClock _clock;
    private readonly IRuntimeEnvironmentDescriptor _environment;
    private readonly IPaperOperationsReadSource _bounded;
    private readonly IPaperReadinessSource _readiness;

    public OperationsObservatory(IKillSwitch killSwitch, IPaperExecutionStateSource paper, IRiskAssessmentSource risk, IClock clock, IRuntimeEnvironmentDescriptor environment)
        : this(killSwitch, paper, risk, clock, environment, new PaperOperationsReadNotConfigured())
    {
    }

    /// <summary>
    /// PAPER-HARDENING-1B: with a bounded persisted source. When it is configured the dashboard reads paper state from it -
    /// bounded queries, never the account's full history; otherwise it falls back to <paramref name="paper"/>.
    /// </summary>
    public OperationsObservatory(IKillSwitch killSwitch, IPaperExecutionStateSource paper, IRiskAssessmentSource risk, IClock clock, IRuntimeEnvironmentDescriptor environment,
        IPaperOperationsReadSource bounded)
        : this(killSwitch, paper, risk, clock, environment, bounded, new PaperReadinessNotConfigured())
    {
    }

    /// <summary>PAPER-REAL-READINESS-1: with the strategy panel and real-security eligibility breakdown source.</summary>
    public OperationsObservatory(IKillSwitch killSwitch, IPaperExecutionStateSource paper, IRiskAssessmentSource risk, IClock clock, IRuntimeEnvironmentDescriptor environment,
        IPaperOperationsReadSource bounded, IPaperReadinessSource readiness)
    {
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
        _bounded = bounded ?? throw new ArgumentNullException(nameof(bounded));
        _killSwitch = killSwitch ?? throw new ArgumentNullException(nameof(killSwitch));
        _paper = paper ?? throw new ArgumentNullException(nameof(paper));
        _risk = risk ?? throw new ArgumentNullException(nameof(risk));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    /// <summary>The operational header, research, Shari'ah, health, freshness and blockers.</summary>
    public async Task<OperationalStatusView> ReadStatusAsync(CancellationToken cancellationToken = default)
    {
        var killSwitch = await _killSwitch.ReadAsync(null, cancellationToken).ConfigureAwait(false);
        var paper = await PaperStatusAsync(killSwitch, cancellationToken).ConfigureAwait(false);
        var gateBlocks = !new FinalShariahExecutionEligibilityGate().Evaluate(EligibilityProbe).Eligible;
        var risk = await _risk.RecentAsync(1, cancellationToken).ConfigureAwait(false);
        var latestRisk = risk.Assessments.Count > 0 ? risk.Assessments[0].Assessment.EvaluatedAtUtc : (DateTime?)null;
        var consistency = risk.State == RiskRecordState.Available ? await _risk.ConsistencyAsync(cancellationToken).ConfigureAwait(false) : RiskProjectionConsistency.Unavailable;
        var persistence = paper.Persistence;

        var shariah = Shariah(gateBlocks);
        var environment = await _environment.DescribeAsync(cancellationToken).ConfigureAwait(false);

        return new OperationalStatusView(
            _clock.UtcNow,
            SystemMode: "ResearchAndObservation",
            ExecutionMode: paper.ExecutionMode,
            ExecutionAccountState: paper.AccountState,
            KillSwitchState: killSwitch.ToString(),
            PaperReadiness: gateBlocks ? "Blocked" : "Unresolved",
            RealSecurityPaperEligibility: gateBlocks ? "Blocked" : "Unresolved",
            LiveReadiness: "Blocked",
            FinalShariahExecutionEligibility: shariah.FinalExecutionEligibility,
            SemanticReplayHealth: "GreenAtLastSeal",
            RiskFoundationHealth: "ReadyAnalysisOnly",
            SecurityBaselineHealth: SealedObservabilityBaseline.CriticalVulnerabilities == 0 && SealedObservabilityBaseline.HighVulnerabilities == 0
                ? "NoCriticalOrHigh"
                : "AttentionRequired",
            ProductionWriteState: "None",
            PaperPersistence: persistence,
            ReadyToTrade: false,
            Research(),
            shariah,
            Health(persistence),
            [
                new FreshnessItemView("MarketSnapshot", "NotConfigured", null, "no runtime market snapshot source; nothing is fetched to refresh one"),
                new FreshnessItemView("LatestResearchCutoff", "Recorded", SealedObservabilityBaseline.LatestHistoricalRankingCutoffUtc, SealedObservabilityBaseline.ResearchValidationReport),
                new FreshnessItemView("LastSemanticReplay", "RecordedAtSeal", null, SealedObservabilityBaseline.SemanticReplaySealedBy + "; re-run with scripts/run-semantic-replay.ps1"),
                new FreshnessItemView("LastRiskEvaluation", risk.State != RiskRecordState.Available ? risk.State.ToString() : latestRisk is null ? "NotRecorded" : "Recorded", latestRisk, "RK-1 assessments"),
            ],
            Blockers(gateBlocks, paper, persistence, killSwitch, consistency),
            environment);
    }

    /// <summary>Recorded RK-1 assessments, or Unavailable when none are recorded.</summary>
    public async Task<RiskPanelView> ReadRiskAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var read = await _risk.RecentAsync(Clamp(limit), cancellationToken).ConfigureAwait(false);

        if (read.State != RiskRecordState.Available)
        {
            return new RiskPanelView("Unavailable", AuthorizesExecution: false, []);
        }

        var recent = read.Assessments.Take(Clamp(limit)).ToList();
        var consistency = await _risk.ConsistencyAsync(cancellationToken).ConfigureAwait(false);

        return new RiskPanelView(recent.Count == 0 ? "NoAssessmentsRecorded" : "Available", AuthorizesExecution: false, [.. recent.Select(Project)])
        {
            Consistency = RiskProjectionConsistencyView.From(consistency),
        };
    }

    /// <summary>The paper account, or a not-configured view with empty lists.</summary>
    public async Task<PaperOperationsView> ReadPaperAsync(CancellationToken cancellationToken = default)
    {
        var killSwitch = await _killSwitch.ReadAsync(null, cancellationToken).ConfigureAwait(false);
        var now = _clock.UtcNow;

        var bounded = await _bounded.ReadAsync(killSwitch, now, cancellationToken).ConfigureAwait(false);

        if (bounded.Persistence != PaperPersistenceState.NotConfigured)
        {
            return bounded.View ?? new PaperOperationsView(now, Code(bounded.Persistence), Configured: false, ExecutionMode.Disabled.ToString(), "NotConfigured", killSwitch.ToString(),
                null, [], [], [], [], new PaperReconciliationView(Code(bounded.Persistence), false, 0, null, []), [], null, null);
        }

        var read = await _paper.ReadAsync(cancellationToken).ConfigureAwait(false);

        return read.State is { } state
            ? Project(state, killSwitch, now, Code(read.Persistence))
            : new PaperOperationsView(now, Code(read.Persistence), Configured: false, ExecutionMode.Disabled.ToString(), "NotConfigured", killSwitch.ToString(),
                null, [], [], [], [], new PaperReconciliationView(Code(read.Persistence), false, 0, null, []), [], null, null);
    }

    // ---- projections --------------------------------------------------------------------------------------

    /// <summary>Projects one RK-1 assessment. Pure; the decision is reported, never re-derived.</summary>
    public static RiskAssessmentView Project(RecordedRiskAssessment recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);

        var a = recorded.Assessment;
        var s = recorded.Sizing;

        return new RiskAssessmentView(
            a.AssessmentId, a.ProposalId, a.SecurityId.Value, a.EvaluatedAtUtc, a.Decision.ToString(), a.PolicyVersion, a.PolicyDigest, a.Digest(),
            a.InputDigest, a.PortfolioDigest, a.MarketSnapshotDigest,
            [.. a.LimitResults.Select(r => new LimitResultView(r.Kind.ToString(), r.Status.ToString(), r.ObservedValue, r.LimitValue, r.Unit, r.Reason.ToString()))],
            s is null ? null : new RiskSizingView("Analysis", s.Status.ToString(), s.MaximumAllowedQuantity, s.MaximumAllowedNotional?.Amount,
                s.MaximumAllowedNotional?.Currency.ToString(), s.BindingConstraint?.ToString(), s.Reason.ToString()));
    }

    /// <summary>
    /// Projects a paper account. Pure: the account's digests are unchanged by projecting. Reuses
    /// <see cref="PaperExecutionReadModel"/> for the account summary and positions.
    /// </summary>
    public static PaperOperationsView Project(PaperExecutionState state, KillSwitchState killSwitch, DateTime projectedAtUtc, string persistence = "InMemoryReadModel")
    {
        ArgumentNullException.ThrowIfNull(state);

        var account = state.Account;
        var view = PaperExecutionReadModel.Project(account, state.Mode, killSwitch, projectedAtUtc, recentFills: MaxRows);
        var summary = view.Account;
        var lastReconciliation = account.Reconciliations.Count > 0 ? account.Reconciliations[^1] : null;

        // PAPER-HARDENING-1A: a V1 record lists every comparison; a V2 record stores only its exceptions, and the account's
        // own Reconciled audit entry at that sequence lists every compared subject - bounded by the relevant set, never the
        // lifetime history.
        IReadOnlyList<ReconciliationItemView> reconciled = lastReconciliation is null ? []
            : lastReconciliation.PersistenceVersion == 2
                ? ParseReconciliation(account.Audit.LastOrDefault(a => a.Kind == PaperAuditKind.Reconciled && a.Sequence == lastReconciliation.Sequence)?.Detail ?? string.Empty)
                : [.. lastReconciliation.Result.Items.Select(i => new ReconciliationItemView(i.Subject, i.Status.ToString()))];
        var byOrder = OrderStatuses(reconciled);
        var orders = account.Orders;
        var awaiting = orders.Count(o => o.NeedsReconciliation);

        return new PaperOperationsView(
            projectedAtUtc,
            persistence,
            Configured: true,
            state.Mode.ToString(),
            account.State.ToString(),
            killSwitch.ToString(),
            new PaperAccountView(summary.AccountId, summary.Currency, summary.Cash, summary.ReservedCash, summary.PositionsAtCost, summary.Equity,
                summary.RealisedPnLBeforeFees, summary.Fees, summary.RealisedPnLNetOfFees, summary.State.ToString(), summary.ReconciliationRequired),
            [.. orders.OrderByDescending(o => o.Intent.CreatedAtUtc).ThenBy(o => o.Intent.OrderIntentId).Take(MaxRows).Select(o => new PaperOrderView(
                o.Intent.OrderIntentId, o.Intent.ProposalId, o.Intent.SecurityId.Value, o.Intent.DisplayInstrument, o.Intent.Side.ToString(), o.Intent.Quantity,
                o.FilledQuantity, o.RemainingQuantity, o.Intent.OrderType.ToString(), o.Intent.LimitPrice?.Amount, o.Intent.TimeInForce.ToString(), o.State.ToString(),
                o.Intent.CreatedAtUtc, o.Intent.RiskAssessmentId, o.Intent.PolicyDecisionId, o.Intent.ExecutionMode.ToString(), KeyDigest(o.Intent.IdempotencyKey),
                o.State switch
                {
                    PaperOrderState.Ambiguous => "Ambiguous",
                    PaperOrderState.ReconciliationRequired => "ReconciliationRequired",
                    _ => byOrder.GetValueOrDefault(o.Intent.OrderIntentId.ToString("D"), "NotReconciled"),
                },
                o.Fills.Count,
                [.. o.Transitions.Select(t => new PaperTransitionView(t.Sequence, t.From.ToString(), t.To.ToString(), t.AtUtc, t.Reason))]))],
            [.. view.Positions.Select(p => new PaperPositionView(p.SecurityId, p.DisplayInstrument, p.Quantity, p.AverageCost, p.CostBasis, p.RealisedPnL, p.UnrealisedPnL, "Resolved"))],
            [.. account.Positions.LegacyIdentityUnresolved.Take(MaxRows).Select(e => new UnresolvedIdentityView(e.Instrument, e.Change.ToString(), e.Quantity, e.OccurredAtUtc, "IdentityUnresolved"))],
            [.. orders.SelectMany(o => o.Fills)
                .OrderByDescending(f => f.FilledAtUtc).ThenBy(f => f.OrderIntentId).ThenByDescending(f => f.FillNumber).Take(MaxRows)
                .Select(f => new PaperFillView(f.FillId, f.OrderIntentId, f.SecurityId.Value, f.Side.ToString(), f.Quantity,
                    f.ReferencePrice.Amount, f.Price.Amount, f.SlippageModel, f.Fees.Amount, f.FeeModel, f.FilledAtUtc, f.FillNumber, f.FillPolicyVersion, f.MarketSnapshotDigest))],
            new PaperReconciliationView(
                account.ReconciliationRequired || awaiting > 0 ? "ReconciliationRequired"
                    : lastReconciliation is null ? "NotReconciled"
                    : reconciled.All(i => i.Status == nameof(ReconciliationStatus.Matched)) ? "Matched"
                    : "ReconciliationRequired",
                account.ReconciliationRequired,
                awaiting,
                lastReconciliation?.AtUtc,
                reconciled)
            {
                Summary = lastReconciliation is null ? null : new PaperReconciliationSummaryView(
                    lastReconciliation.PersistenceVersion,
                    lastReconciliation.Kind.ToString(),
                    lastReconciliation.Successful ? "Matched" : "Mismatched",
                    account.ReconciliationWatermark,
                    lastReconciliation.PreviousSuccessfulWatermark,
                    lastReconciliation.ComparedThroughSequence,
                    lastReconciliation.PersistenceVersion == 2 ? lastReconciliation.RelevantOrderCount : reconciled.Count(i => i.Subject.StartsWith("order:", StringComparison.Ordinal)),
                    lastReconciliation.PersistenceVersion == 2 ? lastReconciliation.MatchedCount : reconciled.Count(i => i.Status == nameof(ReconciliationStatus.Matched)),
                    lastReconciliation.PersistenceVersion == 2 ? lastReconciliation.MismatchCount : reconciled.Count(i => i.Status != nameof(ReconciliationStatus.Matched)),
                    lastReconciliation.StatementDigest),
                Exceptions = lastReconciliation is null ? [] : [.. lastReconciliation.Result.Items.Where(i => i.Status != ReconciliationStatus.Matched).Take(MaxRows)
                    .Select(i => new ReconciliationExceptionView(i.Subject, i.Status.ToString(), i.Detail))],
            },
            [.. account.Audit.Skip(Math.Max(0, account.Audit.Count - MaxRows)).Select(e => new PaperAuditView(e.Sequence, e.AtUtc, e.Kind.ToString(), e.Subject, e.Detail))],
            account.CurrentStateDigest(),
            account.CurrentAuditDigest());
    }

    /// <summary>A safe, shortened stand-in for an idempotency key: the first 16 hex digits of its SHA-256.</summary>
    public static string KeyDigest(string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKey);

        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))[..16].ToLowerInvariant();
    }

    /// <summary>Order id → last reconciliation status. A repeated subject never throws; the last record wins.</summary>
    public static Dictionary<string, string> OrderStatuses(IReadOnlyList<ReconciliationItemView> items) =>
        items.Where(i => i.Subject.StartsWith("order:", StringComparison.Ordinal))
            .GroupBy(i => i.Subject["order:".Length..], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Status, StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the account's own reconciliation record (<c>subject=Status;…</c>). An unknown status stays "Unknown".</summary>
    public static IReadOnlyList<ReconciliationItemView> ParseReconciliation(string detail) =>
        [.. (detail ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var at = part.LastIndexOf('=');
            var subject = at < 0 ? part : part[..at];
            var status = at < 0 ? string.Empty : part[(at + 1)..];

            return new ReconciliationItemView(subject, Enum.TryParse<ReconciliationStatus>(status, out var parsed) && Enum.IsDefined(parsed)
                ? parsed.ToString()
                : nameof(ReconciliationStatus.Unknown));
        })];

    // ---- composed sections --------------------------------------------------------------------------------

    private static ResearchOverviewView Research()
    {
        var score = ResearchScoreCatalogue.V1;

        return new ResearchOverviewView(
            ResearchOnly: true,
            SealedObservabilityBaseline.SealedUniverseMembers,
            SealedObservabilityBaseline.UniverseAtCanonicalCutoff,
            SealedObservabilityBaseline.RankingEligibleAtCanonicalCutoff,
            score.Key,
            score.Version.ToString(),
            "ResearchOrderingUnvalidatedWeights",
            SealedObservabilityBaseline.CanonicalCutoffUtc,
            SealedObservabilityBaseline.LatestHistoricalRankingCutoffUtc,
            SealedObservabilityBaseline.HistoricalRankingDates,
            SealedObservabilityBaseline.PredictiveValidation,
            SealedObservabilityBaseline.ResearchLimitations,
            SealedObservabilityBaseline.ResearchValidationReport);
    }

    private static ShariahStatusView Shariah(bool gateBlocks) => new(
        [
            new ShariahDimensionView("BusinessActivity", "SealedResearchOnly", "owner-activity-npi-research-interpretation", null, null, null,
                SealedObservabilityBaseline.ActivityInterpretationDigest, SealedObservabilityBaseline.ActivityInterpretationDeclaration),
            new ShariahDimensionView("Rule342", "ResearchPolicyResult", "TotalDebtV3", SealedObservabilityBaseline.Rule342Pass, SealedObservabilityBaseline.Rule342Fail,
                SealedObservabilityBaseline.Rule342Refused, SealedObservabilityBaseline.DebtV3Result, SealedObservabilityBaseline.SemanticReplayDeclaration),
            new ShariahDimensionView("Rule344", "ResearchPolicyResult", "Rule344V2", SealedObservabilityBaseline.Rule344V2Pass, SealedObservabilityBaseline.Rule344V2Fail,
                SealedObservabilityBaseline.Rule344V2Refused, SealedObservabilityBaseline.Rule344V2Result, SealedObservabilityBaseline.SemanticReplayDeclaration),
            new ShariahDimensionView("OwnershipNpiAuthority", "PendingQualifiedExternalReview", "npi-ownership-external-review-package", null, null, null,
                SealedObservabilityBaseline.OwnershipReviewPackageDigest, SealedObservabilityBaseline.OwnershipReviewPackageDeclaration),
            new ShariahDimensionView("FinalExecutionEligibility", gateBlocks ? "Blocked" : "Unresolved", nameof(FinalShariahExecutionEligibilityGate), null, null, null,
                string.Empty, "src/AI.Investment.Domain/Execution/PaperExecutionEligibility.cs"),
        ],
        FinalExecutionEligible: false,
        gateBlocks ? "PendingExternalReview" : "Unresolved",
        gateBlocks ? nameof(PaperEligibilityBasis.BlockedFinalShariahExecutionEligibilityUnresolved) : nameof(PaperEligibilityBasis.Unknown));

    private static SystemHealthView Health(string paperPersistence) => new(
        "GreenAtLastSeal",
        SealedObservabilityBaseline.SemanticReplaySealedBy,
        [
            new DigestView("MarketCap", SealedObservabilityBaseline.MarketCapReceipt),
            new DigestView("DebtV1", SealedObservabilityBaseline.DebtV1Result),
            new DigestView("DebtV2", SealedObservabilityBaseline.DebtV2Result),
            new DigestView("DebtV3", SealedObservabilityBaseline.DebtV3Result),
            new DigestView("Rule344V1", SealedObservabilityBaseline.Rule344V1Result),
            new DigestView("Rule344V2", SealedObservabilityBaseline.Rule344V2Result),
        ],
        SealedObservabilityBaseline.Rule344V3Created,
        SealedObservabilityBaseline.CriticalVulnerabilities,
        SealedObservabilityBaseline.HighVulnerabilities,
        SealedObservabilityBaseline.TrackedModerateAdvisories,
        SealedObservabilityBaseline.SecurityAuditCommand,
        SealedObservabilityBaseline.Gate6Counts,
        "UnchangedAtLastVerification",
        paperPersistence,
        "None",
        "RecordedBySealedStages",
        [SealedObservabilityBaseline.OwnershipShariahReviewPending]);

    /// <summary>What the status header needs about paper: from the bounded source when configured, else the state source.</summary>
    private sealed record PaperStatus(string Persistence, bool Available, string? AccountId, string ExecutionMode, string AccountState, bool ReconciliationRequired);

    private async Task<PaperStatus> PaperStatusAsync(KillSwitchState killSwitch, CancellationToken cancellationToken)
    {
        var bounded = await _bounded.ReadAsync(killSwitch, _clock.UtcNow, cancellationToken).ConfigureAwait(false);

        if (bounded.Persistence != PaperPersistenceState.NotConfigured)
        {
            var v = bounded.View;

            return new(Code(bounded.Persistence), v?.Account is not null, v?.Account?.AccountId, v?.ExecutionMode ?? ExecutionMode.Disabled.ToString(),
                v?.ExecutionAccountState ?? "NotConfigured",
                v is not null && (v.Reconciliation.AccountReconciliationRequired || v.Reconciliation.OrdersAwaitingReconciliation > 0));
        }

        var read = await _paper.ReadAsync(cancellationToken).ConfigureAwait(false);
        var paper = read.State;

        return new(Code(read.Persistence), paper is not null, paper?.Account.AccountId, (paper?.Mode ?? ExecutionMode.Disabled).ToString(),
            paper?.Account.State.ToString() ?? "NotConfigured",
            paper is not null && (paper.Account.ReconciliationRequired || paper.Account.Orders.Any(o => o.NeedsReconciliation)));
    }

    /// <summary>PAPER-REAL-READINESS-1: the registered strategies and their measured exposure. Read only; authorises nothing.</summary>
    public Task<StrategyPanelView> ReadStrategiesAsync(CancellationToken cancellationToken = default) =>
        _readiness.ReadStrategiesAsync(_clock.UtcNow, cancellationToken);

    /// <summary>
    /// PAPER-REAL-READINESS-1: the real-security eligibility AND-gate for one SecurityId, gate by gate. Read only; it never
    /// reports Halal, Compliant or Investable, and it authorises nothing.
    /// </summary>
    public async Task<EligibilityBreakdownView> ReadEligibilityAsync(Guid securityId, CancellationToken cancellationToken = default)
    {
        var killSwitch = await _killSwitch.ReadAsync(null, cancellationToken).ConfigureAwait(false);
        var facts = await _readiness.ReadFactsAsync(new SecurityId(securityId), killSwitch, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var breakdown = RealSecurityEligibilityEvaluator.Evaluate(facts);
        var shariah = breakdown.Gates.Single(g => g.Gate == RealSecurityGate.Shariah);

        return new EligibilityBreakdownView(securityId, breakdown.Decision.ToString(), RealSecurityEligibilityBreakdown.AuthorizesExecution,
            shariah.Reason == "QualifiedExternalShariahApprovalPending" ? "PendingExternalShariahReview" : "NotARealSecurityShariahBasis",
            [.. breakdown.Gates.Select(g => new EligibilityGateView(g.Gate.ToString(), g.Status.ToString(), g.Reason))]);
    }

    private static List<BlockerView> Blockers(bool gateBlocks, PaperStatus paper, string persistence, KillSwitchState killSwitch, RiskProjectionConsistency consistency)
    {
        var blockers = new List<BlockerView>
        {
            new(SealedObservabilityBaseline.OwnershipShariahReviewPending,
                "ownership-derived non-permissible income authority awaits a qualified external reviewer", SealedObservabilityBaseline.OwnershipReviewPackageDeclaration),
        };

        if (gateBlocks)
        {
            blockers.Add(new(SealedObservabilityBaseline.FinalShariahExecutionGateBlocked,
                "the only shipping eligibility source blocks every security", nameof(FinalShariahExecutionEligibilityGate)));
            blockers.Add(new(SealedObservabilityBaseline.RealSecurityPaperEligibilityBlocked,
                "no real security may be paper-traded until final execution-grade Shari'ah eligibility exists", nameof(FinalShariahExecutionEligibilityGate)));
        }

        if (!paper.Available)
        {
            blockers.Add(new(SealedObservabilityBaseline.PaperPersistenceDeferred,
                "no persisted paper account is available to this host (" + persistence + "); nothing is fabricated", "PAPER-PERSISTENCE-1"));
        }

        // PAPER-REAL-READINESS-1: strategy identity and per-strategy limits exist; the VALUES for any real-security strategy are
        // the owner's decision, and the provider network needs a deployment-supplied non-personal project contact.
        blockers.Add(new(SealedObservabilityBaseline.StrategyCapValuesOwnerDecisionPending,
            "per-strategy limits are implemented; real-security strategy cap values await an owner decision", "PAPER-REAL-READINESS-1"));
        blockers.Add(new(SealedObservabilityBaseline.ProjectContactDeploymentValuePending,
            "outbound providers require a non-personal project contact; none is deployed, so the provider network stays disabled", "PAPER-REAL-READINESS-1"));

        if (killSwitch != KillSwitchState.Disengaged)
        {
            blockers.Add(new(SealedObservabilityBaseline.KillSwitchNotDisengaged,
                "the kill switch is " + killSwitch.ToString() + "; Unknown is read as engaged", nameof(IKillSwitch)));
        }

        if (paper.Available && paper.ReconciliationRequired)
        {
            blockers.Add(new(SealedObservabilityBaseline.PaperReconciliationRequired,
                "internal and external records disagree, or an order outcome is ambiguous; nothing is auto-corrected", paper.AccountId!));
        }

        // PAPER-HARDENING-1A: the account audit names an assessment the risk read model does not hold (or holds differently).
        // Surfaced, never silently shown as "no assessment"; nothing is repaired here.
        if (consistency.State == RiskProjectionConsistency.GapDetected)
        {
            blockers.Add(new("RiskProjectionGapDetected",
                $"risk read model disagrees with the paper audit: missing {consistency.MissingAssessmentRows}, unexpected {consistency.UnexpectedAssessmentRows}, digest mismatches {consistency.AssessmentDigestMismatches}, missing limit results {consistency.MissingLimitResults}, orphan limit results {consistency.UnexpectedLimitResults}; {consistency.RepairStatus}",
                "RiskProjectionConsistencyChecker"));
        }

        return blockers;
    }

    /// <summary>The stable code a persistence state travels as. InMemory keeps its DASHBOARD-OPS-1 code.</summary>
    public static string Code(PaperPersistenceState state) => state == PaperPersistenceState.InMemory ? "InMemoryReadModel" : state.ToString();

    private static int Clamp(int limit) => limit < 1 ? 1 : Math.Min(limit, MaxRows);
}
