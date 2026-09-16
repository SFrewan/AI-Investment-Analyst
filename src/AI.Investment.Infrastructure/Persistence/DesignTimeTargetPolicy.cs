using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Persistence;

/// <summary>
/// Where the design-time connection string came from. The guard needs this because "which
/// database" is only half the question - "did anybody choose it" is the other half.
/// </summary>
public enum DesignTimeTargetSource
{
    /// <summary>No connection string was configured at all.</summary>
    None = 0,

    /// <summary>
    /// <c>AIINV_DESIGNTIME_DB</c>. An explicit, deliberate act by the operator running the tool.
    /// </summary>
    ExplicitOverride = 1,

    /// <summary>
    /// The <c>Database__ConnectionString</c> environment variable. Also explicit: it had to be set
    /// in the process environment for this run.
    /// </summary>
    ExplicitEnvironment = 2,

    /// <summary>
    /// User secrets or an <c>appsettings</c> file. Ambient: it is whatever this machine happens to
    /// be configured with, and nobody chose it when they typed the command.
    /// </summary>
    AmbientConfiguration = 3,
}

/// <summary>
/// The outcome of the targeting decision. A refusal is a value, never an exception - a guard that
/// throws before it can report is hard to test and easy to swallow.
/// </summary>
/// <param name="Allowed">Whether the EF design-time tooling may use this connection string.</param>
/// <param name="ExitCode">A stable code a script can exit with. 0 when allowed.</param>
/// <param name="Database">The database the connection string names, or an empty string.</param>
/// <param name="Source">Where the connection string was resolved from.</param>
/// <param name="IsProtectedDatabase">Whether <paramref name="Database"/> is a protected database.</param>
/// <param name="AcknowledgementSupplied">Whether the exact acknowledgement token was present.</param>
/// <param name="Message">An operator-facing explanation. Never contains the connection string.</param>
public sealed record DesignTimeTargetDecision(
    bool Allowed,
    int ExitCode,
    string Database,
    DesignTimeTargetSource Source,
    bool IsProtectedDatabase,
    bool AcknowledgementSupplied,
    string Message);

/// <summary>
/// Decides whether the EF Core design-time tooling may target a given database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why this exists.</strong> A bare <c>dotnet ef database update</c> in this repository
/// resolved to <c>ai_investment</c> - the evidence database - and would have applied schema to it.
/// Not through a bypass or a bug, but through the ordinary resolution order of
/// <see cref="DesignTimeDbContextFactory"/>: with no override set it falls through to the API
/// project's user secrets, and on a developer machine that is where the real connection string
/// lives. The factory's own remarks argued that defaulting the environment to <c>Development</c>
/// kept production out of reach; that reasoning does not hold, because user secrets are not
/// environment-scoped and are read whatever <c>ASPNETCORE_ENVIRONMENT</c> says.
/// </para>
/// <para>
/// <strong>The invariant.</strong> An EF design-time command must never target a protected
/// database unless the operator explicitly opted into that exact target. "Explicitly" means two
/// independent things, and both are required:
/// </para>
/// <list type="number">
/// <item>the connection string was supplied for this run - an environment variable, not a file
/// sitting on the machine; and</item>
/// <item><c>AIINV_ALLOW_PRODUCTION_MIGRATIONS</c> carries the exact acknowledgement token.</item>
/// </list>
/// <para>
/// Two parts, because either one alone is something an operator can arrive at without having
/// decided anything. A connection string can be inherited from a shell that dot-sourced
/// <c>scripts\verify.local.ps1</c> - which on this machine sets <c>AIINV_DESIGNTIME_DB</c> to
/// <c>ai_investment</c>. An acknowledgement can be left set from an earlier deliberate run. Only
/// the conjunction is evidence of intent.
/// </para>
/// <para>
/// <strong>The guard is on the NAME.</strong> Not on which variable the string arrived in. That is
/// the rule <c>scripts\Resolve-ScaffoldTarget.ps1</c> already established for migration
/// scaffolding, for the same reason: putting <c>ai_investment</c> into a variable the guard
/// considers safe must not get past it. This type is the same policy moved to the place the EF
/// tooling actually goes through, so it protects <c>dotnet ef</c> itself rather than only the
/// scripts that remember to call the resolver.
/// </para>
/// <para>
/// <strong>This is design-time only.</strong> Nothing here runs when the application runs. The only
/// caller is <see cref="DesignTimeDbContextFactory"/>, which EF constructs and the host never does,
/// so the API keeps using its configured connection exactly as before. The separation is structural
/// rather than a heuristic about who is calling.
/// </para>
/// </remarks>
public static partial class DesignTimeTargetPolicy
{
    /// <summary>The variable carrying the production-migration acknowledgement.</summary>
    public const string AcknowledgementEnvironmentVariable = "AIINV_ALLOW_PRODUCTION_MIGRATIONS";

