using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AI.Investment.Infrastructure.Configuration;

/// <summary>PAPER-ENV-1: what kind of environment this host is. Declared in configuration, never inferred.</summary>
public enum EnvironmentClass
{
    /// <summary>Not declared. Behaves exactly as before PAPER-ENV-1: Database:ConnectionString, no paper environment.</summary>
    Unknown = 0,

    Production = 1,

    /// <summary>The dedicated non-production paper environment. Its database comes only from PaperEnvironment:DatabaseConnection.</summary>
    ControlledPaperEnvironment = 2,

    Test = 3,

    Development = 4,
}

/// <summary>
/// PAPER-ENV-1 configuration contract (section <c>PaperEnvironment</c>). Every flag defaults to its safe value, and the
/// guard refuses any other value: an environment existing is not an authorisation to execute.
/// </summary>
public sealed class PaperEnvironmentOptions
{
    public const string SectionName = "PaperEnvironment";

    /// <summary>The key that declares the environment class: <c>Environment:Class</c>.</summary>
    public const string ClassKey = "Environment:Class";

    /// <summary>The paper database. Required in a ControlledPaperEnvironment; there is no fallback to Database:ConnectionString.</summary>
    public string? DatabaseConnection { get; set; }

    /// <summary>The database the paper connection must name and the server must report.</summary>
    public string ExpectedDatabaseName { get; set; } = PaperEnvironmentGuard.PaperDatabaseName;

    public string ExecutionMode { get; set; } = "Disabled";

    public bool PaperRuntimeWriterEnabled { get; set; }

    public bool LiveVenueEnabled { get; set; }

    public bool RealSecurityPaperEnabled { get; set; }
}

/// <summary>
/// PAPER-ENV-1: the deterministic environment guard. Pure except <see cref="VerifyServerIdentity"/>, which asks the
/// database which database it is.
/// </summary>
public static class PaperEnvironmentGuard
{
    public const string PaperDatabaseName = "ai_investment_paper";

    public const string PaperEnvironmentUnavailable = "PaperEnvironmentUnavailable";
    public const string ProductionDatabaseName = "ProductionDatabaseName";
    public const string ProductionIdentity = "ProductionIdentity";
    public const string UnexpectedPaperDatabase = "UnexpectedPaperDatabase";
    public const string PaperSettingsOnProductionHost = "PaperSettingsOnProductionHost";
    public const string ExecutionNotDisabled = "ExecutionNotDisabled";
    public const string RuntimeWriterEnabled = "RuntimeWriterEnabled";
    public const string LiveVenueEnabled = "LiveVenueEnabled";
    public const string RealSecurityPaperEnabled = "RealSecurityPaperEnabled";
    public const string ServerReportsProduction = "ServerReportsProduction";
    public const string ServerReportsUnexpectedDatabase = "ServerReportsUnexpectedDatabase";
    public const string PaperDatabaseUnreachable = "PaperDatabaseUnreachable";

    /// <summary>The declared class. Absent or unrecognised is Unknown, which keeps the pre-PAPER-ENV-1 behaviour.</summary>
    public static EnvironmentClass Classify(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return Enum.TryParse<EnvironmentClass>(configuration[PaperEnvironmentOptions.ClassKey], ignoreCase: false, out var value) && Enum.IsDefined(value)
            ? value
            : EnvironmentClass.Unknown;
    }

    /// <summary>Every reason this configuration may not run. Empty is the only "go".</summary>
    public static IReadOnlyList<string> Evaluate(EnvironmentClass environment, PaperEnvironmentOptions paper, string? productionConnection)
    {
        ArgumentNullException.ThrowIfNull(paper);

        var refusals = new List<string>();

        if (environment == EnvironmentClass.Production && !string.IsNullOrWhiteSpace(paper.DatabaseConnection))
        {
            refusals.Add(PaperSettingsOnProductionHost);
        }

        if (environment != EnvironmentClass.ControlledPaperEnvironment)
        {
            return refusals;
        }

        if (string.IsNullOrWhiteSpace(paper.DatabaseConnection))
        {
            refusals.Add(PaperEnvironmentUnavailable);
        }
        else
        {
            var target = Parse(paper.DatabaseConnection);

            if (string.Equals(target.Database, PaperDeploymentPreflight.ProductionDatabaseName, StringComparison.Ordinal))
            {
                refusals.Add(ProductionDatabaseName);
            }

            if (!string.Equals(target.Database, paper.ExpectedDatabaseName, StringComparison.Ordinal) || !IsAcceptablePaperName(paper.ExpectedDatabaseName))
            {
                refusals.Add(UnexpectedPaperDatabase);
            }

            if (!string.IsNullOrWhiteSpace(productionConnection) && SameIdentity(target, Parse(productionConnection)))
            {
                refusals.Add(ProductionIdentity);
            }
        }

        if (!string.Equals(paper.ExecutionMode, "Disabled", StringComparison.Ordinal))
        {
            refusals.Add(ExecutionNotDisabled);
        }

        if (paper.PaperRuntimeWriterEnabled)
        {
            refusals.Add(RuntimeWriterEnabled);
        }

        if (paper.LiveVenueEnabled)
        {
            refusals.Add(LiveVenueEnabled);
        }

        if (paper.RealSecurityPaperEnabled)
        {
            refusals.Add(RealSecurityPaperEnabled);
        }

        return refusals;
    }

