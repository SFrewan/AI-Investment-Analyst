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

    /// <summary>
    /// DOM-4E's own gate. Separate from DOM-3C's on purpose.
    /// </summary>
    /// <remarks>
    /// The two comparisons land different numbers of CorporateActions into their targets - 19 and 65 -
    /// and each asserts the count it landed. Sharing one variable would point both at one database
    /// and make each stage's assertion depend on which ran first, so DOM-4E takes its own pair and
    /// the two shadows never meet.
    /// </remarks>
    internal const string Dom4eGateVariable = "AIINV_GATE6_SHADOW_DOM4E";

    /// <summary>DOM-4E's fresh disposable shadow database's connection string.</summary>
    internal const string Dom4eConnectionStringVariable = "AIINV_GATE6_SHADOW_DOM4E_DB";

    /// <summary>
    /// DOM-4G's own gate, for the same reason DOM-4E has one.
    /// </summary>
    /// <remarks>
    /// DOM-4G lands 68 actions where DOM-4E lands 65, and each run asserts the count it landed. One
    /// shared variable would point both at one database and make each assertion depend on which ran
    /// first, so the scopes never meet.
    /// </remarks>
    internal const string Dom4gGateVariable = "AIINV_GATE6_SHADOW_DOM4G";

    /// <summary>DOM-4G's fresh disposable shadow database's connection string.</summary>
    internal const string Dom4gConnectionStringVariable = "AIINV_GATE6_SHADOW_DOM4G_DB";

    /// <summary>
    /// DOM-5A's gate. The rehearsal target is a production-shaped clone, not a shadow copy.
    /// </summary>
    /// <remarks>
    /// The same interlocks apply and for the same reasons - the run writes, so the target must be
    /// disposable and must not be protected. What differs is what the operator is expected to supply:
    /// DOM-4E and DOM-4G take a copy of the evidence base, and DOM-5A takes a copy of production with
    /// the CorporateActions migration applied through the guarded design-time path. The guard cannot
    /// tell those apart, which is why the harness also refuses a target that is not empty of securities
    /// and actions.
    /// </remarks>
    internal const string Dom5aGateVariable = "AIINV_GATE6_REHEARSAL_DOM5A";

    /// <summary>DOM-5A's fresh disposable production-shaped clone's connection string.</summary>
    internal const string Dom5aConnectionStringVariable = "AIINV_GATE6_REHEARSAL_DOM5A_DB";

    /// <summary>
    /// DOM-5B's gate. The same rehearsal, on a clone that also carries the referential-integrity
    /// migration.
    /// </summary>
    /// <remarks>
    /// Separate from DOM-5A's for the reason every stage's is separate - each asserts the count it
    /// landed - and for one more: DOM-5A's clone has no foreign key on <c>corporate_actions</c> and
    /// DOM-5B's does, so a run that reached the wrong one would be measuring the wrong schema while
    /// reporting the right numbers.
    /// </remarks>
    internal const string Dom5bGateVariable = "AIINV_GATE6_REHEARSAL_DOM5B";

    /// <summary>DOM-5B's fresh disposable production-shaped clone's connection string.</summary>
    internal const string Dom5bConnectionStringVariable = "AIINV_GATE6_REHEARSAL_DOM5B_DB";

    /// <summary>The suffix a database must carry before anything here writes to it.</summary>
    internal const string RequiredSuffix = "_tests";

    /// <summary>Whether the operator asked for the shadow comparison.</summary>
    /// <param name="read">Reads an environment variable.</param>
    /// <param name="gateVariable">Which stage's gate to read. DOM-3C's when omitted.</param>
    internal static bool IsGateOpen(Func<string, string?> read, string? gateVariable = null)
    {
        ArgumentNullException.ThrowIfNull(read);

        return string.Equals(read(gateVariable ?? GateVariable), "1", StringComparison.Ordinal);
    }

    /// <summary>The shadow database's name, or a refusal.</summary>
    /// <param name="read">Reads an environment variable.</param>
    /// <param name="connectionStringVariable">Which stage's target to read. DOM-3C's when omitted.</param>
    internal static string RequireDisposableTarget(Func<string, string?> read, string? connectionStringVariable = null)
    {
        ArgumentNullException.ThrowIfNull(read);

        var variable = connectionStringVariable ?? ConnectionStringVariable;
        var connectionString = read(variable);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new Gate6ShadowTargetRefusedException(
                $"No {variable}. The shadow comparison writes - it materialises securities and "
                + "appends CorporateActions - so it will not fall back to any configured target.");
        }

        var database = DesignTimeTargetPolicy.ReadDatabaseName(connectionString);

        if (database.Length == 0)
        {
            throw new Gate6ShadowTargetRefusedException(
                $"{variable} does not name exactly one database. A target whose identity cannot be "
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
