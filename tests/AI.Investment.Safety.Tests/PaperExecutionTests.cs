using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.Investment.Safety.Tests;

/// <summary>
/// TEST-ONLY synthetic compliance fixture. It lives in this test project - never in a shipping assembly - and
/// marks paper-eligible only reserved synthetic SecurityIds (version-0 GUIDs no real SecurityId can be).
/// It exercises paper mechanics; it is not, and cannot become, eligibility for a real security.
/// </summary>
internal sealed class SyntheticComplianceFixture : IPaperExecutionEligibility
{
    private const string Prefix = "5e5e5e5e-0000-0000-0000-";

    public static bool IsSyntheticComplianceFixture => true;

    public static SecurityId Security(int n) => new(Guid.Parse(Prefix + n.ToString("D12", System.Globalization.CultureInfo.InvariantCulture)));

    public PaperExecutionEligibility Evaluate(SecurityId securityId) =>
        securityId.Value.ToString("D").StartsWith(Prefix, StringComparison.Ordinal)
            ? PaperExecutionEligibility.TestOnlyFixture(securityId)
            : PaperExecutionEligibility.BlockedFinalShariahUnresolved(securityId);
}

internal sealed class PaperClock(DateTime now) : IClock
{
    public DateTime UtcNow { get; set; } = now;
}

internal sealed class PaperKillSwitch(KillSwitchState state = KillSwitchState.Disengaged) : IKillSwitch
{
    public KillSwitchState State { get; set; } = state;

    public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(State);
}

/// <summary>A venue whose outcome is unknown. Counts calls, so a retry would be visible.</summary>
internal sealed class AmbiguousPaperVenue : IPaperVenue
{
    public int Calls { get; private set; }

    public string VenueId => "ambiguous-test-double";

    public bool IsSimulated => true;

    public PaperVenueOutcome Execute(PaperOrder order, PaperMarketSnapshot snapshot, PaperFillPolicyV1 policy, DateTime nowUtc)
    {
        Calls++;

        return new PaperVenueOutcome(PaperVenueOutcomeKind.Ambiguous, null, "injected: submission outcome unknown");
    }
}

/// <summary>PAPER-FOUNDATION-1-R: the paper path end to end, and failure injections C-AJ.</summary>
public sealed class PaperExecutionTests
{
    private static readonly DateTime T0 = new(2026, 11, 2, 15, 0, 0, DateTimeKind.Utc);

    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly SecurityId S1 = SyntheticComplianceFixture.Security(1);

    private static readonly SecurityId S2 = SyntheticComplianceFixture.Security(2);

    private static Money M(decimal a) => Money.Create(a, Usd);

