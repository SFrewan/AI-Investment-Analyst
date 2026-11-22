using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1A §15-§19 at the DATABASE, as the real paper_runtime role, on a disposable migration-17 copy of the paper
/// cluster with policy-2 grants. Gated: AIINV_PAPER_MARKER_DB (paper_runtime) and AIINV_PAPER_MARKER_OWNER_DB (paper_migrator)
/// on the same disposable database - scripts/rollout-paper-environment.ps1 -Step Rehearse17 sets both. Every probe runs in a
/// transaction that is rolled back; nothing remains.
/// </summary>
public sealed class PaperMarkerGuardTests
{
    private const string Guard = "paper_marker_guard";

    private static readonly string? Runtime = Environment.GetEnvironmentVariable("AIINV_PAPER_MARKER_DB");
    private static readonly string? Owner = Environment.GetEnvironmentVariable("AIINV_PAPER_MARKER_OWNER_DB");

    private readonly ITestOutputHelper _output;

    public PaperMarkerGuardTests(ITestOutputHelper output) => _output = output;

    private const string Account = "marker-probe";

    private const string Ledger = "INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description, opportunity_id, execution_id";

    private const string Position = "INSERT INTO position_events (id, instrument, change, quantity, price, price_currency, fees, fees_currency, venue_reference, opportunity_id, occurred_at_utc";

    private static string Values(string guid) => $"VALUES ('{guid}', 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', '2026-11-22T00:00:00Z', 'probe', NULL, NULL";

    private static string PositionValues(string guid) => $"VALUES ('{guid}', 'CPA', 'Acquired', 1, 100.0000, 'USD', 0, 'USD', 'probe-{guid[..8]}', '7a7a7a7a-0000-4000-8000-0000000000ff', '2026-11-22T00:00:00Z'";

    /// <summary>A probe: runs <paramref name="sql"/> in a rolled-back transaction (with the probe account present) and returns its SQLSTATE and constraint, or OK.</summary>
    private static async Task<(string State, string? Constraint, string Message)> ProbeAsync(string connection, string sql, bool prepared = false, Func<NpgsqlConnection, Task>? body = null)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var transaction = await c.BeginTransactionAsync();

