using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1B, migration 18 on disposable databases (never ai_investment_paper, never Production): additive from 17
/// with every existing account left @1; rollback allowed before any @2 data and refused after; and this build's behaviour
/// against a 16 or 17 database - SchemaNotDeployed, with no statement naming a table or column that does not exist.
/// </summary>
public sealed class PaperHardening1BMigrationTests
{
    private static readonly string? Base = Environment.GetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable);

    /// <summary>The economic and history rows, byte for byte (the paper_accounts header separately, by its migration-17 columns).</summary>
    private static async Task<string> EconomicContentAsync(DisposableDatabase db)
    {
        var parts = new List<string>();

        foreach (var table in new[] { "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items", "paper_reconciliations", "risk_assessments", "risk_limit_results", "ledger_entries", "position_events" })
        {
            parts.Add(table + "=" + await db.ScalarAsync($"SELECT count(*)::text || ':' || md5(coalesce(string_agg(t::text, E'\\n' ORDER BY t::text), '')) FROM {table} t"));
        }

        parts.Add("header=" + await db.ScalarAsync(
            "SELECT md5(string_agg(concat_ws('|', account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, state_digest, audit_digest), E'\\n' ORDER BY account_id)) FROM paper_accounts"));

        return string.Join(';', parts);
    }

    private static async Task<long> LongAsync(DisposableDatabase db, string sql) => Convert.ToInt64(await db.ScalarAsync(sql), CultureInfo.InvariantCulture);

    private static PaperAccount V1Account(string id)
    {
        var account = PaperAccount.Rehydrate(new PaperAccount(id, Usd).Snapshot());
        account.Fund(M(100_000m), T0);
        var buy = Admit(account, Intent(id, A, "AAA", RiskSide.Buy, 70m, "m18-buy", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, buy, 100m, 70m, T0.AddMinutes(2));
        var sell = Admit(account, Intent(id, A, "AAA", RiskSide.Sell, 10m, "m18-sell", T0.AddMinutes(3)), 99.9m, T0.AddMinutes(3));
        FillFrom(account, sell, 100m, 10m, T0.AddMinutes(4));
        account.Reconcile(new ExternalStatement([.. account.Orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
            [new ExternalPositionRecord(A, 60m)], account.Cash), T0.AddMinutes(5));

        return account;
    }

    private static async Task<PaperTransitionResult> TransitionAsync(DisposableDatabase db, string id)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(db.ConnectionString).Options, authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new PaperDigestTransitionOperator(context).TransitionAsync(id, "PH1B-M18");
        }
    }

    [SkippableFact]
    public async Task Migration_18_is_additive_leaves_every_account_at_v1_and_rolls_back_only_before_v2_data()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var db = await DisposableDatabase.CreateAsync(Base!, "pp1");
        await db.MigrateToAsync(PaperPersistenceMigration.HardeningId);
        var account = V1Account("m18-v1");
        await PaperTestHistory.SaveV1Async(db.ConnectionString, account);
        var before = await EconomicContentAsync(db);

        // 17 -> 18: every existing row unchanged; existing accounts stay @1; nothing transitioned; no snapshot fabricated.
        await db.MigrateToAsync(PaperPersistenceMigration.Hardening1BId);
        Assert.Equal(18, (await db.AppliedAsync()).Count);
        Assert.Equal(before, await EconomicContentAsync(db));
        Assert.Equal(1L, await LongAsync(db, "SELECT digest_version FROM paper_accounts WHERE account_id = 'm18-v1'"));
        Assert.Equal(0L, await LongAsync(db, "SELECT last_snapshot_sequence FROM paper_accounts WHERE account_id = 'm18-v1'"));
        Assert.Equal(0L, await LongAsync(db, "SELECT count(*) FROM paper_accounts WHERE history_head IS NOT NULL OR ledger_head IS NOT NULL OR digest_v2_commitment IS NOT NULL OR state_digest_v2 IS NOT NULL"));
        Assert.Equal(0L, await LongAsync(db, "SELECT count(*) FROM paper_account_snapshots"));
        Assert.Equal(0L, await LongAsync(db, "SELECT count(*) FROM paper_account_digest_transitions"));

        // PAPER-REAL-READINESS-1: this build's store needs migration 19 too; it reads the account 18 left at @1 unchanged.
        await db.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);

        await using (var context = db.Context())
        {
            var loaded = (await new EfPaperAccountStore(context).LoadAsync("m18-v1"))!;
            Assert.Equal(1, loaded.DigestVersion);
            Assert.Equal(account.StateDigest(), loaded.StateDigest());
            Assert.Equal(account.AuditDigest(), loaded.AuditDigest());
        }

        // 18 -> 17 before any @2 data: clean, nothing lost, 17's columns exactly as they were.
        await db.MigrateToAsync(PaperPersistenceMigration.HardeningId);
        Assert.Equal(17, (await db.AppliedAsync()).Count);
        Assert.Equal(before, await EconomicContentAsync(db));
        Assert.Equal(0L, await LongAsync(db, "SELECT count(*) FROM information_schema.tables WHERE table_name IN ('paper_account_snapshots', 'paper_account_digest_transitions')"));
        Assert.Equal(0L, await LongAsync(db, "SELECT count(*) FROM information_schema.columns WHERE table_name = 'paper_accounts' AND column_name IN ('state_digest', 'audit_digest') AND (is_nullable = 'YES' OR column_default IS NOT NULL)"));

        // Forward again (to this build's 19); an @2-native account exists: the 18 downgrade refuses, changing nothing.
        await db.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);
        var native = new PaperAccount("m18-native", Usd);
        native.Fund(M(1_000m), T0);
        var authorization = new ScopedWriteAuthorization();

        await using (var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(db.ConnectionString).Options, authorization))
        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            Assert.Equal(PaperSaveOutcome.Saved, (await new EfPaperAccountStore(context).SaveAsync(native)).Outcome);
        }

        // 19 -> 18 is clean (no strategy or SecurityMaster data); the 18 -> 17 downgrade then refuses, changing nothing.
        await db.MigrateToAsync(PaperPersistenceMigration.Hardening1BId);
        var withV2 = await EconomicContentAsync(db);
        var refusal = await Assert.ThrowsAsync<PostgresException>(() => db.MigrateToAsync(PaperPersistenceMigration.HardeningId));
        Assert.Contains("PaperHardening1BRollbackRefusedAfterV2Transition", refusal.MessageText, StringComparison.Ordinal);
        Assert.Equal(18, (await db.AppliedAsync()).Count);
        Assert.Equal(withV2, await EconomicContentAsync(db));

        // And after an operator transition of the @1 account (through this build, at 19): still refused.
        await db.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);
        Assert.Equal(PaperTransitionOutcome.Transitioned, (await TransitionAsync(db, "m18-v1")).Outcome);
        Assert.Contains("PaperHardening1BRollbackRefusedAfterV2Transition", (await Assert.ThrowsAsync<PostgresException>(() => db.MigrateToAsync(PaperPersistenceMigration.HardeningId))).MessageText, StringComparison.Ordinal);
        Assert.Equal(1L, await LongAsync(db, "SELECT count(*) FROM paper_account_digest_transitions"));
    }

    [SkippableFact]
    public async Task This_build_reports_schema_not_deployed_at_16_and_17_without_naming_a_missing_table()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var db = await DisposableDatabase.CreateAsync(Base!, "pp1");

        // PAPER-REAL-READINESS-1: this build needs migration 19 as well, so an 18 database is "not deployed" for it too.
        foreach (var (migration, expected) in new[] { (PaperPersistenceMigration.Id, "Migration16Applied"), (PaperPersistenceMigration.HardeningId, "Migration17Applied"),
            (PaperPersistenceMigration.Hardening1BId, "Migration18Applied") })
        {
            await db.MigrateToAsync(migration);
            var options = Options.Create(new PaperPersistenceOptions { ObservedAccountId = "any" });

            await using var context = db.Context();
            Assert.Equal(PaperPersistenceState.SchemaNotDeployed, (await new EfPaperExecutionStateSource(context, new EfPaperAccountStore(context), options).ReadAsync()).Persistence);
            Assert.Equal(PaperPersistenceState.SchemaNotDeployed, (await new EfPaperOperationsReadSource(context, options, new ControlledPaperRuntimeOptions()).ReadAsync(KillSwitchState.Disengaged, T0)).Persistence);
            Assert.Equal(RiskRecordState.SchemaNotDeployed, (await new EfRiskAssessmentSource(context).RecentAsync(5)).State);
            Assert.Equal(expected, (await new ConfiguredRuntimeEnvironment(new ConfigurationBuilder().Build(), context).DescribeAsync()).MigrationState);

            // The store refuses before any statement about paper tables: SchemaNotDeployed, never a missing-column error.
            var load = await Assert.ThrowsAsync<PaperAccountUnavailableException>(() => new EfPaperAccountStore(context).LoadAsync("any"));
            Assert.Equal(PaperAccountUnavailableException.SchemaNotDeployed, load.Status);
            var save = await Assert.ThrowsAsync<PaperAccountUnavailableException>(() => new EfPaperAccountStore(context).SaveAsync(new PaperAccount("any", Usd)));
            Assert.Equal(PaperAccountUnavailableException.SchemaNotDeployed, save.Status);
        }

        await db.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);

        await using (var context = db.Context())
        {
            Assert.Equal("Migration19Applied", (await new ConfiguredRuntimeEnvironment(new ConfigurationBuilder().Build(), context).DescribeAsync()).MigrationState);
            Assert.Equal(PaperPersistenceState.NoAccount, (await new EfPaperOperationsReadSource(context, Options.Create(new PaperPersistenceOptions { ObservedAccountId = "any" }), new ControlledPaperRuntimeOptions())
                .ReadAsync(KillSwitchState.Disengaged, T0)).Persistence);
        }
    }
}
