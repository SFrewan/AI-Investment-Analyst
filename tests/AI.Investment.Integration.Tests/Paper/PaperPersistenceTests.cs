using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-PERSISTENCE-1 against the migrated test database: round trip, replay after reload, atomicity, duplicate and
/// concurrent protection, identity, the write guard, the read sources and RK-1 persistence. Failure injections B-Q.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperPersistenceTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;

    public PaperPersistenceTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---- helpers ----------------------------------------------------------------------------------------------

    private async Task<PaperSaveResult> SaveAsync(PaperAccount account, AppDbContext? context = null)
    {
        var authorization = new ScopedWriteAuthorization();
        var owned = context is null;
        var db = context ?? _fixture.CreateContext(authorization);

        try
        {
            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
            {
                return await new EfPaperAccountStore(db).SaveAsync(account);
            }
        }
        finally
        {
            if (owned)
            {
                await db.DisposeAsync();
            }
        }
    }

    private async Task<PaperAccount?> LoadAsync(string accountId)
    {
        await using var db = _fixture.CreateContext(new ScopedWriteAuthorization());

        return await new EfPaperAccountStore(db).LoadAsync(accountId);
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<PostgresException> SqlFailsAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
    }

    private static void AssertSameAccount(PaperAccount expected, PaperAccount actual)
    {
        Assert.Equal(expected.StateDigest(), actual.StateDigest());
        Assert.Equal(expected.AuditDigest(), actual.AuditDigest());
        Assert.Equal(expected.Cash, actual.Cash);
        Assert.Equal(expected.PositionsAtCost, actual.PositionsAtCost);
        Assert.Equal(expected.RealisedPnL, actual.RealisedPnL);
        Assert.Equal(expected.Fees, actual.Fees);
        Assert.Equal(expected.Sequence, actual.Sequence);
        Assert.Equal(expected.State, actual.State);
        Assert.Equal(expected.ReconciliationRequired, actual.ReconciliationRequired);
        Assert.Equal(
            expected.Orders.Select(o => (o.Intent.OrderIntentId, o.State, o.FilledQuantity, o.Fills.Count, o.Transitions.Count)),
            actual.Orders.Select(o => (o.Intent.OrderIntentId, o.State, o.FilledQuantity, o.Fills.Count, o.Transitions.Count)));
        Assert.Equal(
            expected.Orders.SelectMany(o => o.Fills).Select(f => (f.FillId, f.Quantity, f.Price, f.ReferencePrice, f.Fees, f.FillNumber)),
            actual.Orders.SelectMany(o => o.Fills).Select(f => (f.FillId, f.Quantity, f.Price, f.ReferencePrice, f.Fees, f.FillNumber)));
        Assert.Equal(
            expected.Positions.Positions.Select(p => (p.SecurityId, p.Quantity, p.CostBasis, p.RealisedPnL)),
            actual.Positions.Positions.Select(p => (p.SecurityId, p.Quantity, p.CostBasis, p.RealisedPnL)));
        Assert.Equal(
            expected.Reconciliations.Select(r => (r.Sequence, r.AtUtc, string.Join(';', r.Result.Items.Select(i => i.Subject + "=" + i.Status + "|" + i.Detail)))),
            actual.Reconciliations.Select(r => (r.Sequence, r.AtUtc, string.Join(';', r.Result.Items.Select(i => i.Subject + "=" + i.Status + "|" + i.Detail)))));
    }

    // ---- §29 / §30 / I: round trip and replay after reload ----------------------------------------------------

    [SkippableFact]
    public async Task A_full_scenario_round_trips_and_reloads_unchanged()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = Full("pp1-round-trip");

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var reloaded = await LoadAsync("pp1-round-trip");

        Assert.NotNull(reloaded);
        AssertSameAccount(account, reloaded!);

        // The semantic figures, not only the digests.
        Assert.Equal(M(100_000m - 10_010m + 4_995m), reloaded!.Cash);
        Assert.Equal(M(-10m), reloaded.RealisedPnL);
        Assert.Equal(50m, reloaded.Held(A));
        Assert.All(reloaded.Orders, o => Assert.Equal(PaperOrderState.Filled, o.State));
        Assert.True(Assert.Single(reloaded.Reconciliations).Result.Clean);

        // Saving the reloaded account again writes nothing.
        Assert.Equal(PaperSaveOutcome.NothingToSave, (await SaveAsync(reloaded)).Outcome);
    }

    [SkippableFact]
    public async Task An_incremental_save_appends_only_what_is_new_and_still_reloads_exactly()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = FundedAndBought("pp1-incremental");

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var fillsBefore = await CountAsync("SELECT count(*) FROM paper_fills WHERE account_id = 'pp1-incremental'");

        SellAndReconcile(account);

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);
        Assert.Equal(fillsBefore + 1, await CountAsync("SELECT count(*) FROM paper_fills WHERE account_id = 'pp1-incremental'"));
        Assert.Equal(account.Audit.Count, await CountAsync("SELECT count(*) FROM paper_audit_entries WHERE account_id = 'pp1-incremental'"));
        Assert.Equal(account.Ledger.Count, await CountAsync("SELECT count(*) FROM ledger_entries WHERE paper_account_id = 'pp1-incremental'"));

        AssertSameAccount(account, (await LoadAsync("pp1-incremental"))!);
    }

    /// <summary>I: a stored row edited behind the store's back makes the reload refuse rather than present a different account.</summary>
    [SkippableFact]
    public async Task I_a_reload_that_would_change_state_is_refused()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(Full("pp1-tamper"))).Outcome);

        // Simulated corruption outside the platform (the guard refuses it through the context): one fill's price.
        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE paper_fills SET fill_price = fill_price + 1 WHERE fill_number = 2 AND account_id = 'pp1-tamper'", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        // PAPER-HARDENING-1B: the @2 load fails closed - the tail no longer reproduces the header's commitment and state digest.
        var refused = await Assert.ThrowsAsync<PaperAccountUnavailableException>(() => LoadAsync("pp1-tamper"));
        Assert.Equal(PaperAccountUnavailableException.TailInconsistent, refused.Status);
    }

    // ---- §6 / §7 / J / K: reference price ---------------------------------------------------------------------

    [SkippableFact]
    public async Task J_K_the_reference_price_is_persisted_as_the_policy_input_not_derived_from_the_fill_price()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = FundedAndBought("pp1-reference");

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        await using var db = _fixture.CreateContext(new ScopedWriteAuthorization());
        var rows = await db.PaperFills.AsNoTracking().Where(f => f.AccountId == "pp1-reference").OrderBy(f => f.FillNumber).ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(100m, r.ReferencePrice);
            Assert.Equal(100.1m, r.Price);
            Assert.Equal(0.1m, r.SlippagePerUnit);
            Assert.Equal(PaperFillPolicyV1.Version, r.FillPolicyVersion);
            Assert.Equal("FixedBasisPointsSlippageV1(10bp)", r.SlippageModel);
            Assert.Equal(ZeroFeeSimulationV1.Version, r.FeeModel);
        });

        // A database row without a positive reference price is refused by the schema itself.
        var missing = await SqlFailsAsync("UPDATE paper_fills SET reference_price = 0 WHERE account_id = 'pp1-reference'");
        Assert.Equal(PostgresErrorCodes.CheckViolation, missing.SqlState);
    }

    // ---- §8 / E: duplicate fills ------------------------------------------------------------------------------

    [SkippableFact]
    public async Task E_a_duplicate_fill_has_one_effect_in_the_aggregate_and_in_the_database()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = FundedAndBought("pp1-dup-fill");
        var fill = account.Orders.Single().Fills[0];
        var digest = account.StateDigest();

        Assert.False(account.ApplyFill(fill));
        Assert.Equal(digest, account.StateDigest());
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM paper_fills WHERE account_id = 'pp1-dup-fill'"));

        // The database half: the fill id is the primary key.
        var duplicate = await SqlFailsAsync(
            "INSERT INTO paper_fills (fill_id, order_intent_id, account_id, security_id, side, quantity, reference_price, fill_price, slippage_per_unit, currency, fees, filled_at_utc, fill_number, fill_policy_version, slippage_model, fee_model, market_snapshot_digest) " +
            "SELECT fill_id, order_intent_id, account_id, security_id, side, quantity, reference_price, fill_price, slippage_per_unit, currency, fees, filled_at_utc, 99, fill_policy_version, slippage_model, fee_model, market_snapshot_digest FROM paper_fills WHERE account_id = 'pp1-dup-fill' AND fill_number = 1");
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
    }

    // ---- §32 / E: concurrent duplicate saves ------------------------------------------------------------------

    [SkippableFact]
    public async Task E_two_concurrent_writers_of_the_same_fills_commit_once()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var first = FundedAndBought("pp1-concurrent");
        var second = FundedAndBought("pp1-concurrent");

        Assert.Equal(first.StateDigest(), second.StateDigest());

        var results = await Task.WhenAll(SaveAsync(first), SaveAsync(second));

        Assert.Single(results, r => r.Outcome == PaperSaveOutcome.Saved);
        Assert.Single(results, r => r.Outcome is PaperSaveOutcome.ConcurrentWriteRejected or PaperSaveOutcome.IdempotencyConflict or PaperSaveOutcome.NothingToSave);
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM paper_fills WHERE account_id = 'pp1-concurrent'"));
        Assert.Equal(first.Ledger.Count, await CountAsync("SELECT count(*) FROM ledger_entries WHERE paper_account_id = 'pp1-concurrent'"));
        Assert.Equal(first.PositionEvents.Count, await CountAsync("SELECT count(*) FROM position_events WHERE paper_account_id = 'pp1-concurrent'"));

        // PAPER-PRECISION-1 repair of a pre-existing race in this test (reproduced: 7 of 20 runs on f6611d1): the two
        // accounts share a state digest but not an audit digest - their intents carry different random proposal and
        // decision ids - and either writer may win. The stored account must be exactly the WINNER's, state and audit.
        var winner = results[0].Outcome == PaperSaveOutcome.Saved ? first : second;
        var loser = ReferenceEquals(winner, first) ? second : first;
        var stored = (await LoadAsync("pp1-concurrent"))!;

        AssertSameAccount(winner, stored);
        Assert.NotEqual(loser.AuditDigest(), stored.AuditDigest());
    }

    // ---- §9 / F / G: order idempotency ------------------------------------------------------------------------

    [SkippableFact]
    public async Task F_G_one_key_is_one_logical_order_and_a_different_request_under_it_conflicts()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("pp1-idem", Usd);
        account.Fund(M(100_000m), T0);
        var intent = Intent("pp1-idem", A, "AAA", RiskSide.Buy, 10m, "k-idem", T0.AddMinutes(1));
        var order = Admit(account, intent, 100.1m, T0.AddMinutes(1));

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var reloaded = (await LoadAsync("pp1-idem"))!;

        // F: the same key and the same request is the same order, after reload too.
        var same = reloaded.CheckIdempotency("k-idem", intent.Fingerprint());
        Assert.True(same.Duplicate);
        Assert.Equal(order.Intent.OrderIntentId, same.Order!.Intent.OrderIntentId);

        // G: the same key with a different request is a conflict, after reload.
        var different = Intent("pp1-idem", A, "AAA", RiskSide.Buy, 11m, "k-idem", T0.AddMinutes(2));
        Assert.Equal(PaperRefusalCode.IdempotencyConflict, reloaded.CheckIdempotency("k-idem", different.Fingerprint()).Refusal);

        // G at the database: a second writer that admitted a different request under the same key commits nothing.
        var rival = new PaperAccount("pp1-idem", Usd);
        rival.Fund(M(100_000m), T0);
        Admit(rival, different, 100.1m, T0.AddMinutes(2));
        rival.Fund(M(1m), T0.AddMinutes(3));

        var conflict = await SaveAsync(rival);

        Assert.False(conflict.Committed);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM paper_orders WHERE account_id = 'pp1-idem'"));
        Assert.Equal(10m, (await LoadAsync("pp1-idem"))!.Orders.Single().Intent.Quantity);

        // And the unique index itself: a second order row under the same (account, key).
        var index = await SqlFailsAsync(
            "INSERT INTO paper_orders SELECT gen_random_uuid(), account_id, proposal_id, security_id, display_instrument, side, quantity, order_type, limit_price, time_in_force, created_at_utc, risk_assessment_id, policy_decision_id, idempotency_key, execution_mode, opportunity_id, currency, reservation_price, state, filled_quantity, remaining_quantity, needs_reconciliation, last_transition_sequence FROM paper_orders WHERE account_id = 'pp1-idem'");
        Assert.Equal(PostgresErrorCodes.UniqueViolation, index.SqlState);
        Assert.Equal("ux_paper_orders_account_idempotency_key", index.ConstraintName);
    }

    // ---- §31 / H: atomicity -------------------------------------------------------------------------------------

    private sealed class FailOnFillInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO paper_fills", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected failure while writing a fill")
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO paper_fills", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected failure while writing a fill")
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    [SkippableFact]
    public async Task H_a_failure_part_way_through_a_fill_commits_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = FundedAndBought("pp1-atomic");
        var authorization = new ScopedWriteAuthorization();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString).AddInterceptors(new FailOnFillInsert()).Options;

        await using (var failing = new AppDbContext(options, authorization))
        {
            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
            {
                var failure = await Assert.ThrowsAnyAsync<Exception>(() => new EfPaperAccountStore(failing).SaveAsync(account));
                Assert.Contains("injected failure", failure.ToString(), StringComparison.Ordinal);
            }
        }

        foreach (var table in new[] { "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries" })
        {
            Assert.Equal(0, await CountAsync($"SELECT count(*) FROM {table}"));
        }

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NOT NULL"));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM position_events WHERE paper_account_id IS NOT NULL"));

        // And the same save without the injection succeeds whole.
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);
        AssertSameAccount(account, (await LoadAsync("pp1-atomic"))!);
    }

    // ---- §18 / L / M / C / D: SecurityId identity --------------------------------------------------------------

    [SkippableFact]
    public async Task L_M_identity_is_the_security_id_through_storage()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("pp1-identity", Usd);
        account.Fund(M(100_000m), T0);

        // L: one label on two securities. M: one security under two labels.
        FillFrom(account, Admit(account, Intent("pp1-identity", A, "SAME", RiskSide.Buy, 10m, "k1", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1)), 100m, 10m, T0.AddMinutes(1));
        FillFrom(account, Admit(account, Intent("pp1-identity", B, "SAME", RiskSide.Buy, 5m, "k2", T0.AddMinutes(2)), 100.1m, T0.AddMinutes(2)), 100m, 5m, T0.AddMinutes(2));
        FillFrom(account, Admit(account, Intent("pp1-identity", A, "RENAMED", RiskSide.Buy, 3m, "k3", T0.AddMinutes(3)), 100.1m, T0.AddMinutes(3)), 100m, 3m, T0.AddMinutes(3));

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var reloaded = (await LoadAsync("pp1-identity"))!;

        Assert.Equal(2, reloaded.Positions.Positions.Count);
        Assert.Equal(13m, reloaded.Held(A));
        Assert.Equal(5m, reloaded.Held(B));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM position_events WHERE paper_account_id = 'pp1-identity' AND security_id IS NULL"));
        Assert.Equal(2, await CountAsync("SELECT count(DISTINCT security_id) FROM paper_orders WHERE account_id = 'pp1-identity'"));
    }

    [SkippableFact]
    public async Task C_D_an_order_fill_or_paper_position_event_without_a_security_id_cannot_be_stored()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(FundedAndBought("pp1-null-id"))).Outcome);

        Assert.Equal(PostgresErrorCodes.NotNullViolation, (await SqlFailsAsync("UPDATE paper_orders SET security_id = NULL WHERE account_id = 'pp1-null-id'")).SqlState);
        Assert.Equal(PostgresErrorCodes.NotNullViolation, (await SqlFailsAsync("UPDATE paper_fills SET security_id = NULL WHERE account_id = 'pp1-null-id'")).SqlState);

        var position = await SqlFailsAsync("UPDATE position_events SET security_id = NULL WHERE paper_account_id = 'pp1-null-id'");
        Assert.Equal(PostgresErrorCodes.CheckViolation, position.SqlState);
        Assert.Equal("ck_position_events_paper_identity", position.ConstraintName);

        Assert.Throws<DomainValidationException>(() => Intent("pp1-null-id", new SecurityId(Guid.Empty), "X", RiskSide.Buy, 1m, "k", T0));
    }

    /// <summary>B: an account holding a label-only legacy event is refused whole; no SecurityId is inferred from its ticker.</summary>
    [SkippableFact]
    public async Task B_a_legacy_label_only_position_event_is_never_stored_or_mapped()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("pp1-legacy", Usd, existingPositionEvents: [Legacy()]);
        account.Fund(M(1_000m), T0);

        var result = await SaveAsync(account);

        Assert.Equal(PaperSaveOutcome.LegacyPositionIdentity, result.Outcome);
        Assert.Contains("LegacyPositionIdentityMigrationRequired", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM paper_accounts"));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM position_events"));
    }

    // ---- the write guard, and the platform's own book ----------------------------------------------------------

    [SkippableFact]
    public async Task Paper_persistence_needs_an_authorisation_and_its_history_cannot_be_rewritten()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using (var unauthorised = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            await Assert.ThrowsAsync<UnauthorizedWriteException>(() => new EfPaperAccountStore(unauthorised).SaveAsync(FundedAndBought("pp1-guard")));
        }

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM paper_accounts"));
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(FundedAndBought("pp1-guard"))).Outcome);

        var authorization = new ScopedWriteAuthorization();
        await using var db = _fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            var fill = await db.PaperFills.FirstAsync(f => f.AccountId == "pp1-guard");
            fill.ReferencePrice = 1m;
            await Assert.ThrowsAsync<UnauthorizedWriteException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();

            var order = await db.PaperOrders.FirstAsync(o => o.AccountId == "pp1-guard");
            order.SecurityId = B.Value;
            await Assert.ThrowsAsync<UnauthorizedWriteException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();

            db.PaperAuditEntries.Remove(await db.PaperAuditEntries.FirstAsync(a => a.AccountId == "pp1-guard"));
            await Assert.ThrowsAsync<UnauthorizedWriteException>(() => db.SaveChangesAsync());
        }
    }

    [SkippableFact]
    public async Task The_platforms_own_book_never_sees_a_paper_row()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(Full("pp1-isolated"))).Outcome);

        await using var db = _fixture.CreateContext(new ScopedWriteAuthorization());

        Assert.Empty(await new EfLedgerStore(db).ListAsync());
        Assert.Empty(await new EfPositionEventStore(db).ListAsync());
        Assert.True(await CountAsync("SELECT count(*) FROM ledger_entries WHERE paper_account_id = 'pp1-isolated'") > 0);
    }

    // ---- §15 / §20 / O: read sources, and stored tables enable nothing ----------------------------------------

    [SkippableFact]
    public async Task O_the_persisted_source_reports_each_state_and_stored_paper_enables_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        await using var db = _fixture.CreateContext(new ScopedWriteAuthorization());
        var store = new EfPaperAccountStore(db);

        PaperExecutionRead Read(string? observed) => new EfPaperExecutionStateSource(db, store, Options.Create(new PaperPersistenceOptions { ObservedAccountId = observed }))
            .ReadAsync().GetAwaiter().GetResult();

        Assert.Equal(PaperPersistenceState.NotConfigured, Read(null).Persistence);
        Assert.Equal(PaperPersistenceState.NoAccount, Read("pp1-source").Persistence);

        var account = Full("pp1-source");
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var read = Read("pp1-source");

        Assert.Equal(PaperPersistenceState.Persisted, read.Persistence);
        Assert.Equal(ExecutionMode.Disabled, read.State!.Mode);
        Assert.Equal(account.StateDigest(), read.State.Account.StateDigest());

        var observatory = new OperationsObservatory(new DisengagedKillSwitch(), new EfPaperExecutionStateSource(db, store,
            Options.Create(new PaperPersistenceOptions { ObservedAccountId = "pp1-source" })), new EfRiskAssessmentSource(db), new FixedClock(T0), new RuntimeEnvironmentNotDeclared());

        var view = await observatory.ReadPaperAsync();
        var status = await observatory.ReadStatusAsync();

        Assert.Equal("Persisted", view.PersistenceState);
        Assert.Equal("Disabled", view.ExecutionMode);
        Assert.All(view.Fills, f => Assert.Equal(100m, f.ReferencePrice));
        Assert.Equal("Disabled", status.ExecutionMode);
        Assert.Equal("Blocked", status.RealSecurityPaperEligibility);
        Assert.False(status.ReadyToTrade);
        Assert.DoesNotContain(status.Blockers, b => b.Code == SealedObservabilityBaseline.PaperPersistenceDeferred);
    }

    // ---- §14 / Q: RK-1 persistence ----------------------------------------------------------------------------

    private static RiskAssessment Assessment(RiskDecision decision, Guid id) => new(
        id, Guid.NewGuid(), A, T0, decision,
        [
            new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 10_010.0000m, 50_000m, "USD", RiskReasonCode.None, "within"),
            new LimitCheckResult(LimitKind.MaxMarketDataAge, LimitCheckStatus.NotEvaluable, null, 3_600m, "seconds", RiskReasonCode.LimitConfigurationMissing, "missing"),
        ],
        "rk-1-policy@1", "policy-digest", "portfolio-digest", "market-digest", "input-digest");

    [SkippableFact]
    public async Task Q_risk_assessments_round_trip_append_only_and_never_authorise_eligibility()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var accepted = Assessment(RiskDecision.Accepted, Guid.Parse("11111111-0000-4000-8000-000000000001"));
        var sizing = new RiskSizingResult(RiskSizingStatus.Sized, 499m, M(49_949.9m), LimitKind.MaxPositionSize, RiskReasonCode.None);

        // A decision record: writable with no authorisation window open, like a shadow decision.
        await using (var db = _fixture.CreateContext(new ScopedWriteAuthorization()))
        {
            Assert.True(await new EfRiskAssessmentStore(db).AppendAsync(new RecordedRiskAssessment(accepted, sizing)));
            Assert.False(await new EfRiskAssessmentStore(db).AppendAsync(new RecordedRiskAssessment(accepted, sizing)));
        }

        await using var reader = _fixture.CreateContext(new ScopedWriteAuthorization());
        var read = await new EfRiskAssessmentSource(reader).RecentAsync(10);
        var recorded = Assert.Single(read.Assessments);

        Assert.Equal(RiskRecordState.Available, read.State);
        Assert.Equal(accepted.Digest(), recorded.Assessment.Digest());
        Assert.Equal(sizing, recorded.Sizing);

        // Q: an accepted, persisted assessment changes no eligibility answer.
        var observatory = new OperationsObservatory(new DisengagedKillSwitch(), new PaperExecutionStateNotConfigured(), new EfRiskAssessmentSource(reader), new FixedClock(T0), new RuntimeEnvironmentNotDeclared());
        var status = await observatory.ReadStatusAsync();

        Assert.Equal("Available", (await observatory.ReadRiskAsync()).State);
        Assert.Equal("PendingExternalReview", status.FinalShariahExecutionEligibility);
        Assert.Equal("Blocked", status.RealSecurityPaperEligibility);
        Assert.False(new FinalShariahExecutionEligibilityGate().Evaluate(A).Eligible);

        // Append-only.
        var row = await reader.RiskAssessments.FirstAsync();
        row.Decision = nameof(RiskDecision.Refused);
        await Assert.ThrowsAsync<UnauthorizedWriteException>(() => reader.SaveChangesAsync());
    }

    // ---- §21 / P: the Shari'ah wall reaches storage too ----------------------------------------------------------

    private sealed class DisengagedKillSwitch : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(KillSwitchState.Disengaged);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "paper persistence test";
    }

    [SkippableFact]
    public async Task P_a_real_security_with_unresolved_shariah_never_reaches_a_persisted_order()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var clock = new FixedClock(T0.AddMinutes(1));
        var service = new PaperExecutionService(
            new PaperExecutionOptions { Mode = ExecutionMode.Paper }, new DisengagedKillSwitch(), new FinalShariahExecutionEligibilityGate(),
            new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), clock), clock);

        var account = new PaperAccount("pp1-shariah", Usd);
        account.Fund(M(100_000m), T0);

        var proposal = ActionProposal.Create(
            CorrelationId.New(), Capability.SimulatedExecution, ActionType.Create("execution.paper-order"),
            ActionTarget.Create("Security", RiskPortfolioSnapshot.Key(A)), new Parameters(),
            ActionEconomics.Create(M(0m), M(1_000m), ReversibilityClass.ReversibleWithCost),
            ProposedBy.Service("paper-persistence-tests", "1.0"), Guid.NewGuid().ToString("n"), clock.UtcNow);

        var submission = await service.SubmitAsync(account, new PaperOrderRequest(
                proposal, PolicyDecision.Execute(proposal, "permitted", ["test"], clock.UtcNow), A, "AAA", RiskSide.Buy, 10m, PaperOrderType.Market, null,
                PaperTimeInForce.Day, "k-real", OpportunityId.New(), new PaperMarketSnapshot(A, M(100m), clock.UtcNow, 100m), null, null),
            RiskPolicy.Create("pp1@1", Usd, LimitSet.Create([Limit.OfMoney(LimitKind.MaxPositionSize, M(50_000m))]), [LimitKind.MaxPositionSize], 1m),
            Policy);

        Assert.Equal(PaperRefusalCode.ShariahExecutionEligibilityUnresolved, submission.Refusal);
        Assert.Empty(account.Orders);
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM paper_orders"));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM paper_fills"));
    }
}
