using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Tests.PaperSoak;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1B on a migration-18 database: the @1 -> @2 transition (evidence, idempotency, concurrency, crash safety),
/// threshold snapshots and retention, the bounded load and its fallbacks, rebuild, the deep verifier, historical lookups,
/// mixed @1/@2 accounts, the bounded dashboard read and its indexes, and an account beyond 25,000 sequences.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperHardening1BTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PaperHardening1BTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private AppDbContext Context(IWriteAuthorization? authorization = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString).Options, authorization ?? new ScopedWriteAuthorization());

    private async Task<PaperSaveResult> SaveAsync(PaperAccount account)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = Context(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new EfPaperAccountStore(db).SaveAsync(account);
        }
    }

    private async Task SavedAsync(PaperAccount account) => Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

    private async Task<PaperAccount?> LoadAsync(string id)
    {
        await using var db = Context();

        return await new EfPaperAccountStore(db).LoadAsync(id);
    }

    private async Task<PaperTransitionResult> TransitionAsync(string id, Func<PaperTransitionStage, Task>? fault = null, string? expected = null)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = Context(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new PaperDigestTransitionOperator(db, fault: fault).TransitionAsync(id, "PH1B-TEST", expected);
        }
    }

    private async Task<PaperRebuildResult> RebuildAsync(string id)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = Context(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new PaperSnapshotMaintenance(db).RebuildAsync(id);
        }
    }

    private async Task<PaperDeepVerification> VerifyAsync(string id)
    {
        await using var db = Context();

        return await new PaperHistoryVerifier(db).VerifyAsync(id, verifyState: true);
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task<string?> TextAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private async Task<int> ExecuteAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Cycles of buy 70 / sell 10 / (every 10th) reconciliation - the 10-of-70 and repeating partial-sell shapes - on two
    /// securities, at strictly increasing times from <paramref name="start"/>.
    /// </summary>
    private static void Trade(PaperAccount account, int from, int cycles, DateTime start, string prefix = "c")
    {
        for (var i = from; i < from + cycles; i++)
        {
            var at = start.AddMinutes(10 * (i - from));
            var security = i % 2 == 0 ? A : B;
            var buy = Admit(account, Intent(account.AccountId, security, security == A ? "AAA" : "BBB", RiskSide.Buy, 70m, prefix + "-buy-" + i, at), 101m, at);
            FillFrom(account, buy, 100m, 70m, at.AddSeconds(1));
            var sell = Admit(account, Intent(account.AccountId, security, security == A ? "AAA" : "BBB", RiskSide.Sell, 10m, prefix + "-sell-" + i, at.AddSeconds(2)), 99m, at.AddSeconds(2));
            FillFrom(account, sell, 100m, 10m, at.AddSeconds(3));

            if (i % 10 == 9)
            {
                account.Reconcile(new ExternalStatement(
                    [.. account.ReconciliationRelevantOrders(account.ReconciliationWatermark).Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                    [.. account.Positions.Positions.Where(p => p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
                    account.Cash), at.AddSeconds(4));
            }
        }
    }

    /// <summary>An @1 account: built as the pre-1B runtime would (digest version 1) and written as the pre-1B store wrote it.</summary>
    private async Task<PaperAccount> V1AccountAsync(string id, int cycles)
    {
        var account = PaperAccount.Rehydrate(new PaperAccount(id, Usd).Snapshot());
        account.Fund(M(100_000_000m), T0);
        Trade(account, 0, cycles, T0.AddMinutes(1), "v1");
        await PaperTestHistory.SaveV1Async(_fixture.ConnectionString!, account);

        return account;
    }

    private static string Economics(PaperAccount a) => string.Join('|', a.Cash.Amount, a.PositionsAtCost.Amount, a.Fees.Amount, a.RealisedPnL.Amount,
        string.Join(';', a.Positions.Positions.Select(p => p.SecurityId!.Value.Value + ":" + p.Quantity + "@" + p.CostBasis.Amount + "/" + p.RealisedPnL.Amount)),
        a.ReconciliationWatermark, a.ReconciliationRequired, a.State);

    // ---- §13-§20 transition and the @1 write policy -------------------------------------------------------------------

    [SkippableFact]
    public async Task Transition_preserves_v1_evidence_writes_one_anchor_and_reloads_the_same_economics()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var v1 = await V1AccountAsync("ph1b-transition", 30);
        var stateV1 = v1.StateDigest();
        var auditV1 = v1.AuditDigest();
        var loadedV1 = (await LoadAsync("ph1b-transition"))!;
        Assert.Equal(1, loadedV1.DigestVersion);

        // §19: an @1 account is read-only under the 1B runtime.
        Trade(loadedV1, 100, 1, T0.AddDays(1));
        var refused = await SaveAsync(loadedV1);
        Assert.Equal(PaperSaveOutcome.RequiresDigestTransition, refused.Outcome);
        Assert.Contains(PaperAccount.RequiresDigestTransitionCode, refused.Detail, StringComparison.Ordinal);

        var result = await TransitionAsync("ph1b-transition");
        Assert.Equal(PaperTransitionOutcome.Transitioned, result.Outcome);
        var anchor = result.Anchor!;

        Assert.Equal(stateV1, anchor.V1StateDigest);
        Assert.Equal(auditV1, anchor.V1AuditDigest);
        Assert.Equal(v1.Sequence, anchor.TransitionSequence);
        Assert.Equal(v1.Orders.Count, anchor.V1OrderCount);
        Assert.Equal(v1.Orders.Sum(o => o.Fills.Count), anchor.V1FillCount);
        Assert.Equal(v1.Audit.Count, anchor.V1AuditCount);
        Assert.Equal(v1.Ledger.Count, anchor.V1LedgerCount);
        Assert.Equal(v1.Reconciliations.Count, anchor.V1ReconciliationCount);
        Assert.Equal(PaperDigestV2.TransitionId("ph1b-transition", anchor.TransitionSequence, stateV1, auditV1, anchor.V2Commitment), anchor.TransitionId);
        Assert.Equal(v1.HistoryHeadAt(v1.Sequence), anchor.V2HistoryHead);
        Assert.Equal(v1.LedgerHeadAt(v1.LedgerEntryCount), anchor.V2LedgerHead);
        Assert.Equal(v1.StateDigestV2(), anchor.V2StateDigest);

        Assert.Equal(2L, await CountAsync("SELECT digest_version FROM paper_accounts WHERE account_id = 'ph1b-transition'"));
        Assert.Equal(stateV1, await TextAsync("SELECT state_digest FROM paper_accounts WHERE account_id = 'ph1b-transition'"));
        Assert.Equal(auditV1, await TextAsync("SELECT audit_digest FROM paper_accounts WHERE account_id = 'ph1b-transition'"));
        Assert.Equal("Transition", await TextAsync($"SELECT kind FROM paper_account_snapshots WHERE account_id = 'ph1b-transition' AND snapshot_sequence = {anchor.TransitionSequence}"));

        var v2 = (await LoadAsync("ph1b-transition"))!;
        Assert.Equal(2, v2.DigestVersion);
        Assert.True(v2.IsResumed);
        Assert.Equal(Economics(v1), Economics(v2));
        Assert.Equal(v1.StateDigestV2(), v2.StateDigestV2());

        // Idempotent: a retry is AlreadyApplied (the same anchor); a contradicting expectation is a Conflict.
        var retry = await TransitionAsync("ph1b-transition");
        Assert.Equal(PaperTransitionOutcome.AlreadyApplied, retry.Outcome);
        Assert.Equal(anchor.TransitionId, retry.Anchor!.TransitionId);
        Assert.Equal(PaperTransitionOutcome.Conflict, (await TransitionAsync("ph1b-transition", expected: new string('0', 64))).Outcome);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM paper_account_digest_transitions"));

        // §18: many @2 writes later, the @1 evidence is unchanged and queryable.
        for (var round = 0; round < 6; round++)
        {
            var account = (await LoadAsync("ph1b-transition"))!;
            Trade(account, 1_000 + (round * 20), 20, T0.AddDays(2 + round), "v2");
            await SavedAsync(account);
        }

        Assert.Equal(stateV1, await TextAsync("SELECT v1_state_digest FROM paper_account_digest_transitions WHERE account_id = 'ph1b-transition'"));
        Assert.Equal(auditV1, await TextAsync("SELECT v1_audit_digest FROM paper_account_digest_transitions WHERE account_id = 'ph1b-transition'"));
        Assert.Equal(stateV1, await TextAsync("SELECT state_digest FROM paper_accounts WHERE account_id = 'ph1b-transition'"));
        Assert.Equal(auditV1, await TextAsync("SELECT audit_digest FROM paper_accounts WHERE account_id = 'ph1b-transition'"));
        Assert.True(await CountAsync("SELECT count(*) FROM paper_account_snapshots WHERE account_id = 'ph1b-transition' AND kind = 'Threshold'") >= 2);
        Assert.True((await VerifyAsync("ph1b-transition")).Green);
    }

    [SkippableFact]
    public async Task Every_crash_point_before_commit_leaves_no_transition_and_a_lost_acknowledgement_leaves_exactly_one()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        foreach (var stage in Enum.GetValues<PaperTransitionStage>())
        {
            var id = "ph1b-crash-" + (int)stage;
            var v1 = await V1AccountAsync(id, 4);
            var before = await TextAsync($"SELECT state_digest || audit_digest || sequence || ledger_entry_count FROM paper_accounts WHERE account_id = '{id}'");

            var thrown = await Assert.ThrowsAsync<InjectedSoakFaultException>(() =>
                TransitionAsync(id, s => s == stage ? throw new InjectedSoakFaultException(SoakFault.BeforeSave) : Task.CompletedTask));
            _ = thrown;

            var anchors = await CountAsync($"SELECT count(*) FROM paper_account_digest_transitions WHERE account_id = '{id}'");
            var snapshots = await CountAsync($"SELECT count(*) FROM paper_account_snapshots WHERE account_id = '{id}'");
            var version = await CountAsync($"SELECT digest_version FROM paper_accounts WHERE account_id = '{id}'");
            _output.WriteLine($"{stage}: anchors {anchors}, snapshots {snapshots}, digest_version {version}");

            if (stage == PaperTransitionStage.AfterCommit)
            {
                Assert.Equal((1L, 1L, 2L), (anchors, snapshots, version));
                Assert.Equal(PaperTransitionOutcome.AlreadyApplied, (await TransitionAsync(id)).Outcome);
            }
            else
            {
                Assert.Equal((0L, 0L, 1L), (anchors, snapshots, version));
                Assert.Equal(before, await TextAsync($"SELECT state_digest || audit_digest || sequence || ledger_entry_count FROM paper_accounts WHERE account_id = '{id}'"));
                Assert.Equal(PaperTransitionOutcome.Transitioned, (await TransitionAsync(id)).Outcome);
            }

            Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM paper_account_digest_transitions WHERE account_id = '{id}'"));
            Assert.Equal(Economics(v1), Economics((await LoadAsync(id))!));
        }
    }

    [SkippableFact]
    public async Task Concurrent_transitions_serialise_and_a_writer_racing_the_transition_makes_it_refuse()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // Two operators at once: the advisory lock serialises them - one transitions, the other finds it applied.
        await V1AccountAsync("ph1b-race", 8);
        var both = await Task.WhenAll(TransitionAsync("ph1b-race"), TransitionAsync("ph1b-race"));
        Assert.Equal([PaperTransitionOutcome.Transitioned, PaperTransitionOutcome.AlreadyApplied], both.Select(r => r.Outcome).Order());
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM paper_account_digest_transitions WHERE account_id = 'ph1b-race'"));

        // A pre-1B writer (it takes no lock) commits while the transition verifies: the header check refuses the transition,
        // and nothing partial is left. A retry then transitions the longer history.
        var v1 = await V1AccountAsync("ph1b-writer", 8);
        var written = false;

        var raced = await TransitionAsync("ph1b-writer", async stage =>
        {
            if (stage == PaperTransitionStage.DuringV1Verification && !written)
            {
                written = true;
                Trade(v1, 50, 1, T0.AddDays(1));
                await PaperTestHistory.SaveV1Async(_fixture.ConnectionString!, v1);
            }
        });

        Assert.True(written);
        Assert.Equal(PaperTransitionOutcome.Refused, raced.Outcome);
        Assert.Equal("PaperTransitionConcurrentWriter", raced.Code);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM paper_account_digest_transitions WHERE account_id = 'ph1b-writer'"));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM paper_account_snapshots WHERE account_id = 'ph1b-writer'"));
        Assert.Equal(1L, await CountAsync("SELECT digest_version FROM paper_accounts WHERE account_id = 'ph1b-writer'"));

        var retried = await TransitionAsync("ph1b-writer");
        Assert.Equal(PaperTransitionOutcome.Transitioned, retried.Outcome);
        Assert.Equal(v1.Sequence, retried.Anchor!.TransitionSequence);
        Assert.Equal(v1.StateDigest(), retried.Anchor.V1StateDigest);
    }

    // ---- §20-§23 snapshots: native @2, threshold, retention, historical lookups -----------------------------------------

    [SkippableFact]
    public async Task Snapshots_are_written_at_the_500_threshold_retained_three_plus_transition_and_history_answers_for_the_prefix()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await V1AccountAsync("ph1b-snap", 10);
        var transition = (await TransitionAsync("ph1b-snap")).Anchor!;
        var round = 0;

        while ((await LoadAsync("ph1b-snap"))!.Sequence < transition.TransitionSequence + 3_300)
        {
            var account = (await LoadAsync("ph1b-snap"))!;
            Trade(account, 10_000 + (round * 12), 12, T0.AddDays(1 + round), "s");
            await SavedAsync(account);

            // A retry of the same save (the commit happened; the acknowledgement was lost): nothing more, no duplicate snapshot.
            Assert.Equal(PaperSaveOutcome.NothingToSave, (await SaveAsync(account)).Outcome);
            round++;
        }

        var snapshots = new List<(long Sequence, string Kind)>();

        await using (var c = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await c.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT snapshot_sequence, kind FROM paper_account_snapshots WHERE account_id = 'ph1b-snap' ORDER BY snapshot_sequence", c);
            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                snapshots.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        _output.WriteLine("snapshots: " + string.Join(", ", snapshots.Select(s => s.Kind + "@" + s.Sequence)));
        Assert.Equal(("Transition", transition.TransitionSequence), (snapshots[0].Kind, snapshots[0].Sequence));
        Assert.True(snapshots.Count(s => s.Kind == "Threshold") >= 4);

        for (var i = 1; i < snapshots.Count; i++)
        {
            var gap = snapshots[i].Sequence - snapshots[i - 1].Sequence;
            Assert.InRange(gap, PaperSnapshotRows.Threshold, PaperSnapshotRows.Threshold + 400);
        }

        var historyRows = await CountAsync("SELECT (SELECT count(*) FROM paper_audit_entries) + (SELECT count(*) FROM paper_order_transitions) + (SELECT count(*) FROM position_events) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM paper_fills)");

        // Retention (operator): the newest 3 valid normal snapshots + the Transition snapshot; no history row is deleted.
        var authorization = new ScopedWriteAuthorization();
        IReadOnlyList<long> pruned;

        await using (var db = Context(authorization))
        {
            pruned = await new PaperSnapshotMaintenance(db).PruneAsync("ph1b-snap");
        }

        Assert.Equal(snapshots.Count - 4, pruned.Count);
        Assert.Equal(4L, await CountAsync("SELECT count(*) FROM paper_account_snapshots WHERE account_id = 'ph1b-snap'"));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM paper_account_snapshots WHERE account_id = 'ph1b-snap' AND kind = 'Transition'"));
        Assert.Equal(historyRows, await CountAsync("SELECT (SELECT count(*) FROM paper_audit_entries) + (SELECT count(*) FROM paper_order_transitions) + (SELECT count(*) FROM position_events) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM paper_fills)"));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM paper_account_digest_transitions WHERE account_id = 'ph1b-snap'"));

        // §47 / §48: a key and a fill older than every retained normal snapshot are still recognised.
        var resumed = (await LoadAsync("ph1b-snap"))!;
        Assert.True(resumed.IsResumed);
        Assert.Equal(snapshots[^1].Sequence, resumed.BaseSequence);
        var original = resumed.FindByIdempotencyKey("v1-buy-0")!;
        Assert.NotNull(original);
        Assert.True(original.Transitions.Max(t => t.Sequence) < snapshots.Where(s => s.Kind == "Threshold").Min(s => s.Sequence));

        var same = OrderIntent.Create("ph1b-snap", original.Intent.ProposalId, A, "AAA", RiskSide.Buy, 70m, PaperOrderType.Market, null, PaperTimeInForce.Day,
            original.Intent.CreatedAtUtc, original.Intent.RiskAssessmentId, original.Intent.PolicyDecisionId, "v1-buy-0", ExecutionMode.Paper, original.Intent.OpportunityId);
        Assert.True(resumed.Admit(same, M(101m), false, T0.AddDays(60)).Duplicate);
        var different = Intent("ph1b-snap", A, "AAA", RiskSide.Buy, 71m, "v1-buy-0", T0.AddDays(60));
        Assert.Equal(PaperRefusalCode.IdempotencyConflict, resumed.Admit(different, M(101m), false, T0.AddDays(60)).Refusal);

        var economics = Economics(resumed);
        Assert.False(resumed.ApplyFill(original.Fills[0]));
        await SavedAsync(resumed);
        Assert.Equal(economics, Economics((await LoadAsync("ph1b-snap"))!));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM paper_fills WHERE fill_id = '{original.Fills[0].FillId}'"));
        Assert.True((await VerifyAsync("ph1b-snap")).Green);
    }

    // ---- §27-§29 corruption, fallback, rebuild -----------------------------------------------------------------------------

    [SkippableFact]
    public async Task A_corrupt_newest_snapshot_falls_back_all_corrupt_refuses_and_the_rebuild_is_deterministic()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("ph1b-corrupt", Usd);
        account.Fund(M(100_000_000m), T0);

        for (var round = 0; round < 12; round++)
        {
            Trade(account, round * 12, 12, T0.AddDays(round));
            await SavedAsync(account);
        }

        var expected = account.StateDigestV2();
        var newest = await CountAsync("SELECT max(snapshot_sequence) FROM paper_account_snapshots WHERE account_id = 'ph1b-corrupt'");
        Assert.True(await CountAsync("SELECT count(*) FROM paper_account_snapshots WHERE account_id = 'ph1b-corrupt'") >= 2);

        // Every bound field the database lets one corrupt: each makes the newest snapshot fail validation, and the load falls
        // back to the older one with exactly the same state. (Versions and kinds are pinned by CHECK constraints as well.)
        string[] corruptions =
        [
            "history_head = repeat('a', 64)",
            "ledger_head = repeat('b', 64)",
            "commitment = repeat('c', 64)",
            "state_digest = repeat('d', 64)",
            "snapshot_digest = repeat('e', 64)",
            "payload = overlay(payload placing '\\xff'::bytea from 20 for 1)",
            "payload = payload || '\\x00'::bytea",
            "boundary_occurred_at_utc = boundary_occurred_at_utc - interval '1 second'",
            "boundary_sequence = boundary_sequence - 1",
            "ledger_entry_count = ledger_entry_count - 1",
            "accounting_policy_version = 'accounting-precision@9'",
        ];

        foreach (var corruption in corruptions)
        {
            await using var c = new NpgsqlConnection(_fixture.ConnectionString);
            await c.OpenAsync();
            await using var transaction = await c.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand($"UPDATE paper_account_snapshots SET {corruption} WHERE account_id = 'ph1b-corrupt' AND snapshot_sequence = {newest}", c, transaction))
            {
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(c).Options, new ScopedWriteAuthorization());
            await db.Database.UseTransactionAsync(transaction);
            var fallback = (await new EfPaperAccountStore(db).LoadAsync("ph1b-corrupt"))!;

            Assert.True(fallback.BaseSequence < newest, corruption);
            Assert.Equal(expected, fallback.StateDigestV2());
            await transaction.RollbackAsync();
        }

        // Every snapshot corrupt: refused for a rebuild; the runtime writes nothing; the dashboard says so.
        Assert.True(await ExecuteAsync("UPDATE paper_account_snapshots SET snapshot_digest = repeat('0', 64) WHERE account_id = 'ph1b-corrupt'") >= 2);
        var unavailable = await Assert.ThrowsAsync<PaperAccountUnavailableException>(() => LoadAsync("ph1b-corrupt"));
        Assert.Equal(PaperAccountUnavailableException.SnapshotUnavailable, unavailable.Status);

        var host = new DatabaseSoakHost(SoakWorkload.Generate("ph1b-corrupt", 1), new SoakLatency(), _fixture.ConnectionString!);
        var write = await host.WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.NoNewPositions, T0.AddDays(30), "test"));
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.AccountHistoryUnavailable), (write.Outcome, write.Refusal));

        await using (var db = Context())
        {
            var view = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = "ph1b-corrupt" }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, T0);
            Assert.Equal(PaperPersistenceState.HistoryUnavailable, view.Persistence);
        }

        // The operator rebuild: chunked, from the authoritative rows; deterministic; the account loads again.
        var first = await RebuildAsync("ph1b-corrupt");
        Assert.Equal("Rebuilt", first.Outcome);
        Assert.Equal("NoChange", (await RebuildAsync("ph1b-corrupt")).Outcome);
        Assert.Equal(1, await ExecuteAsync($"DELETE FROM paper_account_snapshots WHERE account_id = 'ph1b-corrupt' AND kind = 'Rebuild'"));
        Assert.Equal(first.SnapshotDigest, (await RebuildAsync("ph1b-corrupt")).SnapshotDigest);

        var rebuilt = (await LoadAsync("ph1b-corrupt"))!;
        Assert.Equal(expected, rebuilt.StateDigestV2());
        Assert.Equal(Economics(account), Economics(rebuilt));
    }

    // ---- §25 / §26 the backdated position event --------------------------------------------------------------------------

    [SkippableFact]
    public async Task A_backdated_position_event_invalidates_incremental_resume_and_the_rebuild_matches_the_full_replay()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // A full-history @2 account (never reloaded) crosses the threshold, so its snapshots are written...
        var account = new PaperAccount("ph1b-backdated", Usd);
        account.Fund(M(100_000_000m), T0);

        for (var round = 0; round < 8; round++)
        {
            Trade(account, round * 12, 12, T0.AddDays(10 + round));
            await SavedAsync(account);
        }

        Assert.True(await CountAsync("SELECT count(*) FROM paper_account_snapshots WHERE account_id = 'ph1b-backdated'") >= 2);
        Assert.True((await LoadAsync("ph1b-backdated"))!.IsResumed);

        // ... then a later-sequence fill with an EARLIER time than everything folded: the full replay interleaves it (a buy, so
        // the full replay is valid: it changes the carrying cost every later disposal relieved).
        var late = Admit(account, Intent("ph1b-backdated", A, "AAA", RiskSide.Buy, 5m, "backdated-buy", T0.AddDays(1)), 101m, T0.AddDays(1));
        FillFrom(account, late, 100m, 5m, T0.AddDays(1));
        await SavedAsync(account);

        // No snapshot can be resumed incrementally: refused for a rebuild, never folded out of order.
        var refused = await Assert.ThrowsAsync<PaperAccountUnavailableException>(() => LoadAsync("ph1b-backdated"));
        Assert.Equal(PaperAccountUnavailableException.SnapshotUnavailable, refused.Status);
        Assert.Contains("PaperSnapshotPositionOrderViolated", refused.Message, StringComparison.Ordinal);

        // The rebuild folds the authoritative history in replay order (time first) - exactly the full replay.
        Assert.Equal("Rebuilt", (await RebuildAsync("ph1b-backdated")).Outcome);
        var rebuilt = (await LoadAsync("ph1b-backdated"))!;
        Assert.Equal(account.RunningState().Encode(), rebuilt.RunningState().Encode());
        Assert.Equal(Economics(account), Economics(rebuilt));
        Assert.Equal(account.Positions.For(A, Usd).CostBasis, rebuilt.Positions.For(A, Usd).CostBasis);

        // And a resumed account refuses to fold another backdated fill itself.
        var order = Admit(rebuilt, Intent("ph1b-backdated", A, "AAA", RiskSide.Buy, 1m, "backdated-2", T0.AddDays(2)), 101m, T0.AddDays(2));
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(() => FillFrom(rebuilt, order, 100m, 1m, T0.AddDays(2)));
        Assert.True((await VerifyAsync("ph1b-backdated")).Green);
    }

    // ---- §30 / §49 the deep verifier ---------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task The_deep_verifier_detects_a_pre_snapshot_tamper_the_bounded_load_cannot_see()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await V1AccountAsync("ph1b-tamper", 20);
        Assert.Equal(PaperTransitionOutcome.Transitioned, (await TransitionAsync("ph1b-tamper")).Outcome);
        var account = (await LoadAsync("ph1b-tamper"))!;
        Trade(account, 500, 60, T0.AddDays(5), "t");
        await SavedAsync(account);
        Assert.True((await VerifyAsync("ph1b-tamper")).Green);

        // Privileged test setup on the disposable test database: one historical audit detail, far before every snapshot.
        var original = await TextAsync("SELECT detail FROM paper_audit_entries WHERE account_id = 'ph1b-tamper' AND sequence = 3");
        Assert.Equal(1, await ExecuteAsync("UPDATE paper_audit_entries SET detail = detail || ' (edited)' WHERE account_id = 'ph1b-tamper' AND sequence = 3"));

        // By design the bounded runtime load does not re-read the prefix: it still loads.
        Assert.NotNull(await LoadAsync("ph1b-tamper"));

        var verdict = await VerifyAsync("ph1b-tamper");
        _output.WriteLine(string.Join("\n", verdict.Findings));
        Assert.False(verdict.Green);
        Assert.Contains(verdict.Findings, f => f.Contains("anchor", StringComparison.Ordinal));
        Assert.Contains(verdict.Findings, f => f.Contains("snapshot", StringComparison.Ordinal));

        // Restored, the history verifies again.
        await using (var c = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await c.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE paper_audit_entries SET detail = @d WHERE account_id = 'ph1b-tamper' AND sequence = 3", c);
            command.Parameters.AddWithValue("d", original!);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        Assert.True((await VerifyAsync("ph1b-tamper")).Green);
    }

    // ---- §41 mixed @1 / @2; §37 the bounded dashboard read --------------------------------------------------------------

    [SkippableFact]
    public async Task Mixed_v1_transitioned_and_native_accounts_coexist_and_the_dashboard_reads_each_bounded()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await V1AccountAsync("ph1b-mixed-v1", 6);
        await V1AccountAsync("ph1b-mixed-transitioned", 6);
        Assert.Equal(PaperTransitionOutcome.Transitioned, (await TransitionAsync("ph1b-mixed-transitioned")).Outcome);
        var native = new PaperAccount("ph1b-mixed-native", Usd);
        native.Fund(M(1_000_000m), T0);
        Trade(native, 0, 6, T0.AddMinutes(1));
        await SavedAsync(native);

        // @1: readable, every write refused. @2: fully operational.
        var v1 = (await LoadAsync("ph1b-mixed-v1"))!;
        Assert.Equal(1, v1.DigestVersion);
        Trade(v1, 90, 1, T0.AddDays(1));
        Assert.Equal(PaperSaveOutcome.RequiresDigestTransition, (await SaveAsync(v1)).Outcome);

        foreach (var id in new[] { "ph1b-mixed-transitioned", "ph1b-mixed-native" })
        {
            var account = (await LoadAsync(id))!;
            Assert.Equal(2, account.DigestVersion);
            Trade(account, 90, 1, T0.AddDays(1), "m");
            await SavedAsync(account);
        }

        var runtimeOnV1 = await new DatabaseSoakHost(SoakWorkload.Generate("ph1b-mixed-v1", 1), new SoakLatency(), _fixture.ConnectionString!)
            .WithRuntimeAsync(r => r.ChangeStateAsync(AccountExecutionState.CloseOnly, T0.AddDays(2), "test"));
        Assert.Equal((ControlledPaperOutcome.Refused, PaperRefusalCode.AccountRequiresDigestTransition), (runtimeOnV1.Outcome, runtimeOnV1.Refusal));

        foreach (var id in new[] { "ph1b-mixed-v1", "ph1b-mixed-transitioned", "ph1b-mixed-native" })
        {
            await using var db = Context();
            var read = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = id }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, T0);
            var full = (await LoadAsync(id))!;

            Assert.Equal(PaperPersistenceState.Persisted, read.Persistence);
            Assert.Equal(full.Cash.Amount, read.View!.Account!.Cash);
            Assert.Equal(full.PositionsAtCost.Amount, read.View.Account.PositionsAtCost);
            Assert.Equal(full.Positions.Positions.Count(p => p.Quantity > 0m), read.View.Positions.Count);
            Assert.Equal(full.CurrentStateDigest(), read.View.StateDigest);
        }
    }

    [SkippableFact]
    public async Task The_bounded_dashboard_read_matches_the_in_memory_projection_and_is_capped_at_200_rows()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("ph1b-dashboard", Usd);
        account.Fund(M(100_000_000m), T0);
        Trade(account, 0, 130, T0.AddMinutes(1));
        account.Reconcile(new ExternalStatement([], [], account.Cash.Add(M(1m))), T0.AddDays(3));
        await SavedAsync(account);

        PaperOperationsView bounded;

        await using (var db = Context())
        {
            bounded = (await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = "ph1b-dashboard" }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, T0)).View!;
        }

        // The in-memory projection of the FULL account (a resumed account holds only its active orders, by design).
        Assert.True((await LoadAsync("ph1b-dashboard"))!.IsResumed);
        var projected = OperationsObservatory.Project(new PaperExecutionState(account, ExecutionMode.Disabled), KillSwitchState.Disengaged, T0, "Persisted");

        Assert.Equal(projected.Account, bounded.Account);
        Assert.Equal(200, bounded.Orders.Count);
        Assert.Equal(200, bounded.Fills.Count);
        Assert.Equal(200, bounded.Audit.Count);
        Assert.Equal(projected.Orders.Select(o => (o.OrderIntentId, o.State, o.FilledQuantity, o.FillCount, o.ReconciliationState, o.Transitions.Count)),
            bounded.Orders.Select(o => (o.OrderIntentId, o.State, o.FilledQuantity, o.FillCount, o.ReconciliationState, o.Transitions.Count)));
        Assert.Equal(projected.Fills.Select(f => f.FillId), bounded.Fills.Select(f => f.FillId));
        Assert.Equal(projected.Positions, bounded.Positions);
        Assert.Equal(projected.Audit, bounded.Audit);
        Assert.Equal(projected.Reconciliation.State, bounded.Reconciliation.State);
        Assert.Equal(projected.Reconciliation.Summary, bounded.Reconciliation.Summary);
        Assert.Equal(projected.Reconciliation.Exceptions, bounded.Reconciliation.Exceptions);
        Assert.Equal(projected.StateDigest, bounded.StateDigest);
        Assert.Equal(projected.AuditDigest, bounded.AuditDigest);
    }

    [SkippableFact]
    public async Task The_migration_18_indexes_serve_the_bounded_queries()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("ph1b-plans", Usd);
        account.Fund(M(100_000_000m), T0);
        Trade(account, 0, 40, T0.AddMinutes(1));
        await SavedAsync(account);

        async Task<string> PlanAsync(string sql)
        {
            await using var c = new NpgsqlConnection(_fixture.ConnectionString);
            await c.OpenAsync();
            // Sequential, bitmap and sort plans off: what remains must be an ordered (or partial) scan of the intended index.
            await using (var off = new NpgsqlCommand("SET enable_seqscan = off; SET enable_bitmapscan = off; SET enable_sort = off; ANALYZE paper_orders; ANALYZE paper_fills;", c))
            {
                await off.ExecuteNonQueryAsync();
            }

            await using var explain = new NpgsqlCommand("EXPLAIN " + sql, c);
            await using var reader = await explain.ExecuteReaderAsync();
            var lines = new List<string>();

            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }

            _output.WriteLine(sql + "\n  " + string.Join("\n  ", lines));

            return string.Join('\n', lines);
        }

        Assert.Contains("ix_paper_orders_account_created", await PlanAsync("SELECT * FROM paper_orders WHERE account_id = 'ph1b-plans' ORDER BY created_at_utc DESC, order_intent_id LIMIT 200"));
        Assert.Contains("ix_paper_fills_account_filled", await PlanAsync("SELECT * FROM paper_fills WHERE account_id = 'ph1b-plans' ORDER BY filled_at_utc DESC, order_intent_id, fill_number DESC LIMIT 200"));
        Assert.Contains("ix_paper_orders_account_active", await PlanAsync("SELECT * FROM paper_orders WHERE account_id = 'ph1b-plans' AND state <> 'Filled' AND state <> 'Cancelled' AND state <> 'Rejected' AND state <> 'Expired' AND state <> 'Resolved'"));
        Assert.Contains("ix_paper_orders_account_last_transition", await PlanAsync("SELECT * FROM paper_orders WHERE account_id = 'ph1b-plans' AND last_transition_sequence > 100"));
    }

    // ---- §39 / §40 more than 25,000 authoritative sequences ------------------------------------------------------------------

    [SkippableFact]
    public async Task An_account_beyond_25000_sequences_transitions_resumes_bounded_and_keeps_every_guarantee()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // Built as the pre-1B runtime would and written in chunks as the pre-1B store wrote it: an @1 account over the old
        // 20,000 lifetime guard - which the @1 full path still refuses.
        var v1 = PaperAccount.Rehydrate(new PaperAccount("ph1b-large", Usd).Snapshot());
        v1.Fund(M(1_000_000_000m), T0);

        for (var chunk = 0; v1.Sequence <= 25_500; chunk++)
        {
            Trade(v1, chunk * 100, 100, T0.AddDays(chunk), "large");
            await PaperTestHistory.SaveV1Async(_fixture.ConnectionString!, v1);
        }

        _output.WriteLine($"@1 sequences {v1.Sequence}, ledger {v1.Ledger.Count}, orders {v1.Orders.Count}");
        Assert.True(v1.Sequence > 25_000);
        await Assert.ThrowsAsync<PaperHistoryTooLargeException>(() => LoadAsync("ph1b-large"));

        // The chunked transition verifies the whole @1 history without loading it as one list.
        int largestChunk;
        PaperTransitionResult transition;
        var authorization = new ScopedWriteAuthorization();

        await using (var db = Context(authorization))
        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            transition = await new PaperDigestTransitionOperator(db).TransitionAsync("ph1b-large", "PH1B-25K");
        }

        await using (var db = Context())
        await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            var scanner = new PaperHistoryScanner(db);
            await scanner.ScanAsync(await db.PaperAccounts.AsNoTracking().SingleAsync(a => a.AccountId == "ph1b-large"), PaperScanOptions.ChainsOnly);
            largestChunk = scanner.LargestChunk;
        }

        Assert.Equal(PaperTransitionOutcome.Transitioned, transition.Outcome);
        Assert.Equal(v1.StateDigest(), transition.Anchor!.V1StateDigest);
        Assert.True(largestChunk <= PaperHistoryScanner.DefaultChunkSize, $"largest chunk {largestChunk}");

        // The @2 load is bounded: it resumes from the transition snapshot with an empty tail.
        var account = (await LoadAsync("ph1b-large"))!;
        Assert.True(account.IsResumed);
        Assert.Empty(account.Audit);
        Assert.Equal(Economics(v1), Economics(account));

        // It keeps operating past the old lifetime guard, writing snapshots; the tail stays bounded.
        Trade(account, 900_000, 60, T0.AddDays(400), "after");
        await SavedAsync(account);
        var again = (await LoadAsync("ph1b-large"))!;
        Assert.True(again.Sequence - again.BaseSequence <= EfPaperAccountStore.MaxActiveTailRecords);
        Assert.True(again.Sequence > 25_000);

        // Historical idempotency and a historical duplicate fill, from the first chunk.
        var original = again.FindByIdempotencyKey("large-buy-0")!;
        Assert.Equal(PaperRefusalCode.IdempotencyConflict, again.Admit(Intent("ph1b-large", A, "AAA", RiskSide.Buy, 1m, "large-buy-0", T0.AddDays(500)), M(101m), false, T0.AddDays(500)).Refusal);
        var before = Economics(again);
        Assert.False(again.ApplyFill(original.Fills[0]));
        Assert.Equal(before, Economics(again));

        // The dashboard stays bounded; the deep verifier recomputes everything from genesis.
        await using (var db = Context())
        {
            var read = await new EfPaperOperationsReadSource(db, Options.Create(new PaperPersistenceOptions { ObservedAccountId = "ph1b-large" }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, T0);
            Assert.Equal(PaperPersistenceState.Persisted, read.Persistence);
            Assert.Equal(200, read.View!.Orders.Count);
            Assert.Equal(again.Cash.Amount, read.View.Account!.Cash);
        }

        var verdict = await VerifyAsync("ph1b-large");
        Assert.True(verdict.Green, string.Join("; ", verdict.Findings));
    }

    // ---- §44 restart stability -------------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Repeated_reloads_reproduce_the_same_heads_snapshot_and_economics()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await V1AccountAsync("ph1b-restart", 15);
        await TransitionAsync("ph1b-restart");
        var account = (await LoadAsync("ph1b-restart"))!;
        Trade(account, 200, 70, T0.AddDays(3), "r");
        await SavedAsync(account);

        var first = (await LoadAsync("ph1b-restart"))!;

        for (var i = 0; i < 5; i++)
        {
            var reloaded = (await LoadAsync("ph1b-restart"))!;
            Assert.Equal(first.RunningState().Encode(), reloaded.RunningState().Encode());
            Assert.Equal(Economics(first), Economics(reloaded));
            Assert.Equal(first.BaseSequence, reloaded.BaseSequence);
            Assert.NotNull(reloaded.FindByIdempotencyKey("v1-buy-0"));
        }
    }
}
