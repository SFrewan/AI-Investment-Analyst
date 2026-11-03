using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Persistence.Paper;
using Npgsql;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-DEPLOY-REVIEW-1: PostgreSQL backup and restore for rehearsals, through pg_dump / pg_restore.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Never Production.</strong> A dump source may be a disposable clone or a *_tests database, never
/// ai_investment - Production backups have their own governed door (scripts/backup-production.ps1) and its own token,
/// which this stage does not hold. A restore target must be a disposable clone. Both are checked by name before any
/// process starts.
/// </para>
/// <para>
/// <strong>No credential on a command line.</strong> The password travels in the child process's PGPASSWORD only; the
/// arguments carry host, port, user and database. Nothing here prints any of them.
/// </para>
/// </remarks>
internal static class PgTools
{
    public static string Bin => Environment.GetEnvironmentVariable("AIINV_PG_BIN") is { Length: > 0 } bin ? bin : @"C:\Program Files\PostgreSQL\16\bin";

    public static bool Available => File.Exists(Path.Combine(Bin, "pg_dump.exe")) && File.Exists(Path.Combine(Bin, "pg_restore.exe"));

    /// <summary>A: refuses ai_investment as a dump source, and anything that is neither a disposable clone nor a *_tests database.</summary>
    public static void EnsureRehearsalSource(string database)
    {
        if (string.Equals(database, PaperDeploymentPreflight.ProductionDatabaseName, StringComparison.Ordinal)
            || !(PaperDeploymentPreflight.IsDisposableName(database) || database.EndsWith("_tests", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"REFUSED: '{database}' is not a rehearsal source. Production is backed up only through its own governed door.");
        }
    }

    /// <summary>Dumps schema, data and migration history in custom format; returns the artifact's SHA-256.</summary>
    public static async Task<string> DumpAsync(string connectionString, string file)
    {
        var c = new NpgsqlConnectionStringBuilder(connectionString);

        EnsureRehearsalSource(c.Database!);

        await RunAsync("pg_dump.exe", c, ["--format=custom", "--no-owner", "--no-privileges", "--file", file, "--dbname", c.Database!]);

        await using var stream = File.OpenRead(file);

        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    public static async Task RestoreAsync(string connectionString, string file)
    {
        var c = new NpgsqlConnectionStringBuilder(connectionString);

        DisposableDatabase.EnsureDisposable(c.Database!);

        await RunAsync("pg_restore.exe", c, ["--no-owner", "--no-privileges", "--exit-on-error", "--dbname", c.Database!, file]);
    }

    private static async Task RunAsync(string tool, NpgsqlConnectionStringBuilder c, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Bin, tool))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };

        foreach (var argument in new[] { "--host", c.Host!, "--port", c.Port.ToString(CultureInfo.InvariantCulture), "--username", c.Username! }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["PGPASSWORD"] = c.Password;
        start.Environment["PGCONNECT_TIMEOUT"] = "10";

        using var process = Process.Start(start) ?? throw new InvalidOperationException(tool + " did not start");
        var stderr = process.StandardError.ReadToEndAsync();
        _ = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{tool} exited {process.ExitCode}: {(await stderr).Replace(c.Password ?? "\u0000", "***", StringComparison.Ordinal)}");
        }
    }
}

/// <summary>Per-table row counts and order-independent content fingerprints over a fixed column list.</summary>
internal static class TableFingerprint
{
    /// <summary>Every base table's columns in ordinal order, as the database holds them now.</summary>
    public static async Task<Dictionary<string, string[]>> ColumnsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT c.table_name, c.column_name FROM information_schema.columns c JOIN information_schema.tables t ON t.table_name = c.table_name AND t.table_schema = c.table_schema " +
            "WHERE c.table_schema = 'public' AND t.table_type = 'BASE TABLE' ORDER BY c.table_name, c.ordinal_position", connection);
        await using var reader = await command.ExecuteReaderAsync();

        var columns = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        while (await reader.ReadAsync())
        {
            var table = reader.GetString(0);

            if (!columns.TryGetValue(table, out var list))
            {
                columns[table] = list = [];
            }

            list.Add(reader.GetString(1));
        }

        return columns.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>(rows, fingerprint) per table, computed over exactly the given columns - so a later added column changes nothing.</summary>
    public static async Task<SortedDictionary<string, (long Rows, string Fingerprint)>> MeasureAsync(string connectionString, IReadOnlyDictionary<string, string[]> columns)
    {
        var result = new SortedDictionary<string, (long, string)>(StringComparer.Ordinal);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        foreach (var (table, cols) in columns)
        {
            var row = "ROW(" + string.Join(", ", cols.Select(c => "\"" + c + "\"")) + ")::text";
            await using var command = new NpgsqlCommand(
                $"SELECT count(*), coalesce(sum(('x' || substr(md5({row}), 1, 15))::bit(60)::bigint::numeric), 0)::text FROM \"{table}\"", connection)
            {
                CommandTimeout = 600,
            };
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            result[table] = (reader.GetInt64(0), reader.GetString(1));
        }

        return result;
    }

    public static string Digest(IReadOnlyDictionary<string, (long Rows, string Fingerprint)> measured) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', measured.Select(p => p.Key + "|" + p.Value.Rows + "|" + p.Value.Fingerprint))))).ToLowerInvariant();
}

