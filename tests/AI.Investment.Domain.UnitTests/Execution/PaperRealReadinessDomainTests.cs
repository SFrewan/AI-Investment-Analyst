using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Execution;

/// <summary>
/// PAPER-REAL-READINESS-1: strategy identity and registry, per-strategy risk combined with account risk, the order intent's
/// strategy with byte-compatible legacy encoding, the in-memory strategy exposure, and the real-security eligibility AND-gate.
/// </summary>
public sealed class PaperRealReadinessDomainTests
{
    private static readonly DateTime T0 = new(2026, 11, 24, 14, 0, 0, DateTimeKind.Utc);
    private static readonly Currency Usd = Currency.Create("USD");
    private static readonly SecurityId A = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001"));
    private static readonly SecurityId B = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000002"));
    private static readonly SecurityId Real = new(Guid.Parse("4e1d5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7"));
    private static readonly StrategyId S1 = StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-000000000001"));
    private static readonly StrategyId S2 = StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-000000000002"));

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    private static StrategyDefinition Strategy(StrategyId? id = null, bool enabled = true, bool paper = true, StrategyLimits? limits = null) =>
        StrategyDefinition.Create(id ?? S1, "controlled-synthetic", 1, "strategy.controlled-synthetic", enabled, paper, false, "pe1-controlled-paper@1", Usd,
            limits ?? new StrategyLimits(10_000m, 10_000m, 2, 5_000m, 8_000m, null));

    private static StrategyExposure Empty(StrategyId? id = null) => StrategyExposure.From(id ?? S1, Usd, T0, [], 0m);

    // ---- identity and registry --------------------------------------------------------------------------------------

    [Fact]
    public void A_strategy_is_never_live_eligible_and_its_definition_is_validated()
    {
        Assert.Throws<DomainRuleViolationException>(() =>
            StrategyDefinition.Create(S1, "x-strategy", 1, "k", true, true, liveEligible: true, "p", Usd, StrategyLimits.None));
        Assert.Throws<DomainValidationException>(() => StrategyDefinition.Create(S1, "Has Upper", 1, "k", true, true, false, "p", Usd, StrategyLimits.None));
        Assert.Throws<DomainValidationException>(() => StrategyDefinition.Create(S1, "ok-key", 0, "k", true, true, false, "p", Usd, StrategyLimits.None));
        Assert.Throws<DomainValidationException>(() => StrategyDefinition.Create(S1, "ok-key", 1, "k", true, true, false, "p", Usd, new StrategyLimits(-1m, null, null, null, null, null)));
        Assert.Throws<DomainValidationException>(() => StrategyId.Create(Guid.Empty));
        Assert.False(Strategy().LiveEligible);
    }

    [Fact]
    public void The_registry_resolves_by_StrategyId_only_and_fails_closed()
    {
        var registry = PaperStrategyRegistry.Create([Strategy(), StrategyDefinition.Create(S2, "other-strategy", 1, "k", false, true, false, "p", Usd, StrategyLimits.None)]);

        Assert.Equal(StrategyResolutionStatus.StrategyRequired, registry.Resolve(null).Status);
        Assert.Equal(StrategyResolutionStatus.StrategyUnknown, registry.Resolve(StrategyId.Create(Guid.NewGuid())).Status);
        Assert.Equal(StrategyResolutionStatus.StrategyDisabled, registry.Resolve(S2).Status);
        Assert.True(registry.Resolve(S1).Accepted);
        Assert.Equal(StrategyResolutionStatus.StrategyNotPaperEligible,
            PaperStrategyRegistry.Create([Strategy(paper: false)]).Resolve(S1).Status);

        // A duplicate id - or the same key and version under another id - is refused.
        Assert.Throws<DomainValidationException>(() => PaperStrategyRegistry.Create([Strategy(), Strategy()]));
        Assert.Throws<DomainValidationException>(() => PaperStrategyRegistry.Create([Strategy(), Strategy(S2)]));
    }

    // ---- the intent's strategy, idempotency and the @2 encoding ------------------------------------------------------

