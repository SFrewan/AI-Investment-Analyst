using System.Text;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-ROLLOUT-1 §13-§15: the paper_runtime privilege matrix is what the shipping code issues - measured, not inferred
/// from table names - and it is enough for that code and no more.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperRuntimePrivilegeDerivationTests : IAsyncLifetime
{
    // PAPER-HARDENING-1B: the shipping code at the newest migration (18) is measured against policy 3. Policy 2 (17) and policy 1
    // (16, the grants deployed on ai_investment_paper today) stay the records of their stages.
    // PAPER-REAL-READINESS-1: at migration 19 the shipping code is measured against policy 4.
    // PAPER-REAL-READINESS-DEPLOY-PLAN-1: at migration 20, policy 5.
    private const string Policy = "declarations/deployment/paper-reference-data-1-runtime-privileges.json";

    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PaperRuntimePrivilegeDerivationTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    internal static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    internal static string PolicyJson() => File.ReadAllText(Path.Combine(Root(), Policy), Encoding.UTF8);

    [SkippableFact]
    public async Task The_declared_runtime_privileges_equal_exactly_what_the_shipping_paper_code_issues()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var commands = await PaperRuntimeWorkload.RunAsync(_fixture.ConnectionString!);
        var derived = PaperRuntimeWorkload.Derive(commands);
        var declared = PaperRuntimeWorkload.Declared(PolicyJson());

        _output.WriteLine("derived:\n" + PaperRuntimeWorkload.Describe(derived));

        // No DELETE anywhere, and no UPDATE of an append-only table.
        Assert.DoesNotContain(derived, u => u.Value.Delete);

        foreach (var appendOnly in new[] { "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items", "paper_reconciliations", "ledger_entries", "position_events", "risk_assessments", "risk_limit_results", "paper_account_snapshots", "paper_account_digest_transitions" })
        {
            Assert.True(!derived.TryGetValue(appendOnly, out var use) || use.UpdateColumns.Count == 0, appendOnly + " was updated");
        }

        Assert.Equal(PaperRuntimeWorkload.Describe(declared), PaperRuntimeWorkload.Describe(derived));
    }

    [Fact]
    public void The_declaration_lists_every_table_once_and_grants_nothing_beyond_select_insert_and_column_update()
    {
        using var document = System.Text.Json.JsonDocument.Parse(PolicyJson());
        var root = document.RootElement;
        var tables = root.GetProperty("Tables").EnumerateArray().Select(t => t.GetProperty("Table").GetString()!).ToList();

        Assert.Equal("paper_runtime", root.GetProperty("Role").GetString());
        // PAPER-REAL-READINESS-1: migration 19 adds paper_instruments.
        // PAPER-REAL-READINESS-DEPLOY-PLAN-1: migration 20 adds paper_reference_snapshots and paper_security_reference_versions.
        Assert.Equal(47, tables.Count);
        Assert.Equal(tables.Count, tables.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(root.GetProperty("Sequences").EnumerateArray());
        Assert.Equal(["USAGE"], root.GetProperty("SchemaPrivileges").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("none", root.GetProperty("Secrets").GetString());

        foreach (var t in root.GetProperty("Tables").EnumerateArray())
        {
            Assert.Equal(["Table", "Select", "Insert", "UpdateColumns", "Reason"], t.EnumerateObject().Select(p => p.Name));
            Assert.False(string.IsNullOrWhiteSpace(t.GetProperty("Reason").GetString()));
        }

        // Append-only tables carry no UPDATE column.
        foreach (var appendOnly in root.GetProperty("AppendOnlyTables").EnumerateArray().Select(a => a.GetString()))
        {
            Assert.Empty(root.GetProperty("Tables").EnumerateArray().Single(t => t.GetProperty("Table").GetString() == appendOnly).GetProperty("UpdateColumns").EnumerateArray());
        }
    }
}

/// <summary>
/// PAPER-ROLLOUT-1 §18 / CASE B: the same workload, as paper_runtime with exactly the declared grants, on a disposable
/// database on the paper cluster (scripts/rollout-paper-environment.ps1 -Step RuntimeRehearsal creates it, sets
/// <c>AIINV_PAPER_RUNTIME_REHEARSAL_DB</c> for this child process only, and drops it). Never ai_investment_paper.
/// </summary>
public sealed class PaperRuntimePrivilegeRehearsalTests
{
    private static readonly string? Target = Environment.GetEnvironmentVariable("AIINV_PAPER_RUNTIME_REHEARSAL_DB");

    [SkippableFact]
    public async Task The_least_privilege_runtime_role_supports_the_whole_shipping_workload_and_nothing_destructive()
    {
        Skip.If(string.IsNullOrWhiteSpace(Target), "AIINV_PAPER_RUNTIME_REHEARSAL_DB is not set (scripts/rollout-paper-environment.ps1 -Step RuntimeRehearsal)");

        var c = new NpgsqlConnectionStringBuilder(Target);
        Assert.Equal("paper_runtime", c.Username);
        Assert.Equal(5433, c.Port);
        Assert.Matches("^ai_investment_penv1_[0-9a-f]{12}_disposable$", c.Database);

        // Every save, reload, append and read succeeds under the declared grants.
        // PAPER-HARDENING-1B: the operator setup (an @1 account and its transition) runs as the operator role, never as paper_runtime.
        var commands = await PaperRuntimeWorkload.RunAsync(Target!, Environment.GetEnvironmentVariable("AIINV_PAPER_OPERATOR_REHEARSAL_DB") ?? throw new InvalidOperationException("AIINV_PAPER_OPERATOR_REHEARSAL_DB is not set"));
        Assert.NotEmpty(commands);

        await using var connection = new NpgsqlConnection(Target);
        await connection.OpenAsync();

        async Task<bool> Refused(string sql)
        {
            await using var transaction = await connection.BeginTransactionAsync();

            try
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                await command.ExecuteNonQueryAsync();

                return false;
            }
            catch (PostgresException e) when (e.SqlState == "42501")
            {
                return true;
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }

        Assert.True(await Refused("DELETE FROM paper_fills"));
        Assert.True(await Refused("TRUNCATE paper_audit_entries"));
        Assert.True(await Refused("UPDATE paper_fills SET quantity = quantity"));
        Assert.True(await Refused("UPDATE paper_order_transitions SET reason = reason"));
        Assert.True(await Refused("UPDATE ledger_entries SET paper_ordinal = paper_ordinal"));
        Assert.True(await Refused("UPDATE position_events SET sequence = sequence"));
        Assert.True(await Refused("UPDATE risk_assessments SET decision = decision"));
        Assert.True(await Refused("UPDATE paper_accounts SET currency = currency"));
        Assert.True(await Refused("UPDATE paper_orders SET quantity = quantity"));
        Assert.True(await Refused("INSERT INTO \"__EFMigrationsHistory\" VALUES ('probe', '0')"));
        Assert.True(await Refused("SELECT count(*) FROM observations"));
        Assert.True(await Refused("SELECT count(*) FROM securities"));
        Assert.True(await Refused("CREATE TABLE paper_probe (x int)"));
        Assert.True(await Refused("ALTER TABLE paper_accounts ADD COLUMN probe int"));
        Assert.True(await Refused("DROP TABLE paper_fills"));

        // PAPER-HARDENING-1B: the @1 evidence, the digest version, the anchors and snapshot deletion are beyond paper_runtime.
        Assert.True(await Refused("UPDATE paper_accounts SET state_digest = state_digest"));
        Assert.True(await Refused("UPDATE paper_accounts SET audit_digest = audit_digest"));
        Assert.True(await Refused("UPDATE paper_accounts SET digest_version = digest_version"));
        Assert.True(await Refused("INSERT INTO paper_account_digest_transitions SELECT * FROM paper_account_digest_transitions"));
        Assert.True(await Refused("UPDATE paper_account_digest_transitions SET operator_reference = operator_reference"));
        Assert.True(await Refused("DELETE FROM paper_account_snapshots"));
        Assert.True(await Refused("UPDATE paper_account_snapshots SET kind = kind"));

        // The approved column UPDATEs succeed (rolled back).
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var command = new NpgsqlCommand(
                "UPDATE paper_accounts SET state = state, reconciliation_required = reconciliation_required, sequence = sequence, ledger_entry_count = ledger_entry_count, " +
                "history_head = history_head, ledger_head = ledger_head, digest_v2_commitment = digest_v2_commitment, state_digest_v2 = state_digest_v2, last_snapshot_sequence = last_snapshot_sequence; " +
                "UPDATE paper_orders SET state = state, filled_quantity = filled_quantity, remaining_quantity = remaining_quantity, needs_reconciliation = needs_reconciliation, last_transition_sequence = last_transition_sequence", connection, transaction);
            Assert.True(await command.ExecuteNonQueryAsync() > 0);
            await transaction.RollbackAsync();
        }
    }
}
