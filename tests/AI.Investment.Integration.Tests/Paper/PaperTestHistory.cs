using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Infrastructure.Actions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1B test helpers. NOT shipping code.
/// </summary>
internal static class PaperTestHistory
{
    /// <summary>
    /// What the 1B store does for an @2 account below its first snapshot: resume from genesis with every record as the tail -
    /// a full-history @2 account. (<see cref="PaperAccount.Rehydrate"/> is the @1 reload, and an @1 account is read-only.)
    /// </summary>
    public static PaperAccount ReloadV2(PaperAccountSnapshot s) => PaperAccount.Resume(
        PaperRunningState.Genesis(s.AccountId, s.Currency),
        new PaperAccountTail(s.Sequence, s.Ledger.Count, s.State, s.ReconciliationRequired, s.Ledger, s.PositionEvents, s.Orders, s.Audit, s.Reconciliations),
        null);

    /// <summary>
    /// Writes an account exactly as the PRE-1B store (PAPER-PERSISTENCE-1 / 1A) did: its records plus an @1 header carrying
    /// <c>paper-account-state@1</c> / <c>-audit@1</c>. The 1B runtime has no @1 writer, so @1 fixtures - on a migration 16, 17
    /// or 18 database - are built here. The header goes through SQL naming only the columns migration 16 has, so it works at
    /// every schema; an 18 database gives it digest_version = 1 by default.
    /// </summary>
    /// <summary>
    /// PAPER-REAL-READINESS-1: a migration 16, 17 or 18 database has no strategy columns and no instrument registry, so a
    /// pre-1B fixture written there uses the model as it was before migration 19 (those two columns and the registry
    /// ignored). Nothing about the database under test changes; the writer only stops naming what it does not have.
    /// </summary>
    internal static async Task<DbContextOptions<AppDbContext>> OptionsAtSchemaAsync(string connectionString)
    {
        await using (var probe = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, new ScopedWriteAuthorization()))
        {
            if ((await probe.Database.GetAppliedMigrationsAsync()).Contains(PaperPersistenceMigration.RealReadiness1Id, StringComparer.Ordinal))
            {
                return new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;
            }
        }

        return new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).ReplaceService<IModelCustomizer, Pre19ModelCustomizer>().Options;
    }

    private sealed class Pre19ModelCustomizer(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<PaperOrderRecord>().Ignore(o => o.StrategyId);
            modelBuilder.Entity<RiskAssessmentRecord>().Ignore(r => r.StrategyId);
            modelBuilder.Ignore<PaperInstrumentRecord>();
        }
    }

    public static async Task SaveV1Async(string connectionString, PaperAccount account)
    {
        var s = account.Snapshot();
        var records = account.Records();
        var authorization = new ScopedWriteAuthorization();

        await using var db = new AppDbContext(await OptionsAtSchemaAsync(connectionString), authorization);
        using var window = authorization.Authorize(SeamTestDecisions.ExecuteDecision(DateTime.SpecifyKind(new DateTime(2026, 11, 22), DateTimeKind.Utc)));

        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();

        long baseSequence = 0;
        long baseLedger = 0;

        await using (var read = new NpgsqlCommand("SELECT sequence, ledger_entry_count FROM paper_accounts WHERE account_id = @a", connection, (NpgsqlTransaction)transaction.GetDbTransaction()))
        {
            read.Parameters.AddWithValue("a", s.AccountId);
            await using var reader = await read.ExecuteReaderAsync();

            if (await reader.ReadAsync())
            {
                baseSequence = reader.GetInt64(0);
                baseLedger = reader.GetInt32(1);
            }
        }

        var sql = baseSequence == 0 && baseLedger == 0
            ? "INSERT INTO paper_accounts (account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, state_digest, audit_digest) VALUES (@a, @c, @st, @rr, @seq, @lc, @sd, @ad)"
            : "UPDATE paper_accounts SET state = @st, reconciliation_required = @rr, sequence = @seq, ledger_entry_count = @lc, state_digest = @sd, audit_digest = @ad WHERE account_id = @a AND sequence = @base";

        await using (var write = new NpgsqlCommand(sql, connection, (NpgsqlTransaction)transaction.GetDbTransaction()))
        {
            write.Parameters.AddWithValue("a", s.AccountId);
            write.Parameters.AddWithValue("c", s.Currency.Code);
            write.Parameters.AddWithValue("st", s.State.ToString());
            write.Parameters.AddWithValue("rr", s.ReconciliationRequired);
            write.Parameters.AddWithValue("seq", s.Sequence);
            write.Parameters.AddWithValue("lc", s.Ledger.Count);
            write.Parameters.AddWithValue("sd", s.StateDigest);
            write.Parameters.AddWithValue("ad", s.AuditDigest);
            write.Parameters.AddWithValue("base", baseSequence);

            if (await write.ExecuteNonQueryAsync() != 1)
            {
                throw new InvalidOperationException("the @1 header did not advance");
            }
        }

        PaperRecordMapping.StageRecords(db, records, baseSequence, baseLedger);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }
}
