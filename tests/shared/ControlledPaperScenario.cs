using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Tests.PaperScenario;

/// <summary>What a scenario host gives the driver: a fresh runtime scope per call, a read-only scalar on the target, and the operator kill switch.</summary>
public interface IControlledPaperScenarioHost
{
    Task<T> WithRuntimeAsync<T>(Func<ControlledPaperRuntime, Task<T>> action);

    Task<long> ScalarAsync(string sql);

    /// <summary>Engages or clears the existing operator kill switch through its proper mechanism for this host.</summary>
    void SetKillSwitch(bool engaged);
}

/// <summary>The state one lifecycle leaves for the next: committed history, by digest.</summary>
public sealed record ControlledPaperCheckpoint(int Phase, long Sequence, string StateDigest, string AuditDigest, string SemanticDigest, decimal Cash, int Fills, int LedgerRows, int PositionRows, string Report);

/// <summary>
/// PAPER-ENABLEMENT-1: the controlled synthetic scenario, in three application lifecycles. Every input is declared
/// (declarations/deployment/paper-enablement-1-controlled-paper.json); every expected number is pinned here. The same
/// driver runs on the shared test database (full suite) and on the real ControlledPaperEnvironment and a disposable copy
/// of it (gated, one process per lifecycle).
/// </summary>
public static partial class ControlledPaperScenario
{
    public const string AccountId = "controlled-paper-synthetic-1";

    public const string AmbiguousKey = "pe1-buy-cpc-ambiguous";

    public static readonly SecurityId Cpa = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001"));
    public static readonly SecurityId Cpb = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000002"));
    public static readonly SecurityId Cpc = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000003"));
    public static readonly SecurityId UndeclaredReserved = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000009"));
    public static readonly SecurityId RealShaped = new(Guid.Parse("4e1d5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7"));

    private static readonly Currency Usd = Currency.Create("USD");

    private static DateTime At(string hhmmss) => DateTime.SpecifyKind(DateTime.Parse("2026-11-23T" + hhmmss, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), DateTimeKind.Utc);

    private static ControlledPaperOrderCommand Buy(string key, SecurityId id, string label, decimal quantity, long snapshot, string at) => new(key, id, label, RiskSide.Buy, quantity, snapshot, At(at));

