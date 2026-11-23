using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1B §43 / §44: on a DISPOSABLE paper-cluster copy of a restore-verified real-paper backup, taken 16 -> 17 -> 18
/// with the reviewed scripts and policy-3 grants by scripts/rollout-paper-environment.ps1 -Step Rehearse18. Phase "transition":
/// every account is verified @1, transitioned by the operator role, and re-verified @2 as paper_runtime. Phase "restart" (run
/// several times, each its own process): every account reloads to exactly what the transition phase recorded. Never
/// ai_investment_paper; gated by AIINV_PAPER_REHEARSAL18_*.
/// </summary>
public sealed class PaperHardening1BRehearsalTests(ITestOutputHelper output)
{
    private static readonly string? Runtime = Environment.GetEnvironmentVariable("AIINV_PAPER_REHEARSAL18_RUNTIME_DB");
    private static readonly string? Operator = Environment.GetEnvironmentVariable("AIINV_PAPER_REHEARSAL18_OPERATOR_DB");
    private static readonly string? Output = Environment.GetEnvironmentVariable("AIINV_PAPER_REHEARSAL18_OUTPUT");
    private static readonly string? Phase = Environment.GetEnvironmentVariable("AIINV_PAPER_REHEARSAL18_PHASE");

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static AppDbContext Context(string connection, ScopedWriteAuthorization? authorization = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, authorization ?? new ScopedWriteAuthorization());

    private static void Guard()
    {
        foreach (var (connection, role) in new[] { (Runtime!, "paper_runtime"), (Operator!, "paper_migrator") })
        {
            var c = new NpgsqlConnectionStringBuilder(connection);
            Assert.Equal((role, 5433), (c.Username, c.Port));
            Assert.True(PaperDeploymentPreflight.IsDisposableName(c.Database!), "the 1B rehearsal runs on a disposable paper-cluster copy only, never " + c.Database);
        }

        Assert.Equal(new NpgsqlConnectionStringBuilder(Runtime).Database, new NpgsqlConnectionStringBuilder(Operator).Database);
    }

    private static async Task<List<string>> AccountsAsync()
    {
        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT account_id FROM paper_accounts ORDER BY account_id", c);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();

        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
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

    /// <summary>What must be identical across the transition and every restart.</summary>
    private static async Task<Dictionary<string, string>> ObserveAsync(string id, PaperAccount account)
    {
        string? snapshot;

        await using (var c = new NpgsqlConnection(Runtime))
        {
            await c.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT string_agg(snapshot_sequence || ':' || kind || ':' || snapshot_digest, ';' ORDER BY snapshot_sequence) FROM paper_account_snapshots WHERE account_id = @a", c);
            command.Parameters.AddWithValue("a", id);
            snapshot = (await command.ExecuteScalarAsync())?.ToString();
        }

        var first = (await FirstKeyAsync(id)) is { } key ? account.FindByIdempotencyKey(key)?.Intent.OrderIntentId.ToString("D") : "none";

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sequence"] = account.Sequence.ToString(CultureInfo.InvariantCulture),
            ["digestVersion"] = account.DigestVersion.ToString(CultureInfo.InvariantCulture),
            ["historyHead"] = account.HistoryHeadAt(account.Sequence),
            ["ledgerHead"] = account.LedgerHeadAt(account.LedgerEntryCount),
            ["stateDigestV2"] = account.StateDigestV2(),
            ["snapshots"] = snapshot ?? string.Empty,
            ["cash"] = account.Cash.Amount.ToString(CultureInfo.InvariantCulture),
            ["positionsAtCost"] = account.PositionsAtCost.Amount.ToString(CultureInfo.InvariantCulture),
            ["fees"] = account.Fees.Amount.ToString(CultureInfo.InvariantCulture),
            ["realised"] = account.RealisedPnL.Amount.ToString(CultureInfo.InvariantCulture),
            ["positions"] = string.Join(';', account.Positions.Positions.Select(p => p.SecurityId!.Value.Value.ToString("D") + ":" + p.Quantity + "@" + p.CostBasis.Amount + "/" + p.RealisedPnL.Amount)),
            ["openOrders"] = string.Join(';', account.Orders.Where(o => !o.IsSettled).Select(o => o.Intent.OrderIntentId.ToString("D") + ":" + o.State + ":" + o.FilledQuantity).Order(StringComparer.Ordinal)),
            ["reconciliation"] = account.State + "|" + account.ReconciliationRequired + "|" + account.ReconciliationWatermark,
            ["firstKeyOrder"] = first ?? "missing",
        };
    }

    private static async Task<string?> FirstKeyAsync(string id)
    {
        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT idempotency_key FROM paper_orders WHERE account_id = @a ORDER BY created_at_utc, order_intent_id LIMIT 1", c);
        command.Parameters.AddWithValue("a", id);

        return (await command.ExecuteScalarAsync())?.ToString();
    }

    [SkippableFact]
    public async Task Every_real_paper_account_transitions_on_the_copy_and_reloads_identically_after_restarts()
    {
        Skip.If(string.IsNullOrWhiteSpace(Runtime) || string.IsNullOrWhiteSpace(Operator) || string.IsNullOrWhiteSpace(Output) || string.IsNullOrWhiteSpace(Phase),
            "AIINV_PAPER_REHEARSAL18_* are not set (scripts/rollout-paper-environment.ps1 -Step Rehearse18)");
        Guard();
        Assert.Equal(18L, await ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\""));

