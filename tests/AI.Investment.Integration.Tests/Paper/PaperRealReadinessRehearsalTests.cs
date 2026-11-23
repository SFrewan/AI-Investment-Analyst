using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-REAL-READINESS-1 §30: migration 19 rehearsed on DISPOSABLE copies of the real paper data (a restore of the
/// restore-verified post-transition backup), run only by scripts/rollout-paper-environment.ps1 -Step Rehearse19. Phase
/// "pre" records the migration-18 state; the script then applies the reviewed 18 -> 19 script and the policy-4 grants;
/// phase "post" proves every @2 head, snapshot, anchor and economic row unchanged, the registry backfilled from evidence and
/// its keys validated, the deep verifier green, synthetic execution working with a strategy as paper_runtime, no strategy
/// fabricated for history, the downgrade refused once strategy data exists, and - on a second copy - clean before it.
/// Gated on AIINV_PAPER_R19_*; refuses anything but a disposable paper-cluster copy on port 5433.
/// </summary>
public sealed class PaperRealReadinessRehearsalTests(ITestOutputHelper output)
{
    private static readonly string? Phase = Environment.GetEnvironmentVariable("AIINV_PAPER_R19_PHASE");
    private static readonly string? Runtime = Environment.GetEnvironmentVariable("AIINV_PAPER_R19_RUNTIME_DB");
    private static readonly string? Operator = Environment.GetEnvironmentVariable("AIINV_PAPER_R19_OPERATOR_DB");
    private static readonly string? Clean = Environment.GetEnvironmentVariable("AIINV_PAPER_R19_CLEAN_DB");
    private static readonly string? Record = Environment.GetEnvironmentVariable("AIINV_PAPER_R19_RECORD");
    private static readonly string? Down = Environment.GetEnvironmentVariable("AIINV_PAPER_R19_DOWN_SQL");

    private static readonly StrategyId Synthetic = StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-000000000001"));

    internal static string? Refusal(string? runtime, string? @operator, string? clean)
    {
        foreach (var (cs, role) in new[] { (runtime, "paper_runtime"), (@operator, "paper_migrator"), (clean, "paper_migrator") })
        {
            if (string.IsNullOrWhiteSpace(cs))
            {
                return "connections missing";
            }

            var b = new NpgsqlConnectionStringBuilder(cs);

            if (b.Port != 5433 || b.Host is not ("127.0.0.1" or "localhost") || b.Username != role || !PaperDeploymentPreflight.IsDisposableName(b.Database ?? string.Empty))
            {
                return "only a disposable paper-cluster copy on 127.0.0.1:5433, with the expected role, is rehearsed: " + b.Database;
            }
        }

        return new NpgsqlConnectionStringBuilder(runtime).Database != new NpgsqlConnectionStringBuilder(@operator).Database
            ? "runtime and operator must name the same copy"
            : null;
    }

    [Fact]
    public void The_rehearsal_refuses_every_target_but_a_disposable_copy()
    {
        const string R = "Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_0123456789ab_disposable;Username=paper_runtime";
        const string O = "Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_0123456789ab_disposable;Username=paper_migrator";
        const string C = "Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_ba9876543210_disposable;Username=paper_migrator";

        Assert.Null(Refusal(R, O, C));
        Assert.NotNull(Refusal(R.Replace("ai_investment_penv1_0123456789ab_disposable", "ai_investment_paper"), O.Replace("ai_investment_penv1_0123456789ab_disposable", "ai_investment_paper"), C));
        Assert.NotNull(Refusal(R.Replace("5433", "5432"), O, C));
        Assert.NotNull(Refusal(R, O, C.Replace("ai_investment_penv1_ba9876543210_disposable", "ai_investment")));
        Assert.NotNull(Refusal(R, O.Replace("paper_migrator", "postgres"), C));
    }

    private static AppDbContext Context(string cs, ScopedWriteAuthorization? authorization = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options, authorization ?? new ScopedWriteAuthorization());

    private static async Task<string> TextAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>What migration 19 must leave exactly as it was: @2 headers, snapshots, anchors, and every economic row.</summary>
    private static async Task<Dictionary<string, string>> StateAsync(string cs) => new(StringComparer.Ordinal)
    {
        ["headers"] = await TextAsync(cs, "SELECT string_agg(concat_ws('|', account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, digest_version, history_head, ledger_head, digest_v2_commitment, state_digest_v2, last_snapshot_sequence, state_digest, audit_digest), E'\\n' ORDER BY account_id) FROM paper_accounts"),
        ["snapshots"] = await TextAsync(cs, "SELECT string_agg(concat_ws('|', account_id, snapshot_sequence, kind, md5(payload)), E'\\n' ORDER BY account_id, snapshot_sequence) FROM paper_account_snapshots"),
        ["anchors"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.account_id)) FROM paper_account_digest_transitions t"),
        ["fills"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.fill_id)) FROM paper_fills t"),
        ["ledger"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.id)) FROM ledger_entries t"),
        ["positions"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.id)) FROM position_events t"),
        ["audit"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.account_id, t.sequence)) FROM paper_audit_entries t"),
        ["transitions"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.order_intent_id, t.sequence)) FROM paper_order_transitions t"),
        ["limits"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.assessment_id, t.ordinal)) FROM risk_limit_results t"),
        // Only the columns migration 18 has: 19 adds strategy_id to these two.
        ["orders"] = await TextAsync(cs, "SELECT md5(string_agg(concat_ws('|', order_intent_id, account_id, security_id, side, quantity, state, filled_quantity, remaining_quantity, reservation_price, idempotency_key, last_transition_sequence), E'\\n' ORDER BY order_intent_id)) FROM paper_orders"),
        ["assessments"] = await TextAsync(cs, "SELECT md5(string_agg(concat_ws('|', assessment_id, security_id, decision, input_digest, assessment_digest), E'\\n' ORDER BY assessment_id)) FROM risk_assessments"),
    };

    [SkippableFact]
    public async Task Migration_nineteen_rehearsal()
    {
        Skip.If(string.IsNullOrWhiteSpace(Phase), "AIINV_PAPER_R19_PHASE is not set (scripts/rollout-paper-environment.ps1 -Step Rehearse19)");
        var refusal = Refusal(Runtime, Operator, Clean);
        Assert.True(refusal is null, "REFUSED: " + refusal);

        if (Phase == "pre")
        {
            Assert.Equal("18", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
            Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM paper_accounts WHERE digest_version <> 2"));
            await File.WriteAllTextAsync(Record!, JsonSerializer.Serialize(await StateAsync(Operator!)));
            output.WriteLine("recorded the migration-18 state of " + await TextAsync(Operator!, "SELECT count(*) FROM paper_accounts") + " @2 account(s)");

            return;
        }

        Assert.Equal("post", Phase);
        Assert.Equal("19", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));

        // 1. Nothing that existed changed.
        var before = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(Record!))!;
        var after = await StateAsync(Operator!);
        Assert.All(before, kv => Assert.True(kv.Value == after[kv.Key], kv.Key + " changed"));

        // 2. The registry holds exactly the reserved identities the rows carried; every key is validated; no strategy was fabricated.
        Assert.Equal("Synthetic", await TextAsync(Operator!, "SELECT string_agg(DISTINCT instrument_kind, ',') FROM paper_instruments"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments WHERE security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%' OR registered_by NOT LIKE 'PaperRealReadiness1:%'"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM (SELECT security_id FROM paper_orders UNION SELECT security_id FROM paper_fills UNION SELECT security_id FROM risk_assessments) s WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = s.security_id)"));
        Assert.Equal("3", await TextAsync(Operator!, "SELECT count(*) FROM pg_constraint WHERE conname IN ('fk_paper_orders_paper_instruments', 'fk_paper_fills_paper_instruments', 'fk_risk_assessments_paper_instruments') AND convalidated"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT (SELECT count(*) FROM paper_orders WHERE strategy_id IS NOT NULL) + (SELECT count(*) FROM risk_assessments WHERE strategy_id IS NOT NULL)"));
        Assert.Equal("4", await TextAsync(Operator!, "SELECT count(*) FROM pg_trigger WHERE tgname IN ('trg_ledger_entries_paper_marker_guard', 'trg_position_events_paper_marker_guard', 'trg_position_events_paper_instrument_guard', 'trg_paper_instruments_kind_guard') AND tgenabled = 'O'"));

        // 3. Every @2 account reads through this build as paper_runtime and deep-verifies; risk is consistent.
        var accounts = (await TextAsync(Runtime!, "SELECT string_agg(account_id, ',' ORDER BY account_id) FROM paper_accounts")).Split(',');

        foreach (var id in accounts)
        {
            await using var db = Context(Runtime!);
            var account = (await new EfPaperAccountStore(db).LoadAsync(id))!;
            Assert.Equal(2, account.DigestVersion);
            Assert.Equal(await TextAsync(Runtime!, $"SELECT state_digest_v2 FROM paper_accounts WHERE account_id = '{id}'"), account.StateDigestV2());
            Assert.True((await new PaperHistoryVerifier(db).VerifyAsync(id)).Green, id);
        }

        await using (var db = Context(Runtime!))
        {
            Assert.Equal(RiskProjectionConsistency.Healthy, (await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true)).State);
        }

        // 4. Synthetic execution with the shipping strategy, as paper_runtime, on the migrated copy. A fresh @2-native account
        //    takes the order: the declared market script (14:01-15:20) predates the real account's latest records, and a
        //    backdated fill on that account is refused by the 1B position-ordering rule, by design.
        var declaration = ControlledPaperDeclaration.Load(ControlledPaperScenarioTests.DeclarationPath());
        var cpa = new SecurityId(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001"));
        var at = new DateTime(2026, 11, 23, 14, 5, 0, DateTimeKind.Utc);
        const string Fresh = "r19-strategy-account";
        Assert.Equal(ControlledPaperOutcome.Persisted, (await RunAsync(declaration, r => r.BootstrapAsync(at), at, Fresh)).Outcome);
        var placed = await RunAsync(declaration, r => r.SubmitAsync(new ControlledPaperOrderCommand("r19-strategy-1", cpa, "CPA", RiskSide.Buy, 1m, 1, at, Synthetic)), at, Fresh);
        output.WriteLine($"strategy order: {placed.Outcome} {placed.Refusal} {placed.Detail}");
        Assert.Equal(ControlledPaperOutcome.Persisted, placed.Outcome);
        Assert.Equal("1", await TextAsync(Operator!, $"SELECT count(*) FROM paper_orders WHERE strategy_id = '{Synthetic}'"));

        // Legacy holdings are never attributed: the strategy cannot sell what the pre-readiness orders bought.
        var sell = await RunAsync(declaration, r => r.SubmitAsync(new ControlledPaperOrderCommand("r19-legacy-sell", cpa, "CPA", RiskSide.Sell, 5m, 1, at, Synthetic)), at);
        Assert.Equal(PaperRefusalCode.RiskRefused, sell.Refusal);
        Assert.Contains(sell.Risk!.LimitResults, l => l.Reason == RiskReasonCode.StrategySellExceedsStrategyHolding);

        // A new order without a strategy is refused.
        Assert.Equal(PaperRefusalCode.StrategyRequired, (await RunAsync(declaration, r => r.SubmitAsync(new ControlledPaperOrderCommand("r19-none", cpa, "CPA", RiskSide.Buy, 1m, 1, at)), at, Fresh)).Refusal);

        await using (var db = Context(Runtime!))
        {
            Assert.True((await new PaperHistoryVerifier(db).VerifyAsync(declaration.AccountId)).Green);
            Assert.True((await new PaperHistoryVerifier(db).VerifyAsync(Fresh)).Green);
            Assert.Equal(RiskProjectionConsistency.Healthy, (await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true)).State);
        }

        // 5. The downgrade is refused now that strategy data exists; on the clean copy it is allowed and returns schema 18.
        var downSql = await File.ReadAllTextAsync(Down!);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Operator!, downSql));
        Assert.Contains("PaperRealReadiness1RollbackRefused", refused.MessageText, StringComparison.Ordinal);
        Assert.Equal("19", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));

        await ExecuteAsync(Clean!, downSql);
        Assert.Equal("18", await TextAsync(Clean!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
        Assert.Equal("0", await TextAsync(Clean!, "SELECT count(*) FROM information_schema.tables WHERE table_name = 'paper_instruments'"));
        Assert.Equal("0", await TextAsync(Clean!, "SELECT count(*) FROM information_schema.columns WHERE column_name = 'strategy_id'"));
        var restored = await StateAsync(Clean!);
        Assert.All(before, kv => Assert.True(kv.Value == restored[kv.Key], kv.Key + " differs after the clean downgrade"));
    }

    private static async Task ExecuteAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class PolicyContextFixed : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(PolicyContext.Create(
            "PaperRealReadinessRehearsal", KillSwitchState.Disengaged, [CapabilityPolicy.Create(Capability.SimulatedExecution, enabled: true, RiskTier.Medium)]));
    }

    private sealed class Disengaged : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(KillSwitchState.Disengaged);
    }

    private sealed class Clock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private static async Task<ControlledPaperResult> RunAsync(ControlledPaperDeclaration declaration, Func<ControlledPaperRuntime, Task<ControlledPaperResult>> action, DateTime at, string? accountId = null)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = Context(Runtime!, authorization);
        await using var exposure = Context(Runtime!);
        var options = new ControlledPaperRuntimeOptions
        {
            Mode = ExecutionMode.Paper, AccountId = accountId ?? declaration.AccountId, Currency = declaration.Currency, InitialFunding = declaration.InitialFunding,
            RiskPolicy = declaration.RiskPolicy, FillPolicy = declaration.FillPolicy, Strategies = declaration.Strategies,
        };
        var runtime = new ControlledPaperRuntime(options, new EfPaperAccountStore(db), authorization, new PolicyEngine(), new PolicyContextFixed(), new Disengaged(),
            new ControlledPaperInstrumentEligibility(declaration), new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), new Clock(at)),
            new ControlledPaperMarketData(declaration), new EfPaperStrategyExposureSource(exposure));

        return await action(runtime);
    }
}
