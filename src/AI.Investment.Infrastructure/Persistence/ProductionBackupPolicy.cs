using System.Globalization;

namespace AI.Investment.Infrastructure.Persistence;

/// <summary>
/// The outcome of a production-backup request. A refusal is a value, never an exception.
/// </summary>
/// <param name="Allowed">Whether a backup may be taken.</param>
/// <param name="ExitCode">A stable code a script can exit with. 0 when allowed.</param>
/// <param name="Database">The database the connection string names, or an empty string.</param>
/// <param name="FileName">The file the backup must be written to, or an empty string.</param>
/// <param name="Message">An operator-facing explanation. Never contains the connection string.</param>
public sealed record ProductionBackupDecision(
    bool Allowed,
    int ExitCode,
    string Database,
    string FileName,
    string Message);

/// <summary>
/// Decides whether a read-only backup of the production database may be taken, and what it is called.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why a separate policy.</strong> <see cref="DesignTimeTargetPolicy"/> answers "may the EF
/// tooling apply schema here", and its answer is no by default. A backup is the opposite shape: it
/// must reach production, it must be refused everywhere <em>else</em>, and it must be incapable of
/// changing anything. Reusing the migration guard would have meant either widening it - making the
/// dangerous path easier in order to make the safe one possible - or carrying the migration
/// acknowledgement token around for an operation that applies no schema. Neither is acceptable, so
/// this is its own decision with its own token.
/// </para>
/// <para>
/// <strong>What it deliberately does not do.</strong> It opens nothing, reads no environment variable
/// and touches no file: every input is a parameter, so a test can drive every branch without a
/// database, a disk or a credential. It also never returns, logs or echoes the connection string -
/// only the database name it parsed out of it.
/// </para>
/// <para>
/// <strong>It cannot mutate anything, and that is structural rather than promised.</strong> The
/// decision names a file to write and a database to read; it issues no statement and holds no
/// connection. The caller is expected to be <c>pg_dump</c>, which has no write path into the database
/// it reads. The architecture tests assert that nothing on this path names a DDL or DML verb.
/// </para>
/// </remarks>
public static class ProductionBackupPolicy
{
    /// <summary>The variable naming the database to back up. Explicit, never ambient.</summary>
    /// <remarks>
    /// Its own variable rather than <c>AIINV_DESIGNTIME_DB</c>. Those two mean different things and
    /// an operator who set one should not silently have set the other, even though on this machine
    /// they would often carry the same value.
    /// </remarks>
    public const string TargetEnvironmentVariable = "AIINV_PRODUCTION_BACKUP_DB";

    /// <summary>The variable carrying the backup acknowledgement.</summary>
    public const string AcknowledgementEnvironmentVariable = "AIINV_ALLOW_PRODUCTION_BACKUP";

    /// <summary>The variable naming the durable directory a backup is written into.</summary>
    public const string DestinationEnvironmentVariable = "AIINV_PRODUCTION_BACKUP_DIR";

    /// <summary>
    /// The exact token. Deliberately not the migration token.
    /// </summary>
    /// <remarks>
    /// An operator who opted into applying schema to the evidence database has not thereby opted into
    /// writing a full copy of it to disk, and the reverse matters more: somebody taking a backup must
    /// not find that they also hold the token that opens the database to migrations.
    /// </remarks>
    public const string AcknowledgementToken = "I-UNDERSTAND-THIS-READS-AND-COPIES-THE-EVIDENCE-DATABASE";

    /// <summary>Allowed.</summary>
    public const int ExitAllowed = 0;

    /// <summary>Refused: no target is configured.</summary>
    public const int ExitNoTarget = 3;

    /// <summary>Refused: the acknowledgement is missing or is not the exact token.</summary>
    public const int ExitWithoutAcknowledgement = 4;

    /// <summary>Refused: the connection string does not unambiguously name one database.</summary>
    public const int ExitDatabaseNotNamed = 5;

    /// <summary>Refused: the target is not a database this policy backs up.</summary>
    public const int ExitNotAProductionDatabase = 6;

    /// <summary>Refused: the destination is missing, relative, or a transient build directory.</summary>
    public const int ExitDestinationUnsuitable = 7;

    /// <summary>Refused: a backup of that name already exists.</summary>
    public const int ExitWouldOverwrite = 8;

    /// <summary>The stem every backup file carries, so one is recognisable on sight.</summary>
    public const string FileNamePrefix = "ai_investment-backup-";

    /// <summary>Custom-format pg_dump. Compressed, and restorable table by table if it ever must be.</summary>
    public const string FileNameExtension = ".dump";

    /// <summary>
    /// Directory segments a backup may never be written under.
    /// </summary>
    /// <remarks>
    /// Each is deleted by an ordinary clean or is excluded from version control, and a backup that a
    /// build can remove is not a backup. Matched segment-wise rather than by substring, so a directory
    /// legitimately called <c>obsidian</c> is not refused for starting with <c>obj</c>.
    /// </remarks>
    public static IReadOnlyList<string> ForbiddenDestinationSegments { get; } =
        ["bin", "obj", "artifacts", "temp", "tmp", ".git"];

