using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

namespace AI.Investment.Integration.Tests;

/// <summary>
/// SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION (work package E): the fail-closed identity check that runs before ANY
/// migration, drop, truncate, restore or destructive fixture touches a configured database. The <c>_tests</c> suffix is
/// not trusted on its own: the database must have been created for THIS run (nonce in its name and in its comment),
/// be owned by the expected non-superuser role, live on the expected cluster, and be none of the protected databases.
/// </summary>
/// <remarks>
/// The runner (<c>scripts/run-isolated-suite.ps1</c>) creates <c>ai_investment_t&lt;12 hex&gt;_tests</c> as <c>aiinv_test</c>,
/// stamps <c>COMMENT ON DATABASE … IS 'aiinv-disposable-test nonce &lt;32 hex&gt;'</c>, and exports
/// <see cref="NonceVariable"/>, <see cref="ClusterVariable"/> and optionally <see cref="RoleVariable"/>.
/// </remarks>
internal static partial class DisposableTestDatabaseGuard
{
    public const string NonceVariable = "AIINV_TEST_RUN_NONCE";
    public const string ClusterVariable = "AIINV_TEST_CLUSTER_ID";
    public const string RoleVariable = "AIINV_TEST_EXPECTED_ROLE";
    public const string DefaultRole = "aiinv_test";
    public const string PaperClusterSystemIdentifier = "7703897153962947100";
    public const string CommentPrefix = "aiinv-disposable-test nonce ";

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex NonceShape();

    [GeneratedRegex("^ai_investment_t(?<n>[0-9a-f]{12})_tests$", RegexOptions.CultureInvariant)]
    private static partial Regex NameShape();

    /// <summary>The checks that need no connection. Throws <see cref="InvalidOperationException"/> naming the refusal.</summary>
    public static void CheckStatic(string connectionString, string? nonce)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        var db = b.Database ?? string.Empty;

        if (string.Equals(db, "ai_investment", StringComparison.OrdinalIgnoreCase)) { Refuse("ProductionDatabase", db); }
        if (string.Equals(db, "ai_investment_tests", StringComparison.OrdinalIgnoreCase)) { Refuse("SharedLegacyTestDatabase", db); }
        if (db.StartsWith("ai_investment_paper", StringComparison.OrdinalIgnoreCase)) { Refuse("PaperDatabase", db); }
        if (db.EndsWith("_disposable", StringComparison.OrdinalIgnoreCase)) { Refuse("PaperDisposableDatabase", db); }
        if (b.Port == 5433) { Refuse("PaperClusterPort", db); }
        if (b.Host is not ("127.0.0.1" or "localhost" or "::1")) { Refuse("NonLoopbackHost", db); }
        if (nonce is null || !NonceShape().IsMatch(nonce)) { Refuse("RunNonceMissingOrMalformed", db); }

        var m = NameShape().Match(db);
        if (!m.Success) { Refuse("NameNotDisposablePattern", db); }
        if (!string.Equals(m.Groups["n"].Value, nonce![..12], StringComparison.Ordinal)) { Refuse("NameNotBoundToRunNonce", db); }
    }

    /// <summary>
    /// The live identity checks, on a connection that performs no write. Returns whether the database is still unmigrated
    /// and empty (fresh), which is the only state in which the fixture may create the schema.
    /// </summary>
    public static async Task<bool> VerifyLiveAsync(string connectionString, string nonce, string expectedRole, string expectedClusterId)
    {
        CheckStatic(connectionString, nonce);

        if (string.IsNullOrWhiteSpace(expectedClusterId)) { Refuse("ExpectedClusterIdentityMissing", "(n/a)"); }
        if (expectedClusterId == PaperClusterSystemIdentifier) { Refuse("ExpectedClusterIsPaper", "(n/a)"); }

        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await c.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT current_database(), current_user, r.rolsuper, (SELECT system_identifier FROM pg_control_system())::text,
                   pg_get_userbyid(d.datdba), coalesce(shobj_description(d.oid, 'pg_database'), ''),
                   (SELECT count(*) FROM pg_class k JOIN pg_namespace n ON n.oid = k.relnamespace
                     WHERE k.relkind IN ('r','p') AND n.nspname NOT IN ('pg_catalog','information_schema') AND n.nspname NOT LIKE 'pg_toast%'),
                   to_regclass('public."__EFMigrationsHistory"') IS NOT NULL
            FROM pg_database d JOIN pg_roles r ON r.rolname = current_user
            WHERE d.datname = current_database()
            """, c);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await r.ReadAsync().ConfigureAwait(false)) { Refuse("IdentityQueryEmpty", "(n/a)"); }

        var db = r.GetString(0);
        var user = r.GetString(1);
        var super = r.GetBoolean(2);
        var cluster = r.GetString(3);
        var owner = r.GetString(4);
        var comment = r.GetString(5);
        var tables = r.GetInt64(6);
        var migrated = r.GetBoolean(7);

        if (!string.Equals(db, new NpgsqlConnectionStringBuilder(connectionString).Database, StringComparison.Ordinal)) { Refuse("ConnectedToDifferentDatabase", db); }
        if (super) { Refuse("SuperuserSession", db); }
        if (!string.Equals(user, expectedRole, StringComparison.Ordinal)) { Refuse("UnexpectedRole", db); }
        if (!string.Equals(owner, expectedRole, StringComparison.Ordinal)) { Refuse("DatabaseNotOwnedByRunRole", db); }
        if (!string.Equals(cluster, expectedClusterId, StringComparison.Ordinal)) { Refuse("UnexpectedCluster", db); }
        if (!string.Equals(comment, CommentPrefix + nonce, StringComparison.Ordinal)) { Refuse("RunNonceCommentMismatch", db); }

        // Absence of protected evidence: a database created by this run either holds nothing yet, or holds the schema the
        // migrations produced (EF history present). A database with tables but no migration history is foreign: refuse.
        if (tables > 0 && !migrated) { Refuse("UnmigratedTablesPresent", db); }
        return tables == 0;
    }

    /// <summary>Reads the run's expectations from the environment and verifies; throws on any refusal.</summary>
    public static Task<bool> VerifyFromEnvironmentAsync(string connectionString) =>
        VerifyLiveAsync(
            connectionString,
            Environment.GetEnvironmentVariable(NonceVariable) ?? string.Empty,
            Environment.GetEnvironmentVariable(RoleVariable) is { Length: > 0 } role ? role : DefaultRole,
            Environment.GetEnvironmentVariable(ClusterVariable) ?? string.Empty);

    private static void Refuse(string reason, string database) =>
        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
            $"DisposableTestDatabaseGuard refused '{database}': {reason}. The integration tests truncate every table; they run only against a database created for this run by scripts/run-isolated-suite.ps1."));
}
