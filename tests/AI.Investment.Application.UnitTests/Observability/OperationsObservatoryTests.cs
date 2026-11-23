using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Application.UnitTests.Fakes;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Application.UnitTests.Observability;

/// <summary>
/// DASHBOARD-OPS-1: the Application query facade. It reports the platform's own state, never fabricates any,
/// and never turns a missing fact into a pass.
/// </summary>
public sealed class OperationsObservatoryTests
{
    private static readonly DateTime T0 = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Currency Usd = Currency.Create("USD");
    private static readonly SecurityId A = new(Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
    private static readonly SecurityId B = new(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"));

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    private sealed class KillSwitchReader(KillSwitchState state) : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(state);
    }

    private sealed class FixedPaper(PaperExecutionState state) : IPaperExecutionStateSource
    {
        public Task<PaperExecutionRead> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaperExecutionRead(PaperPersistenceState.InMemory, state));
    }

    private sealed class FixedRisk(params RecordedRiskAssessment[] recorded) : IRiskAssessmentSource
    {
        public Task<RiskAssessmentRead> RecentAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RiskAssessmentRead(RiskRecordState.Available, [.. recorded.Take(limit)]));
    }

    private static OperationsObservatory Observatory(
        KillSwitchState killSwitch = KillSwitchState.Disengaged, IPaperExecutionStateSource? paper = null, IRiskAssessmentSource? risk = null) =>
        new(new KillSwitchReader(killSwitch), paper ?? new PaperExecutionStateNotConfigured(), risk ?? new RiskAssessmentsNotRecorded(), new FixedClock(T0), new RuntimeEnvironmentNotDeclared());

    // ---- a real paper account, driven through its own methods -----------------------------------------------

    private static OrderIntent Intent(SecurityId security, string ticker, decimal quantity, string key, RiskSide side = RiskSide.Buy) =>
        OrderIntent.Create("acct", Guid.NewGuid(), security, ticker, side, quantity, PaperOrderType.Market, null, PaperTimeInForce.Day, T0,
            Guid.NewGuid(), Guid.NewGuid(), key, ExecutionMode.Paper, OpportunityId.New());

    private static PaperFill Fill(PaperOrder order, decimal quantity, int number, decimal price = 100.1m) => new(
        PaperFillPolicyV1.FillId(order.Intent.OrderIntentId, number), order.Intent.OrderIntentId, order.Intent.SecurityId, order.Intent.Side,
        quantity, M(price), M(0m), T0.AddMinutes(number), number, PaperFillPolicyV1.Version, "FixedBasisPointsSlippageV1(10bp)", ZeroFeeSimulationV1.Version, "snapshot-digest", M(100m));

    private static PaperOrder Admit(PaperAccount account, OrderIntent intent)
    {
        var admission = account.Admit(intent, M(100.1m), killSwitchEngaged: false, T0);

        Assert.True(admission.Admitted, admission.Refusal.ToString());
        account.Submit(admission.Order!, T0);

        return admission.Order!;
    }

    private static PaperAccount FundedAccount(IEnumerable<PositionEvent>? legacy = null)
    {
        var account = new PaperAccount("acct", Usd, existingPositionEvents: legacy);
        account.Fund(M(100_000m), T0);

        return account;
    }

    // ---- status -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_with_the_shipping_sources_is_blocked_disabled_and_never_ready_to_trade()
    {
        var status = await Observatory().ReadStatusAsync();

        Assert.Equal("Disabled", status.ExecutionMode);
        Assert.Equal("NotConfigured", status.ExecutionAccountState);
        Assert.Equal("Disengaged", status.KillSwitchState);
        Assert.Equal("Blocked", status.PaperReadiness);
        Assert.Equal("Blocked", status.RealSecurityPaperEligibility);
        Assert.Equal("Blocked", status.LiveReadiness);
        Assert.Equal("PendingExternalReview", status.FinalShariahExecutionEligibility);
        Assert.Equal("None", status.ProductionWriteState);
        Assert.Equal("NotConfigured", status.PaperPersistence);
        Assert.False(status.ReadyToTrade);

        Assert.Equal(
            [
                SealedObservabilityBaseline.OwnershipShariahReviewPending,
                SealedObservabilityBaseline.FinalShariahExecutionGateBlocked,
                SealedObservabilityBaseline.RealSecurityPaperEligibilityBlocked,
                SealedObservabilityBaseline.PaperPersistenceDeferred,
                // PAPER-REAL-READINESS-1: strategy identity exists; the cap values and the project contact are the open decisions.
                SealedObservabilityBaseline.StrategyCapValuesOwnerDecisionPending,
                SealedObservabilityBaseline.ProjectContactDeploymentValuePending,
            ],
            status.Blockers.Select(b => b.Code));
    }

    [Fact]
    public async Task Shariah_dimensions_are_separate_and_the_final_answer_is_blocked()
    {
        var shariah = (await Observatory().ReadStatusAsync()).Shariah;

        Assert.False(shariah.FinalExecutionEligible);
        Assert.Equal(nameof(PaperEligibilityBasis.BlockedFinalShariahExecutionEligibilityUnresolved), shariah.FinalExecutionBasis);
        Assert.Equal(["BusinessActivity", "Rule342", "Rule344", "OwnershipNpiAuthority", "FinalExecutionEligibility"], shariah.Dimensions.Select(d => d.Dimension));

        var rule344 = shariah.Dimensions.Single(d => d.Dimension == "Rule344");
        Assert.Equal(("ResearchPolicyResult", 0, 55, 4525), (rule344.State, rule344.Pass, rule344.Fail, rule344.Refused));
        Assert.Equal("SealedResearchOnly", shariah.Dimensions.Single(d => d.Dimension == "BusinessActivity").State);
        Assert.Equal("PendingQualifiedExternalReview", shariah.Dimensions.Single(d => d.Dimension == "OwnershipNpiAuthority").State);
        Assert.Equal("Blocked", shariah.Dimensions.Single(d => d.Dimension == "FinalExecutionEligibility").State);
    }

    [Fact]
    public async Task Research_is_research_only_and_not_validated()
    {
        var research = (await Observatory().ReadStatusAsync()).Research;

        Assert.True(research.ResearchOnly);
        Assert.Equal("research.opportunity-score", research.ScoreId);
        Assert.Equal("SignalObservedNotValidated", research.PredictiveValidation);
        Assert.Contains("ResearchOrderingNotRecommendation", research.Limitations);
    }

    [Theory]
    [InlineData(KillSwitchState.Engaged)]
    [InlineData(KillSwitchState.Unknown)]
    public async Task A_kill_switch_that_is_not_disengaged_is_a_blocker(KillSwitchState state)
    {
        var status = await Observatory(state).ReadStatusAsync();

        Assert.Equal(state.ToString(), status.KillSwitchState);
        Assert.Contains(status.Blockers, b => b.Code == SealedObservabilityBaseline.KillSwitchNotDisengaged);
    }

    [Fact]
    public async Task Freshness_states_what_is_not_configured_and_fetches_nothing()
    {
        var freshness = (await Observatory().ReadStatusAsync()).Freshness.ToDictionary(f => f.Input, f => f.State, StringComparer.Ordinal);

        Assert.Equal("NotConfigured", freshness["MarketSnapshot"]);
        Assert.Equal("NotConfigured", freshness["LastRiskEvaluation"]);
        Assert.Equal("Recorded", freshness["LatestResearchCutoff"]);
        Assert.Equal("RecordedAtSeal", freshness["LastSemanticReplay"]);
    }

    // ---- N: risk ------------------------------------------------------------------------------------------

    [Fact]
    public async Task N_no_risk_store_is_unavailable_never_a_pass()
    {
        var risk = await Observatory().ReadRiskAsync();

        Assert.Equal("Unavailable", risk.State);
        Assert.False(risk.AuthorizesExecution);
        Assert.Empty(risk.Assessments);
    }

    [Fact]
    public async Task A_configured_but_empty_store_says_nothing_was_recorded()
    {
        Assert.Equal("NoAssessmentsRecorded", (await Observatory(risk: new FixedRisk()).ReadRiskAsync()).State);
    }

    [Fact]
    public async Task I_an_accepted_assessment_is_projected_as_recorded_and_authorises_nothing()
    {
        var assessment = new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), A, T0, RiskDecision.Accepted,
            [
                new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 10_010m, 50_000m, "USD", RiskReasonCode.None, "within"),
                new LimitCheckResult(LimitKind.MaxMarketDataAge, LimitCheckStatus.NotEvaluable, null, 300m, "seconds", RiskReasonCode.LimitConfigurationMissing, "missing"),
            ],
            "rk-1@1", "policy-digest", "portfolio-digest", "market-digest", "input-digest");
        var sizing = new RiskSizingResult(RiskSizingStatus.Sized, 499m, M(49_949.9m), LimitKind.MaxPositionSize, RiskReasonCode.None);
        var observatory = Observatory(risk: new FixedRisk(new RecordedRiskAssessment(assessment, sizing)));

        var risk = await observatory.ReadRiskAsync();
        var view = Assert.Single(risk.Assessments);

        Assert.Equal("Available", risk.State);
        Assert.False(risk.AuthorizesExecution);
        Assert.False(RiskAssessment.AuthorizesExecution);
        Assert.Equal("Accepted", view.Decision);
        Assert.Equal(assessment.Digest(), view.AssessmentDigest);
        Assert.Equal(("MaxMarketDataAge", "NotEvaluable", "LimitConfigurationMissing"), (view.Limits[1].LimitKind, view.Limits[1].Status, view.Limits[1].ReasonCode));
        Assert.Equal("Analysis", view.Sizing!.Classification);
        Assert.Equal(T0, (await observatory.ReadStatusAsync()).Freshness.Single(f => f.Input == "LastRiskEvaluation").AtUtc);
    }

    // ---- M: paper not configured ---------------------------------------------------------------------------

    [Fact]
    public async Task M_absent_paper_persistence_is_not_configured_with_no_history()
    {
        var paper = await Observatory().ReadPaperAsync();

        Assert.False(paper.Configured);
        Assert.Equal("NotConfigured", paper.PersistenceState);
        Assert.Equal("Disabled", paper.ExecutionMode);
        Assert.Null(paper.Account);
        Assert.Empty(paper.Orders);
        Assert.Empty(paper.Fills);
        Assert.Empty(paper.Positions);
        Assert.Equal("NotConfigured", paper.Reconciliation.State);
    }

    // ---- paper projections -------------------------------------------------------------------------------

    [Fact]
    public async Task Q_partial_fills_are_separate_rows_and_a_duplicate_fill_changes_nothing()
    {
        var account = FundedAccount();
        var order = Admit(account, Intent(A, "AAA", 100m, "key-1"));

        Assert.True(account.ApplyFill(Fill(order, 40m, 1)));
        Assert.True(account.ApplyFill(Fill(order, 60m, 2)));

        var source = new FixedPaper(new PaperExecutionState(account, ExecutionMode.Paper));
        var before = await Observatory(paper: source).ReadPaperAsync();
        var economics = account.StateDigest();

        Assert.False(account.ApplyFill(Fill(order, 60m, 2)));

        var after = await Observatory(paper: source).ReadPaperAsync();

        Assert.Equal(2, after.Fills.Count);
        Assert.Equal(2, after.Fills.Select(f => f.FillId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal([2, 1], after.Fills.Select(f => f.Sequence));
        Assert.All(after.Fills, f => Assert.Equal(100m, f.ReferencePrice));

        var row = Assert.Single(after.Orders);
        Assert.Equal(("Filled", 100m, 0m, 2), (row.State, row.FilledQuantity, row.RemainingQuantity, row.FillCount));
        // PAPER-HARDENING-1B: the economics (paper-account-state@1) are unchanged by the duplicate; the view shows the account's own
        // digest, paper-account-state@2, which binds the history head - so it moves with the FillDuplicateIgnored audit record.
        Assert.Equal(economics, account.StateDigest());
        Assert.Equal(before.Account, after.Account);
        Assert.Equal(before.Positions, after.Positions);
        Assert.Equal(account.CurrentStateDigest(), after.StateDigest);
        Assert.NotEqual(before.StateDigest, after.StateDigest);
        Assert.Contains(after.Audit, e => e.Kind == nameof(PaperAuditKind.FillDuplicateIgnored));
    }

    [Fact]
    public void Order_lifecycle_carries_every_identifier_and_a_shortened_idempotency_key()
    {
        var account = FundedAccount();
        var intent = Intent(A, "AAA", 10m, "a-long-and-private-idempotency-key");
        Admit(account, intent);

        var row = Assert.Single(OperationsObservatory.Project(new PaperExecutionState(account, ExecutionMode.Paper), KillSwitchState.Disengaged, T0).Orders);

        Assert.Equal((intent.OrderIntentId, intent.SecurityId.Value, intent.RiskAssessmentId, intent.PolicyDecisionId), (row.OrderIntentId, row.SecurityId, row.RiskAssessmentId, row.PolicyDecisionId));
        Assert.Equal("Paper", row.ExecutionMode);
        Assert.Equal("Submitted", row.State);
        Assert.StartsWith("sha256:", row.IdempotencyKeyDigest, StringComparison.Ordinal);
        Assert.Equal(23, row.IdempotencyKeyDigest.Length);
        Assert.DoesNotContain("idempotency-key", row.IdempotencyKeyDigest, StringComparison.Ordinal);
        Assert.Equal(["Created->RiskAccepted", "RiskAccepted->PolicyAccepted", "PolicyAccepted->Submitted"], row.Transitions.Select(t => t.From + "->" + t.To));
    }

    [Fact]
    public void J_one_ticker_on_two_securities_is_two_positions_and_legacy_events_stay_unresolved()
    {
        var legacy = PositionEvent.Record("SAME", PositionChange.Acquired, 7m, M(100m), M(0m), "legacy", OpportunityId.New(), T0);
        var account = new PaperAccount("acct", Usd, existingPositionEvents: [legacy]);
        account.Fund(M(100_000m), T0);

        var view = OperationsObservatory.Project(new PaperExecutionState(account, ExecutionMode.Paper), KillSwitchState.Disengaged, T0);

        var unresolved = Assert.Single(view.UnresolvedIdentities);
        Assert.Equal(("SAME", "IdentityUnresolved", 7m), (unresolved.DisplayInstrument, unresolved.IdentityState, unresolved.Quantity));
        Assert.Empty(view.Positions);

        var clean = FundedAccount();
        clean.ApplyFill(Fill(Admit(clean, Intent(A, "SAME", 10m, "k-a")), 10m, 1));
        clean.ApplyFill(Fill(Admit(clean, Intent(B, "SAME", 5m, "k-b")), 5m, 1));

        var positions = OperationsObservatory.Project(new PaperExecutionState(clean, ExecutionMode.Paper), KillSwitchState.Disengaged, T0).Positions;

        Assert.Equal(2, positions.Count);
        Assert.Equal([A.Value, B.Value], positions.Select(p => p.SecurityId).Order());
        Assert.All(positions, p => Assert.Equal(("SAME", "Resolved"), (p.DisplayInstrument, p.IdentityState)));
    }

    [Fact]
    public async Task P_an_ambiguous_order_requires_reconciliation_and_is_a_blocker()
    {
        var account = FundedAccount();
        var order = Admit(account, Intent(A, "AAA", 10m, "k-amb"));
        account.MarkAmbiguous(order, T0, "venue outcome unknown");

        var source = new FixedPaper(new PaperExecutionState(account, ExecutionMode.Paper));
        var view = await Observatory(paper: source).ReadPaperAsync();

        Assert.Equal("ReconciliationRequired", Assert.Single(view.Orders).ReconciliationState);
        Assert.Equal(("ReconciliationRequired", 1), (view.Reconciliation.State, view.Reconciliation.OrdersAwaitingReconciliation));
        Assert.Contains((await Observatory(paper: source).ReadStatusAsync()).Blockers, b => b.Code == SealedObservabilityBaseline.PaperReconciliationRequired);
    }

    [Fact]
    public void A_clean_reconciliation_is_matched_and_a_mismatch_is_not_repaired()
    {
        var account = FundedAccount();
        var order = Admit(account, Intent(A, "AAA", 10m, "k-rec"));
        account.ApplyFill(Fill(order, 10m, 1));

        account.Reconcile(new ExternalStatement([new ExternalOrderRecord(order.Intent.OrderIntentId, 10m)], [new ExternalPositionRecord(A, 10m)], account.Cash), T0);

        var clean = OperationsObservatory.Project(new PaperExecutionState(account, ExecutionMode.Paper), KillSwitchState.Disengaged, T0).Reconciliation;

        Assert.Equal("Matched", clean.State);
        Assert.All(clean.Items, i => Assert.Equal("Matched", i.Status));

        account.Reconcile(new ExternalStatement([new ExternalOrderRecord(order.Intent.OrderIntentId, 10m)], [new ExternalPositionRecord(A, 10m)], M(1m)), T0);

        var broken = OperationsObservatory.Project(new PaperExecutionState(account, ExecutionMode.Paper), KillSwitchState.Disengaged, T0).Reconciliation;

        Assert.Equal("ReconciliationRequired", broken.State);
        Assert.Contains(broken.Items, i => i is { Subject: "cash", Status: "CashMismatch" });
        Assert.True(broken.AccountReconciliationRequired);
    }

    [Theory]
    [InlineData("order:x=Matched;cash=CashMismatch", "Matched,CashMismatch")]
    [InlineData("order:x=Bogus", "Unknown")]
    [InlineData("order:x=99", "Unknown")]
    [InlineData("", "")]
    public void The_reconciliation_record_is_read_without_guessing(string detail, string expected)
    {
        Assert.Equal(expected, string.Join(',', OperationsObservatory.ParseReconciliation(detail).Select(i => i.Status)));
    }

    [Fact]
    public void A_repeated_reconciliation_subject_does_not_throw()
    {
        var statuses = OperationsObservatory.OrderStatuses(OperationsObservatory.ParseReconciliation("order:x=Matched;order:X=QuantityMismatch;cash=Matched"));

        Assert.Equal("QuantityMismatch", Assert.Single(statuses).Value);
    }

    [Fact]
    public async Task Lists_are_bounded()
    {
        Assert.Equal(200, OperationsObservatory.MaxRows);
        Assert.Single((await Observatory(risk: new FixedRisk(Enumerable.Range(0, 3).Select(_ => new RecordedRiskAssessment(
            new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), A, T0, RiskDecision.Refused, [], "v", "p", "o", "m", "i"), null)).ToArray())).ReadRiskAsync(limit: 1)).Assessments);
    }
}
