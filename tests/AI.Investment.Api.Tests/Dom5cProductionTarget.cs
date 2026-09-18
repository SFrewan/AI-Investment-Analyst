using AI.Investment.Infrastructure.Persistence;

namespace AI.Investment.Api.Tests;

/// <summary>A DOM-5C production deployment target was refused before anything was opened.</summary>
internal sealed class Dom5cTargetRefusedException(string message) : Exception(message);

/// <summary>
/// Decides whether a database may be the DOM-5C production deployment target. Nothing is opened here.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The inverse of every other target guard in this repository, and deliberately so.</strong>
/// <see cref="Gate6ShadowTarget"/> refuses a protected database and demands the disposable suffix,
/// because a rehearsal must never reach production. DOM-5C is the one stage authorised to write
/// production, so its guard refuses everything <em>except</em> production: a deployment that silently
/// ran against a clone would report success having deployed nothing, which is the failure this
/// direction exists to prevent.
/// </para>
/// <para>
/// <strong>No new acknowledgement was invented.</strong> The token is
/// <see cref="DesignTimeTargetPolicy.AcknowledgementToken"/>, carried in
/// <see cref="DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable"/> - the same sealed contract
/// that authorises applying schema to the evidence database, and the one the deployment manifest names
/// as the migration path's guard. The deployment applies that schema and then fills it; requiring a
/// second, weaker opt-in for the second half would be a weaker path to the same database.
/// </para>
/// <para>
/// <strong>Both halves are required, and so is the gate.</strong> The target must name exactly one
/// database, that database must be one <see cref="DesignTimeTargetPolicy.ProtectedDatabases"/>
/// protects, the acknowledgement must be the exact token, and the run must have been asked for. Three
/// deliberate acts, none of which can be supplied by accident.
/// </para>
/// </remarks>
internal static class Dom5cProductionTarget
{
    /// <summary>Set to <c>1</c> to run the DOM-5C deployment at all.</summary>
    internal const string GateVariable = "AIINV_DEPLOY_DOM5C";

    /// <summary>The production connection string. Explicit, and never a fallback.</summary>
    internal const string ConnectionStringVariable = "AIINV_DEPLOY_DOM5C_DB";

    /// <summary>Whether the operator asked for the deployment.</summary>
    internal static bool IsGateOpen(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        return string.Equals(read(GateVariable), "1", StringComparison.Ordinal);
    }

    /// <summary>The production database's name, or a refusal.</summary>
    /// <param name="read">Reads an environment variable.</param>
    internal static string RequireProductionTarget(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var connectionString = read(ConnectionStringVariable);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new Dom5cTargetRefusedException(
                $"No {ConnectionStringVariable}. The deployment writes to production and will not fall "
                + "back to any configured target: a deployment that reached the wrong database would "
                + "report success having deployed nothing.");
        }

        var database = DesignTimeTargetPolicy.ReadDatabaseName(connectionString);

        if (database.Length == 0)
        {
            throw new Dom5cTargetRefusedException(
                $"{ConnectionStringVariable} does not name exactly one database. A target whose "
                + "identity cannot be stated is refused.");
        }

        if (!DesignTimeTargetPolicy.IsProtected(database))
        {
            throw new Dom5cTargetRefusedException(
                $"'{database}' is not the evidence database. DOM-5C deploys to production and to "
                + "nothing else; a rehearsal against a clone is DOM-5B's job and has already been done.");
        }

        var acknowledgement = read(DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable);

        if (!DesignTimeTargetPolicy.IsAcknowledged(acknowledgement))
        {
            throw new Dom5cTargetRefusedException(
                $"'{database}' is the evidence database. Set "
                + $"{DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable}="
                + $"{DesignTimeTargetPolicy.AcknowledgementToken} to allow this deployment to write to "
                + "it. This is the same sealed acknowledgement the migration path requires; no weaker "
                + "one exists.");
        }

        return database;
    }
}
