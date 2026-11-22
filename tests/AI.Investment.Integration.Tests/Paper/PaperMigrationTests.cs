using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// A throwaway database for one migration test: created with a name that can only be a disposable one, and dropped
/// afterwards. It refuses any other name - in particular the evidence database - before it connects to anything.
/// </summary>
internal sealed class DisposableDatabase : IAsyncDisposable
{
    private readonly string _maintenance;

    private DisposableDatabase(string maintenance, string connectionString, string name)
    {
        _maintenance = maintenance;
        ConnectionString = connectionString;
        Name = name;
    }

    public string ConnectionString { get; }

    public string Name { get; }

    /// <summary>A: only names this helper mints are acceptable targets. Throws for anything else, including ai_investment.</summary>
    public static void EnsureDisposable(string database)
    {
        if (!PaperDeploymentPreflight.IsDisposableName(database ?? string.Empty))
        {
            throw new InvalidOperationException($"REFUSED: '{database}' is not a disposable PAPER-PERSISTENCE-1 test database. Migrations are never applied to it from a test.");
        }
    }

    public static async Task<DisposableDatabase> CreateAsync(string baseConnectionString, string prefix = "pp1")
    {
        var name = "ai_investment_" + prefix + "_" + Guid.NewGuid().ToString("N")[..12] + "_disposable";

        EnsureDisposable(name);

        var target = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = name, Pooling = false }.ConnectionString;

        await using (var connection = new NpgsqlConnection(baseConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await create.ExecuteNonQueryAsync();
        }

        return new DisposableDatabase(baseConnectionString, target, name);
    }

    public AppDbContext Context() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).Options, new NeverAuthorized());

    public async Task MigrateToAsync(string? migration)
    {
        await using var context = Context();
        await context.GetService<IMigrator>().MigrateAsync(migration);
    }

    public async Task<IReadOnlyList<string>> AppliedAsync()
    {
        await using var context = Context();

        return [.. await context.Database.GetAppliedMigrationsAsync()];
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteScalarAsync();
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        EnsureDisposable(Name);

        await using var connection = new NpgsqlConnection(_maintenance);
        await connection.OpenAsync();
        // On Windows, DROP DATABASE waits for an immediate checkpoint, which first waits for any checkpoint already running.
        // Under full-suite load a scheduled checkpoint syncing thousands of files took 36 s, and the default 30 s client
        // timeout cancelled the drop (PAPER-HARDENING-1A, reproduced from the server log). Bounded, not unbounded: a drop
        // genuinely stuck for five minutes still fails.
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", connection) { CommandTimeout = 300 };
        await drop.ExecuteNonQueryAsync();
    }

    private sealed class NeverAuthorized : IWriteAuthorization
    {
        public bool IsAuthorized => false;

        public Guid? AuthorizingDecisionId => null;

        public IDisposable Authorize(PolicyDecision decision) => throw new NotSupportedException("Schema tests write by SQL only.");
    }
}

/// <summary>
/// PAPER-PERSISTENCE-1 migration governance against disposable databases: from zero, upgrade from 15, the legacy-identity
/// refusal, and the rollback guard. Never against ai_investment (failure injection A).
/// </summary>
public sealed class PaperMigrationTests
{
    private const string Fifteen = "20260918135130_DOM5BCorporateActionSecurityFk";

