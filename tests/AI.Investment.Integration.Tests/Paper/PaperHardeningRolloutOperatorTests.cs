using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Tests.PaperSoak;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-ROLLOUT-PLAN-1: the operator actions of the controlled paper hardening rollout, run ONLY by
/// scripts/rollout-paper-environment.ps1 (Hardening* steps) in their own process. Every action is gated by
/// AIINV_PAPER_ROLLOUT_* and refuses any target that is not port 5433, the expected roles, and either a disposable paper-cluster
/// copy or ai_investment_paper. Against ai_investment_paper a mutating action also requires its exact operator confirmation:
/// AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION (transition) or AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT (smoke); the
/// continuation runs on disposable copies only. Confirmations are typed acknowledgements, not secrets.
/// </summary>
public sealed class PaperHardeningRolloutOperatorTests(ITestOutputHelper output)
{
    public const string RolloutToken = "AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT";
    public const string TransitionToken = "AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION";

    private static readonly string? Action = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_ACTION");
    private static readonly string? Runtime = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_RUNTIME_DB");
    private static readonly string? Operator = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_OPERATOR_DB");
    private static readonly string? Account = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_ACCOUNT");
    private static readonly string? Token = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_TOKEN");
    private static readonly string? Output = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_OUTPUT");
    private static readonly string? Expected = Environment.GetEnvironmentVariable("AIINV_PAPER_ROLLOUT_EXPECTED");

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The pure guard, decided from the connection strings and the action alone - before any connection opens.</summary>
    internal static string? Refusal(string? action, string? runtime, string? @operator, string? token)
    {
        if (string.IsNullOrWhiteSpace(runtime) || string.IsNullOrWhiteSpace(@operator))
        {
            return "connections missing";
        }

        var r = new NpgsqlConnectionStringBuilder(runtime);
        var o = new NpgsqlConnectionStringBuilder(@operator);

        if (r.Port != 5433 || o.Port != 5433 || r.Host is not ("127.0.0.1" or "localhost" or "::1") || o.Host is not ("127.0.0.1" or "localhost" or "::1"))
        {
            return "not the loopback paper cluster on 5433";
        }

        if (r.Username != "paper_runtime" || o.Username != "paper_migrator" || r.Database != o.Database)
        {
            return "roles or databases do not match paper_runtime / paper_migrator on one database";
        }

        var real = r.Database == "ai_investment_paper";

        if (!real && !PaperDeploymentPreflight.IsDisposableName(r.Database ?? string.Empty))
        {
            return "the database is neither ai_investment_paper nor a disposable paper-cluster copy: " + r.Database;
        }

        return action switch
        {
            "validate18" or "verify" => null,
            "transition" => real && token != TransitionToken ? "the real transition requires " + TransitionToken : null,
            "smoke" => real && token != RolloutToken ? "the real smoke requires " + RolloutToken : null,
            "continuation" => real ? "the continuation runs on a disposable copy only" : null,
            _ => "unknown action " + action,
        };
    }

    [Fact]
    public void The_operator_guard_refuses_every_wrong_target_and_a_missing_confirmation()
    {
        const string R = "Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_runtime";
        const string O = "Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_migrator";
        const string Rd = "Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_0123456789ab_disposable;Username=paper_runtime";
        const string Od = "Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_0123456789ab_disposable;Username=paper_migrator";

        Assert.NotNull(Refusal("transition", R.Replace("5433", "5432"), O, TransitionToken));
        Assert.NotNull(Refusal("transition", R.Replace("ai_investment_paper", "ai_investment"), O.Replace("ai_investment_paper", "ai_investment"), TransitionToken));
        Assert.NotNull(Refusal("verify", R.Replace("127.0.0.1", "10.0.0.5"), O, null));
        Assert.NotNull(Refusal("verify", R.Replace("paper_runtime", "postgres"), O, null));
        Assert.NotNull(Refusal("verify", R, O.Replace("ai_investment_paper", "ai_investment_tests"), null));
        Assert.NotNull(Refusal("transition", R, O, null));
        Assert.NotNull(Refusal("transition", R, O, RolloutToken));
        Assert.NotNull(Refusal("smoke", R, O, TransitionToken));
        Assert.NotNull(Refusal("continuation", R, O, RolloutToken));
        Assert.NotNull(Refusal("rollback", Rd, Od, null));
        Assert.Null(Refusal("transition", R, O, TransitionToken));
        Assert.Null(Refusal("transition", Rd, Od, null));
        Assert.Null(Refusal("verify", R, O, null));
        Assert.Null(Refusal("continuation", Rd, Od, null));
    }