    /// <summary>
    /// The exact token. Long, specific and unpleasant to type by reflex, following the token in
    /// <c>Resolve-ScaffoldTarget.ps1</c>. An opt-in that reads like a shrug - <c>yes</c>, <c>1</c> -
    /// is one an operator supplies without having decided anything.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT the same token as the scaffolding guard's. Scaffolding writes files and
    /// connects to nothing; this authorises applying schema. An operator who opted into the first
    /// must not silently have opted into the second.
    /// </remarks>
    public const string AcknowledgementToken = "I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE";

    /// <summary>Allowed: the target is not protected, or the opt-in was complete.</summary>
    public const int ExitAllowed = 0;

    /// <summary>Refused: no connection string is configured at all.</summary>
    public const int ExitNoConnectionString = 3;

    /// <summary>Refused: a protected database without the exact acknowledgement.</summary>
    public const int ExitProtectedWithoutAcknowledgement = 4;

    /// <summary>Refused: the connection string does not unambiguously name one database.</summary>
    public const int ExitDatabaseNotNamed = 5;

    /// <summary>Refused: a protected database reached without an explicit target for this run.</summary>
    public const int ExitProtectedWithoutExplicitTarget = 6;

    // A connection string may quote a value. Named constants because the escaped character
    // literals are easy to mangle when this file is edited by a tool rather than by hand.
    private const char DoubleQuote = '"';
    private const char SingleQuote = '\'';

    /// <summary>
    /// The databases that require the two-part opt-in. A name, not a variable.
    /// </summary>
    public static ImmutableArray<string> ProtectedDatabases { get; } = ["ai_investment"];

    /// <summary>
    /// Reads the database name out of a connection string.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A regex rather than a <c>DbConnectionStringBuilder</c>, for the reason
    /// <c>Resolve-ScaffoldTarget.ps1</c> records from an observed failure: the builder's indexer
    /// throws for a key it has not seen, and a guard that throws before it can refuse is not a
    /// guard. Everything here returns a value.
    /// </para>
    /// <para>
    /// <strong>Every</strong> match is collected, not the first. A connection string can name the
    /// key more than once - including inside a quoted value - and Npgsql and a first-match guard
    /// would then disagree about which database is being targeted. Disagreement is the bypass, so
    /// more than one distinct value is treated as "not named" and refused.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"(^|;)\s*(database|db|initial\s+catalog)\s*=\s*(?<value>[^;]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex DatabaseKeyRegex();

    /// <summary>
    /// Extracts the database name, or an empty string when it is absent or ambiguous.
    /// </summary>
    public static string ReadDatabaseName(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return string.Empty;
        }

        var values = new List<string>();

        foreach (Match match in DatabaseKeyRegex().Matches(connectionString))
        {
            var value = match.Groups["value"].Value.Trim().Trim(DoubleQuote, SingleQuote).Trim();

            if (value.Length > 0 && !values.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                values.Add(value);
            }
        }