        try
        {
            await using (var account = new NpgsqlCommand(
                $"INSERT INTO paper_accounts (account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, state_digest, audit_digest) VALUES ('{Account}', 'USD', 'Normal', false, 0, 0, repeat('0', 64), repeat('0', 64))", c, transaction))
            {
                await account.ExecuteNonQueryAsync();
            }

            if (body is not null)
            {
                await body(c);
            }
            else
            {
                await using var command = new NpgsqlCommand(sql, c, transaction);

                if (prepared)
                {
                    await command.PrepareAsync();
                }

                await command.ExecuteNonQueryAsync();
            }

            return ("OK", null, string.Empty);
        }
        catch (PostgresException e)
        {
            return (e.SqlState, e.ConstraintName, e.MessageText);
        }
        finally
        {
            // Every probe is rolled back: nothing it wrote - not even the probe account - remains.
            try
            {
                await transaction.RollbackAsync();
            }
            catch (InvalidOperationException)
            {
                // the connection already ended the transaction
            }
        }
    }

    public static TheoryData<string, string> UnmarkedInserts() => new()
    {
        { "ledger: paper_account_id omitted", Ledger + ") " + Values("7a7a7a7a-0000-4000-8000-000000000101") + ")" },
        { "ledger: explicit NULL marker", Ledger + ", paper_account_id, paper_ordinal) " + Values("7a7a7a7a-0000-4000-8000-000000000102") + ", NULL, NULL)" },
        { "ledger: account without ordinal", Ledger + ", paper_account_id) " + Values("7a7a7a7a-0000-4000-8000-000000000103") + $", '{Account}')" },
        { "ledger: alternate column order", "INSERT INTO ledger_entries (description, amount, id, currency, debit_account, debit_account_kind, credit_account, credit_account_kind, occurred_at_utc) VALUES ('probe', 1.0000, '7a7a7a7a-0000-4000-8000-000000000104', 'USD', 'cash', 'Asset', 'contributed-capital', 'Equity', '2026-11-22T00:00:00Z')" },
        { "ledger: INSERT ... SELECT", "INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description) SELECT '7a7a7a7a-0000-4000-8000-000000000105', 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', now(), 'probe' FROM (VALUES (1)) v" },
        { "ledger: multi-row, one unmarked", Ledger + ", paper_account_id, paper_ordinal) " + Values("7a7a7a7a-0000-4000-8000-000000000106") + $", '{Account}', 900001), ('7a7a7a7a-0000-4000-8000-000000000107', 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', '2026-11-22T00:00:00Z', 'probe', NULL, NULL, NULL, NULL)" },
        { "ledger: writable CTE", "WITH x AS (INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description) VALUES ('7a7a7a7a-0000-4000-8000-000000000108', 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', now(), 'probe') RETURNING id) SELECT count(*) FROM x" },
        { "position: no marker at all", Position + ") " + PositionValues("7a7a7a7a-0000-4000-8000-000000000201") + ")" },
        { "position: security_id missing", Position + ", paper_account_id, sequence) " + PositionValues("7a7a7a7a-0000-4000-8000-000000000202") + $", '{Account}', 900001)" },
        { "position: sequence missing", Position + ", paper_account_id, security_id) " + PositionValues("7a7a7a7a-0000-4000-8000-000000000203") + $", '{Account}', 'c0a7ed00-0000-0000-0000-000000000001')" },
        { "position: paper_account_id NULL", Position + ", paper_account_id, security_id, sequence) " + PositionValues("7a7a7a7a-0000-4000-8000-000000000204") + ", NULL, 'c0a7ed00-0000-0000-0000-000000000001', 900001)" },
    };

    [SkippableTheory]
    [MemberData(nameof(UnmarkedInserts))]
    public async Task Paper_runtime_cannot_insert_an_unmarked_shared_row_in_any_sql_shape(string shape, string sql)
    {
        Skip.If(string.IsNullOrWhiteSpace(Runtime), "AIINV_PAPER_MARKER_DB is not set (scripts/rollout-paper-environment.ps1 -Step Rehearse17)");
        Assert.Equal("paper_runtime", new NpgsqlConnectionStringBuilder(Runtime).Username);

        foreach (var prepared in new[] { false, true })
        {
            var (state, constraint, message) = await ProbeAsync(Runtime!, sql, prepared);
            _output.WriteLine($"{shape} (prepared={prepared}): {state} {constraint} {message}");

            Assert.Equal((PostgresErrorCodes.CheckViolation, Guard), (state, constraint));
            Assert.StartsWith("PaperMarkerRequired", message, StringComparison.Ordinal);
        }
    }

    [SkippableFact]
    public async Task Paper_runtime_cannot_copy_in_an_unmarked_row_and_correctly_marked_rows_are_allowed()
    {
        Skip.If(string.IsNullOrWhiteSpace(Runtime), "AIINV_PAPER_MARKER_DB is not set");

        var copy = await ProbeAsync(Runtime!, string.Empty, body: async c =>
        {
            await using var writer = await c.BeginTextImportAsync("COPY ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description) FROM STDIN");
            await writer.WriteLineAsync("7a7a7a7a-0000-4000-8000-000000000301\tcash\tAsset\tcontributed-capital\tEquity\t1.0000\tUSD\t2026-11-22T00:00:00Z\tprobe");
        });
        _output.WriteLine($"COPY: {copy.State} {copy.Constraint}");
        Assert.Equal((PostgresErrorCodes.CheckViolation, Guard), (copy.State, copy.Constraint));

        var ledger = await ProbeAsync(Runtime!, Ledger + ", paper_account_id, paper_ordinal) " + Values("7a7a7a7a-0000-4000-8000-000000000302") + $", '{Account}', 900002)");
        var position = await ProbeAsync(Runtime!, Position + ", paper_account_id, security_id, sequence) " + PositionValues("7a7a7a7a-0000-4000-8000-000000000303") + $", '{Account}', 'c0a7ed00-0000-0000-0000-000000000001', 900003)");
        _output.WriteLine($"marked ledger: {ledger.State} {ledger.Message}; marked position: {position.State} {position.Message}");
        Assert.Equal("OK", ledger.State);
        Assert.Equal("OK", position.State);

        // UPDATE is no route around it: paper_runtime holds no UPDATE on either shared table.
        var update = await ProbeAsync(Runtime!, "UPDATE ledger_entries SET paper_account_id = NULL WHERE paper_account_id IS NOT NULL");
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, update.State);
    }

    [SkippableFact]
    public async Task The_guard_is_role_scoped_another_writer_is_unaffected()
    {
        Skip.If(string.IsNullOrWhiteSpace(Owner), "AIINV_PAPER_MARKER_OWNER_DB is not set");
        Assert.Equal("paper_migrator", new NpgsqlConnectionStringBuilder(Owner).Username);

        var ledger = await ProbeAsync(Owner!, Ledger + ") " + Values("7a7a7a7a-0000-4000-8000-000000000401") + ")");
        var position = await ProbeAsync(Owner!, Position + ") " + PositionValues("7a7a7a7a-0000-4000-8000-000000000402") + ")");
        _output.WriteLine($"paper_migrator unmarked ledger: {ledger.State} {ledger.Message}; unmarked position: {position.State} {position.Message}");

        // paper_migrator is not paper_runtime: the guard lets the platform's own unmarked rows through, as before migration 17.
        Assert.Equal("OK", ledger.State);
        Assert.Equal("OK", position.State);
    }

    public static TheoryData<string, string> DisablingAttempts() => new()
    {
        { "disable the ledger trigger", "ALTER TABLE ledger_entries DISABLE TRIGGER trg_ledger_entries_paper_marker_guard" },
        { "disable all position triggers", "ALTER TABLE position_events DISABLE TRIGGER ALL" },
        { "drop the trigger", "DROP TRIGGER trg_ledger_entries_paper_marker_guard ON ledger_entries" },
        { "drop the function", "DROP FUNCTION paper_ledger_marker_guard() CASCADE" },
        { "replace the function", "CREATE OR REPLACE FUNCTION paper_ledger_marker_guard() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$" },
        { "shadow it in a temporary schema", "CREATE FUNCTION pg_temp.paper_ledger_marker_guard() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$" },
        { "replica mode skips triggers", "SET session_replication_role = replica" },
        { "become the owner role", "SET ROLE paper_migrator" },
        { "become the owner session", "SET SESSION AUTHORIZATION paper_migrator" },
        { "take ownership", "ALTER TABLE ledger_entries OWNER TO paper_runtime" },
        { "become superuser", "ALTER ROLE paper_runtime SUPERUSER" },
    };

    [SkippableTheory]
    [MemberData(nameof(DisablingAttempts))]
    public async Task Paper_runtime_cannot_disable_alter_or_escape_the_guard(string attempt, string sql)
    {
        Skip.If(string.IsNullOrWhiteSpace(Runtime), "AIINV_PAPER_MARKER_DB is not set");

        var (state, _, message) = await ProbeAsync(Runtime!, sql);
        _output.WriteLine($"{attempt}: {state} {message}");

        Assert.NotEqual("OK", state);
        Assert.Contains(state, new[] { PostgresErrorCodes.InsufficientPrivilege, PostgresErrorCodes.CantChangeRuntimeParam, "42501" });
    }

    [SkippableFact]
    public async Task Paper_runtime_holds_no_attribute_membership_or_trigger_privilege()
    {
        Skip.If(string.IsNullOrWhiteSpace(Runtime), "AIINV_PAPER_MARKER_DB is not set");

        await using var c = new NpgsqlConnection(Runtime);
        await c.OpenAsync();

        // A non-owner GRANT is not an error in PostgreSQL - it warns "no privileges were granted". Attempt it; nothing may change.
        await using (var grant = new NpgsqlCommand("GRANT TRIGGER ON ledger_entries, position_events TO paper_runtime", c))
        {
            await grant.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(
            "SELECT r.rolsuper, r.rolcreaterole, r.rolcreatedb, r.rolbypassrls, r.rolreplication, " +
            "(SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid), " +
            "has_table_privilege('paper_runtime', 'ledger_entries', 'TRIGGER') OR has_table_privilege('paper_runtime', 'position_events', 'TRIGGER'), " +
            "pg_has_role('paper_runtime', (SELECT tableowner FROM pg_tables WHERE tablename = 'ledger_entries'), 'MEMBER'), " +
            "(SELECT count(*) FROM pg_trigger WHERE tgname IN ('trg_ledger_entries_paper_marker_guard', 'trg_position_events_paper_marker_guard') AND tgenabled = 'O'), " +
            "session_user, current_user FROM pg_roles r WHERE r.rolname = 'paper_runtime'", c);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());

        Assert.False(reader.GetBoolean(0) || reader.GetBoolean(1) || reader.GetBoolean(2) || reader.GetBoolean(3) || reader.GetBoolean(4));
        Assert.Equal(0L, reader.GetInt64(5));
        Assert.False(reader.GetBoolean(6));
        Assert.False(reader.GetBoolean(7));
        Assert.Equal(2L, reader.GetInt64(8));
        Assert.Equal(("paper_runtime", "paper_runtime"), (reader.GetString(9), reader.GetString(10)));
    }
}
