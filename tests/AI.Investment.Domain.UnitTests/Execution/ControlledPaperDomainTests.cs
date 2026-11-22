using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Execution;

/// <summary>PAPER-ENABLEMENT-1: the explicit reconciliation resolution, the Resolved state, and the reserved controlled-paper identity.</summary>
public sealed class ControlledPaperDomainTests
{
    private static readonly DateTime T0 = new(2026, 11, 23, 14, 0, 0, DateTimeKind.Utc);
    private static readonly Currency Usd = Currency.Create("USD");
    private static readonly SecurityId A = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001"));

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    private static (PaperAccount Account, PaperOrder Order) AmbiguousAccount()
    {
        var account = new PaperAccount("acct", Usd);
        account.Fund(M(10_000m), T0);
        var intent = OrderIntent.Create("acct", Guid.NewGuid(), A, "CPA", RiskSide.Buy, 5m, PaperOrderType.Market, null, PaperTimeInForce.Day, T0,
            Guid.NewGuid(), Guid.NewGuid(), "k-amb", ExecutionMode.Paper, OpportunityId.New());
        var order = account.Admit(intent, M(25m), false, T0).Order!;
        account.Submit(order, T0);
        account.MarkAmbiguous(order, T0, "unknown");

        return (account, order);
    }

    private static ExternalStatement Agreeing(PaperAccount account, decimal? cash = null) =>
        new([.. account.Orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))], [], cash is { } c ? M(c) : account.Cash);

    [Fact]
    public void An_ambiguous_order_is_resolved_only_by_a_statement_that_agrees_with_the_books_and_nothing_is_corrected()
    {
        var (account, order) = AmbiguousAccount();
        Assert.True(account.HasUnresolvedAmbiguity(A));
        var cash = account.Cash;

        // A disagreeing statement resolves nothing and corrects nothing.
        var wrong = account.ResolveReconciliation(Agreeing(account, cash: 1m), T0.AddMinutes(1), "operator check");
        Assert.False(wrong.Clean);
        Assert.Equal(PaperOrderState.ReconciliationRequired, order.State);
        Assert.True(account.ReconciliationRequired);
        Assert.Equal(cash, account.Cash);

        // The agreeing statement resolves it: the order is Resolved, the flag clears, the security reopens, the books stand.
        var resolved = account.ResolveReconciliation(Agreeing(account), T0.AddMinutes(2), "external statement confirms nothing filled");
        Assert.True(resolved.Clean);
        Assert.Equal(PaperOrderState.Resolved, order.State);
        Assert.False(order.NeedsReconciliation);
        Assert.False(order.IsOpen);
        Assert.False(account.ReconciliationRequired);
        Assert.False(account.HasUnresolvedAmbiguity(A));
        Assert.Equal(cash, account.Cash);
        Assert.Equal(PaperAuditKind.ReconciliationResolved, account.Audit[^1].Kind);
        Assert.Equal(2, account.Reconciliations.Count);

        // Resolved is terminal, and a second resolution has nothing to resolve.
        Assert.False(PaperOrder.IsLegal(PaperOrderState.Resolved, PaperOrderState.ReconciliationRequired));
        Assert.Throws<DomainRuleViolationException>(() => account.ResolveReconciliation(Agreeing(account), T0.AddMinutes(3), "again"));

        // And the history reloads unchanged.
        var reloaded = PaperAccount.Rehydrate(account.Snapshot());
        Assert.Equal(account.StateDigest(), reloaded.StateDigest());
        Assert.Equal(PaperOrderState.Resolved, reloaded.Find(order.Intent.OrderIntentId)!.State);
    }

    [Fact]
    public void A_resolution_needs_a_reason_and_an_outstanding_reconciliation()
    {
        var (account, _) = AmbiguousAccount();

        Assert.Throws<DomainValidationException>(() => account.ResolveReconciliation(Agreeing(account), T0, " "));

        var clean = new PaperAccount("clean", Usd);
        clean.Fund(M(1m), T0);
        Assert.Throws<DomainRuleViolationException>(() => clean.ResolveReconciliation(Agreeing(clean), T0, "nothing outstanding"));
    }

    [Fact]
    public void Only_the_reserved_version_zero_family_can_be_a_controlled_paper_instrument()
    {
        Assert.True(ControlledPaperInstrument.IsReservedIdentity(A));
        Assert.False(ControlledPaperInstrument.IsReservedIdentity(new SecurityId(Guid.Parse("c0a7ed00-0000-0000-0000-000000000000"))));
        Assert.False(ControlledPaperInstrument.IsReservedIdentity(new SecurityId(Guid.Parse("c0a7ed00-0000-4000-8000-000000000001"))));

        for (var i = 0; i < 1000; i++)
        {
            var real = SecurityId.New();
            Assert.False(ControlledPaperInstrument.IsReservedIdentity(real));
            Assert.Throws<DomainValidationException>(() => ControlledPaperInstrument.Declare(real, "X", "X"));
        }

        var declared = ControlledPaperInstrument.Declare(A, "CPA", "Controlled Paper Instrument A");
        var eligibility = PaperExecutionEligibility.DeclaredControlledPaperInstrument(declared);
        Assert.True(eligibility.Eligible && eligibility.IsControlledPaperInstrument && !eligibility.IsTestOnlyFixture);
        Assert.Equal(PaperEligibilityBasis.ControlledPaperDeclaredInstrument, eligibility.Basis);
    }
}