/// <summary>
/// The rehearsal's test-only compliance fixture, mirroring Safety.Tests' SyntheticComplianceFixture: eligible only for
/// reserved synthetic SecurityIds (prefix 5e5e5e5e), which no real security can carry. Every other id - every real
/// security - is blocked by the same answer the final Shari'ah gate gives.
/// </summary>
internal sealed class RehearsalComplianceFixture : IPaperExecutionEligibility
{
    private const string Prefix = "5e5e5e5e-0000-0000-0000-";

    public static SecurityId Security(int n) => new(Guid.Parse(Prefix + n.ToString("D12", CultureInfo.InvariantCulture)));

    public PaperExecutionEligibility Evaluate(SecurityId securityId) =>
        securityId.Value.ToString("D").StartsWith(Prefix, StringComparison.Ordinal)
            ? PaperExecutionEligibility.TestOnlyFixture(securityId)
            : PaperExecutionEligibility.BlockedFinalShariahUnresolved(securityId);
}

/// <summary>
/// The 15 → 16 migration script, reviewed mechanically: additive only, against declared tables, with no statement that
/// could delete, rewrite or fabricate a row.
/// </summary>
internal static partial class MigrationSqlReview
{
    public static readonly string[] AlteredTables = ["position_events", "ledger_entries"];

    public static readonly string[] CreatedTables =
    [
        "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items",
        "risk_assessments", "risk_limit_results",
    ];

    /// <summary>H: every finding is a reason the script may not be deployed. Empty means reviewed clean.</summary>
    public static IReadOnlyList<string> Findings(string sql)
    {
        var findings = new List<string>();

        foreach (var (pattern, name) in new (System.Text.RegularExpressions.Regex, string)[]
        {
            (Delete(), "DELETE"), (Truncate(), "TRUNCATE"), (Update(), "UPDATE"), (DropTable(), "DROP TABLE"), (DropColumn(), "DROP COLUMN"),
            (AlterColumn(), "ALTER COLUMN"), (Rename(), "RENAME"), (TickerMapping(), "ticker/instrument mapping"),
        })
        {
            if (pattern.IsMatch(sql))
            {
                findings.Add(name);
            }
        }

        findings.AddRange(AlterTarget().Matches(sql).Select(m => m.Groups["t"].Value)
            .Where(t => !AlteredTables.Contains(t, StringComparer.Ordinal) && !CreatedTables.Contains(t, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).Select(t => "ALTER TABLE outside scope: " + t));

        findings.AddRange(CreateTarget().Matches(sql).Select(m => m.Groups["t"].Value)
            .Where(t => !CreatedTables.Contains(t, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).Select(t => "CREATE TABLE outside scope: " + t));

        if (!sql.Contains("LegacyPositionIdentityMigrationRequired", StringComparison.Ordinal))
        {
            findings.Add("legacy identity guard missing");
        }

        return findings;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bDELETE\s+FROM\b")]
    private static partial System.Text.RegularExpressions.Regex Delete();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bTRUNCATE\b")]
    private static partial System.Text.RegularExpressions.Regex Truncate();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bUPDATE\s+[""a-z_]+\s+SET\b")]
    private static partial System.Text.RegularExpressions.Regex Update();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bDROP\s+TABLE\b")]
    private static partial System.Text.RegularExpressions.Regex DropTable();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bDROP\s+COLUMN\b")]
    private static partial System.Text.RegularExpressions.Regex DropColumn();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bALTER\s+COLUMN\b")]
    private static partial System.Text.RegularExpressions.Regex AlterColumn();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)\bRENAME\b")]
    private static partial System.Text.RegularExpressions.Regex Rename();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)security_id\s*=\s*\(?\s*SELECT|JOIN\s+security_identifiers|instrument\s*=\s*.*ticker")]
    private static partial System.Text.RegularExpressions.Regex TickerMapping();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)ALTER\s+TABLE\s+""?(?<t>[a-z_]+)""?")]
    private static partial System.Text.RegularExpressions.Regex AlterTarget();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)CREATE\s+TABLE\s+""?(?<t>[a-z_]+)""?")]
    private static partial System.Text.RegularExpressions.Regex CreateTarget();
}