    private static AppDbContext Context(string connection, ScopedWriteAuthorization? authorization = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, authorization ?? new ScopedWriteAuthorization());

    private static async Task<List<(string Id, int Version)>> AccountsAsync()
    {
        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT account_id, digest_version FROM paper_accounts ORDER BY account_id COLLATE \"C\"", c);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<(string, int)>();

        while (await reader.ReadAsync())
        {
            ids.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return ids;
    }

    private static async Task<long> ScalarAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<PaperAccount> LoadAsync(string id)
    {
        await using var db = Context(Runtime!);

        return (await new EfPaperAccountStore(db).LoadAsync(id))!;
    }

    private static async Task<PaperDeepVerification> DeepAsync(string id)
    {
        await using var db = Context(Runtime!);

        return await new PaperHistoryVerifier(db).VerifyAsync(id);
    }

    private static async Task<string> RiskAsync()
    {
        await using var db = Context(Runtime!);

        return (await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true)).State;
    }

    private static async Task<long> UnmarkedAsync() => await ScalarAsync(
        "SELECT (SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL OR paper_ordinal IS NULL) + (SELECT count(*) FROM position_events WHERE paper_account_id IS NULL OR security_id IS NULL OR sequence IS NULL)");

    /// <summary>What must survive a transition, a backup/restore and every reload unchanged.</summary>
    private static Dictionary<string, string> Economics(PaperAccount a) => new(StringComparer.Ordinal)
    {
        ["cash"] = a.Cash.Amount.ToString(CultureInfo.InvariantCulture),
        ["positionsAtCost"] = a.PositionsAtCost.Amount.ToString(CultureInfo.InvariantCulture),
        ["fees"] = a.Fees.Amount.ToString(CultureInfo.InvariantCulture),
        ["realised"] = a.RealisedPnL.Amount.ToString(CultureInfo.InvariantCulture),
        ["positions"] = string.Join(';', a.Positions.Positions.Select(p => p.SecurityId!.Value.Value.ToString("D") + ":" + p.Quantity + "@" + p.CostBasis.Amount + "/" + p.RealisedPnL.Amount)),
        ["openOrders"] = string.Join(';', a.Orders.Where(o => !o.IsSettled).Select(o => o.Intent.OrderIntentId.ToString("D") + ":" + o.State + ":" + o.FilledQuantity).Order(StringComparer.Ordinal)),
        ["reconciliation"] = a.State + "|" + a.ReconciliationRequired + "|" + a.ReconciliationWatermark,
        ["stateDigestV2"] = a.StateDigestV2(),
    };

    private static async Task<(string? Key, string? FillId)> FirstAsync(string id)
    {
        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT o.idempotency_key, (SELECT f.fill_id FROM paper_fills f WHERE f.order_intent_id = o.order_intent_id ORDER BY f.fill_number LIMIT 1) " +
            "FROM paper_orders o WHERE o.account_id = @a AND EXISTS (SELECT 1 FROM paper_fills f WHERE f.order_intent_id = o.order_intent_id) ORDER BY o.created_at_utc, o.order_intent_id LIMIT 1", c);
        command.Parameters.AddWithValue("a", id);
        await using var reader = await command.ExecuteReaderAsync();

        return await reader.ReadAsync() ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)) : (null, null);
    }

    private static async Task WriteAsync(object value)
    {
        if (!string.IsNullOrWhiteSpace(Output))
        {
            await File.WriteAllTextAsync(Output, JsonSerializer.Serialize(value, Indented));
        }
    }

    [SkippableFact]
    public async Task Rollout_operator_action()
    {
        Skip.If(string.IsNullOrWhiteSpace(Action), "AIINV_PAPER_ROLLOUT_ACTION is not set (scripts/rollout-paper-environment.ps1 -Step Hardening*)");
        var refusal = Refusal(Action, Runtime, Operator, Token);
        Assert.True(refusal is null, "REFUSED: " + refusal);
        Assert.Equal(18L, await ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\""));

        var accounts = await AccountsAsync();
        output.WriteLine("accounts: " + string.Join(", ", accounts.Select(a => a.Id + "@" + a.Version)));

        switch (Action)
        {
            case "validate18": await Validate18Async(accounts); break;
            case "transition": await TransitionAsync(accounts); break;
            case "verify": await VerifyAsync(accounts); break;
            case "continuation": await ContinuationAsync(accounts); break;
            case "smoke": await SmokeAsync(accounts); break;
        }
    }

    /// <summary>Schema 18, before any transition: every account @1, readable, write-refused; nothing fabricated.</summary>
    private async Task Validate18Async(List<(string Id, int Version)> accounts)
    {
        Assert.NotEmpty(accounts);
        Assert.All(accounts, a => Assert.Equal(1, a.Version));
        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM paper_account_snapshots) + (SELECT count(*) FROM paper_account_digest_transitions)"));

        var rows = await ScalarAsync("SELECT (SELECT count(*) FROM paper_audit_entries) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM paper_accounts WHERE digest_version <> 1)");
        var result = new List<object>();

        foreach (var (id, _) in accounts)
        {
            var v1 = await LoadAsync(id);
            Assert.Equal(1, v1.DigestVersion);
            Assert.True((await DeepAsync(id)).Green);

            // Execution writes are refused before any statement: PaperAccountRequiresDigestTransition.
            var refused = await new DatabaseSoakHost(SoakWorkload.Generate(id, 1), new SoakLatency(), Runtime!)
                .WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.NoNewPositions, DateTime.UtcNow, "rollout validation"));
            Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.AccountRequiresDigestTransition), (refused.Outcome, refused.Refusal));

            await using var db = Context(Runtime!);
            var read = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = id }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, DateTime.UtcNow);
            Assert.Equal(PaperPersistenceState.Persisted, read.Persistence);
            Assert.Equal(v1.Cash.Amount, read.View!.Account!.Cash);

            result.Add(new { account = id, v1.Sequence, v1StateDigest = v1.StateDigest(), v1AuditDigest = v1.AuditDigest(), economics = Economics(v1) });
            output.WriteLine($"validated {id}: @1, {v1.Sequence} sequences, write refused, bounded read Persisted, deep verifier green");
        }

        Assert.Equal(rows, await ScalarAsync("SELECT (SELECT count(*) FROM paper_audit_entries) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM paper_accounts WHERE digest_version <> 1)"));
        Assert.Equal(RiskProjectionConsistency.Healthy, await RiskAsync());
        Assert.Equal(0L, await UnmarkedAsync());
        await WriteAsync(result);
    }

    /// <summary>ONE account, independently: pre-checks, the operator transition, post-checks. The caller moves on only when this passes.</summary>
    private async Task TransitionAsync(List<(string Id, int Version)> accounts)
    {
        var id = Account ?? throw new InvalidOperationException("AIINV_PAPER_ROLLOUT_ACCOUNT is not set");
        Assert.Contains(accounts, a => a.Id == id);
        Assert.Equal(RiskProjectionConsistency.Healthy, await RiskAsync());

        var before = await LoadAsync(id);
        string v1State;
        string v1Audit;

        if (before.DigestVersion == 1)
        {
            v1State = before.StateDigest();
            v1Audit = before.AuditDigest();
            Assert.True((await DeepAsync(id)).Green);
        }
        else
        {
            v1State = (await ScalarTextAsync("SELECT v1_state_digest FROM paper_account_digest_transitions WHERE account_id = @a", id))!;
            v1Audit = (await ScalarTextAsync("SELECT v1_audit_digest FROM paper_account_digest_transitions WHERE account_id = @a", id))!;
        }

        PaperTransitionResult result;
        var authorization = new ScopedWriteAuthorization();

        await using (var db = Context(Operator!, authorization))
        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(DateTime.UtcNow)))
        {
            result = await new PaperDigestTransitionOperator(db).TransitionAsync(id, "PAPER-HARDENING-ROLLOUT", v1State);
        }

        output.WriteLine($"transition {id}: {result.Outcome} {result.Code} {result.Detail}");
        Assert.Contains(result.Outcome, new[] { PaperTransitionOutcome.Transitioned, PaperTransitionOutcome.AlreadyApplied });
        Assert.Equal((v1State, v1Audit), (result.Anchor!.V1StateDigest, result.Anchor.V1AuditDigest));

        var after = await LoadAsync(id);
        Assert.Equal(2, after.DigestVersion);

        if (before.DigestVersion == 1)
        {
            Assert.Equal(Economics(before), Economics(after));
        }

        var deep = await DeepAsync(id);
        Assert.True(deep.Green, string.Join("; ", deep.Findings));

        var (key, fillId) = await FirstAsync(id);

        if (key is not null)
        {
            Assert.NotNull(after.FindByIdempotencyKey(key));
        }

        if (fillId is not null)
        {
            Assert.NotNull(after.FindFill(fillId));
        }

        Assert.Equal(RiskProjectionConsistency.Healthy, await RiskAsync());
        await WriteAsync(new { account = id, outcome = result.Outcome.ToString(), transitionId = result.Anchor.TransitionId, v1State, v1Audit, economics = Economics(after) });
    }

    private static async Task<string?> ScalarTextAsync(string sql, string id)
    {
        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        command.Parameters.AddWithValue("a", id);

        return (await command.ExecuteScalarAsync())?.ToString();
    }

    /// <summary>Every account @2, deep-verified; the record of heads and economics (compared with an earlier record when given).</summary>
    private static async Task VerifyAsync(List<(string Id, int Version)> accounts)
    {
        Assert.NotEmpty(accounts);
        Assert.All(accounts, a => Assert.Equal(2, a.Version));
        var recorded = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (var (id, _) in accounts)
        {
            var deep = await DeepAsync(id);
            Assert.True(deep.Green, id + ": " + string.Join("; ", deep.Findings));
            var account = await LoadAsync(id);
            var e = Economics(account);
            e["historyHead"] = account.HistoryHeadAt(account.Sequence);
            e["sequence"] = account.Sequence.ToString(CultureInfo.InvariantCulture);
            recorded[id] = e;

            await using var db = Context(Runtime!);
            var read = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = id }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, DateTime.UtcNow);
            Assert.Equal(PaperPersistenceState.Persisted, read.Persistence);
            Assert.Equal(account.Cash.Amount, read.View!.Account!.Cash);
        }

        if (!string.IsNullOrWhiteSpace(Expected))
        {
            var expected = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(await File.ReadAllTextAsync(Expected))!;
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), recorded.Keys.Order(StringComparer.Ordinal));

            foreach (var (id, e) in expected)
            {
                Assert.Equal(e.OrderBy(kv => kv.Key, StringComparer.Ordinal), recorded[id].OrderBy(kv => kv.Key, StringComparer.Ordinal));
            }
        }

        Assert.Equal(RiskProjectionConsistency.Healthy, await RiskAsync());
        Assert.Equal(0L, await UnmarkedAsync());
        await WriteAsync(recorded);
    }

    /// <summary>
    /// A restored @2 copy is operationally resumable (disposable only): 100 synthetic attempts on a fresh account (crossing the
    /// snapshot threshold), and on every transitioned account a historical fill redelivered (zero effect) and a matching
    /// reconciliation, then the deep verifier.
    /// </summary>
    private async Task ContinuationAsync(List<(string Id, int Version)> accounts)
    {
        var latency = new SoakLatency();
        var workload = SoakWorkload.Generate("rollout-continuation", 100, accountIndex: 500);
        var host = new DatabaseSoakHost(workload, latency, Runtime!);
        var engine = new PaperSoakEngine(host, workload, latency, output.WriteLine);
        await engine.RunAsync(0, 100, SoakWorkload.Start.AddMinutes(-1), checkpointEvery: 25);

        Assert.Empty(engine.Counters.Unexpected);
        Assert.Empty(engine.Counters.InvariantFailures);
        Assert.Equal(0, engine.Counters.DuplicateOrderEconomicEffects + engine.Counters.DuplicateFillEconomicEffects);
        Assert.Equal(0, engine.Counters.SnapshotIntegrityFailures);

        foreach (var (id, _) in accounts)
        {
            var before = Economics(await LoadAsync(id));
            var (_, fillId) = await FirstAsync(id);
            var existing = new DatabaseSoakHost(SoakWorkload.Generate(id, 1), latency, Runtime!);

            if (fillId is not null)
            {
                var redelivered = await existing.WithRuntimeAsync(r => r.RedeliverFillAsync(fillId, DateTime.UtcNow));
                Assert.Equal("duplicate ignored", redelivered.Detail);
            }

            var account = await LoadAsync(id);
            var statement = new ExternalStatement(
                [.. account.ReconciliationRelevantOrders(account.ReconciliationWatermark).Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                [.. account.Positions.Positions.Where(p => p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
                account.Cash);
            await existing.WithRuntimeAsync(r => r.ReconcileAsync(statement, DateTime.UtcNow));

            var after = Economics(await LoadAsync(id));
            Assert.Equal(before.Where(kv => kv.Key is not ("stateDigestV2" or "reconciliation")), after.Where(kv => kv.Key is not ("stateDigestV2" or "reconciliation")));
            Assert.True((await DeepAsync(id)).Green);
        }

        Assert.True((await DeepAsync(workload.AccountId)).Green);
        Assert.True(await ScalarAsync($"SELECT count(*) FROM paper_account_snapshots WHERE account_id = '{workload.AccountId}'") >= 1);
        Assert.Equal(RiskProjectionConsistency.Healthy, await RiskAsync());
        await WriteAsync(new { attempts = engine.Counters.Attempts, unexpected = engine.Counters.Unexpected.Count, accounts = accounts.Count });
    }

    /// <summary>
    /// The minimal real smoke after the transitions: one historical fill of one account redelivered through the real runtime
    /// composition - it must be recognised (zero economic effect), persist its audit record on the @2 chain, and leave the
    /// account deep-verified.
    /// </summary>
    private static async Task SmokeAsync(List<(string Id, int Version)> accounts)
    {
        var id = Account ?? accounts.Select(a => a.Id).Order(StringComparer.Ordinal).Last();
        var before = await LoadAsync(id);
        var economics = Economics(before);
        var (_, fillId) = await FirstAsync(id);
        Assert.NotNull(fillId);

        var result = await new DatabaseSoakHost(SoakWorkload.Generate(id, 1), new SoakLatency(), Runtime!)
            .WithRuntimeAsync(r => r.RedeliverFillAsync(fillId!, DateTime.UtcNow));
        Assert.Equal((ControlledPaperOutcome.Persisted, "duplicate ignored"), (result.Outcome, result.Detail));

        var after = await LoadAsync(id);
        Assert.Equal(before.Sequence + 1, after.Sequence);
        Assert.Equal(economics.Where(kv => kv.Key != "stateDigestV2"), Economics(after).Where(kv => kv.Key != "stateDigestV2"));
        Assert.True((await DeepAsync(id)).Green);
        Assert.Equal(RiskProjectionConsistency.Healthy, await RiskAsync());
        Assert.Equal(0L, await UnmarkedAsync());
        await WriteAsync(new { account = id, fillId, sequenceBefore = before.Sequence, sequenceAfter = after.Sequence });
    }
}