    /// <summary>
    /// The connection the platform's database context uses. A ControlledPaperEnvironment gets its paper connection or
    /// an exception - never Database:ConnectionString, which on a development machine names Production.
    /// </summary>
    public static string? ResolveDatabaseConnection(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var environment = Classify(configuration);
        var production = configuration[$"{DatabaseOptions.SectionName}:ConnectionString"];

        if (environment != EnvironmentClass.ControlledPaperEnvironment)
        {
            var refusals = Evaluate(environment, Bind(configuration), production);

            return refusals.Count == 0 ? production : throw new PaperEnvironmentRefusedException(refusals);
        }

        var paper = Bind(configuration);
        var paperRefusals = Evaluate(environment, paper, production);

        return paperRefusals.Count == 0 ? paper.DatabaseConnection : throw new PaperEnvironmentRefusedException(paperRefusals);
    }

    /// <summary>C: asks the paper database which database it is. A server that answers ai_investment, or anything but the expected name, refuses.</summary>
    public static IReadOnlyList<string> VerifyServerIdentity(string paperConnection, string expectedDatabase)
    {
        try
        {
            using var connection = new NpgsqlConnection(paperConnection);
            connection.Open();
            using var command = new NpgsqlCommand("SELECT current_database()", connection);

            return Identity(Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture), expectedDatabase);
        }
        catch (NpgsqlException)
        {
            return [PaperDatabaseUnreachable];
        }
    }

    /// <summary>The pure half of <see cref="VerifyServerIdentity"/>.</summary>
    public static IReadOnlyList<string> Identity(string? reported, string expectedDatabase) =>
        string.Equals(reported, PaperDeploymentPreflight.ProductionDatabaseName, StringComparison.Ordinal) ? [ServerReportsProduction]
        : !string.Equals(reported, expectedDatabase, StringComparison.Ordinal) ? [ServerReportsUnexpectedDatabase]
        : [];

    public static PaperEnvironmentOptions Bind(IConfiguration configuration)
    {
        var options = new PaperEnvironmentOptions();
        configuration.GetSection(PaperEnvironmentOptions.SectionName).Bind(options);

        return options;
    }

    /// <summary>The real paper database, or a disposable rehearsal clone; never a production or *_tests name.</summary>
    private static bool IsAcceptablePaperName(string name) =>
        string.Equals(name, PaperDatabaseName, StringComparison.Ordinal) || PaperDeploymentPreflight.IsDisposableName(name);

    private static (string Host, int Port, string Database) Parse(string connection)
    {
        var builder = new NpgsqlConnectionStringBuilder(connection);
        var host = (builder.Host ?? "localhost").Trim().ToLowerInvariant();

        return (host is "127.0.0.1" or "::1" or "[::1]" ? "localhost" : host, builder.Port, builder.Database ?? string.Empty);
    }

    private static bool SameIdentity((string Host, int Port, string Database) a, (string Host, int Port, string Database) b) =>
        a.Port == b.Port && string.Equals(a.Host, b.Host, StringComparison.Ordinal) && string.Equals(a.Database, b.Database, StringComparison.Ordinal);
}

/// <summary>The host's configuration may not run as declared. Carries refusal codes only - never a connection string.</summary>
public sealed class PaperEnvironmentRefusedException(IReadOnlyList<string> refusals)
    : InvalidOperationException("Environment configuration refused: " + string.Join(", ", refusals) + ". A paper environment never falls back to the Production database.")
{
    public IReadOnlyList<string> Refusals { get; } = refusals;
}

/// <summary>
/// Refuses host start (ValidateOnStart on DatabaseOptions) when the environment guard refuses, and - for a paper
/// environment - when the server does not identify as the expected paper database.
/// </summary>
public sealed class PaperEnvironmentStartupValidation(IConfiguration configuration) : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        var environment = PaperEnvironmentGuard.Classify(configuration);
        var paper = PaperEnvironmentGuard.Bind(configuration);
        var refusals = PaperEnvironmentGuard.Evaluate(environment, paper, configuration[$"{DatabaseOptions.SectionName}:ConnectionString"]).ToList();

        if (environment == EnvironmentClass.ControlledPaperEnvironment && refusals.Count == 0)
        {
            refusals.AddRange(PaperEnvironmentGuard.VerifyServerIdentity(paper.DatabaseConnection!, paper.ExpectedDatabaseName));
        }

        return refusals.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail("Environment configuration refused: " + string.Join(", ", refusals));
    }
}
