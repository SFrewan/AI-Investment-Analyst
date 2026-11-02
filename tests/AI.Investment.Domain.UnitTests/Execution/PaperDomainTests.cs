using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Execution;

/// <summary>PAPER-FOUNDATION-1-R: SecurityId identity, replay order, risk reduction, fill policy and postings.</summary>
public sealed class PaperDomainTests
{
    private static readonly DateTime T0 = new(2026, 11, 2, 15, 0, 0, DateTimeKind.Utc);

    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly SecurityId A = new(Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));

    private static readonly SecurityId B = new(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"));

    private static Money M(decimal a) => Money.Create(a, Usd);

    private static PositionEvent Event(SecurityId id, string label, PositionChange change, decimal qty, decimal price, string reference, long sequence, DateTime? at = null) =>
        PositionEvent.RecordForSecurity(id, label, change, qty, M(price), M(0m), reference, OpportunityId.New(), at ?? T0, sequence);

    // ---- identity and replay ---------------------------------------------------------------------------

    /// <summary>E and F at the projection: one label on two securities is two positions; one security under two labels is one.</summary>
    [Fact]
    public void Positions_are_keyed_by_security_id_not_label()
    {
        var replay = PositionCalculator.ReplayBySecurity(
        [
            Event(A, "SAME", PositionChange.Acquired, 10m, 100m, "r1", 1),
            Event(B, "SAME", PositionChange.Acquired, 20m, 100m, "r2", 2),
            Event(A, "RENAMED", PositionChange.Acquired, 5m, 100m, "r3", 3),
        ]);

        Assert.Equal(2, replay.Positions.Count);
        Assert.Equal(15m, replay.For(A, Usd).Quantity);
        Assert.Equal(20m, replay.For(B, Usd).Quantity);
        Assert.Empty(replay.LegacyIdentityUnresolved);
    }

    /// <summary>D at the projection: a label-only legacy event is surfaced as unresolved and never bound by its label.</summary>
    [Fact]
    public void Legacy_events_are_unresolved_never_inferred()
    {
        var legacy = PositionEvent.Record("SAME", PositionChange.Acquired, 7m, M(100m), M(0m), "legacy", OpportunityId.New(), T0);
        var replay = PositionCalculator.ReplayBySecurity([legacy, Event(A, "SAME", PositionChange.Acquired, 10m, 100m, "r1", 1)]);

        Assert.Same(legacy, Assert.Single(replay.LegacyIdentityUnresolved));
        Assert.Equal(10m, replay.For(A, Usd).Quantity);
        Assert.False(legacy.IdentityResolved);
        Assert.Throws<DomainValidationException>(() => Event(new SecurityId(Guid.Empty), "x", PositionChange.Acquired, 1m, 1m, "r", 1));
    }

    /// <summary>§29: two fills at the same instant replay in sequence, not by venue reference; legacy order is unchanged.</summary>
    [Fact]
    public void Equal_timestamps_replay_by_explicit_sequence()
    {
        // The sell's reference sorts first; without the sequence it would replay before the buy and over-dispose.
        var replay = PositionCalculator.ReplayBySecurity(
        [
            Event(A, "x", PositionChange.Disposed, 10m, 100m, "a-sell", 2),
            Event(A, "x", PositionChange.Acquired, 10m, 100m, "z-buy", 1),
        ]);

        Assert.Equal(0m, replay.For(A, Usd).Quantity);

        var legacy = PositionCalculator.Replay(
        [
            PositionEvent.Record("L", PositionChange.Acquired, 5m, M(1m), M(0m), "a", OpportunityId.New(), T0),
            PositionEvent.Record("L", PositionChange.Acquired, 5m, M(1m), M(0m), "b", OpportunityId.New(), T0),
        ]);

        Assert.Equal(10m, Assert.Single(legacy).Quantity);
    }

    // ---- RK-1 reduction recognition ---------------------------------------------------------------------

    private static RiskAssessment AssessSell(decimal quantity, decimal? held)
    {
        var proposal = ActionProposal.Create(
            CorrelationId.New(), Capability.SimulatedExecution, ActionType.Create("execution.paper-order"),
            ActionTarget.Create("Security", RiskPortfolioSnapshot.Key(A)), new Parameters(),
            ActionEconomics.Create(M(0m), M(quantity * 100m), ReversibilityClass.ReversibleWithCost),
            ProposedBy.Service("paper-domain-tests", "1.0"), Guid.NewGuid().ToString("n"), T0);
        var book = RiskPortfolioSnapshot.Create(Usd, M(100_000m), M(100_000m), M(0m), M(0m), M(0m), null, null,
            [new RiskPosition(A, M(40_000m), "S", "A", held)]);
        var policy = RiskPolicy.Create("reduction@1", Usd,
            LimitSet.Create([Limit.OfRatio(LimitKind.MaxConcentration, Percentage.FromRatio(0.25m)), Limit.OfMoney(LimitKind.MaxPositionSize, M(50_000m))]),
            [LimitKind.MaxConcentration, LimitKind.MaxPositionSize], 1m);

        return RiskAssessor.Assess(new RiskAssessmentRequest(proposal, A, RiskSide.Sell, quantity, M(100m), T0, null, "S", book), policy, T0);
    }

    /// <summary>
    /// §8: a sell no larger than the held position is a reduction and cannot breach concentration, although the
    /// book is already over it; unknown or insufficient holdings are assessed exactly as before (additively).
    /// </summary>
    [Fact]
    public void A_verified_reduction_cannot_breach_exposure_limits()
    {
        Assert.Equal(RiskDecision.Accepted, AssessSell(100m, held: 400m).Decision);
        Assert.Equal(RiskDecision.Refused, AssessSell(100m, held: null).Decision);
        Assert.Equal(RiskDecision.Refused, AssessSell(500m, held: 400m).Decision);

        // The per-order cap still applies to a reduction.
        Assert.Equal(RiskDecision.Refused, AssessSell(600m, held: 1_000m).Decision);
    }

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "paper domain test";
    }

    // ---- order intent ------------------------------------------------------------------------------------

    private static OrderIntent Intent(decimal quantity = 10m, RiskSide side = RiskSide.Buy, PaperOrderType type = PaperOrderType.Market, decimal? limit = null, string key = "k") =>
        OrderIntent.Create("acct", Guid.Parse("11111111-1111-4111-8111-111111111111"), A, "A", side, quantity, type, limit is { } l ? M(l) : null,
            PaperTimeInForce.Day, T0, Guid.NewGuid(), Guid.NewGuid(), key, ExecutionMode.Paper, OpportunityId.New());

    /// <summary>The intent id is derived from account and key; the fingerprint is the request; malformed intents refuse.</summary>
    [Fact]
    public void Order_intents_are_deterministic_and_well_formed()
    {
        Assert.Equal(Intent().OrderIntentId, Intent(quantity: 20m).OrderIntentId);
        Assert.NotEqual(Intent().OrderIntentId, Intent(key: "other").OrderIntentId);
        Assert.NotEqual(Intent().Fingerprint(), Intent(quantity: 20m).Fingerprint());

        Assert.Throws<DomainValidationException>(() => Intent(quantity: 0m));
        Assert.Throws<DomainValidationException>(() => Intent(quantity: -1m));
        Assert.Throws<DomainValidationException>(() => Intent(type: PaperOrderType.Limit));
        Assert.Throws<DomainValidationException>(() => Intent(side: RiskSide.Unknown));
    }

    // ---- fill policy -------------------------------------------------------------------------------------

    private static PaperOrder Open(OrderIntent intent)
    {
        var account = new PaperAccount("acct", Usd);
        account.Fund(M(1_000_000m), T0);
        var order = account.Admit(intent, M(200m), killSwitchEngaged: false, T0).Order!;
        account.Submit(order, T0);

        return order;
    }

    /// <summary>A limit sell fills at or above its limit only; exact rounding is to the stated places, midpoint to even.</summary>
    [Fact]
    public void Fill_policy_limits_and_rounding()
    {
        var policy = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));
        var buy = Open(Intent());

        Assert.Equal(M(100.1000m), policy.ExecutionPrice(M(100m), RiskSide.Buy));
        Assert.Equal(M(99.9000m), policy.ExecutionPrice(M(100m), RiskSide.Sell));
        Assert.Equal(M(100.0525m), PaperFillPolicyV1.Create(5m, 4, TimeSpan.FromHours(1)).ExecutionPrice(M(100.0025m), RiskSide.Buy));

        Assert.Equal(PaperFillAttemptKind.Filled, policy.Attempt(buy, new PaperMarketSnapshot(A, M(100m), T0, 100m), T0).Kind);
        Assert.Equal(PaperFillPolicyV1.Version, policy.Attempt(buy, new PaperMarketSnapshot(A, M(100m), T0, 100m), T0).Fill!.FillPolicyVersion);
        Assert.Equal("ZeroFeeSimulationV1", policy.Attempt(buy, new PaperMarketSnapshot(A, M(100m), T0, 100m), T0).Fill!.FeeModel);
    }

    /// <summary>Wrong security, future data, stale data and no liquidity never fill.</summary>
    [Fact]
    public void Fill_policy_refuses_bad_snapshots()
    {
        var policy = PaperFillPolicyV1.Create(0m, 4, TimeSpan.FromHours(1));
        var order = Open(Intent());

        Assert.Equal(PaperFillAttemptKind.Rejected, policy.Attempt(order, new PaperMarketSnapshot(B, M(100m), T0, 100m), T0).Kind);
        Assert.Equal(PaperFillAttemptKind.Rejected, policy.Attempt(order, new PaperMarketSnapshot(A, M(100m), T0.AddTicks(1), 100m), T0).Kind);
        Assert.Equal(PaperFillAttemptKind.NoFill, policy.Attempt(order, new PaperMarketSnapshot(A, M(100m), T0.AddHours(-1).AddTicks(-1), 100m), T0).Kind);
        Assert.Equal(PaperFillAttemptKind.Filled, policy.Attempt(order, new PaperMarketSnapshot(A, M(100m), T0.AddHours(-1), 100m), T0).Kind);
        Assert.Equal(PaperFillAttemptKind.NoFill, policy.Attempt(order, new PaperMarketSnapshot(A, M(100m), T0, 0m), T0).Kind);
    }

    // ---- postings ----------------------------------------------------------------------------------------

    /// <summary>The shared postings: buy debits positions; a sale credits them and books a realised result; fees are separate.</summary>
    [Fact]
    public void Fill_postings_book_one_fill_once()
    {
        var buy = FillPostings.For(PositionChange.Acquired, "A", M(1_000m), M(2m), null, T0, null);
        Assert.Equal(["Bought A", "Fees on A"], buy.Select(e => e.Description));

        var gain = FillPostings.For(PositionChange.Disposed, "A", M(1_100m), M(0m), M(1_000m), T0, null);
        Assert.Equal(["Sold A", "Realised gain on A"], gain.Select(e => e.Description));
        Assert.Equal(M(100m), gain[1].Amount);

        var loss = FillPostings.For(PositionChange.Disposed, "A", M(900m), M(0m), M(1_000m), T0, null);
        Assert.Equal(LedgerAccount.RealisedLosses, loss[1].Debit);
        Assert.True(CapitalLedger.IsBalanced([.. buy, .. gain], Usd));
    }
}
