using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-PERSISTENCE-1: a deterministic paper scenario driven through the aggregate's own methods - funding, a buy that
/// fills in two parts, a reducing sell, and a reconciliation. The securities are arbitrary test identifiers; nothing here
/// asks an eligibility source, because persistence stores what the aggregate already admitted.
/// </summary>
internal static class PaperScenario
{
    public static readonly DateTime T0 = new(2026, 11, 3, 14, 0, 0, DateTimeKind.Utc);

    public static readonly Currency Usd = Currency.Create("USD");

    public static readonly SecurityId A = new(Guid.Parse("a1a1a1a1-0000-4000-8000-00000000000a"));

    public static readonly SecurityId B = new(Guid.Parse("b2b2b2b2-0000-4000-8000-00000000000b"));

    public static readonly PaperFillPolicyV1 Policy = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));

    public static Money M(decimal amount) => Money.Create(amount, Usd);

    public static OrderIntent Intent(string accountId, SecurityId security, string label, RiskSide side, decimal quantity, string key, DateTime at) =>
        OrderIntent.Create(accountId, Guid.NewGuid(), security, label, side, quantity, PaperOrderType.Market, null, PaperTimeInForce.Day, at,
            Guid.NewGuid(), Guid.NewGuid(), key, ExecutionMode.Paper, OpportunityId.New());

    public static PaperOrder Admit(PaperAccount account, OrderIntent intent, decimal reservation, DateTime at)
    {
        var admission = account.Admit(intent, M(reservation), killSwitchEngaged: false, at);

        if (!admission.Admitted)
        {
            throw new InvalidOperationException("scenario admission refused: " + admission.Refusal);
        }

        account.Submit(admission.Order!, at);

        return admission.Order!;
    }

    public static void FillFrom(PaperAccount account, PaperOrder order, decimal reference, decimal available, DateTime at) =>
        account.ApplyAttempt(order, Policy.Attempt(order, new PaperMarketSnapshot(order.Intent.SecurityId, M(reference), at, available), at), at);

    /// <summary>Funding and a buy of 100 A that fills 40 then 60 at reference 100 (+10bp = 100.1).</summary>
    public static PaperAccount FundedAndBought(string accountId)
    {
        var account = new PaperAccount(accountId, Usd);
        account.Fund(M(100_000m), T0);

        var buy = Admit(account, Intent(accountId, A, "AAA", RiskSide.Buy, 100m, "k-buy", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, buy, 100m, 40m, T0.AddMinutes(2));
        FillFrom(account, buy, 100m, 100m, T0.AddMinutes(3));

        return account;
    }

    /// <summary>Continues: sell 50 A at reference 100 (-10bp = 99.9), then a clean reconciliation.</summary>
    public static void SellAndReconcile(PaperAccount account)
    {
        var sell = Admit(account, Intent(account.AccountId, A, "AAA", RiskSide.Sell, 50m, "k-sell", T0.AddMinutes(4)), 99.9m, T0.AddMinutes(4));
        FillFrom(account, sell, 100m, 50m, T0.AddMinutes(5));

        account.Reconcile(
            new ExternalStatement([.. account.Orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                [new ExternalPositionRecord(A, account.Held(A))], account.Cash),
            T0.AddMinutes(6));
    }

    public static PaperAccount Full(string accountId)
    {
        var account = FundedAndBought(accountId);
        SellAndReconcile(account);

        return account;
    }

    /// <summary>A label-only legacy event: no SecurityId, and therefore never persistable.</summary>
    public static PositionEvent Legacy() =>
        PositionEvent.Record("AAA", PositionChange.Acquired, 7m, M(100m), M(0m), "legacy-fill", OpportunityId.New(), T0);
}
