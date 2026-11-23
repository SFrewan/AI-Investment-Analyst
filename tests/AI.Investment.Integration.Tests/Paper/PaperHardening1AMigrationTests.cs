using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1A migration 17 governance on disposable databases: additive (existing rows unchanged), the marker guard
/// installed and scoped to paper_runtime (a non-paper writer is unaffected), rollback allowed while no V2 evidence exists and
/// refused - losing nothing - once it does. Never against ai_investment or the real paper environment.
/// </summary>
public sealed class PaperHardening1AMigrationTests
{
    private static readonly string? Base = Environment.GetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable);

    private static async Task<long> LongAsync(DisposableDatabase db, string sql) => Convert.ToInt64(await db.ScalarAsync(sql), CultureInfo.InvariantCulture);

    private static async Task<string> ContentAsync(DisposableDatabase db)
    {
        var parts = new List<string>();

        foreach (var table in new[] { "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items", "risk_assessments", "risk_limit_results", "ledger_entries", "position_events" })
        {
            parts.Add(table + "=" + await db.ScalarAsync($"SELECT count(*)::text || ':' || md5(coalesce(string_agg(t::text, E'\\n' ORDER BY t::text), '')) FROM {table} t"));
        }

        return string.Join(';', parts);
    }

    /// <summary>
    /// PAPER-HARDENING-1B: an @1 account is written as the pre-1B store wrote it (the 1B runtime has no @1 writer, and its store
    /// needs migration 18); this is how @1 paper state exists on a migration 16 or 17 database.
    /// </summary>
    private static Task SaveAsync(DisposableDatabase db, PaperAccount account) => PaperTestHistory.SaveV1Async(db.ConnectionString, account);

    private static async Task<PaperAccount?> LoadAsync(DisposableDatabase db, string id)
    {
        await using var context = db.Context();

        return await new EfPaperAccountStore(context).LoadAsync(id);
    }

    /// <summary>
    /// The paper state a migration-16 database can hold, written as rows: an @1 account with a fill and a V1 reconciliation,
    /// written (as the pre-1B store did) to a staging database at the newest migration and copied across at the SQL level -
    /// columns migration 16 does not have are dropped by json_populate_record.
    /// </summary>
    private static async Task<(PaperAccount Account, DisposableDatabase Sixteen)> SixteenWithPaperStateAsync()
    {
        var account = Full("m17");

        // The account's reconciliation as a V1 record (every comparison), as every reconciliation before this stage was.
        var s = account.Snapshot();
        var r = s.Reconciliations[0];
        var full = new ReconciliationResult([.. account.Audit.Single(a => a.Kind == PaperAuditKind.Reconciled).Detail.Split(';')
            .Select(p => new ReconciliationItem(p[..p.LastIndexOf('=')], Enum.Parse<ReconciliationStatus>(p[(p.LastIndexOf('=') + 1)..]), string.Empty))]);
        account = PaperAccount.Rehydrate(s with { Reconciliations = [new PaperReconciliationRecord(r.Sequence, r.AtUtc, full)] });

        var sixteen = await DisposableDatabase.CreateAsync(Base!, "pp1");
        await sixteen.MigrateToAsync(PaperPersistenceMigration.Id);

        await using (var staging = await DisposableDatabase.CreateAsync(Base!, "pp1"))
        {
            await staging.MigrateToAsync(PaperPersistenceMigration.Hardening1BId);
            await SaveAsync(staging, account);

            foreach (var table in new[] { "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items", "ledger_entries", "position_events" })
            {
                var rows = (string?)await staging.ScalarAsync($"SELECT coalesce(string_agg(format('INSERT INTO {table} SELECT * FROM json_populate_record(NULL::{table}, %L);', row_to_json(t)::text), ' '), '') FROM {table} t");

                if (!string.IsNullOrEmpty(rows))
                {
                    await sixteen.ExecuteAsync(rows);
                }
            }
        }

        return (account, sixteen);
    }

    [SkippableFact]
    public async Task Migration_17_is_additive_installs_the_role_scoped_guard_and_v1_history_reads_unchanged()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        var (account, sixteen) = await SixteenWithPaperStateAsync();

        await using (sixteen)
        {
            var before = await ContentAsync(sixteen);
            Assert.Equal(0L, await LongAsync(sixteen, "SELECT count(*) FROM information_schema.tables WHERE table_name = 'paper_reconciliations'"));

            await sixteen.MigrateToAsync(PaperPersistenceMigration.HardeningId);

            // Additive: every existing row identical, the new table empty, the guard installed.
            Assert.Equal(before, await ContentAsync(sixteen));
            Assert.Equal(0L, await LongAsync(sixteen, "SELECT count(*) FROM paper_reconciliations"));
            Assert.Equal(2L, await LongAsync(sixteen, "SELECT count(*) FROM pg_trigger WHERE tgname IN ('trg_ledger_entries_paper_marker_guard', 'trg_position_events_paper_marker_guard') AND tgenabled = 'O'"));
            Assert.Equal(17, (await sixteen.AppliedAsync()).Count);

            // V1 history reads unchanged through this build's store - which needs migrations 18 (PAPER-HARDENING-1B) and 19
            // (PAPER-REAL-READINESS-1), and reads an account that 18 leaves at digest_version = 1 through the @1 full path.
            await sixteen.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);
            Assert.Equal(1L, await LongAsync(sixteen, "SELECT digest_version FROM paper_accounts WHERE account_id = 'm17'"));
            var reloaded = (await LoadAsync(sixteen, "m17"))!;
            Assert.Equal(1, reloaded.DigestVersion);
            Assert.Equal(account.StateDigest(), reloaded.StateDigest());
            Assert.Equal(account.AuditDigest(), reloaded.AuditDigest());
            Assert.Equal(1, Assert.Single(reloaded.Reconciliations).PersistenceVersion);

            // Role scoping: the test role (not paper_runtime) still writes the platform's own unmarked rows as before.
            await sixteen.ExecuteAsync(
                "INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description, opportunity_id, execution_id) " +
                "VALUES ('7a7a7a7a-0000-4000-8000-0000000000a1', 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', '2026-11-22T00:00:00Z', 'platform book', NULL, NULL)");
            Assert.Equal(1L, await LongAsync(sixteen, "SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL"));
            Assert.NotEqual("paper_runtime", (string?)await sixteen.ScalarAsync("SELECT session_user"));
        }
    }

    /// <summary>§24: 17 -> 16 is allowed while no V2 record exists (nothing is lost), and refused - changing nothing - once one does.</summary>
    [SkippableFact]
    public async Task Rollback_is_allowed_before_v2_evidence_and_refused_after()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        var (account, sixteen) = await SixteenWithPaperStateAsync();

        await using (sixteen)
        {
            var before = await ContentAsync(sixteen);

            await sixteen.MigrateToAsync(PaperPersistenceMigration.HardeningId);
            await sixteen.MigrateToAsync(PaperPersistenceMigration.Id);

            Assert.Equal(before, await ContentAsync(sixteen));
            Assert.Equal(16, (await sixteen.AppliedAsync()).Count);
            Assert.Equal(0L, await LongAsync(sixteen, "SELECT count(*) FROM pg_trigger WHERE tgname LIKE '%paper_marker_guard'"));
            Assert.Equal(0L, await LongAsync(sixteen, "SELECT count(*) FROM pg_proc WHERE proname IN ('paper_ledger_marker_guard', 'paper_position_marker_guard')"));

            // Forward again, then a V2 reconciliation written as a 1A-era writer would: the downgrade now refuses and loses nothing.
            await sixteen.MigrateToAsync(PaperPersistenceMigration.HardeningId);
            var reloaded = account;
            reloaded.Reconcile(new ExternalStatement([], [new ExternalPositionRecord(A, reloaded.Held(A))], reloaded.Cash), T0.AddMinutes(30));
            await SaveAsync(sixteen, reloaded);

            var withV2 = await ContentAsync(sixteen) + "|" + await sixteen.ScalarAsync("SELECT count(*) FROM paper_reconciliations");
            var refusal = await Assert.ThrowsAsync<PostgresException>(() => sixteen.MigrateToAsync(PaperPersistenceMigration.Id));

            Assert.Contains("PaperHardening1ARollbackRefused", refusal.MessageText, StringComparison.Ordinal);
            Assert.Equal(17, (await sixteen.AppliedAsync()).Count);
            Assert.Equal(withV2, await ContentAsync(sixteen) + "|" + await sixteen.ScalarAsync("SELECT count(*) FROM paper_reconciliations"));

            // This build reads it through migrations 18 and 19, still @1, unchanged.
            await sixteen.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);
            Assert.Equal(reloaded.StateDigest(), (await LoadAsync(sixteen, "m17"))!.StateDigest());
        }
    }
}