    private static OrderIntent Intent(StrategyId? strategy, string key = "k1", decimal quantity = 10m) =>
        OrderIntent.Create("acct", Guid.Parse("11111111-1111-4111-8111-111111111111"), A, "CPA", RiskSide.Buy, quantity, PaperOrderType.Market, null,
            PaperTimeInForce.Day, T0, Guid.Parse("22222222-2222-4222-8222-222222222222"), Guid.Parse("33333333-3333-4333-8333-333333333333"), key,
            ExecutionMode.Paper, new OpportunityId(Guid.Parse("44444444-4444-4444-8444-444444444444")), strategy);

    [Fact]
    public void A_legacy_intent_keeps_its_fingerprint_and_a_strategy_is_part_of_the_request()
    {
        var legacy = Intent(null);

        // Exactly the pre-1B fingerprint text: nothing is appended for an intent without a strategy.
        Assert.Equal("11111111-1111-4111-8111-111111111111|c0a7ed00-0000-0000-0000-000000000001|Buy|10|Market|-|Day", legacy.Fingerprint());
        Assert.Equal(legacy.Fingerprint() + "|strategy=" + S1, Intent(S1).Fingerprint());
        Assert.NotEqual(Intent(S1).Fingerprint(), Intent(S2).Fingerprint());

        // The id still derives from the account and key alone, so a strategy can never mint a second order for a key.
        Assert.Equal(legacy.OrderIntentId, Intent(S1).OrderIntentId);

        var account = new PaperAccount("acct", Usd);
        account.Fund(M(10_000m), T0);
        Assert.True(account.Admit(Intent(S1), M(10m), false, T0).Admitted);
        Assert.True(account.CheckIdempotency("k1", Intent(S1).Fingerprint()).Duplicate);
        Assert.Equal(PaperRefusalCode.IdempotencyConflict, account.CheckIdempotency("k1", Intent(S2).Fingerprint()).Refusal);
        Assert.EndsWith("|strategy=" + S1, account.Audit.Single(e => e.Kind == PaperAuditKind.IntentAdmitted).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void The_intent_record_encodes_a_strategy_only_when_present()
    {
        PaperAuditEntry Admitted(OrderIntent intent)
        {
            var account = new PaperAccount("acct", Usd);
            account.Fund(M(10_000m), T0);
            account.Admit(intent, M(10m), false, T0);

            return account.Audit.Single(e => e.Kind == PaperAuditKind.IntentAdmitted);
        }

        var legacyEntry = Admitted(Intent(null));
        var legacyBytes = PaperHistoryEncoding.Audit("acct", legacyEntry, PaperAccount.SnapshotOf(Order(Intent(null))), null, null);
        var strategyBytes = PaperHistoryEncoding.Audit("acct", legacyEntry, PaperAccount.SnapshotOf(Order(Intent(S1))), null, null);

        // The legacy record's bytes end at the reservation price; the strategy adds exactly "strategy@1" and the id.
        Assert.True(strategyBytes.Length > legacyBytes.Length);
        Assert.Equal(legacyBytes, strategyBytes[..legacyBytes.Length]);
        Assert.Contains("strategy@1", System.Text.Encoding.UTF8.GetString(strategyBytes[legacyBytes.Length..]), StringComparison.Ordinal);
    }

    private static PaperOrder Order(OrderIntent intent)
    {
        var account = new PaperAccount("acct", Usd);
        account.Fund(M(10_000m), T0);

        return account.Admit(intent, M(10m), false, T0).Order!;
    }

    // ---- strategy risk ----------------------------------------------------------------------------------------------

    [Fact]
    public void Each_strategy_limit_refuses_above_its_ceiling_and_an_unconfigured_core_limit_is_not_evaluable()
    {
        var input = new StrategyRiskInput(Strategy(), Empty());

        // 60 x 100 = 6,000: above the 5,000 single-security ceiling only.
        var single = StrategyRiskEvaluator.Evaluate(input, A, RiskSide.Buy, 60m, M(100m), null);
        Assert.Equal(LimitCheckStatus.Fail, single.Single(r => r.Kind == LimitKind.StrategyMaxSingleSecurityExposure).Status);
        Assert.Equal(RiskReasonCode.StrategySingleSecurityExposureExceeded, single.Single(r => r.Kind == LimitKind.StrategyMaxSingleSecurityExposure).Reason);
        Assert.Equal(LimitCheckStatus.Pass, single.Single(r => r.Kind == LimitKind.StrategyMaxGrossNotional).Status);

        // 90 x 100 = 9,000: above the 8,000 daily-new ceiling as well.
        Assert.Equal(LimitCheckStatus.Fail, StrategyRiskEvaluator.Evaluate(input, A, RiskSide.Buy, 90m, M(100m), null).Single(r => r.Kind == LimitKind.StrategyMaxDailyNewNotional).Status);

        // A third security when two are held: above the open-positions ceiling.
        var held = StrategyExposure.From(S1, Usd, T0, [new StrategyFillTotals(A, 1m, 10m, 0m, 0m, 0m), new StrategyFillTotals(B, 1m, 10m, 0m, 0m, 0m)], 0m);
        Assert.Equal(LimitCheckStatus.Fail,
            StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(), held), Real, RiskSide.Buy, 1m, M(10m), null).Single(r => r.Kind == LimitKind.StrategyMaxOpenPositions).Status);

        // No configured core limit is ever read as unlimited.
        var unconfigured = StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(limits: StrategyLimits.None), Empty()), A, RiskSide.Buy, 1m, M(10m), null);
        Assert.Equal(StrategyRiskEvaluator.CoreKinds.Order(), unconfigured.Select(r => r.Kind).Order());
        Assert.All(unconfigured, r => Assert.Equal((LimitCheckStatus.NotEvaluable, RiskReasonCode.LimitConfigurationMissing), (r.Status, r.Reason)));

        // A configured liquidity cap without an average daily volume is not evaluable; with one it is measured.
        var liquidity = Strategy(limits: new StrategyLimits(10_000m, null, 2, 5_000m, 8_000m, 0.1m));
        Assert.Equal(LimitCheckStatus.NotEvaluable, StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(liquidity, Empty()), A, RiskSide.Buy, 5m, M(10m), null)
            .Single(r => r.Kind == LimitKind.StrategyMaxLiquidityParticipation).Status);
        Assert.Equal(LimitCheckStatus.Fail, StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(liquidity, Empty()), A, RiskSide.Buy, 50m, M(10m), 100m)
            .Single(r => r.Kind == LimitKind.StrategyMaxLiquidityParticipation).Status);
    }

    [Fact]
    public void A_strategy_sells_only_what_it_holds_and_never_another_strategys_or_a_legacy_position()
    {
        var holding = StrategyExposure.From(S1, Usd, T0, [new StrategyFillTotals(A, 10m, 1_000m, 0m, 0m, 0m)], 0m);
        var within = StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(), holding), A, RiskSide.Sell, 10m, M(100m), null);
        Assert.DoesNotContain(within, r => r.Status != LimitCheckStatus.Pass);

        var beyond = StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(), holding), A, RiskSide.Sell, 11m, M(100m), null);
        Assert.Contains(beyond, r => (r.Status, r.Reason) == (LimitCheckStatus.Fail, RiskReasonCode.StrategySellExceedsStrategyHolding));

        // Another strategy's holding of A is not this strategy's.
        Assert.Contains(StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(S2), Empty(S2)), A, RiskSide.Sell, 1m, M(100m), null),
            r => r.Reason == RiskReasonCode.StrategySellExceedsStrategyHolding);

        // The wrong strategy's exposure, or another currency, is never evaluated.
        Assert.Equal(RiskReasonCode.StrategyExposureUnavailable, Assert.Single(StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(), Empty(S2)), A, RiskSide.Buy, 1m, M(1m), null)).Reason);
        Assert.Equal(RiskReasonCode.StrategyCurrencyMismatch,
            Assert.Single(StrategyRiskEvaluator.Evaluate(new StrategyRiskInput(Strategy(), Empty()), A, RiskSide.Buy, 1m, Money.Create(1m, Currency.Create("EUR")), null)).Reason);
    }

    private static readonly SecurityId Target = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    private static RiskAssessment Assess(decimal quantity, StrategyRiskInput? strategy, decimal accountCap = 10_000m) =>
        RiskAssessor.Assess(
            new RiskAssessmentRequest(
                ActionProposal.Create(CorrelationId.New(), Capability.SimulatedExecution, ActionType.Create("execution.simulated-order"),
                    ActionTarget.Create("Security", RiskPortfolioSnapshot.Key(Target)), new Parameters(),
                    ActionEconomics.Create(M(0m), M(quantity * 100m), ReversibilityClass.ReversibleWithCost), ProposedBy.Service("pr1", "1.0"), "k", T0),
                Target, RiskSide.Buy, quantity, M(100m), T0.AddMinutes(-1), null, null,
                RiskPortfolioSnapshot.Create(Usd, M(100_000m), M(100_000m), M(0m), M(0m), M(0m), null, null, []),
                strategy),
            RiskPolicy.Create("pr1@1", Usd, LimitSet.Create([Limit.OfMoney(LimitKind.MaxPositionSize, M(accountCap)), Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromHours(1))]),
                [LimitKind.MaxPositionSize, LimitKind.MaxMarketDataAge], 1m),
            T0);

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "pr1";
    }

    [Fact]
    public void Account_and_strategy_risk_are_both_required_under_the_one_rk1_precedence()
    {
        var strategy = new StrategyRiskInput(Strategy(), Empty());

        // Both pass: Accepted, and the assessment names the strategy.
        var both = Assess(10m, strategy);
        Assert.Equal(RiskDecision.Accepted, both.Decision);
        Assert.Equal(S1, both.StrategyId);

        // Strategy cap exceeded only (6,000 > 5,000 single-security; account cap 10,000): Refused.
        Assert.Equal(RiskDecision.Refused, Assess(60m, strategy).Decision);

        // Account cap exceeded only (account cap 1,000; strategy fine): Refused.
        Assert.Equal(RiskDecision.Refused, Assess(20m, strategy, accountCap: 1_000m).Decision);

        // Both exceeded: Refused.
        Assert.Equal(RiskDecision.Refused, Assess(60m, strategy, accountCap: 1_000m).Decision);

        // Strategy not evaluable and the account passes: NotEvaluable. With an account Fail: Refused (Fail > NotEvaluable).
        var unconfigured = new StrategyRiskInput(Strategy(limits: StrategyLimits.None), Empty());
        Assert.Equal(RiskDecision.NotEvaluable, Assess(10m, unconfigured).Decision);
        Assert.Equal(RiskDecision.Refused, Assess(20m, unconfigured, accountCap: 1_000m).Decision);

        // Without a strategy the assessment is exactly the account assessment it always was.
        var legacy = Assess(10m, null);
        Assert.Null(legacy.StrategyId);
        Assert.DoesNotContain(legacy.LimitResults, r => r.Kind.ToString().StartsWith("Strategy", StringComparison.Ordinal));
        Assert.NotEqual(legacy.InputDigest, both.InputDigest);
    }

    // ---- exposure ---------------------------------------------------------------------------------------------------

    [Fact]
    public void In_memory_exposure_counts_only_this_strategys_orders()
    {
        var account = new PaperAccount("acct", Usd);
        account.Fund(M(100_000m), T0);

        void Buy(string key, SecurityId security, decimal quantity, StrategyId? strategy)
        {
            var intent = OrderIntent.Create("acct", Guid.NewGuid(), security, "X", RiskSide.Buy, quantity, PaperOrderType.Market, null, PaperTimeInForce.Day, T0,
                Guid.NewGuid(), Guid.NewGuid(), key, ExecutionMode.Paper, OpportunityId.New(), strategy);
            var order = account.Admit(intent, M(10m), false, T0).Order!;
            account.Submit(order, T0);
        }

        Buy("legacy", A, 5m, null);
        Buy("other", A, 7m, S2);
        Buy("mine", A, 3m, S1);

        var exposure = PaperStrategyExposure.FromOrders(account.Orders, S1, Usd, T0);
        var position = Assert.Single(exposure.Positions);

        // Open (unfilled) at the reservation price: only this strategy's 3 x 10.
        Assert.Equal((A, 0m, 30m), (position.SecurityId, position.NetQuantity, position.OpenBuyNotional));
        Assert.Equal(30m, exposure.DailyNewNotional);
        Assert.Equal(30m, exposure.GrossNotional);
        Assert.Equal(1, exposure.OpenPositions);
        Assert.Empty(PaperStrategyExposure.FromOrders(account.Orders, StrategyId.Create(Guid.NewGuid()), Usd, T0).Positions);
    }

    // ---- real-security eligibility: the AND-gate, fail closed --------------------------------------------------------

    private static RealSecurityEligibilityFacts Facts(
        SecurityId? security = null, bool? inMaster = true, string? kind = "SecurityMaster", bool? instrument = true, ListingStatus? listing = ListingStatus.Listed,
        RealSecurityMarketData? market = null, RiskDecision? account = RiskDecision.Accepted, RiskDecision? strategy = RiskDecision.Accepted,
        AccountExecutionState? state = AccountExecutionState.Normal, bool? reconciliation = false, bool realSwitch = true, bool live = false,
        KillSwitchState kill = KillSwitchState.Disengaged) =>
        new(security ?? Real, T0, inMaster, kind, instrument, listing, market ?? new RealSecurityMarketData(M(10m), T0.AddMinutes(-1), "evidence:1", true),
            TimeSpan.FromMinutes(15), account, strategy, state, reconciliation, new FinalShariahExecutionEligibilityGate().Evaluate(security ?? Real), realSwitch, live, kill, InLatestReferenceSnapshot: true,
            // INSTRUMENT-CLASS-FOUNDATION: verified operating-company evidence, so "every other gate passes" stays the premise.
            IssuerStatusFacts: [new IssuerStatusFact(IssuerStatus.OperatingCompany, T0.AddDays(-1), "bd92f28321b21fb28028629e6f9fe3f21cd6c04b483c021f9667c5d2d72ecf91", true)]);

    private static RealSecurityGateResult Gate(RealSecurityEligibilityBreakdown b, RealSecurityGate gate) => b.Gates.Single(g => g.Gate == gate);

    [Fact]
    public void Every_gate_is_reported_separately_and_the_shariah_gate_blocks_even_when_everything_else_passes()
    {
        var b = RealSecurityEligibilityEvaluator.Evaluate(Facts());

        Assert.Equal(12, b.Gates.Count); // 11 + the independent issuer-status gate (D-ICF-7A Option B)
        Assert.Equal(Enum.GetValues<RealSecurityGate>().Where(g => g != RealSecurityGate.Unknown).Order(), b.Gates.Select(g => g.Gate).Order());
        Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision);
        Assert.Equal((RealSecurityGateStatus.Fail, "QualifiedExternalShariahApprovalPending"), (Gate(b, RealSecurityGate.Shariah).Status, Gate(b, RealSecurityGate.Shariah).Reason));
        Assert.All(b.Gates.Where(g => g.Gate != RealSecurityGate.Shariah), g => Assert.Equal(RealSecurityGateStatus.Pass, g.Status));
        Assert.False(RealSecurityEligibilityBreakdown.AuthorizesExecution);

        // No eligibility basis that exists today passes the Shari'ah gate - not the controlled-paper declaration, not a fixture.
        var declared = PaperExecutionEligibility.DeclaredControlledPaperInstrument(ControlledPaperInstrument.Declare(A, "CPA", "A"));
        var withDeclared = RealSecurityEligibilityEvaluator.Evaluate(Facts() with { Shariah = declared });
        Assert.Equal((RealSecurityGateStatus.Fail, "NotARealSecurityShariahBasis"), (Gate(withDeclared, RealSecurityGate.Shariah).Status, Gate(withDeclared, RealSecurityGate.Shariah).Reason));
        Assert.Equal(RealSecurityEligibilityDecision.Refused, withDeclared.Decision);
    }

    [Fact]
    public void The_fail_closed_matrix_never_yields_eligibility()
    {
        (RealSecurityEligibilityFacts Facts, RealSecurityGate Gate, RealSecurityGateStatus Status, string Reason)[] cases =
        [
            (Facts(inMaster: false, kind: null), RealSecurityGate.SecurityMasterIntegrity, RealSecurityGateStatus.Fail, "NotInSecurityMaster"),
            (Facts(inMaster: null, kind: null), RealSecurityGate.SecurityMasterIntegrity, RealSecurityGateStatus.NotEvaluable, "SecurityMasterUnavailable"),
            (Facts(security: A, kind: "Synthetic"), RealSecurityGate.SecurityMasterIntegrity, RealSecurityGateStatus.Fail, "SyntheticIdentityPresentedAsReal"),
            (Facts(kind: "Synthetic"), RealSecurityGate.SecurityMasterIntegrity, RealSecurityGateStatus.Fail, "SyntheticIdentityPresentedAsReal"),
            (Facts(kind: null), RealSecurityGate.SecurityMasterIntegrity, RealSecurityGateStatus.Fail, "NotRegisteredAsPaperInstrument"),
            (Facts(instrument: null), RealSecurityGate.InstrumentEligibility, RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"),
            (Facts(listing: ListingStatus.Suspended), RealSecurityGate.InstrumentEligibility, RealSecurityGateStatus.Fail, "ListingSuspended"),
            (Facts() with { MarketData = null }, RealSecurityGate.MarketData, RealSecurityGateStatus.NotEvaluable, "MarketDataMissing"),
            (Facts(market: new RealSecurityMarketData(M(10m), T0.AddHours(-1), "e", true)), RealSecurityGate.MarketData, RealSecurityGateStatus.NotEvaluable, "MarketDataStale"),
            (Facts(market: new RealSecurityMarketData(M(10m), T0.AddMinutes(1), "e", true)), RealSecurityGate.MarketData, RealSecurityGateStatus.Fail, "MarketDataFromFuture"),
            (Facts(market: new RealSecurityMarketData(null, T0, "e", true)), RealSecurityGate.MarketData, RealSecurityGateStatus.NotEvaluable, "PriceMissingOrNotPositive"),
            (Facts(market: new RealSecurityMarketData(M(10m), T0, null, true)), RealSecurityGate.MarketData, RealSecurityGateStatus.NotEvaluable, "SourceEvidenceMissing"),
            (Facts(market: new RealSecurityMarketData(M(10m), T0, "e", null)), RealSecurityGate.MarketData, RealSecurityGateStatus.NotEvaluable, "CorporateActionAdjustmentUnknown"),
            (Facts(account: RiskDecision.Refused), RealSecurityGate.AccountRisk, RealSecurityGateStatus.Fail, "Refused"),
            (Facts(strategy: RiskDecision.Refused), RealSecurityGate.StrategyRisk, RealSecurityGateStatus.Fail, "Refused"),
            (Facts(strategy: null), RealSecurityGate.StrategyRisk, RealSecurityGateStatus.NotEvaluable, "NoOrderAssessed"),
            (Facts() with { IssuerStatusFacts = null }, RealSecurityGate.IssuerStatus, RealSecurityGateStatus.NotEvaluable, "IssuerStatusNotEvidenced"),
            (Facts() with { IssuerStatusFacts = [new IssuerStatusFact(IssuerStatus.Reit, T0.AddDays(-1), "bd92f28321b21fb28028629e6f9fe3f21cd6c04b483c021f9667c5d2d72ecf91", true)] }, RealSecurityGate.IssuerStatus, RealSecurityGateStatus.Fail, "IssuerStatusUnsupportedReit"),
            (Facts(state: AccountExecutionState.NoNewPositions), RealSecurityGate.SafetyState, RealSecurityGateStatus.Fail, "AccountNoNewPositions"),
            (Facts(reconciliation: true), RealSecurityGate.Reconciliation, RealSecurityGateStatus.Fail, "ReconciliationRequired"),
            (Facts(realSwitch: false), RealSecurityGate.RealSecurityPaperSwitch, RealSecurityGateStatus.Fail, "RealSecurityPaperDisabled"),
            (Facts(live: true), RealSecurityGate.LiveSwitch, RealSecurityGateStatus.Fail, "LiveVenueMustStayDisabledForPaper"),
            (Facts(kill: KillSwitchState.Engaged), RealSecurityGate.KillSwitch, RealSecurityGateStatus.Fail, "KillSwitchEngaged"),
            (Facts(kill: KillSwitchState.Unknown), RealSecurityGate.KillSwitch, RealSecurityGateStatus.Fail, "KillSwitchUnknown"),
        ];

        foreach (var (facts, gate, status, reason) in cases)
        {
            var b = RealSecurityEligibilityEvaluator.Evaluate(facts);
            Assert.Equal((status, reason), (Gate(b, gate).Status, Gate(b, gate).Reason));
            Assert.NotEqual(RealSecurityEligibilityDecision.Eligible, b.Decision);
            Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision); // the Shari'ah gate alone already refuses
        }
    }
}