    private static ControlledPaperOrderCommand Sell(string key, SecurityId id, string label, decimal quantity, long snapshot, string at) => new(key, id, label, RiskSide.Sell, quantity, snapshot, At(at));

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    public static async Task<ControlledPaperCheckpoint> RunPhaseAsync(int phase, IControlledPaperScenarioHost host, ControlledPaperCheckpoint? previous, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(host);
        var report = new StringBuilder();

        void Step(string name, ControlledPaperResult r)
        {
            var line = $"P{phase} {name}: {r.Outcome} {r.Refusal} | {r.Detail}";
            report.AppendLine(line);
            log(line);
        }

        // Every lifecycle starts by recovering what is persisted, and proves the committed history is unchanged.
        var recovered = await host.WithRuntimeAsync(r => r.LoadAsync());

        if (previous is null)
        {
            Assert.Null(recovered);
        }
        else
        {
            Assert.NotNull(recovered);
            Assert.Equal(previous.Sequence, recovered!.Sequence);
            Assert.Equal(previous.StateDigest, recovered.StateDigest());
            Assert.Equal(previous.AuditDigest, recovered.AuditDigest());
            Assert.Equal(previous.AuditDigest, recovered.AuditDigest(previous.Sequence));
            Assert.Equal(previous.Fills, recovered.Orders.Sum(o => o.Fills.Count));
            report.AppendLine($"P{phase} recovered: sequence {recovered.Sequence}, state {recovered.StateDigest()[..16]}, audit {recovered.AuditDigest()[..16]} - identical to P{previous.Phase}");
        }

        // Bootstrap on every start: the first funds once, every later one changes nothing.
        var boot = await host.WithRuntimeAsync(r => r.BootstrapAsync(At("14:00:00")));
        Step("bootstrap", boot);
        Assert.Equal(phase == 1 ? ControlledPaperOutcome.Persisted : ControlledPaperOutcome.NoChange, boot.Outcome);
        Assert.Equal(ControlledPaperOutcome.NoChange, (await host.WithRuntimeAsync(r => r.BootstrapAsync(At("14:00:05")))).Outcome);
        Assert.Equal(1L, await host.ScalarAsync($"SELECT count(*) FROM ledger_entries WHERE paper_account_id = '{AccountId}' AND description LIKE 'Initial funding%'"));

        switch (phase)
        {
            case 1:
                await PhaseOneAsync(host, Step);
                break;
            case 2:
                await PhaseTwoAsync(host, Step);
                break;
            case 3:
                await PhaseThreeAsync(host, Step);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase));
        }

        await AssertPaperMarkerInvariantAsync(host);

        var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;

        return new ControlledPaperCheckpoint(phase, account.Sequence, account.StateDigest(), account.AuditDigest(), await SemanticDigestAsync(account, host),
            account.Cash.Amount, account.Orders.Sum(o => o.Fills.Count),
            (int)await host.ScalarAsync("SELECT count(*) FROM ledger_entries"), (int)await host.ScalarAsync("SELECT count(*) FROM position_events"), report.ToString());
    }

    // ---- start #1: initial funding, a partial buy, the real-security walls, an interrupted acknowledgement --------

    private static async Task PhaseOneAsync(IControlledPaperScenarioHost host, Action<string, ControlledPaperResult> step)
    {
        var funded = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal(M(100_000m), funded.Cash);

        var buy = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-buy-cpa", Cpa, "CPA", 100m, 1, "14:01:00")));
        step("buy CPA 100 (partial)", buy);
        Assert.Equal(ControlledPaperOutcome.Persisted, buy.Outcome);
        Assert.Equal(RiskDecision.Accepted, buy.Risk!.Decision);
        Assert.Equal(PaperOrderState.PartiallyFilled, buy.Order!.State);
        Assert.Equal((40m, 60m), (buy.Order.FilledQuantity, buy.Order.RemainingQuantity));

        // §12: the runtime fill policy and its recorded terms, exactly.
        var fill = Assert.Single(buy.Order.Fills);
        Assert.Equal((100.1m, 100m, 0m, 1), (fill.Price.Amount, fill.ReferencePrice.Amount, fill.Fees.Amount, fill.FillNumber));
        Assert.Equal(PaperFillPolicyV1.Version, fill.FillPolicyVersion);
        Assert.StartsWith("FixedBasisPointsSlippageV1", fill.SlippageModel, StringComparison.Ordinal);
        Assert.Equal("ZeroFeeSimulationV1", fill.FeeModel);
        Assert.Equal(64, fill.MarketSnapshotDigest.Length);
        Assert.Equal(1L, await host.ScalarAsync("SELECT count(*) FROM paper_fills"));
        Assert.Equal((100L, 1001L, 1L), (await host.ScalarAsync("SELECT (reference_price)::bigint FROM paper_fills"), await host.ScalarAsync("SELECT (fill_price * 10)::bigint FROM paper_fills"),
            await host.ScalarAsync("SELECT (slippage_per_unit * 10)::bigint FROM paper_fills")));

        // §5: real-shaped and undeclared identities never reach an order - even with policy permitting and risk acceptable.
        var real = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-probe-v4", RealShaped, "REAL", 10m, 91, "14:03:30")));
        step("real-shaped v4 identity", real);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.ShariahExecutionEligibilityUnresolved), (real.Outcome, real.Refusal));
        var undeclared = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-probe-reserved", UndeclaredReserved, "CPA", 10m, 90, "14:03:40")));
        step("undeclared reserved identity labelled CPA", undeclared);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.ShariahExecutionEligibilityUnresolved), (undeclared.Outcome, undeclared.Refusal));
        Assert.Equal(0L, await host.ScalarAsync($"SELECT count(*) FROM paper_orders WHERE security_id IN ('{RealShaped.Value:D}', '{UndeclaredReserved.Value:D}')"));
        Assert.Equal(0L, await host.ScalarAsync($"SELECT count(*) FROM risk_assessments WHERE security_id IN ('{RealShaped.Value:D}', '{UndeclaredReserved.Value:D}')"));

        // §14: the buy commits, and the caller never sees the acknowledgement - the lifecycle ends here, as a crash would.
        var interrupted = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-buy-cpb", Cpb, "CPB", 10m, 2, "14:02:30")));
        step("buy CPB 10 (acknowledgement then lost)", interrupted);
        Assert.Equal(ControlledPaperOutcome.Persisted, interrupted.Outcome);

        var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal(M(95_495.5m), account.Cash);
    }

    // ---- restart #2: recover, retry safely, complete the buy, duplicates, ambiguity, reconciliation -------------------

    private static async Task PhaseTwoAsync(IControlledPaperScenarioHost host, Action<string, ControlledPaperResult> step)
    {
        var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        var cpa = account.FindByIdempotencyKey("pe1-buy-cpa")!;
        Assert.Equal((PaperOrderState.PartiallyFilled, 40m, 60m), (cpa.State, cpa.FilledQuantity, cpa.RemainingQuantity));
        Assert.Equal(M(95_495.5m), account.Cash);
        Assert.Equal((40m, 10m), (account.Held(Cpa), account.Held(Cpb)));
        var rows = await RowsAsync(host);

        // §14 / §23: the caller retries the request whose acknowledgement it lost: the same order comes back, nothing repeats.
        var retry = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-buy-cpb", Cpb, "CPB", 10m, 2, "14:05:00")));
        step("retry CPB after lost acknowledgement", retry);
        Assert.Equal(ControlledPaperOutcome.NoChange, retry.Outcome);
        Assert.Equal(account.FindByIdempotencyKey("pe1-buy-cpb")!.Intent.OrderIntentId, retry.Order!.Intent.OrderIntentId);
        Assert.Equal(rows, await RowsAsync(host));

        // §23: the same key for a different request is a conflict, refused and audited; no second order.
        var conflict = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-buy-cpb", Cpb, "CPB", 11m, 2, "14:05:10")));
        step("same key, different request", conflict);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.IdempotencyConflict), (conflict.Outcome, conflict.Refusal));
        Assert.Equal(1L, await host.ScalarAsync("SELECT count(*) FROM paper_orders WHERE idempotency_key = 'pe1-buy-cpb'"));

        // §11 / §13: the first order continues after the restart - the second fill, never the first again.
        var advance = await host.WithRuntimeAsync(r => r.AdvanceAsync("pe1-buy-cpa", 3, At("14:10:30")));
        step("advance CPA (second fill)", advance);
        Assert.Equal((PaperOrderState.Filled, 100m, 0m, 2), (advance.Order!.State, advance.Order.FilledQuantity, advance.Order.RemainingQuantity, advance.Order.Fills.Count));
        Assert.Equal(1L, await host.ScalarAsync("SELECT count(*) FROM paper_fills WHERE fill_number = 1 AND order_intent_id = '" + cpa.Intent.OrderIntentId.ToString("D") + "'"));

        // §24: a venue re-reporting the first fill changes nothing.
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        var before = (account.Cash, account.Held(Cpa), account.RealisedPnL, account.Orders.Sum(o => o.Fills.Count));
        var fillRows = await host.ScalarAsync("SELECT count(*) FROM paper_fills");
        var ledgerRows = await host.ScalarAsync("SELECT count(*) FROM ledger_entries");
        var positionRows = await host.ScalarAsync("SELECT count(*) FROM position_events");
        var redelivered = await host.WithRuntimeAsync(r => r.RedeliverFillAsync(cpa.Fills[0].FillId, At("14:11:00")));
        step("duplicate fill redelivery", redelivered);
        Assert.Equal("duplicate ignored", redelivered.Detail);
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal(before, (account.Cash, account.Held(Cpa), account.RealisedPnL, account.Orders.Sum(o => o.Fills.Count)));
        Assert.Equal((fillRows, ledgerRows, positionRows), (await host.ScalarAsync("SELECT count(*) FROM paper_fills"), await host.ScalarAsync("SELECT count(*) FROM ledger_entries"), await host.ScalarAsync("SELECT count(*) FROM position_events")));
        Assert.Equal(M(89_489.5m), account.Cash);

        // §16: a matching statement reconciles clean.
        var matched = await host.WithRuntimeAsync(r => r.ReconcileAsync(Statement(account), At("14:15:00")));
        step("reconcile (matched)", matched);
        Assert.True(matched.Reconciliation!.Clean);

        // §15: an ambiguous venue outcome - never retried, never replaced; the security is closed to new buys until reconciled.
        var ambiguous = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy(AmbiguousKey, Cpc, "CPC", 5m, 4, "14:20:30")));
        step("buy CPC (ambiguous venue outcome)", ambiguous);
        Assert.Equal(PaperOrderState.ReconciliationRequired, ambiguous.Order!.State);
        Assert.Contains(ambiguous.Order.Transitions, t => t.To == PaperOrderState.Ambiguous);
        Assert.Empty(ambiguous.Order.Fills);
        var again = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy(AmbiguousKey, Cpc, "CPC", 5m, 4, "14:21:00")));
        step("re-issue the ambiguous request", again);
        Assert.Equal(ControlledPaperOutcome.NoChange, again.Outcome);
        var another = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-buy-cpc-2", Cpc, "CPC", 5m, 4, "14:21:30")));
        step("new buy on the ambiguous security", another);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.AmbiguousPriorOrder), (another.Outcome, another.Refusal));
        Assert.Equal(1L, await host.ScalarAsync($"SELECT count(*) FROM paper_orders WHERE security_id = '{Cpc.Value:D}'"));

        // §16: a mismatching statement marks the account and corrects nothing.
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        var books = (account.Cash, account.Held(Cpa), account.Held(Cpb), account.Held(Cpc));
        var wrong = Statement(account, cpaFilled: 90m);
        var mismatch = await host.WithRuntimeAsync(r => r.ReconcileAsync(wrong, At("14:30:00")));
        step("reconcile (quantity mismatch)", mismatch);
        Assert.Contains(mismatch.Reconciliation!.Items, i => i.Status == ReconciliationStatus.QuantityMismatch);
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.True(account.ReconciliationRequired);
        Assert.Equal(books, (account.Cash, account.Held(Cpa), account.Held(Cpb), account.Held(Cpc)));
        var blocked = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-buy-cpc-blocked", Cpc, "CPC", 1m, 4, "14:31:00")));
        step("buy while reconciliation is required", blocked);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.ReconciliationRequired), (blocked.Outcome, blocked.Refusal));

        // An operator resolution with a statement that still disagrees resolves nothing.
        var stillWrong = await host.WithRuntimeAsync(r => r.ResolveReconciliationAsync(Statement(account, cash: 89_000m), At("14:40:00"), "operator re-check"));
        step("resolve (cash still mismatched)", stillWrong);
        Assert.Contains(stillWrong.Reconciliation!.Items, i => i.Status == ReconciliationStatus.CashMismatch);
        Assert.True((await host.WithRuntimeAsync(r => r.LoadAsync()))!.ReconciliationRequired);

        // The explicit resolution: the corrected external statement agrees with the books.
        var resolved = await host.WithRuntimeAsync(r => r.ResolveReconciliationAsync(Statement(account), At("14:45:00"), "external statement re-confirmed: CPA 100, CPC 0 filled"));
        step("resolve (statement agrees)", resolved);
        Assert.True(resolved.Reconciliation!.Clean);
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.False(account.ReconciliationRequired);
        Assert.Equal(PaperOrderState.Resolved, account.FindByIdempotencyKey(AmbiguousKey)!.State);
        Assert.Equal(PaperOrderState.Resolved, account.FindByIdempotencyKey("pe1-buy-cpa")!.State);
        Assert.Equal(books, (account.Cash, account.Held(Cpa), account.Held(Cpb), account.Held(Cpc)));
        // Four reconciliations recorded, whatever their persistence version: V1 records are item groups without a summary row;
        // reconciliation-persistence@2 records are summary rows (a clean one stores no items - PAPER-HARDENING-1A).
        Assert.Equal(4L, await host.ScalarAsync(
            $"SELECT (SELECT count(DISTINCT i.sequence) FROM paper_reconciliation_items i WHERE i.account_id = '{AccountId}' AND NOT EXISTS (SELECT 1 FROM paper_reconciliations s WHERE s.account_id = i.account_id AND s.sequence = i.sequence)) " +
            $"+ (SELECT count(*) FROM paper_reconciliations WHERE account_id = '{AccountId}')"));
    }

    // ---- restart #3: reduction, safety states, kill switch, stale data, cash ---------------------------------------

    private static async Task PhaseThreeAsync(IControlledPaperScenarioHost host, Action<string, ControlledPaperResult> step)
    {
        // §17: a reducing sell.
        var sell = await host.WithRuntimeAsync(r => r.SubmitAsync(Sell("pe1-sell-cpa-30", Cpa, "CPA", 30m, 5, "15:00:30")));
        step("sell CPA 30", sell);
        Assert.Equal((PaperOrderState.Filled, 109.89m), (sell.Order!.State, sell.Order.Fills[0].Price.Amount));
        var account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal((70m, M(92_786.2m), M(293.7m)), (account.Held(Cpa), account.Cash, account.RealisedPnL));

        // §18: NoNewPositions - a buy is refused and audited, a reducing sell proceeds.
        step("state NoNewPositions", await host.WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.NoNewPositions, At("15:05:00"), "controlled safety-state test")));
        var nnpBuy = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-nnp-buy-cpb", Cpb, "CPB", 5m, 6, "15:10:30")));
        step("NoNewPositions buy", nnpBuy);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.NoNewPositions), (nnpBuy.Outcome, nnpBuy.Refusal));
        var nnpSell = await host.WithRuntimeAsync(r => r.SubmitAsync(Sell("pe1-nnp-sell-cpb", Cpb, "CPB", 5m, 6, "15:10:40")));
        step("NoNewPositions reducing sell", nnpSell);
        Assert.Equal(PaperOrderState.Filled, nnpSell.Order!.State);

        // §19: CloseOnly - increase refused, reduce allowed, oversell refused, never negative.
        step("state CloseOnly", await host.WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.CloseOnly, At("15:15:00"), "controlled safety-state test")));
        var coBuy = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-co-buy-cpa", Cpa, "CPA", 1m, 7, "15:20:30")));
        step("CloseOnly buy", coBuy);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.CloseOnlyViolation), (coBuy.Outcome, coBuy.Refusal));
        // PAPER-PRECISION-1: the sale PAPER-ENABLEMENT-1 found refused (PrecisionExceeded) - 10 of 70 - now commits under
        // AccountingPrecisionPolicyV1. Relief = 7007 x 10 / 70 = 1001 exactly; the old factor-first form gave 1000.99...97.
        var coSell = await host.WithRuntimeAsync(r => r.SubmitAsync(Sell("pe1-co-sell-cpa", Cpa, "CPA", 10m, 7, "15:20:40")));
        step("CloseOnly reducing sell 10 of 70 (formerly PrecisionExceeded)", coSell);
        Assert.Equal((ControlledPaperOutcome.Persisted, PaperOrderState.Filled, 107.892m), (coSell.Outcome, coSell.Order!.State, coSell.Order.Fills[0].Price.Amount));
        Assert.Contains((await host.WithRuntimeAsync(r => r.LoadAsync()))!.Audit, a => a.Kind == PaperAuditKind.PositionEffect && a.Detail.EndsWith("|relieved=USD:1001|accounting=accounting-precision@1", StringComparison.Ordinal));
        var oversell = await host.WithRuntimeAsync(r => r.SubmitAsync(Sell("pe1-co-oversell-cpa", Cpa, "CPA", 1000m, 7, "15:20:50")));
        step("CloseOnly oversell", oversell);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.InsufficientHoldings), (oversell.Outcome, oversell.Refusal));
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal((60m, 5m), (account.Held(Cpa), account.Held(Cpb)));
        Assert.Equal((M(94_124.86m), M(381.11m)), (account.Cash, account.RealisedPnL));
        step("state Normal", await host.WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.Normal, At("15:25:00"), "controlled safety-state test complete")));

        // §20: the kill switch - nothing executes and nothing is written; cleared through the same mechanism.
        var sequence = (await host.WithRuntimeAsync(r => r.LoadAsync()))!.Sequence;
        var rows = await RowsAsync(host);
        host.SetKillSwitch(true);

        try
        {
            var killed = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-kill-buy-cpb", Cpb, "CPB", 1m, 8, "15:31:00")));
            step("buy with the kill switch engaged", killed);
            Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.KillSwitchEngaged), (killed.Outcome, killed.Refusal));
            var killedState = await host.WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.Normal, At("15:31:10"), "must not be written"));
            Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.KillSwitchEngaged), (killedState.Outcome, killedState.Refusal));
        }
        finally
        {
            host.SetKillSwitch(false);
        }

        Assert.Equal(sequence, (await host.WithRuntimeAsync(r => r.LoadAsync()))!.Sequence);
        Assert.Equal(rows, await RowsAsync(host));

        // §22: more than the cash - refused, nothing moves.
        var cash = (await host.WithRuntimeAsync(r => r.LoadAsync()))!.Cash;
        var tooMuch = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-cash-buy-cpb", Cpb, "CPB", 3000m, 8, "15:44:00")));
        step("buy beyond cash", tooMuch);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.InsufficientCash), (tooMuch.Outcome, tooMuch.Refusal));
        Assert.Equal(cash, (await host.WithRuntimeAsync(r => r.LoadAsync()))!.Cash);

        // §21: RK-1 MaxMarketDataAge (15 minutes) - older refused, future not evaluable, exactly the maximum passes.
        var stale = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-stale-buy-cpb", Cpb, "CPB", 1m, 8, "15:45:01")));
        step("buy on data 15m01s old", stale);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.RiskRefused), (stale.Outcome, stale.Refusal));
        var future = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-future-buy-cpb", Cpb, "CPB", 1m, 8, "15:29:30")));
        step("buy on data from the future", future);
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.RiskNotEvaluable), (future.Outcome, future.Refusal));
        Assert.Equal(0L, await host.ScalarAsync("SELECT count(*) FROM paper_orders WHERE idempotency_key IN ('pe1-stale-buy-cpb', 'pe1-future-buy-cpb', 'pe1-cash-buy-cpb', 'pe1-kill-buy-cpb')"));
        var boundary = await host.WithRuntimeAsync(r => r.SubmitAsync(Buy("pe1-boundary-buy-cpb", Cpb, "CPB", 1m, 8, "15:45:00")));
        step("buy on data exactly 15m old", boundary);
        Assert.Equal((PaperOrderState.Filled, 51.051m), (boundary.Order!.State, boundary.Order.Fills[0].Price.Amount));

        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal((60m, 6m, 0m), (account.Held(Cpa), account.Held(Cpb), account.Held(Cpc)));
        Assert.Equal((M(94_073.809m), M(381.11m)), (account.Cash, account.RealisedPnL));
        Assert.Equal(M(301.301m), account.Positions.For(Cpb, Usd).CostBasis);

        // PAPER-PRECISION-1: a genuinely repeating allocation, then the final close that absorbs its residual.
        // 1 of 6 at cost 301.301: 50.2168333... -> 50.2168 (ToEven); remaining 251.0842 exactly; the close relieves all of it.
        var partial = await host.WithRuntimeAsync(r => r.SubmitAsync(Sell("pe1-sell-cpb-1-of-6", Cpb, "CPB", 1m, 9, "16:00:30")));
        step("sell CPB 1 of 6 (repeating allocation)", partial);
        Assert.Equal((ControlledPaperOutcome.Persisted, 50.949m), (partial.Outcome, partial.Order!.Fills[0].Price.Amount));
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal((5m, M(251.0842m), M(94_124.758m), M(381.8422m)), (account.Held(Cpb), account.Positions.For(Cpb, Usd).CostBasis, account.Cash, account.RealisedPnL));
        Assert.Contains(account.Audit, a => a.Kind == PaperAuditKind.PositionEffect && a.Detail.EndsWith("|relieved=USD:50.2168|accounting=accounting-precision@1", StringComparison.Ordinal));

        var close = await host.WithRuntimeAsync(r => r.SubmitAsync(Sell("pe1-close-cpb", Cpb, "CPB", 5m, 9, "16:01:00")));
        step("close CPB 5 (absorbs the residual)", close);
        account = (await host.WithRuntimeAsync(r => r.LoadAsync()))!;
        Assert.Equal((0m, 0m), (account.Held(Cpb), account.Positions.For(Cpb, Usd).CostBasis.Amount));
        Assert.Contains(account.Audit, a => a.Kind == PaperAuditKind.PositionEffect && a.Detail.EndsWith("|relieved=USD:251.0842|accounting=accounting-precision@1", StringComparison.Ordinal));

        // Conservation for CPB over its whole life: relieved 250.25 + 50.2168 + 251.0842 = acquired 500.5 + 51.051.
        Assert.Equal((60m, 0m, 0m), (account.Held(Cpa), account.Held(Cpb), account.Held(Cpc)));
        Assert.Equal((M(94_379.503m), M(385.503m)), (account.Cash, account.RealisedPnL));
        Assert.Equal(M(6006m), account.PositionsAtCost);
        Assert.Equal(AccountExecutionState.Normal, account.State);

        var final = await host.WithRuntimeAsync(r => r.ReconcileAsync(Statement(account), At("16:05:00")));
        step("final reconciliation", final);
        Assert.True(final.Reconciliation!.Clean);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    /// <summary>An external statement equal to the books, optionally disagreeing on CPA's filled quantity or on cash.</summary>
    public static ExternalStatement Statement(PaperAccount account, decimal? cpaFilled = null, decimal? cash = null) => new(
        [.. account.Orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId,
            cpaFilled is { } q && o.Intent.IdempotencyKey == "pe1-buy-cpa" ? q : o.FilledQuantity))],
        [.. account.Positions.Positions.Where(p => p.SecurityId is not null && p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
        cash is { } c ? Money.Create(c, account.Currency) : account.Cash);

    private static async Task<string> RowsAsync(IControlledPaperScenarioHost host) => string.Join('|',
        await host.ScalarAsync("SELECT count(*) FROM paper_orders"), await host.ScalarAsync("SELECT count(*) FROM paper_order_transitions"),
        await host.ScalarAsync("SELECT count(*) FROM paper_fills"), await host.ScalarAsync("SELECT count(*) FROM paper_audit_entries"),
        await host.ScalarAsync("SELECT count(*) FROM ledger_entries"), await host.ScalarAsync("SELECT count(*) FROM position_events"),
        await host.ScalarAsync("SELECT count(*) FROM risk_assessments"), await host.ScalarAsync("SELECT count(*) FROM paper_reconciliation_items"));

    /// <summary>
    /// §25: every ledger and position row the paper runtime wrote carries the paper identity - account, ordinal, security,
    /// sequence - and names the declared account. An unmarked row is a STOP RED.
    /// </summary>
    public static async Task AssertPaperMarkerInvariantAsync(IControlledPaperScenarioHost host)
    {
        Assert.Equal(0L, await host.ScalarAsync("SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL OR paper_ordinal IS NULL"));
        Assert.Equal(0L, await host.ScalarAsync("SELECT count(*) FROM position_events WHERE paper_account_id IS NULL OR security_id IS NULL OR sequence IS NULL"));
        Assert.Equal(0L, await host.ScalarAsync($"SELECT count(*) FROM ledger_entries WHERE paper_account_id <> '{AccountId}'"));
        Assert.Equal(0L, await host.ScalarAsync($"SELECT count(*) FROM position_events WHERE paper_account_id <> '{AccountId}' OR security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%'"));
        Assert.Equal(0L, await host.ScalarAsync("SELECT count(*) FROM paper_orders WHERE security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%' OR execution_mode <> 'Paper'"));
    }

    /// <summary>
    /// §32: the scenario's meaning, independent of the random ids a run mints (proposals, decisions, assessments): orders
    /// by key, fills, cash, positions, P&amp;L, risk decisions, reconciliations and the audit with those ids masked.
    /// </summary>
    public static async Task<string> SemanticDigestAsync(PaperAccount account, IControlledPaperScenarioHost host)
    {
        var deterministic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var o in account.Orders)
        {
            deterministic.Add(o.Intent.OrderIntentId.ToString("D"));
            deterministic.Add(o.Intent.SecurityId.Value.ToString("D"));
        }

        string Mask(string text) => Hex64().Replace(GuidPattern().Replace(text, m => deterministic.Contains(m.Value) ? m.Value : "<id>"), "<digest>");

        var lines = new List<string>
        {
            "state=" + account.StateDigest(),
            "cash=" + account.Cash.Amount.ToString(CultureInfo.InvariantCulture),
            "realised=" + account.RealisedPnL.Amount.ToString(CultureInfo.InvariantCulture),
            "risk-rows=" + await host.ScalarAsync("SELECT count(*) FROM risk_assessments"),
            "risk-accepted=" + await host.ScalarAsync("SELECT count(*) FROM risk_assessments WHERE decision = 'Accepted'"),
            "risk-refused=" + await host.ScalarAsync("SELECT count(*) FROM risk_assessments WHERE decision = 'Refused'"),
            "risk-not-evaluable=" + await host.ScalarAsync("SELECT count(*) FROM risk_assessments WHERE decision = 'NotEvaluable'"),
        };

        lines.AddRange(account.Orders.Select(o => string.Join('|', "order", o.Intent.IdempotencyKey, o.Intent.Side, o.Intent.Quantity, o.FilledQuantity, o.State,
            string.Join(',', o.Fills.Select(f => f.FillNumber + ":" + f.Quantity + "@" + f.Price.Amount + "/" + f.ReferencePrice.Amount + "+" + f.Fees.Amount)))));
        lines.AddRange(account.Positions.Positions.Select(p => "position|" + p.SecurityId!.Value.Value + "|" + p.Quantity + "|" + p.CostBasis.Amount + "|" + p.RealisedPnL.Amount));
        lines.AddRange(account.Reconciliations.Select(r => "reconciliation|" + r.Sequence + "|" + string.Join(';', r.Result.Items.Select(i => i.Subject + "=" + i.Status))));
        lines.AddRange(account.Audit.Select(a => "audit|" + a.Sequence + "|" + a.AtUtc.ToString("O", CultureInfo.InvariantCulture) + "|" + a.Kind + "|" + Mask(a.Subject) + "|" + Mask(a.Detail)));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Serialize(ControlledPaperCheckpoint checkpoint) => JsonSerializer.Serialize(checkpoint, Indented);

    public static ControlledPaperCheckpoint? Deserialize(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ControlledPaperCheckpoint>(json);

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\b[0-9a-f]{64}\b")]
    private static partial Regex Hex64();
}
