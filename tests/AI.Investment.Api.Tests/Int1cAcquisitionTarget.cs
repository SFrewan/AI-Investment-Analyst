using AI.Investment.Infrastructure.Persistence;

namespace AI.Investment.Api.Tests;

/// <summary>An INT-1C' ingestion target was refused before anything was opened.</summary>
internal sealed class Int1cTargetRefusedException(string message) : Exception(message);

/// <summary>Where an INT-1C' ingestion run is allowed to write.</summary>
internal enum Int1cTargetClass
{
    /// <summary>Not judged. Never returned.</summary>
    Unjudged = 0,

    /// <summary>A disposable database whose name ends in <c>_tests</c>. The canary's target.</summary>
    Disposable = 1,

    /// <summary>The evidence database. Requires the sealed acknowledgement.</summary>
    Production = 2,
}

/// <summary>
/// Decides whether a database may receive an INT-1C' fundamental-evidence ingestion.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two targets are legitimate in this stage and they are not interchangeable.</strong> The
/// canary proves the ingestion semantics against a disposable restore, because a semantic defect
/// found after writing production is found too late. The full run then writes production, which
/// INT-1C' authorises for this one family of data. So the guard names which of the two it was
/// handed rather than admitting both silently: a canary that had quietly run against production
/// would have proved nothing about safety, and a full run that had quietly run against a clone
/// would report coverage the platform does not have.
/// </para>
/// <para>
/// <strong>No new acknowledgement was invented.</strong> Production requires
/// <see cref="DesignTimeTargetPolicy.AcknowledgementToken"/> in
/// <see cref="DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable"/> - the same sealed
/// contract DOM-5C's deployment used and the migration path requires. A second, weaker opt-in to
/// the same database would be a weaker path to it.
/// </para>
/// <para>
/// A disposable target is refused if it does not carry the <c>_tests</c> suffix, which is the
/// interlock <c>PostgresFixture</c> enforces from the other side.
/// </para>
/// </remarks>
internal static class Int1cAcquisitionTarget
{
    /// <summary>Set to <c>1</c> to let an INT-1C' acquisition run at all.</summary>
    internal const string GateVariable = "AIINV_INGEST_INT1CPRIME";

    /// <summary>The ingestion target. Explicit, and never a fallback.</summary>
    internal const string ConnectionStringVariable = "AIINV_INGEST_INT1CPRIME_DB";

    /// <summary>The suffix a disposable database must carry.</summary>
    internal const string DisposableSuffix = "_tests";

    internal static bool IsGateOpen(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        return string.Equals(read(GateVariable), "1", StringComparison.Ordinal);
    }

    /// <summary>The target database and what class of target it is, or a refusal.</summary>
    internal static (string Database, Int1cTargetClass Class) Require(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var connectionString = read(ConnectionStringVariable);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new Int1cTargetRefusedException(
                $"No {ConnectionStringVariable}. This run writes evidence and will not fall back to "
                + "any configured target: an ingestion that reached the wrong database would report "
                + "coverage the platform does not have.");
        }

        var database = DesignTimeTargetPolicy.ReadDatabaseName(connectionString);

        if (database.Length == 0)
        {
            throw new Int1cTargetRefusedException(
                $"{ConnectionStringVariable} does not name exactly one database. A target whose "
                + "identity cannot be stated is refused.");
        }

        if (DesignTimeTargetPolicy.IsProtected(database))
        {
            var acknowledgement = read(DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable);

            if (!DesignTimeTargetPolicy.IsAcknowledged(acknowledgement))
            {
                throw new Int1cTargetRefusedException(
                    $"'{database}' is the evidence database. Set "
                    + $"{DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable}="
                    + $"{DesignTimeTargetPolicy.AcknowledgementToken} to allow this ingestion to "
                    + "write to it. This is the same sealed acknowledgement the migration path and "
                    + "the DOM-5C deployment required; no weaker one exists.");
            }

            return (database, Int1cTargetClass.Production);
        }

        if (!database.EndsWith(DisposableSuffix, StringComparison.Ordinal))
        {
            throw new Int1cTargetRefusedException(
                $"'{database}' is neither the evidence database nor a disposable one. A disposable "
                + $"target's name ends in '{DisposableSuffix}', which is the same interlock the "
                + "integration fixture enforces from the other side.");
        }

        return (database, Int1cTargetClass.Disposable);
    }
}
