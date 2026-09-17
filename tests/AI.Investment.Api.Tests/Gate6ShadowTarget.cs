using AI.Investment.Infrastructure.Persistence;

namespace AI.Investment.Api.Tests;

/// <summary>A shadow target was refused before anything was opened.</summary>
internal sealed class Gate6ShadowTargetRefusedException(string message) : Exception(message);

/// <summary>
/// Decides whether a database may be used as the DOM-3C shadow target. Nothing is opened here.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two interlocks, both already in the repository, both required.</strong> The name must
/// not be one <see cref="DesignTimeTargetPolicy.ProtectedDatabases"/> protects - that is the guard
/// P1.1 put in front of migrations - and it must end in the suffix
/// <c>PostgresFixture.RequiredDatabaseSuffix</c> demands, because the shadow flow writes: it
/// materialises securities and appends CorporateActions. Reusing the two rules rather than writing
/// a third means a database that becomes protected later becomes refused here for free.
/// </para>
/// <para>
/// <strong>The name is read with the production reader.</strong>
/// <see cref="DesignTimeTargetPolicy.ReadDatabaseName"/> returns empty for a connection string that
/// names no database or names two, and both are refused: a target whose identity cannot be stated
/// exactly is a target that cannot be shown to be safe.
/// </para>
/// </remarks>
internal static class Gate6ShadowTarget
{
    /// <summary>Set to <c>1</c> to run the shadow comparison at all.</summary>
    internal const string GateVariable = "AIINV_GATE6_SHADOW";

    /// <summary>The disposable shadow database's connection string.</summary>
    internal const string ConnectionStringVariable = "AIINV_GATE6_SHADOW_DB";

    /// <summary>The suffix a database must carry before anything here writes to it.</summary>
    internal const string RequiredSuffix = "_tests";

    /// <summary>Whether the operator asked for the shadow comparison.</summary>
    internal static bool IsGateOpen(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        return string.Equals(read(GateVariable), "1", StringComparison.Ordinal);
    }

    /// <summary>The shadow database's name, or a refusal.</summary>
    internal static string RequireDisposableTarget(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var connectionString = read(ConnectionStringVariable);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new Gate6ShadowTargetRefusedException(
                $"No {ConnectionStringVariable}. The shadow comparison writes - it materialises securities and "
                + "appends CorporateActions - so it will not fall back to any configured target.");
        }

        var database = DesignTimeTargetPolicy.ReadDatabaseName(connectionString);

        if (database.Length == 0)
        {
            throw new Gate6ShadowTargetRefusedException(
                $"{ConnectionStringVariable} does not name exactly one database. A target whose identity cannot be "
                + "stated is refused.");
        }

        if (DesignTimeTargetPolicy.IsProtected(database))
        {
            throw new Gate6ShadowTargetRefusedException(
                $"{database} is a protected database. The shadow comparison is never pointed at it.");
        }

        if (!database.EndsWith(RequiredSuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new Gate6ShadowTargetRefusedException(
                $"{database} does not end in '{RequiredSuffix}'. The shadow target must be disposable, and this "
                + "repository marks a disposable database by that suffix.");
        }

        return database;
    }
}
