using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Execution;

/// <summary>PAPER-PERSISTENCE-1 in the domain: the fill's reference price, and rehydration that reproduces or refuses.</summary>
public sealed class PaperPersistenceDomainTests
{
    private static readonly DateTime T0 = new(2026, 11, 3, 14, 0, 0, DateTimeKind.Utc);

    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly SecurityId A = new(Guid.Parse("a1a1a1a1-0000-4000-8000-00000000000a"));

    private static readonly PaperFillPolicyV1 Policy = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    private static PaperOrder Admit(PaperAccount account, RiskSide side, decimal quantity, string key, decimal reservation, DateTime at)
    {
        var intent = OrderIntent.Create(account.AccountId, Guid.NewGuid(), A, "AAA", side, quantity, PaperOrderType.Market, null, PaperTimeInForce.Day, at,
            Guid.NewGuid(), Guid.NewGuid(), key, ExecutionMode.Paper, OpportunityId.New());
        var order = account.Admit(intent, M(reservation), false, at).Order!;
        account.Submit(order, at);

        return order;
    }

    private static PaperAccount Scenario()
    {
        var account = new PaperAccount("domain-pp1", Usd);
        account.Fund(M(100_000m), T0);

        var buy = Admit(account, RiskSide.Buy, 100m, "k-buy", 100.1m, T0.AddMinutes(1));
        account.ApplyAttempt(buy, Policy.Attempt(buy, new PaperMarketSnapshot(A, M(100m), T0.AddMinutes(2), 40m), T0.AddMinutes(2)), T0.AddMinutes(2));
        account.ApplyAttempt(buy, Policy.Attempt(buy, new PaperMarketSnapshot(A, M(100m), T0.AddMinutes(3), 100m), T0.AddMinutes(3)), T0.AddMinutes(3));

        var sell = Admit(account, RiskSide.Sell, 50m, "k-sell", 99.9m, T0.AddMinutes(4));
        account.ApplyAttempt(sell, Policy.Attempt(sell, new PaperMarketSnapshot(A, M(100m), T0.AddMinutes(5), 50m), T0.AddMinutes(5)), T0.AddMinutes(5));
        account.Reconcile(new ExternalStatement([.. account.Orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
            [new ExternalPositionRecord(A, 50m)], account.Cash), T0.AddMinutes(6));

        return account;
    }

    // ---- §7: the reference price -----------------------------------------------------------------------------

    /// <summary>Reference 100 with +10bp slippage fills a buy at 100.1, and the fill states the reference as exactly 100.</summary>
    [Fact]
    public void The_fill_records_the_exact_reference_input_before_slippage()
    {
        var account = Scenario();
        var buys = account.Orders.First(o => o.Intent.Side == RiskSide.Buy).Fills;
        var sell = account.Orders.Single(o => o.Intent.Side == RiskSide.Sell).Fills.Single();

        Assert.All(buys, f =>
        {
            Assert.Equal(M(100m), f.ReferencePrice);
            Assert.Equal(M(100.1000m), f.Price);
        });
        Assert.Equal(M(100m), sell.ReferencePrice);
        Assert.Equal(M(99.9000m), sell.Price);
        Assert.Contains(account.Audit, a => a.Kind == PaperAuditKind.FillApplied && a.Detail.Contains("reference=USD:100", StringComparison.Ordinal));
    }

    /// <summary>J: a fill without a positive reference price in its own currency is malformed and changes nothing.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void J_a_fill_without_a_usable_reference_price_is_refused(decimal reference)
    {
        var account = new PaperAccount("domain-pp1-j", Usd);
        account.Fund(M(10_000m), T0);
        var order = Admit(account, RiskSide.Buy, 1m, "k", 100.1m, T0);
        var digest = account.StateDigest();

        var fill = new PaperFill(PaperFillPolicyV1.FillId(order.Intent.OrderIntentId, 1), order.Intent.OrderIntentId, A, RiskSide.Buy, 1m, M(100.1m), M(0m),
            T0, 1, PaperFillPolicyV1.Version, "s", ZeroFeeSimulationV1.Version, "d", M(reference));

        Assert.Throws<DomainValidationException>(() => account.ApplyFill(fill));
        Assert.Throws<DomainValidationException>(() => account.ApplyFill(fill with { ReferencePrice = Money.Create(100m, "EUR") }));
        Assert.Throws<DomainValidationException>(() => account.ApplyFill(fill with { ReferencePrice = null! }));
        Assert.Equal(digest, account.StateDigest());
    }

    // ---- §30 / I: rehydration ---------------------------------------------------------------------------------

    [Fact]
    public void A_snapshot_rehydrates_to_the_same_account()
    {
        var account = Scenario();
        var reloaded = PaperAccount.Rehydrate(account.Snapshot());

        Assert.Equal(account.StateDigest(), reloaded.StateDigest());
        Assert.Equal(account.AuditDigest(), reloaded.AuditDigest());
        Assert.Equal(account.Sequence, reloaded.Sequence);
        Assert.Equal(account.Cash, reloaded.Cash);
        Assert.Equal(M(-10m), reloaded.RealisedPnL);
        Assert.Single(reloaded.Reconciliations);
        Assert.NotNull(reloaded.FindByIdempotencyKey("k-buy"));
    }

    [Fact]
    public void I_a_snapshot_that_does_not_reproduce_its_digests_is_refused()
    {
        var snapshot = Scenario().Snapshot();

        var tampered = snapshot with
        {
            Orders = [.. snapshot.Orders.Select((o, i) => i == 0 ? o with { Fills = [.. o.Fills.Select(f => f with { Price = M(f.Price.Amount + 1m) })] } : o)],
        };

        Assert.Equal("PaperAccount.RehydrationMismatch", Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Rehydrate(tampered)).Rule);
        Assert.Equal("PaperAccount.RehydrationMismatch", Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Rehydrate(snapshot with { Ledger = [.. snapshot.Ledger.Skip(1)] })).Rule);
        Assert.Equal("PaperAccount.RehydrationMismatch", Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Rehydrate(snapshot with { Sequence = 1 })).Rule);
    }

    [Fact]
    public void A_stored_transition_history_that_breaks_the_table_cannot_load()
    {
        var snapshot = Scenario().Snapshot();
        var broken = snapshot with
        {
            Orders = [.. snapshot.Orders.Select((o, i) => i == 0 ? o with { Transitions = [.. o.Transitions.Skip(1)] } : o)],
        };

        Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Rehydrate(broken));
    }

    /// <summary>B: a label-only legacy event is never part of a persisted account; nothing is inferred from its ticker.</summary>
    [Fact]
    public void B_a_snapshot_with_a_legacy_label_only_event_is_refused()
    {
        var legacy = PositionEvent.Record("AAA", PositionChange.Acquired, 7m, M(100m), M(0m), "legacy", OpportunityId.New(), T0);
        var snapshot = Scenario().Snapshot();

        Assert.Equal("PaperAccount.LegacyPositionIdentity",
            Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Rehydrate(snapshot with { PositionEvents = [legacy, .. snapshot.PositionEvents] })).Rule);
    }

    /// <summary>A stored decimal comes back with a column's scale; the digest is a statement of value, not of scale.</summary>
    [Fact]
    public void The_state_digest_does_not_depend_on_decimal_scale()
    {
        Assert.Equal("100", PaperAccount.Canonical(100.0000m));
        Assert.Equal("100.1", PaperAccount.Canonical(100.10000000m));
        Assert.Equal("-0.25", PaperAccount.Canonical(-0.250m));
        Assert.Equal("0", PaperAccount.Canonical(0.0000m));
    }

    [Fact]
    public void The_audit_digest_through_a_sequence_is_the_digest_of_that_prefix()
    {
        var account = Scenario();
        var midway = account.Audit[5].Sequence;
        var prefix = PaperAccount.Rehydrate(account.Snapshot());

        Assert.Equal(account.AuditDigest(), account.AuditDigest(account.Sequence));
        Assert.NotEqual(account.AuditDigest(), account.AuditDigest(midway));
        Assert.Equal(prefix.AuditDigest(midway), account.AuditDigest(midway));
    }
}