    /// <summary>
    /// The databases this policy will back up. The same list the migration guard protects.
    /// </summary>
    /// <remarks>
    /// Deliberately an allow-list, and deliberately the protected set. A backup tool pointed at an
    /// arbitrary database is a data-exfiltration tool with a helpful name; this one can copy exactly
    /// the database it exists to protect, and refuses everything else - including a disposable
    /// <c>_tests</c> clone, which nobody needs a guarded path to copy.
    /// </remarks>
    public static IReadOnlyList<string> BackedUpDatabases => DesignTimeTargetPolicy.ProtectedDatabases;

    /// <summary>The file name a backup taken at this instant must carry.</summary>
    /// <remarks>
    /// <para>
    /// Derived from the instant rather than supplied, so two backups can never collide and an
    /// operator cannot name one over another by accident. Sorts chronologically as text, which is
    /// what an operator listing a directory of them actually wants.
    /// </para>
    /// <para>
    /// Second resolution, in UTC, with a <c>Z</c>. A local timestamp would be ambiguous twice a year,
    /// and the one thing a backup's name must never be is ambiguous about when it was taken.
    /// </para>
    /// </remarks>
    public static string FileNameFor(string database, DateTime instantUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);

        if (instantUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException(
                $"The backup instant must be UTC (DateTimeKind.Utc). Received Kind={instantUtc.Kind}.",
                nameof(instantUtc));
        }

        var stamp = instantUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        return database.Trim() + "-backup-" + stamp + FileNameExtension;
    }

    /// <summary>Whether the supplied value is the exact acknowledgement token.</summary>
    /// <remarks>
    /// Case-sensitive, matching the migration guard: a half-remembered lowercase version does not
    /// copy the evidence database. Surrounding whitespace is tolerated because a shell adds it.
    /// </remarks>
    public static bool IsAcknowledged(string? acknowledgement) =>
        !string.IsNullOrWhiteSpace(acknowledgement)
        && string.Equals(acknowledgement.Trim(), AcknowledgementToken, StringComparison.Ordinal);

    /// <summary>Whether a directory is one a backup may be written into.</summary>
    /// <remarks>
    /// Rooted, because a relative path means "wherever this happened to run from"; and free of any
    /// forbidden segment, because a build must not be able to delete the backup.
    /// </remarks>
    public static bool IsDurableDestination(string? destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathRooted(destination))
        {
            return false;
        }

        var segments = destination.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return !segments.Any(segment =>
            ForbiddenDestinationSegments.Contains(segment, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Decides whether this backup may be taken, and what it must be called.
    /// </summary>
    /// <param name="connectionString">The target. Never echoed back.</param>
    /// <param name="acknowledgement">The value of the acknowledgement variable.</param>
    /// <param name="destination">The directory the backup is written into.</param>
    /// <param name="instantUtc">When the backup is being taken.</param>
    /// <param name="exists">Whether a file already exists at a given path. Injected, so this is pure.</param>
    public static ProductionBackupDecision Evaluate(
        string? connectionString,
        string? acknowledgement,
        string? destination,
        DateTime instantUtc,
        Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new ProductionBackupDecision(
                false,
                ExitNoTarget,
                string.Empty,
                string.Empty,
                $"No {TargetEnvironmentVariable} is set, so there is nothing to back up. This path "
                + "never falls back to a configured target: a backup of the wrong database is worse "
                + "than no backup, because it looks like one.");
        }

        var database = DesignTimeTargetPolicy.ReadDatabaseName(connectionString);

        if (database.Length == 0)
        {
            return new ProductionBackupDecision(
                false,
                ExitDatabaseNotNamed,
                string.Empty,
                string.Empty,
                $"{TargetEnvironmentVariable} does not name exactly one database, so this guard "
                + "cannot state what would be copied. Refused because safety cannot be established.");
        }

        if (!BackedUpDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            return new ProductionBackupDecision(
                false,
                ExitNotAProductionDatabase,
                database,
                string.Empty,
                $"'{database}' is not a database this path backs up. It exists to copy the evidence "
                + "database under an explicit opt-in, not to copy arbitrary databases; a disposable "
                + "clone needs no guarded path and is refused here.");
        }

        if (!IsAcknowledged(acknowledgement))
        {
            return new ProductionBackupDecision(
                false,
                ExitWithoutAcknowledgement,
                database,
                string.Empty,
                $"'{database}' is the evidence database. Set "
                + $"{AcknowledgementEnvironmentVariable}={AcknowledgementToken} to allow a read-only "
                + "copy of it to be written to disk.");
        }

        if (!IsDurableDestination(destination))
        {
            return new ProductionBackupDecision(
                false,
                ExitDestinationUnsuitable,
                database,
                string.Empty,
                $"{DestinationEnvironmentVariable} must be an absolute path outside "
                + string.Join(", ", ForbiddenDestinationSegments)
                + ". A backup a build can delete is not a backup.");
        }

        var fileName = FileNameFor(database, instantUtc);
        var full = Path.Combine(destination!, fileName);

        if (exists(full))
        {
            return new ProductionBackupDecision(
                false,
                ExitWouldOverwrite,
                database,
                fileName,
                $"'{fileName}' already exists in the destination. A backup is never overwritten: the "
                + "file that is already there may be the only copy of a state nobody can reproduce.");
        }

        return new ProductionBackupDecision(
            true,
            ExitAllowed,
            database,
            fileName,
            $"ALLOWED: a read-only copy of '{database}' may be written as '{fileName}'.");
    }
}