    private static RiskPolicy Risk(IEnumerable<Limit>? limits = null, IEnumerable<LimitKind>? required = null) => RiskPolicy.Create(
        "paper-test@1", Usd,
        LimitSet.Create(limits ?? [Limit.OfMoney(LimitKind.MaxPositionSize, M(50_000m)), Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromHours(1))]),
        required ?? [LimitKind.MaxPositionSize, LimitKind.MaxMarketDataAge], 1m);

    private static readonly PaperFillPolicyV1 Fill = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));

    private sealed class Harness
    {
        public PaperClock Clock { get; } = new(T0);

        public PaperKillSwitch KillSwitch { get; } = new();

        public PaperAccount Account { get; }

        public PaperExecutionService Service { get; }

        /// <summary>The proposal of the last submission, so a test can resubmit exactly the same request.</summary>
        public ActionProposal? LastProposal { get; private set; }

        public PolicyDecision? LastDecision { get; private set; }

        public Harness(
            ExecutionMode mode = ExecutionMode.Paper, IPaperExecutionEligibility? eligibility = null, IPaperVenue? venue = null,
            decimal funding = 100_000m, AccountExecutionState state = AccountExecutionState.Normal, IEnumerable<PositionEvent>? legacy = null)
        {
            Account = new PaperAccount("paper-test", Usd, state, legacy);
            Account.Fund(M(funding), T0.AddHours(-1));
            Service = new PaperExecutionService(
                new PaperExecutionOptions { Mode = mode }, KillSwitch, eligibility ?? new SyntheticComplianceFixture(),
                venue ?? new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), Clock), Clock);
        }

        public Task<PaperSubmission> Submit(
            SecurityId security, RiskSide side, decimal quantity, string key, decimal reference = 100m, decimal available = 1_000m,
            PaperOrderType type = PaperOrderType.Market, decimal? limit = null, PaperTimeInForce tif = PaperTimeInForce.Day,
            string? display = null, string? targetIdentifier = null, DateTime? observedAt = null, RiskPolicy? risk = null,
            bool deny = false, decimal? adv = null, ActionProposal? reuse = null, PolicyDecision? reuseDecision = null)
        {
            var proposal = reuse ?? ActionProposal.Create(
                CorrelationId.New(), Capability.SimulatedExecution, ActionType.Create("execution.paper-order"),
                ActionTarget.Create("Security", targetIdentifier ?? RiskPortfolioSnapshot.Key(security)), new Parameters(),
                ActionEconomics.Create(M(0m), M(quantity * reference), ReversibilityClass.ReversibleWithCost),
                ProposedBy.Service("paper-tests", "1.0"), Guid.NewGuid().ToString("n"), Clock.UtcNow);
            LastProposal = proposal;
            var decision = reuseDecision ?? (deny
                ? PolicyDecision.Deny(proposal, "test deny", ["test"], Clock.UtcNow)
                : PolicyDecision.Execute(proposal, "test permit", ["test"], Clock.UtcNow));
            LastDecision = decision;

            return Service.SubmitAsync(Account, new PaperOrderRequest(
                proposal, decision, security, display, side, quantity, type, limit is { } l ? M(l) : null, tif, key, OpportunityId.New(),
                new PaperMarketSnapshot(security, M(reference), observedAt ?? Clock.UtcNow.AddMinutes(-5), available), adv, null),
                risk ?? Risk(), Fill);
        }
    }

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "paper test";
    }

    // ---- the happy path, slippage, partial fills -----------------------------------------------------

    /// <summary>J and V: a synthetic security fills; a market buy pays exactly reference + 10bp, a sell receives reference - 10bp.</summary>
    [Fact]
    public async Task J_V_synthetic_mechanics_and_deterministic_slippage()
    {
        var h = new Harness();
        var buy = await h.Submit(S1, RiskSide.Buy, 100m, "k1");

        Assert.Equal(PaperSubmissionStatus.Submitted, buy.Status);
        Assert.Equal(PaperOrderState.Filled, buy.Order!.State);
        Assert.Equal(M(100.1000m), Assert.Single(buy.Order.Fills).Price);
        Assert.True(buy.Order.Intent.RiskAssessmentId != Guid.Empty);
        Assert.Equal(M(100_000m - 10_010m), h.Account.Cash);

        var sell = await h.Submit(S1, RiskSide.Sell, 50m, "k2");
        Assert.Equal(M(99.9000m), Assert.Single(sell.Order!.Fills).Price);
        Assert.True(SyntheticComplianceFixture.IsSyntheticComplianceFixture);
    }

    /// <summary>T and U: 40 of 100 fills and 60 remain; the next snapshot completes it.</summary>
    [Fact]
    public async Task T_U_partial_fill_then_completion()
    {
        var h = new Harness();
        var order = (await h.Submit(S1, RiskSide.Buy, 100m, "k1", available: 40m)).Order!;

        Assert.Equal((PaperOrderState.PartiallyFilled, 40m, 60m), (order.State, order.FilledQuantity, order.RemainingQuantity));

        h.Clock.UtcNow = T0.AddMinutes(1);
        h.Service.OnSnapshot(h.Account, order, new PaperMarketSnapshot(S1, M(100m), h.Clock.UtcNow, 500m), Fill);

        Assert.Equal((PaperOrderState.Filled, 100m, 0m), (order.State, order.FilledQuantity, order.RemainingQuantity));
        Assert.Equal(2, order.Fills.Count);
        Assert.Equal(100m, h.Account.Held(S1));
    }

    /// <summary>W: a limit buy fills at or below its limit and not above it.</summary>
    [Fact]
    public async Task W_limit_buy_boundary()
    {
        var h = new Harness();

        var at = await h.Submit(S1, RiskSide.Buy, 10m, "k1", type: PaperOrderType.Limit, limit: 100.10m);
        Assert.Equal(PaperOrderState.Filled, at.Order!.State);

        var below = await h.Submit(S1, RiskSide.Buy, 10m, "k2", type: PaperOrderType.Limit, limit: 100.0999m);
        Assert.Equal(PaperOrderState.Submitted, below.Order!.State);
        Assert.Empty(below.Order.Fills);
    }

    /// <summary>Immediate-or-cancel cancels its remainder; a Day order expires at the end of its UTC day.</summary>
    [Fact]
    public async Task Time_in_force_is_enforced()
    {
        var h = new Harness();

        var ioc = await h.Submit(S1, RiskSide.Buy, 100m, "k1", available: 30m, tif: PaperTimeInForce.ImmediateOrCancel);
        Assert.Equal((PaperOrderState.Cancelled, 30m), (ioc.Order!.State, ioc.Order.FilledQuantity));

        var day = await h.Submit(S1, RiskSide.Buy, 10m, "k2", available: 0m);
        h.Clock.UtcNow = T0.AddDays(1);
        h.Service.OnSnapshot(h.Account, day.Order!, new PaperMarketSnapshot(S1, M(100m), h.Clock.UtcNow, 100m), Fill);
        Assert.Equal(PaperOrderState.Expired, day.Order!.State);
    }

    // ---- accounting --------------------------------------------------------------------------------------

    /// <summary>
    /// The existing convention: weighted average cost, pro-rata relief, realised = proceeds - relieved cost,
    /// fees on their own account. Buy 100 @ 100.1, sell 50 @ 99.9: realised -10, cash 100,000 - 10,010 + 4,995.
    /// </summary>
    [Fact]
    public async Task Accounting_follows_the_existing_ledger_convention()
    {
        var h = new Harness();
        await h.Submit(S1, RiskSide.Buy, 100m, "k1");
        await h.Submit(S1, RiskSide.Sell, 50m, "k2");

        Assert.Equal(M(-10m), h.Account.RealisedPnL);
        Assert.Equal(M(94_985m), h.Account.Cash);
        Assert.Equal(M(5_005m), h.Account.PositionsAtCost);
        Assert.Equal(M(0m), h.Account.Fees);
        Assert.True(AI.Investment.Domain.Capital.CapitalLedger.IsBalanced(h.Account.Ledger, Usd));
        Assert.Contains(h.Account.Ledger, e => e.Description == "Realised loss on " + RiskPortfolioSnapshot.Key(S1));
    }

    // ---- identity --------------------------------------------------------------------------------------

    /// <summary>C: a proposal targeting a ticker is refused by RK-1's identity check; no order exists.</summary>
    [Fact]
    public async Task C_a_ticker_is_never_paper_identity()
    {
        var h = new Harness();
        var result = await h.Submit(S1, RiskSide.Buy, 10m, "k1", targetIdentifier: "AAPL");

        Assert.Equal((PaperSubmissionStatus.Refused, PaperRefusalCode.RiskRefused), (result.Status, result.Refusal));
        Assert.Empty(h.Account.Orders);
    }

    /// <summary>E and F: one label on two securities is two positions; one security under two labels is one.</summary>
    [Fact]
    public async Task E_F_positions_are_keyed_by_security_id()
    {
        var h = new Harness();
        await h.Submit(S1, RiskSide.Buy, 10m, "k1", display: "SAME");
        await h.Submit(S2, RiskSide.Buy, 20m, "k2", display: "SAME");
        await h.Submit(S1, RiskSide.Buy, 5m, "k3", display: "RENAMED");

        Assert.Equal(2, h.Account.Positions.Positions.Count);
        Assert.Equal(15m, h.Account.Held(S1));
        Assert.Equal(20m, h.Account.Held(S2));
    }

    /// <summary>D: a ticker-only legacy position event makes the book's identity unresolved; paper refuses.</summary>
    [Fact]
    public async Task D_legacy_unresolved_identity_refuses_paper_execution()
    {
        var legacy = PositionEvent.Record("AAPL", PositionChange.Acquired, 10m, M(100m), M(0m), "legacy-ref", OpportunityId.New(), T0.AddDays(-10));
        var h = new Harness(legacy: [legacy]);

        Assert.Single(h.Account.Positions.LegacyIdentityUnresolved);
        Assert.Equal(PaperRefusalCode.LegacyIdentityUnresolved, (await h.Submit(S1, RiskSide.Buy, 10m, "k1")).Refusal);
    }

    // ---- risk, eligibility, policy, mode ---------------------------------------------------------------

    /// <summary>G, H and X: Refused, NotEvaluable and stale-data risk create no order intent.</summary>
    [Fact]
    public async Task G_H_X_risk_gates_create_no_intent()
    {
        var h = new Harness();

        Assert.Equal(PaperRefusalCode.RiskRefused, (await h.Submit(S1, RiskSide.Buy, 600m, "g")).Refusal);
        Assert.Equal(PaperRefusalCode.RiskNotEvaluable, (await h.Submit(S1, RiskSide.Buy, 10m, "h",
            risk: Risk([Limit.OfRatio(LimitKind.MaxLiquidityParticipation, Percentage.FromRatio(0.1m))], [LimitKind.MaxLiquidityParticipation]))).Refusal);
        Assert.Equal(PaperRefusalCode.RiskRefused, (await h.Submit(S1, RiskSide.Buy, 10m, "x", observedAt: T0.AddHours(-2))).Refusal);

        Assert.Empty(h.Account.Orders);
    }

    /// <summary>I: a real security is blocked - by the production gate, and by the fixture, which marks only synthetic ids.</summary>
    [Fact]
    public async Task I_real_security_paper_is_blocked()
    {
        var real = new SecurityId(Guid.NewGuid());

        var production = new Harness(eligibility: new FinalShariahExecutionEligibilityGate());
        Assert.Equal(PaperRefusalCode.ShariahExecutionEligibilityUnresolved, (await production.Submit(S1, RiskSide.Buy, 10m, "k1")).Refusal);

        var fixture = new Harness();
        Assert.Equal(PaperRefusalCode.ShariahExecutionEligibilityUnresolved, (await fixture.Submit(real, RiskSide.Buy, 10m, "k1")).Refusal);
        Assert.Empty(production.Account.Orders);
        Assert.Empty(fixture.Account.Orders);
    }

    /// <summary>A policy decision that does not permit execution creates no intent.</summary>
    [Fact]
    public async Task A_denied_policy_creates_no_intent() =>
        Assert.Equal(PaperRefusalCode.PolicyNotPermitted, (await new Harness().Submit(S1, RiskSide.Buy, 10m, "k1", deny: true)).Refusal);

    /// <summary>AG: Disabled is the default, Shadow has no execution surface, Live does not exist.</summary>
    [Fact]
    public async Task AG_only_paper_mode_executes()
    {
        Assert.Equal(ExecutionMode.Disabled, new PaperExecutionOptions().Mode);
        Assert.Equal(PaperRefusalCode.ExecutionDisabled, (await new Harness(ExecutionMode.Disabled).Submit(S1, RiskSide.Buy, 10m, "k")).Refusal);
        Assert.Equal(PaperRefusalCode.ShadowHasNoExecutionSurface, (await new Harness(ExecutionMode.Shadow).Submit(S1, RiskSide.Buy, 10m, "k")).Refusal);
        Assert.Equal(PaperRefusalCode.LiveModeUnavailable, (await new Harness(ExecutionMode.Live).Submit(S1, RiskSide.Buy, 10m, "k")).Refusal);
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(() => OrderIntent.Create(
            "a", Guid.NewGuid(), S1, null, RiskSide.Buy, 1m, PaperOrderType.Market, null, PaperTimeInForce.Day, T0, Guid.NewGuid(), Guid.NewGuid(), "k",
            ExecutionMode.Shadow, OpportunityId.New()));
    }

    // ---- cash, holdings, no negatives ------------------------------------------------------------------

    /// <summary>K and L: a buy beyond cash and a sell beyond holdings are refused before any order.</summary>
    [Fact]
    public async Task K_L_cash_and_holdings_are_enforced()
    {
        var h = new Harness(funding: 1_000m);

        Assert.Equal(PaperRefusalCode.InsufficientCash, (await h.Submit(S1, RiskSide.Buy, 10m, "k1")).Refusal);
        Assert.Equal(PaperRefusalCode.InsufficientHoldings, (await h.Submit(S1, RiskSide.Sell, 1m, "k2")).Refusal);
        Assert.Empty(h.Account.Orders);
    }

    /// <summary>M and N: a fill that would take cash or a position below zero is not applied; nothing goes negative.</summary>
    [Fact]
    public async Task M_N_no_negative_cash_or_position()
    {
        var h = new Harness(funding: 10_100m);
        var order = (await h.Submit(S1, RiskSide.Buy, 100m, "k1", available: 50m)).Order!;
        Assert.Equal(50m, order.FilledQuantity);

        h.Clock.UtcNow = T0.AddMinutes(1);
        h.Service.OnSnapshot(h.Account, order, new PaperMarketSnapshot(S1, M(500m), h.Clock.UtcNow, 50m), Fill);

        Assert.Equal(PaperOrderState.Cancelled, order.State);
        Assert.False(h.Account.Cash.IsNegative);
        Assert.Equal(50m, h.Account.Held(S1));
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(() => Position.Flat(S1, "x", Usd).Dispose(1m, M(1m)));
    }

    // ---- idempotency and duplicate fills ---------------------------------------------------------------

    /// <summary>O and P: the same key and request returns the same order without repeating anything; a different request is a conflict.</summary>
    [Fact]
    public async Task O_P_idempotency()
    {
        var h = new Harness();
        var first = await h.Submit(S1, RiskSide.Buy, 10m, "same");
        var cashAfterFirst = h.Account.Cash;

        var again = await h.Submit(S1, RiskSide.Buy, 10m, "same", reuse: h.LastProposal);

        Assert.Equal(PaperSubmissionStatus.Duplicate, again.Status);
        Assert.Same(first.Order, again.Order);
        Assert.Equal(cashAfterFirst, h.Account.Cash);
        Assert.Single(h.Account.Orders);

        Assert.Equal(PaperRefusalCode.IdempotencyConflict, (await h.Submit(S1, RiskSide.Buy, 11m, "same")).Refusal);
    }

    /// <summary>Q: applying the same FillId twice changes nothing.</summary>
    [Fact]
    public async Task Q_duplicate_fill_is_never_double_counted()
    {
        var h = new Harness();
        var order = (await h.Submit(S1, RiskSide.Buy, 100m, "k1", available: 40m)).Order!;
        var before = (h.Account.Cash, h.Account.Held(S1), order.FilledQuantity, h.Account.StateDigest());

        Assert.False(h.Account.ApplyFill(order.Fills[0]));
        Assert.Equal(before, (h.Account.Cash, h.Account.Held(S1), order.FilledQuantity, h.Account.StateDigest()));
        Assert.Contains(h.Account.Audit, a => a.Kind == PaperAuditKind.FillDuplicateIgnored);
    }

    // ---- the state machine -----------------------------------------------------------------------------

    /// <summary>R and S: Filled cannot go back to Submitted; Rejected and Cancelled can never fill.</summary>
    [Fact]
    public void R_S_illegal_transitions_are_refused()
    {
        Assert.False(PaperOrder.IsLegal(PaperOrderState.Filled, PaperOrderState.Submitted));
        Assert.False(PaperOrder.IsLegal(PaperOrderState.Rejected, PaperOrderState.Filled));
        Assert.False(PaperOrder.IsLegal(PaperOrderState.Cancelled, PaperOrderState.Filled));
        Assert.False(PaperOrder.IsLegal(PaperOrderState.Expired, PaperOrderState.PartiallyFilled));
        Assert.False(PaperOrder.IsLegal(PaperOrderState.Ambiguous, PaperOrderState.Submitted));
        Assert.True(PaperOrder.IsLegal(PaperOrderState.Submitted, PaperOrderState.PartiallyFilled));
        Assert.True(PaperOrder.IsLegal(PaperOrderState.Ambiguous, PaperOrderState.ReconciliationRequired));
    }

    /// <summary>A filled order refuses a further fill: its history is never rewritten.</summary>
    [Fact]
    public async Task A_completed_order_refuses_another_fill()
    {
        var h = new Harness();
        var order = (await h.Submit(S1, RiskSide.Buy, 10m, "k1")).Order!;
        var extra = order.Fills[0] with { FillId = PaperFillPolicyV1.FillId(order.Intent.OrderIntentId, 2), FillNumber = 2 };

        Assert.Equal(PaperOrderState.Filled, order.State);
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(() => h.Account.ApplyFill(extra));
        Assert.Equal(10m, h.Account.Held(S1));
    }

    // ---- account states and the kill switch ------------------------------------------------------------

    /// <summary>Y, Z, AA and AB: NoNewPositions and CloseOnly refuse increases and allow reductions.</summary>
    [Theory]
    [InlineData(AccountExecutionState.NoNewPositions, PaperRefusalCode.NoNewPositions)]
    [InlineData(AccountExecutionState.CloseOnly, PaperRefusalCode.CloseOnlyViolation)]
    public async Task Y_Z_AA_AB_reduce_only_states(AccountExecutionState state, PaperRefusalCode buyRefusal)
    {
        var h = new Harness();
        await h.Submit(S1, RiskSide.Buy, 100m, "k1");
        h.Account.ChangeState(state, T0, "test");

        Assert.Equal(buyRefusal, (await h.Submit(S1, RiskSide.Buy, 1m, "k2")).Refusal);

        var reduce = await h.Submit(S1, RiskSide.Sell, 40m, "k3");
        Assert.Equal(PaperOrderState.Filled, reduce.Order!.State);
        Assert.Equal(60m, h.Account.Held(S1));
        Assert.Equal(PaperRefusalCode.InsufficientHoldings, (await h.Submit(S1, RiskSide.Sell, 61m, "k4")).Refusal);
    }

    /// <summary>AC: a killed account and an engaged (or unknown) kill switch refuse new execution.</summary>
    [Fact]
    public async Task AC_killed_and_kill_switch_refuse()
    {
        Assert.Equal(PaperRefusalCode.AccountKilled, (await new Harness(state: AccountExecutionState.Killed).Submit(S1, RiskSide.Buy, 1m, "k")).Refusal);

        var h = new Harness();
        h.KillSwitch.State = KillSwitchState.Engaged;
        Assert.Equal(PaperRefusalCode.KillSwitchEngaged, (await h.Submit(S1, RiskSide.Buy, 1m, "k")).Refusal);
        h.KillSwitch.State = KillSwitchState.Unknown;
        Assert.Equal(PaperRefusalCode.KillSwitchEngaged, (await h.Submit(S1, RiskSide.Buy, 1m, "k2")).Refusal);
    }

    // ---- ambiguity and reconciliation ------------------------------------------------------------------

    /// <summary>AD and AE: an unknown outcome is never retried, never duplicated, and blocks increases on that security.</summary>
    [Fact]
    public async Task AD_AE_ambiguous_outcome_is_never_retried()
    {
        var venue = new AmbiguousPaperVenue();
        var h = new Harness(venue: venue);
        var first = await h.Submit(S1, RiskSide.Buy, 10m, "k1");

        Assert.Equal(PaperOrderState.ReconciliationRequired, first.Order!.State);
        Assert.Contains(first.Order.Transitions, t => t.To == PaperOrderState.Ambiguous);

        Assert.Equal(PaperSubmissionStatus.Duplicate, (await h.Submit(S1, RiskSide.Buy, 10m, "k1", reuse: h.LastProposal)).Status);
        Assert.Equal(PaperRefusalCode.AmbiguousPriorOrder, (await h.Submit(S1, RiskSide.Buy, 10m, "k2")).Refusal);
        Assert.Equal(1, venue.Calls);
        Assert.Single(h.Account.Orders);
    }

    /// <summary>AF: a mismatch requires reconciliation, corrects nothing, and halts new execution; a clean statement matches.</summary>
    [Fact]
    public async Task AF_reconciliation_mismatch_requires_reconciliation()
    {
        var h = new Harness();
        var order = (await h.Submit(S1, RiskSide.Buy, 10m, "k1")).Order!;

        var clean = h.Account.Reconcile(new ExternalStatement(
            [new ExternalOrderRecord(order.Intent.OrderIntentId, 10m)], [new ExternalPositionRecord(S1, 10m)], h.Account.Cash), T0);
        Assert.True(clean.Clean);
        Assert.False(h.Account.ReconciliationRequired);

        var cash = h.Account.Cash;
        var broken = h.Account.Reconcile(new ExternalStatement(
            [new ExternalOrderRecord(order.Intent.OrderIntentId, 9m)], [new ExternalPositionRecord(S1, 10m)], cash.Add(M(1m))), T0);

        Assert.Contains(broken.Items, i => i.Status == ReconciliationStatus.QuantityMismatch);
        Assert.Contains(broken.Items, i => i.Status == ReconciliationStatus.CashMismatch);
        Assert.True(h.Account.ReconciliationRequired);
        Assert.Equal(PaperOrderState.ReconciliationRequired, order.State);
        Assert.Equal(cash, h.Account.Cash);
        Assert.Equal(PaperRefusalCode.ReconciliationRequired, (await h.Submit(S1, RiskSide.Buy, 1m, "k2")).Refusal);

        var missing = new Harness().Account.Reconcile(new ExternalStatement([new ExternalOrderRecord(Guid.NewGuid(), 1m)], [], M(100_000m)), T0);
        Assert.Contains(missing.Items, i => i.Status == ReconciliationStatus.MissingInternal);
    }

    // ---- replay and the read model ---------------------------------------------------------------------

    /// <summary>
    /// AJ: identical inputs - the same proposals, decisions, snapshots, clock and policies - replayed into a fresh
    /// account give identical orders, fills, cash, positions, P&amp;L and audit: the full state and audit digests match.
    /// </summary>
    [Fact]
    public async Task AJ_replay_is_deterministic()
    {
        var inputs = new List<(ActionProposal Proposal, PolicyDecision Decision)>();

        async Task<(string State, string Audit)> Run(bool replay)
        {
            var h = new Harness();
            (ActionProposal?, PolicyDecision?) Next(int i) => replay ? (inputs[i].Proposal, inputs[i].Decision) : (null, null);
            void Keep() { if (!replay) { inputs.Add((h.LastProposal!, h.LastDecision!)); } }

            var (p0, d0) = Next(0);
            var order = (await h.Submit(S1, RiskSide.Buy, 100m, "a", available: 30m, reuse: p0, reuseDecision: d0)).Order!;
            Keep();
            h.Clock.UtcNow = T0.AddMinutes(1);
            h.Service.OnSnapshot(h.Account, order, new PaperMarketSnapshot(S1, M(101m), h.Clock.UtcNow, 100m), Fill);

            var (p1, d1) = Next(1);
            await h.Submit(S1, RiskSide.Sell, 25m, "b", reference: 102m, reuse: p1, reuseDecision: d1);
            Keep();

            var (p2, d2) = Next(2);
            await h.Submit(S2, RiskSide.Buy, 10m, "c", type: PaperOrderType.Limit, limit: 99m, reuse: p2, reuseDecision: d2);
            Keep();

            return (h.Account.StateDigest(), h.Account.AuditDigest());
        }

        var first = await Run(replay: false);
        var second = await Run(replay: true);

        Assert.Equal(first.State, second.State);
        Assert.Equal(first.Audit, second.Audit);
    }

    /// <summary>The read model projects the account and states the mode, account state and kill switch; unrealised needs a mark.</summary>
    [Fact]
    public async Task Read_model_projects_without_mutating()
    {
        var h = new Harness();
        await h.Submit(S1, RiskSide.Buy, 100m, "k1");
        await h.Submit(S2, RiskSide.Buy, 10m, "k2", available: 4m);
        var digest = h.Account.StateDigest();

        var view = PaperExecutionReadModel.Project(h.Account, ExecutionMode.Paper, KillSwitchState.Disengaged, T0, new Dictionary<SecurityId, Money> { [S1] = M(110m) });

        Assert.Equal(digest, h.Account.StateDigest());
        Assert.Equal(h.Account.Cash.Amount, view.Account.Cash);
        Assert.Single(view.OpenOrders);
        Assert.Equal(6m, view.OpenOrders[0].RemainingQuantity);
        Assert.Equal((110m * 100m) - 10_010m, view.Positions.Single(p => p.SecurityId == S1.Value).UnrealisedPnL);
        Assert.Null(view.Positions.Single(p => p.SecurityId == S2.Value).UnrealisedPnL);
        Assert.Equal((ExecutionMode.Paper, KillSwitchState.Disengaged, AccountExecutionState.Normal), (view.ExecutionMode, view.KillSwitchState, view.ExecutionAccountState));
    }
}