        // Zero means nothing to check. More than one means the guard and the driver could pick
        // different databases. Both are refusals, because safety cannot be established.
        return values.Count == 1 ? values[0] : string.Empty;
    }

    /// <summary>
    /// Whether a database name is one this policy protects. Compared case-insensitively: that is
    /// the fail-closed direction, since it refuses more spellings rather than fewer.
    /// </summary>
    public static bool IsProtected(string? database) =>
        !string.IsNullOrWhiteSpace(database)
        && ProtectedDatabases.Contains(database.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the supplied value is the exact acknowledgement token.
    /// </summary>
    /// <remarks>
    /// Compared case-sensitively, matching <c>-ceq</c> in the scaffolding guard, so a
    /// half-remembered lowercase version does not open the evidence database. Surrounding
    /// whitespace is tolerated because a shell adds it; nothing else is.
    /// </remarks>
    public static bool IsAcknowledged(string? acknowledgement) =>
        !string.IsNullOrWhiteSpace(acknowledgement)
        && string.Equals(acknowledgement.Trim(), AcknowledgementToken, StringComparison.Ordinal);

    /// <summary>
    /// Decides whether the design-time tooling may use this connection string.
    /// </summary>
    /// <remarks>
    /// Pure with respect to its inputs: it reads no environment variable and touches no file, so a
    /// test can drive every branch without touching the machine.
    /// </remarks>
    public static DesignTimeTargetDecision Evaluate(
        string? connectionString,
        DesignTimeTargetSource source,
        string? acknowledgement)
    {
        var acknowledged = IsAcknowledged(acknowledgement);

        if (source == DesignTimeTargetSource.None || string.IsNullOrWhiteSpace(connectionString))
        {
            return new DesignTimeTargetDecision(
                false,
                ExitNoConnectionString,
                string.Empty,
                DesignTimeTargetSource.None,
                false,
                acknowledged,
                "No database connection string is configured, so the EF design-time tooling has "
                + "nothing to connect to.");
        }

        var database = ReadDatabaseName(connectionString);

        if (database.Length == 0)
        {
            return new DesignTimeTargetDecision(
                false,
                ExitDatabaseNotNamed,
                string.Empty,
                source,
                false,
                acknowledged,
                "The connection string does not name exactly one database, so this guard cannot "
                + "establish which database would be migrated. Refused because safety cannot be "
                + "established, rather than because it is known to be unsafe.");
        }

        if (!IsProtected(database))
        {
            return new DesignTimeTargetDecision(
                true,
                ExitAllowed,
                database,
                source,
                false,
                acknowledged,
                $"'{database}' is not a protected database.");
        }

        // From here the target IS the evidence database, and both halves of the opt-in are required.
        var explicitTarget = source is DesignTimeTargetSource.ExplicitOverride
            or DesignTimeTargetSource.ExplicitEnvironment;

        if (!explicitTarget)
        {
            return new DesignTimeTargetDecision(
                false,
                ExitProtectedWithoutExplicitTarget,
                database,
                source,
                true,
                acknowledged,
                $"'{database}' is the evidence database, and it was reached from ambient "
                + "configuration - user secrets or appsettings - rather than chosen for this run. "
                + "That is the default nobody chose, and it is refused whether or not "
                + $"{AcknowledgementEnvironmentVariable} is set. Set "
                + $"{DesignTimeDbContextFactory.ConnectionStringEnvironmentVariable} (or "
                + "Database__ConnectionString) deliberately, and supply the acknowledgement.");
        }

        if (!acknowledged)
        {
            return new DesignTimeTargetDecision(
                false,
                ExitProtectedWithoutAcknowledgement,
                database,
                source,
                true,
                false,
                $"'{database}' is the evidence database. Set "
                + $"{AcknowledgementEnvironmentVariable}={AcknowledgementToken} to allow the EF "
                + "design-time tooling to target it.");
        }

        return new DesignTimeTargetDecision(
            true,
            ExitAllowed,
            database,
            source,
            true,
            true,
            $"ALLOWED AGAINST THE EVIDENCE DATABASE '{database}' by explicit target and explicit "
            + "acknowledgement.");
    }
}