    private static readonly string? Base = Environment.GetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable);

    private static readonly string[] NewTables =
    [
        "paper_accounts", "paper_audit_entries", "paper_fills", "paper_order_transitions", "paper_orders", "paper_reconciliation_items",
        "risk_assessments", "risk_limit_results",
    ];

    private static async Task<long> TablesAsync(DisposableDatabase db) => Convert.ToInt64(
        await db.ScalarAsync("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE'"), CultureInfo.InvariantCulture);

    private static async Task<bool> ColumnAsync(DisposableDatabase db, string table, string column) => Convert.ToInt64(
        await db.ScalarAsync($"SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = '{table}' AND column_name = '{column}'"),
        CultureInfo.InvariantCulture) == 1;

    /// <summary>A: the disposable helper, and the shared fixture, refuse the evidence database by name, before connecting.</summary>
    [Fact]
    public void A_no_migration_test_can_target_the_evidence_database()
    {
        Assert.Throws<InvalidOperationException>(() => DisposableDatabase.EnsureDisposable("ai_investment"));
        Assert.Throws<InvalidOperationException>(() => DisposableDatabase.EnsureDisposable("ai_investment_tests"));
        Assert.Throws<InvalidOperationException>(() => DisposableDatabase.EnsureDisposable("ai_investment_pp1_0123456789ab_disposable;drop"));
        DisposableDatabase.EnsureDisposable("ai_investment_pp1_0123456789ab_disposable");
        Assert.Equal("20261103075910_PaperPersistence1", PaperPersistenceMigration.Id);
    }

    [SkippableFact]
    public async Task A_fresh_database_migrates_from_zero_to_sixteen()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        // Migration 16's own semantics, exactly: zero to sixteen (PAPER-HARDENING-1A's 17 is tested on its own).
        await using var db = await DisposableDatabase.CreateAsync(Base!);
        await db.MigrateToAsync(PaperPersistenceMigration.Id);

        var applied = await db.AppliedAsync();

        Assert.Equal(16, applied.Count);
        Assert.Equal(PaperPersistenceMigration.Id, applied[^1]);
        Assert.Equal(41, await TablesAsync(db));

        foreach (var table in NewTables)
        {
            Assert.Equal(0L, Convert.ToInt64(await db.ScalarAsync($"SELECT count(*) FROM {table}"), CultureInfo.InvariantCulture));
        }

        Assert.True(await ColumnAsync(db, "position_events", "security_id"));
        Assert.True(await ColumnAsync(db, "position_events", "sequence"));
        Assert.True(await ColumnAsync(db, "position_events", "paper_account_id"));
        Assert.True(await ColumnAsync(db, "ledger_entries", "paper_account_id"));
        Assert.True(await ColumnAsync(db, "ledger_entries", "paper_ordinal"));
        Assert.True(await ColumnAsync(db, "paper_fills", "reference_price"));
        Assert.False(await ColumnAsync(db, "paper_orders", "eligible"));

        foreach (var constraint in new[] { "ck_position_events_paper_identity", "ck_ledger_entries_paper_scope", "ck_paper_fills_reference_price_positive", "ck_paper_orders_execution_mode_paper" })
        {
            Assert.Equal(1L, Convert.ToInt64(await db.ScalarAsync($"SELECT count(*) FROM pg_constraint WHERE conname = '{constraint}'"), CultureInfo.InvariantCulture));
        }

        foreach (var index in new[] { "ux_paper_orders_account_idempotency_key", "ux_paper_fills_order_fill_number", "ux_position_events_paper_account_sequence", "ux_ledger_entries_paper_account_ordinal" })
        {
            Assert.Equal(1L, Convert.ToInt64(await db.ScalarAsync($"SELECT count(*) FROM pg_indexes WHERE indexname = '{index}'"), CultureInfo.InvariantCulture));
        }
    }

    /// <summary>§27: data at 15 survives the upgrade, nothing is inferred, and the new structures are empty.</summary>
    [SkippableFact]
    public async Task An_upgrade_from_fifteen_preserves_existing_rows_and_infers_nothing()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var db = await DisposableDatabase.CreateAsync(Base!);
        await db.MigrateToAsync(Fifteen);

        Assert.Equal(15, (await db.AppliedAsync()).Count);
        Assert.Equal(33, await TablesAsync(db));

        // Representative compatible data: an opportunity-path ledger entry and a kill-switch flag.
        await db.ExecuteAsync(
            "INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description, opportunity_id, execution_id) " +
            "VALUES ('7a7a7a7a-0000-4000-8000-000000000001', 'cash', 'Asset', 'contributed-capital', 'Equity', 1000.0000, 'USD', '2026-09-01T00:00:00Z', 'pre-existing funding', NULL, NULL)");

        await db.MigrateToAsync(PaperPersistenceMigration.Id);

        Assert.Equal(16, (await db.AppliedAsync()).Count);
        Assert.Equal(41, await TablesAsync(db));
        Assert.Equal("pre-existing funding", await db.ScalarAsync("SELECT description FROM ledger_entries WHERE id = '7a7a7a7a-0000-4000-8000-000000000001'"));
        Assert.Equal(1000.0000m, await db.ScalarAsync("SELECT amount FROM ledger_entries WHERE id = '7a7a7a7a-0000-4000-8000-000000000001'"));
        Assert.Equal(1L, Convert.ToInt64(await db.ScalarAsync("SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NULL AND paper_ordinal IS NULL"), CultureInfo.InvariantCulture));

        foreach (var table in NewTables)
        {
            Assert.Equal(0L, Convert.ToInt64(await db.ScalarAsync($"SELECT count(*) FROM {table}"), CultureInfo.InvariantCulture));
        }
    }

    /// <summary>§28 / B / C: an existing position event refuses the upgrade; nothing is mapped and the database stays at 15.</summary>
    [SkippableFact]
    public async Task B_an_existing_position_event_refuses_the_upgrade_with_legacy_identity_required()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var db = await DisposableDatabase.CreateAsync(Base!);
        await db.MigrateToAsync(Fifteen);

        await db.ExecuteAsync(
            "INSERT INTO position_events (id, instrument, change, quantity, price, price_currency, fees, fees_currency, venue_reference, opportunity_id, occurred_at_utc) " +
            "VALUES ('7a7a7a7a-0000-4000-8000-000000000002', 'AAPL.US', 'Acquired', 10, 100.0000, 'USD', 0, 'USD', 'legacy-venue-ref', '7a7a7a7a-0000-4000-8000-0000000000ff', '2026-09-01T00:00:00Z')");

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => db.MigrateToAsync(null));

        Assert.Contains("LegacyPositionIdentityMigrationRequired", refusal.MessageText, StringComparison.Ordinal);
        Assert.Equal(15, (await db.AppliedAsync()).Count);
        Assert.False(await ColumnAsync(db, "position_events", "security_id"));
        Assert.Equal("AAPL.US", await db.ScalarAsync("SELECT instrument FROM position_events"));
        Assert.Equal(33, await TablesAsync(db));
    }

    /// <summary>Reversible where semantics permit: an empty schema rolls back to 15; one holding paper records refuses.</summary>
    [SkippableFact]
    public async Task The_migration_rolls_back_cleanly_when_empty_and_refuses_when_it_would_discard_paper_records()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");

        await using var db = await DisposableDatabase.CreateAsync(Base!);
        await db.MigrateToAsync(null);
        await db.MigrateToAsync(Fifteen);

        Assert.Equal(15, (await db.AppliedAsync()).Count);
        Assert.Equal(33, await TablesAsync(db));
        Assert.False(await ColumnAsync(db, "ledger_entries", "paper_account_id"));

        await db.MigrateToAsync(null);
        await db.ExecuteAsync(
            "INSERT INTO paper_accounts (account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, state_digest, audit_digest) " +
            "VALUES ('pp1-rollback', 'USD', 'Normal', false, 0, 0, 'x', 'y')");

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => db.MigrateToAsync(Fifteen));

        Assert.Contains("PaperPersistenceRollbackRefused", refusal.MessageText, StringComparison.Ordinal);
        Assert.Equal(16, (await db.AppliedAsync()).Count);
    }
}