        var accounts = await AccountsAsync();
        output.WriteLine("accounts: " + string.Join(", ", accounts));
        Assert.NotEmpty(accounts);

        if (Phase == "restart")
        {
            var expected = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(await File.ReadAllTextAsync(Output!))!;
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), accounts);

            foreach (var id in accounts)
            {
                var observed = await ObserveAsync(id, await LoadAsync(id));
                Assert.Equal(expected[id].Where(kv => observed.ContainsKey(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal), observed.OrderBy(kv => kv.Key, StringComparer.Ordinal));
                output.WriteLine($"restart {id}: identical ({observed["sequence"]} sequences, state {observed["stateDigestV2"][..16]})");
            }

            return;
        }

        Assert.Equal("transition", Phase);
        Assert.Equal((long)accounts.Count, await ScalarAsync("SELECT count(*) FROM paper_accounts WHERE digest_version = 1"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM paper_account_snapshots"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM paper_account_digest_transitions"));

        var recorded = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (var id in accounts)
        {
            // @1: the full path reproduces the stored digests; the deep verifier (read only, as paper_runtime) agrees.
            var v1 = await LoadAsync(id);
            Assert.Equal(1, v1.DigestVersion);
            var v1State = v1.StateDigest();
            var v1Audit = v1.AuditDigest();

            await using (var db = Context(Runtime!))
            {
                var deep = await new PaperHistoryVerifier(db).VerifyAsync(id);
                Assert.True(deep.Green, string.Join("; ", deep.Findings));
            }

            // The operator transition, as the operator role (paper_runtime holds no anchor INSERT or digest_version UPDATE).
            PaperTransitionResult result;
            var authorization = new ScopedWriteAuthorization();

            await using (var db = Context(Operator!, authorization))
            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(DateTime.UtcNow)))
            {
                result = await new PaperDigestTransitionOperator(db).TransitionAsync(id, "PAPER-HARDENING-1B-REHEARSAL");
            }

            Assert.Equal(PaperTransitionOutcome.Transitioned, result.Outcome);
            Assert.Equal((v1State, v1Audit, v1.Sequence), (result.Anchor!.V1StateDigest, result.Anchor.V1AuditDigest, result.Anchor.TransitionSequence));

            // @2, as paper_runtime: the same economics, a bounded load, a green deep verification, a bounded dashboard read.
            var v2 = await LoadAsync(id);
            Assert.Equal(2, v2.DigestVersion);
            Assert.True(v2.IsResumed);
            Assert.Equal((v1.Cash, v1.PositionsAtCost, v1.Fees, v1.RealisedPnL, v1.State, v1.ReconciliationRequired, v1.ReconciliationWatermark),
                (v2.Cash, v2.PositionsAtCost, v2.Fees, v2.RealisedPnL, v2.State, v2.ReconciliationRequired, v2.ReconciliationWatermark));
            Assert.Equal(v1.Positions.Positions.Select(p => (p.SecurityId, p.Quantity, p.CostBasis, p.RealisedPnL)), v2.Positions.Positions.Select(p => (p.SecurityId, p.Quantity, p.CostBasis, p.RealisedPnL)));
            Assert.Equal(v1.StateDigestV2(), v2.StateDigestV2());
            Assert.Equal(v1.Orders.Where(o => !o.IsSettled).Select(o => o.Intent.OrderIntentId).Order(), v2.Orders.Where(o => !o.IsSettled).Select(o => o.Intent.OrderIntentId).Order());

            await using (var db = Context(Runtime!))
            {
                var deep = await new PaperHistoryVerifier(db).VerifyAsync(id);
                Assert.True(deep.Green, string.Join("; ", deep.Findings));

                var read = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = id }), new ControlledPaperRuntimeOptions())
                    .ReadAsync(KillSwitchState.Disengaged, DateTime.UtcNow);
                Assert.Equal(PaperPersistenceState.Persisted, read.Persistence);
                Assert.Equal(v1.Cash.Amount, read.View!.Account!.Cash);
                Assert.True(read.View.Orders.Count <= OperationsObservatory.MaxRows && read.View.Fills.Count <= OperationsObservatory.MaxRows && read.View.Audit.Count <= OperationsObservatory.MaxRows);
            }

            var observed = await ObserveAsync(id, v2);
            observed["v1StateDigest"] = v1State;
            observed["v1AuditDigest"] = v1Audit;
            observed["transitionId"] = result.Anchor.TransitionId;
            recorded[id] = observed;
            output.WriteLine($"transitioned {id}: {v1.Sequence} sequences, @1 state {v1State[..16]} audit {v1Audit[..16]} -> transition {result.Anchor.TransitionId[..16]}, @2 state {observed["stateDigestV2"][..16]}");
        }

        await using (var db = Context(Runtime!))
        {
            var risk = await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true);
            Assert.Equal(RiskProjectionConsistency.Healthy, risk.State);
        }

        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL OR paper_ordinal IS NULL) + (SELECT count(*) FROM position_events WHERE paper_account_id IS NULL OR security_id IS NULL OR sequence IS NULL)"));
        Assert.Equal((long)accounts.Count, await ScalarAsync("SELECT count(*) FROM paper_account_digest_transitions"));
        Assert.Equal((long)accounts.Count, await ScalarAsync("SELECT count(*) FROM paper_accounts WHERE digest_version = 2 AND state_digest IS NOT NULL AND audit_digest IS NOT NULL"));

        await File.WriteAllTextAsync(Output!, JsonSerializer.Serialize(recorded, Indented));
    }
}
