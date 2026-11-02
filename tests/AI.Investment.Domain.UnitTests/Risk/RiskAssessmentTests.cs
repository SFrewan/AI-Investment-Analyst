using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Risk;

/// <summary>RK-1: the deterministic risk assessment, the RK-1 limit kinds, and sizing as analysis.</summary>
public sealed class RiskAssessmentTests
{
    private static readonly DateTime Now = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly SecurityId Target = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    private static readonly SecurityId Held = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    private static readonly LimitKind[] AllRequired =
    [
        LimitKind.MaxPositionSize, LimitKind.MaxConcentration, LimitKind.MaxDailyGrossNotional,
        LimitKind.MaxSectorExposure, LimitKind.MaxLiquidityParticipation, LimitKind.MaxMarketDataAge,
    ];

    private static Money M(decimal amount, Currency? currency = null) => Money.Create(amount, currency ?? Usd);

    private static Limit[] Limits(decimal sectorRatio = 0.5m) =>
    [
        Limit.OfMoney(LimitKind.MaxPositionSize, M(10_000m)),
        Limit.OfRatio(LimitKind.MaxConcentration, Percentage.FromRatio(0.25m)),
        Limit.OfMoney(LimitKind.MaxDailyGrossNotional, M(50_000m)),
        Limit.OfRatio(LimitKind.MaxSectorExposure, Percentage.FromRatio(sectorRatio)),
        Limit.OfRatio(LimitKind.MaxLiquidityParticipation, Percentage.FromRatio(0.1m)),
        Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromHours(1)),
    ];

    private static RiskPolicy Policy(IEnumerable<Limit>? limits = null, IEnumerable<LimitKind>? required = null) =>
        RiskPolicy.Create("rk-1-test@1", Usd, LimitSet.Create(limits ?? Limits()), required ?? AllRequired, 1m);

    private static RiskPortfolioSnapshot Book(
        decimal equity = 100_000m,
        decimal? grossToday = 0m,
        IEnumerable<RiskPosition>? positions = null) =>
        RiskPortfolioSnapshot.Create(
            Usd, M(equity), M(equity), M(0m), M(0m), grossToday is { } g ? M(g) : null, null, null,
            positions ?? [new RiskPosition(Held, M(10_000m), "Tech", "OLD")]);

    private static ActionProposal Proposal(decimal exposure, string? identifier = null, Currency? currency = null) =>
        ActionProposal.Create(
            CorrelationId.New(),
            Capability.SimulatedExecution,
            ActionType.Create("execution.simulated-order"),
            ActionTarget.Create("Security", identifier ?? RiskPortfolioSnapshot.Key(Target)),
            new Parameters(),
            ActionEconomics.Create(M(0m, currency), M(exposure, currency), ReversibilityClass.ReversibleWithCost),
            ProposedBy.Service("rk-1-tests", "1.0"),
            Guid.NewGuid().ToString("n"),
            Now);

    private static RiskAssessmentRequest Request(
        decimal quantity = 50m,
        decimal? price = 100m,
        DateTime? observedAt = null,
        decimal? adv = 10_000m,
        string? sector = "Health",
        RiskPortfolioSnapshot? book = null,
        ActionProposal? proposal = null,
        RiskSide side = RiskSide.Buy,
        Currency? priceCurrency = null) =>
        new(
            proposal ?? Proposal(quantity * (price ?? 0m), currency: priceCurrency),
            Target,
            side,
            quantity,
            price is { } p ? M(p, priceCurrency) : null,
            observedAt ?? Now.AddMinutes(-30),
            adv,
            sector,
            book ?? Book());

    private static RiskAssessment Assess(RiskAssessmentRequest request, RiskPolicy? policy = null) =>
        RiskAssessor.Assess(request, policy ?? Policy(), Now);

    private static LimitCheckResult Result(RiskAssessment a, LimitKind kind) => Assert.Single(a.LimitResults, r => r.Kind == kind);

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "rk-1 test";
    }

    // ---- overall decision ------------------------------------------------------------------------------

    /// <summary>P: every check passes - Accepted, one Pass result per required kind.</summary>
    [Fact]
    public void P_all_pass_is_accepted()
    {
        var a = Assess(Request());

        Assert.Equal(RiskDecision.Accepted, a.Decision);
        Assert.All(AllRequired, k => Assert.Equal(LimitCheckStatus.Pass, Result(a, k).Status));
    }

    /// <summary>M, N, O: any Fail refuses; NotEvaluable without Fail is NotEvaluable; Fail with NotEvaluable refuses.</summary>
    [Fact]
    public void M_N_O_any_fail_refuses_and_unmeasurable_is_fail_closed()
    {
        Assert.Equal(RiskDecision.Refused, Assess(Request(quantity: 101m)).Decision);
        Assert.Equal(RiskDecision.NotEvaluable, Assess(Request(adv: null)).Decision);
        Assert.Equal(RiskDecision.Refused, Assess(Request(quantity: 101m, adv: null)).Decision);

        static LimitCheckResult R(LimitCheckStatus s) => new(LimitKind.MaxPositionSize, s, null, null, "", RiskReasonCode.None, "x");
        Assert.Equal(RiskDecision.Accepted, RiskAssessor.Decide([R(LimitCheckStatus.Pass), R(LimitCheckStatus.Pass)]));
        Assert.Equal(RiskDecision.Refused, RiskAssessor.Decide([R(LimitCheckStatus.Pass), R(LimitCheckStatus.Fail), R(LimitCheckStatus.NotEvaluable)]));
        Assert.Equal(RiskDecision.NotEvaluable, RiskAssessor.Decide([R(LimitCheckStatus.Pass), R(LimitCheckStatus.NotEvaluable)]));
        Assert.Equal(RiskDecision.NotEvaluable, RiskAssessor.Decide([]));
        Assert.False(RiskAssessment.RefusalOverridable);
        Assert.DoesNotContain(Enum.GetNames<RiskDecision>(), n => n.Contains("Override", StringComparison.OrdinalIgnoreCase));
    }

    // ---- order notional (MaxPositionSize, reused) -------------------------------------------------------

    /// <summary>E and F: exactly the ceiling passes; one minimal unit above fails.</summary>
    [Fact]
    public void E_F_order_notional_boundary()
    {
        var exact = Result(Assess(Request(quantity: 100m, price: 100m)), LimitKind.MaxPositionSize);
        Assert.Equal(LimitCheckStatus.Pass, exact.Status);
        Assert.Equal(10_000m, exact.ObservedValue);

        var over = Assess(Request(quantity: 100m, price: 100.0001m, adv: 1_000_000m));
        Assert.Equal(LimitCheckStatus.Fail, Result(over, LimitKind.MaxPositionSize).Status);
        Assert.Equal(RiskReasonCode.OrderNotionalLimitExceeded, Result(over, LimitKind.MaxPositionSize).Reason);
        Assert.Equal(RiskDecision.Refused, over.Decision);
    }

    /// <summary>G and H: a missing price is not evaluable; a zero price is not evaluable; nothing is fetched.</summary>
    [Fact]
    public void G_H_missing_or_non_positive_price_is_not_evaluable()
    {
        var missing = Assess(Request(price: null, proposal: Proposal(5_000m)));
        Assert.Equal(RiskDecision.NotEvaluable, missing.Decision);
        Assert.Contains(missing.LimitResults, r => r.Reason == RiskReasonCode.MissingPrice);

        var zero = Assess(Request(price: 0m, proposal: Proposal(5_000m)));
        Assert.Equal(RiskDecision.NotEvaluable, zero.Decision);
        Assert.Contains(zero.LimitResults, r => r.Reason == RiskReasonCode.InvalidPrice);
    }

    /// <summary>U: zero and negative quantities are refused, never made positive.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-50)]
    public void U_non_positive_quantity_is_refused(int quantity)
    {
        var a = Assess(Request(quantity: quantity, proposal: Proposal(5_000m)));

        Assert.Equal(RiskDecision.Refused, a.Decision);
        Assert.Contains(a.LimitResults, r => r.Reason == RiskReasonCode.InvalidQuantity);
    }

    /// <summary>An estimated exposure that is not quantity times price is refused; an unstated side is refused.</summary>
    [Fact]
    public void Inconsistent_exposure_and_unknown_side_are_refused()
    {
        Assert.Contains(Assess(Request(proposal: Proposal(4_999m))).LimitResults, r => r.Reason == RiskReasonCode.ExposureInconsistent);
        Assert.Contains(Assess(Request(side: RiskSide.Unknown)).LimitResults, r => r.Reason == RiskReasonCode.InvalidSide);
    }

    // ---- market data age -------------------------------------------------------------------------------

    /// <summary>I, J, K: exactly the maximum passes; one tick older fails; future data is not evaluable.</summary>
    [Fact]
    public void I_J_K_market_data_age()
    {
        Assert.Equal(LimitCheckStatus.Pass, Result(Assess(Request(observedAt: Now.AddHours(-1))), LimitKind.MaxMarketDataAge).Status);

        var stale = Result(Assess(Request(observedAt: Now.AddHours(-1).AddTicks(-1))), LimitKind.MaxMarketDataAge);
        Assert.Equal((LimitCheckStatus.Fail, RiskReasonCode.MarketDataStale), (stale.Status, stale.Reason));

        var future = Assess(Request(observedAt: Now.AddTicks(1)));
        Assert.Equal((LimitCheckStatus.NotEvaluable, RiskReasonCode.MarketDataFromFuture), (Result(future, LimitKind.MaxMarketDataAge).Status, Result(future, LimitKind.MaxMarketDataAge).Reason));
        Assert.Equal(RiskDecision.NotEvaluable, future.Decision);
    }

    // ---- configuration ---------------------------------------------------------------------------------

    /// <summary>L: a required limit that is not configured is not evaluable - never an implicit infinity.</summary>
    [Fact]
    public void L_missing_required_limit_is_not_evaluable()
    {
        var a = Assess(Request(), Policy(required: [.. AllRequired, LimitKind.MaxTotalExposure]));
        var missing = Result(a, LimitKind.MaxTotalExposure);

        Assert.Equal((LimitCheckStatus.NotEvaluable, RiskReasonCode.LimitConfigurationMissing), (missing.Status, missing.Reason));
        Assert.Equal(RiskDecision.NotEvaluable, a.Decision);
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainValidationException>(() => Policy(required: []));
        Assert.Equal(RiskDecision.NotEvaluable, RiskAssessor.Assess(Request(),
            RiskPolicy.Create("fail-closed", Usd, LimitSet.FailClosed, AllRequired, 1m), Now).Decision);
    }

    /// <summary>Q: a price in another currency, with no sealed rate, is not evaluable and nothing is converted.</summary>
    [Fact]
    public void Q_currency_mismatch_is_not_evaluable()
    {
        var eur = Currency.Create("EUR");
        var a = Assess(Request(priceCurrency: eur));

        Assert.Equal(RiskDecision.NotEvaluable, a.Decision);
        Assert.Contains(a.LimitResults, r => r.Reason == RiskReasonCode.CurrencyMismatch);
    }

    // ---- exposure, concentration, sector, liquidity, daily notional ---------------------------------------

    /// <summary>R: the target's projected share of NAV over the ceiling fails; exactly at it passes.</summary>
    [Fact]
    public void R_projected_security_exposure_over_the_ceiling_fails()
    {
        var holding = new RiskPosition(Target, M(20_000m), "Health");

        var at = Result(Assess(Request(book: Book(positions: [holding]))), LimitKind.MaxConcentration);
        Assert.Equal((LimitCheckStatus.Pass, 0.25m), (at.Status, at.ObservedValue));

        var over = Result(Assess(Request(quantity: 51m, book: Book(positions: [holding]))), LimitKind.MaxConcentration);
        Assert.Equal((LimitCheckStatus.Fail, RiskReasonCode.ConcentrationLimitExceeded), (over.Status, over.Reason));
    }

    /// <summary>S: the sector's projected share of NAV over the ceiling fails; an unclassified holding is not evaluable.</summary>
    [Fact]
    public void S_projected_sector_concentration_over_the_ceiling_fails()
    {
        var policy = Policy(Limits(sectorRatio: 0.15m));

        Assert.Equal(LimitCheckStatus.Pass, Result(Assess(Request(sector: "Tech"), policy), LimitKind.MaxSectorExposure).Status);
        Assert.Equal(LimitCheckStatus.Fail, Result(Assess(Request(quantity: 51m, sector: "Tech"), policy), LimitKind.MaxSectorExposure).Status);

        var unclassified = Book(positions: [new RiskPosition(Held, M(10_000m), null)]);
        Assert.Equal(RiskReasonCode.MissingSector, Result(Assess(Request(book: unclassified)), LimitKind.MaxSectorExposure).Reason);
        Assert.Equal(RiskReasonCode.MissingSector, Result(Assess(Request(sector: null)), LimitKind.MaxSectorExposure).Reason);
    }

    /// <summary>T: zero NAV makes every share-of-NAV limit not evaluable; nothing is divided by zero.</summary>
    [Fact]
    public void T_zero_nav_is_not_evaluable()
    {
        var a = Assess(Request(book: Book(equity: 0m)));

        Assert.Equal(RiskReasonCode.MissingPortfolioNav, Result(a, LimitKind.MaxConcentration).Reason);
        Assert.Equal(RiskReasonCode.MissingPortfolioNav, Result(a, LimitKind.MaxSectorExposure).Reason);
        Assert.Equal(RiskDecision.NotEvaluable, a.Decision);
    }

    /// <summary>Liquidity: exactly the participation ceiling passes; above fails; missing volume is not evaluable.</summary>
    [Fact]
    public void Liquidity_participation_boundary()
    {
        var policy = Policy([Limit.OfRatio(LimitKind.MaxLiquidityParticipation, Percentage.FromRatio(0.1m))], [LimitKind.MaxLiquidityParticipation]);

        Assert.Equal(LimitCheckStatus.Pass, Result(Assess(Request(quantity: 1_000m), policy), LimitKind.MaxLiquidityParticipation).Status);
        Assert.Equal(LimitCheckStatus.Fail, Result(Assess(Request(quantity: 1_001m), policy), LimitKind.MaxLiquidityParticipation).Status);
        Assert.Equal(RiskReasonCode.MissingLiquidityInput, Result(Assess(Request(adv: 0m), policy), LimitKind.MaxLiquidityParticipation).Reason);
    }

    /// <summary>Daily gross notional: exactly the ceiling passes; above fails; no prior activity is not evaluable.</summary>
    [Fact]
    public void Daily_gross_notional_boundary()
    {
        Assert.Equal(LimitCheckStatus.Pass, Result(Assess(Request(book: Book(grossToday: 45_000m))), LimitKind.MaxDailyGrossNotional).Status);

        var over = Result(Assess(Request(book: Book(grossToday: 45_000.01m))), LimitKind.MaxDailyGrossNotional);
        Assert.Equal((LimitCheckStatus.Fail, RiskReasonCode.DailyGrossNotionalLimitExceeded), (over.Status, over.Reason));

        Assert.Equal(RiskReasonCode.DailyActivityUnavailable, Result(Assess(Request(book: Book(grossToday: null))), LimitKind.MaxDailyGrossNotional).Reason);
    }

    // ---- identity --------------------------------------------------------------------------------------

    /// <summary>B: a proposal that targets a ticker, not the SecurityId, is refused.</summary>
    [Fact]
    public void B_a_ticker_is_never_the_risk_identity()
    {
        var a = Assess(Request(proposal: Proposal(5_000m, identifier: "AAPL")));

        Assert.Equal(RiskDecision.Refused, a.Decision);
        Assert.Contains(a.LimitResults, r => r.Reason == RiskReasonCode.SecurityIdentityMismatch);
    }

    /// <summary>C: the same ticker on a different SecurityId is a different exposure.</summary>
    [Fact]
    public void C_same_ticker_different_security_is_distinct()
    {
        var other = new RiskPosition(Held, M(24_000m), "Health", "SAME");
        var targetHolding = new RiskPosition(Target, M(1_000m), "Health", "SAME");
        var share = Result(Assess(Request(book: Book(positions: [other, targetHolding]))), LimitKind.MaxConcentration).ObservedValue;

        Assert.Equal(0.06m, share);
    }

    /// <summary>D: a renamed ticker on the same SecurityId is the same exposure, with an identical digest.</summary>
    [Fact]
    public void D_renamed_ticker_same_security_is_the_same_exposure()
    {
        var proposal = Proposal(5_000m);
        var before = Assess(Request(proposal: proposal, book: Book(positions: [new RiskPosition(Target, M(1_000m), "Health", "OLD")])));
        var after = Assess(Request(proposal: proposal, book: Book(positions: [new RiskPosition(Target, M(1_000m), "Health", "NEW")])));

        Assert.Equal(Result(before, LimitKind.MaxConcentration).ObservedValue, Result(after, LimitKind.MaxConcentration).ObservedValue);
        Assert.Equal(before.Digest(), after.Digest());
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainValidationException>(() =>
            Book(positions: [new RiskPosition(Target, M(1m), "A"), new RiskPosition(Target, M(2m), "A")]));
    }

    // ---- determinism and digests -----------------------------------------------------------------------

    /// <summary>V and §23: the same inputs give the same id, results and digest; reordering changes nothing.</summary>
    [Fact]
    public void V_assessment_is_deterministic_and_order_invariant()
    {
        var proposal = Proposal(5_000m);
        var positions = new[] { new RiskPosition(Held, M(10_000m), "Tech"), new RiskPosition(Target, M(1_000m), "Health") };

        var first = Assess(Request(proposal: proposal, book: Book(positions: positions)));
        var second = Assess(Request(proposal: proposal, book: Book(positions: positions)));
        var reversed = RiskAssessor.Assess(
            Request(proposal: proposal, book: Book(positions: positions.Reverse())),
            Policy(Limits().Reverse(), AllRequired.Reverse()),
            Now);

        Assert.Equal(first.AssessmentId, second.AssessmentId);
        Assert.Equal(first.Digest(), second.Digest());
        Assert.Equal(first.Digest(), reversed.Digest());
        Assert.Equal(first.PolicyDigest, reversed.PolicyDigest);
        Assert.Equal(first.LimitResults, reversed.LimitResults);
    }

    /// <summary>The policy digest binds semantics: a changed threshold or version changes it.</summary>
    [Fact]
    public void Policy_digest_binds_thresholds_and_version()
    {
        var baseline = Policy().Digest();

        Assert.NotEqual(baseline, Policy(Limits(sectorRatio: 0.4m)).Digest());
        Assert.NotEqual(baseline, RiskPolicy.Create("rk-1-test@2", Usd, LimitSet.Create(Limits()), AllRequired, 1m).Digest());
        Assert.NotEqual(baseline, RiskPolicy.Create("rk-1-test@1", Usd, LimitSet.Create(Limits()), AllRequired, 0.5m).Digest());
    }

    // ---- sizing ----------------------------------------------------------------------------------------

    /// <summary>
    /// §9.4: the minimum over every limit, floored to the increment, binding constraint named. The sized
    /// quantity is accepted and one increment more is refused, so sizing can never exceed a limit.
    /// </summary>
    [Fact]
    public void Sizing_takes_the_binding_minimum_and_never_exceeds_a_limit()
    {
        var sized = RiskSizing.Analyse(Request(), Policy(), Now);

        // Position size 10,000/100 = 100; concentration 25,000/100 = 250; gross 50,000/100 = 500; sector 50,000/100 = 500; liquidity 1,000.
        Assert.Equal((RiskSizingStatus.Sized, 100m, LimitKind.MaxPositionSize), (sized.Status, sized.MaximumAllowedQuantity, sized.BindingConstraint));
        Assert.Equal(M(10_000m), sized.MaximumAllowedNotional);

        Assert.Equal(RiskDecision.Accepted, Assess(Request(quantity: 100m)).Decision);
        Assert.Equal(RiskDecision.Refused, Assess(Request(quantity: 101m)).Decision);
        Assert.False(RiskSizing.CanExecute);
    }

    /// <summary>Sizing floors a fractional cap; a failed gate sizes to zero; a missing input is not evaluable.</summary>
    [Fact]
    public void Sizing_floors_and_fails_closed()
    {
        Assert.Equal(99m, RiskSizing.Analyse(Request(price: 100.5m, proposal: Proposal(50m * 100.5m)), Policy(), Now).MaximumAllowedQuantity);

        var stale = RiskSizing.Analyse(Request(observedAt: Now.AddHours(-2)), Policy(), Now);
        Assert.Equal((0m, LimitKind.MaxMarketDataAge), (stale.MaximumAllowedQuantity, stale.BindingConstraint));

        Assert.Equal(RiskSizingStatus.NotEvaluable, RiskSizing.Analyse(Request(adv: null), Policy(), Now).Status);
        Assert.Equal(RiskSizingStatus.NotEvaluable, RiskSizing.Analyse(Request(price: null, proposal: Proposal(1m)), Policy(), Now).Status);
        Assert.Equal(RiskReasonCode.NoQuantityConstraint, RiskSizing.Analyse(Request(),
            Policy([Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromHours(1))], [LimitKind.MaxMarketDataAge]), Now).Reason);
    }

    // ---- walls -----------------------------------------------------------------------------------------

    /// <summary>W and X: risk acceptance authorises no execution and implies no Shari'ah eligibility.</summary>
    [Fact]
    public void W_X_acceptance_authorises_nothing()
    {
        Assert.Equal(RiskDecision.Accepted, Assess(Request()).Decision);
        Assert.False(RiskAssessment.AuthorizesExecution);
        Assert.False(RiskAssessment.ImpliesShariahEligibility);

        foreach (var name in new[] { nameof(RiskAssessment.AuthorizesExecution), nameof(RiskAssessment.ImpliesShariahEligibility), nameof(RiskAssessment.RefusalOverridable) })
        {
            var property = typeof(RiskAssessment).GetProperty(name)!;
            Assert.False(property.CanWrite);
            Assert.True(property.GetMethod!.IsStatic);
        }
    }

    /// <summary>Y: an assessment reads the book and writes nothing back - the snapshot is unchanged.</summary>
    [Fact]
    public void Y_assessment_does_not_change_the_book()
    {
        var book = Book();
        var digest = book.Digest();

        _ = Assess(Request(book: book));
        _ = RiskSizing.Analyse(Request(book: book), Policy(), Now);

        Assert.Equal(digest, book.Digest());
    }
}
