using System.Globalization;
using System.Net;
using Npgsql;

namespace AI.Investment.Api.Tests;

/// <summary>The store a Fault[2] evaluation was explicitly told to read, as its connection string states it.</summary>
/// <param name="Host">The single literal host (an IP address or <c>localhost</c>).</param>
/// <param name="Port">The port.</param>
/// <param name="Database">The database name.</param>
internal sealed record GateSixStoreTarget(string Host, int Port, string Database);

/// <summary>What the opened PostgreSQL session reports about itself.</summary>
/// <param name="Database"><c>current_database()</c>.</param>
/// <param name="ServerAddress"><c>host(inet_server_addr())</c>; null over a Unix-domain socket.</param>
/// <param name="ServerPort"><c>inet_server_port()</c>; null over a Unix-domain socket.</param>
/// <param name="TransactionReadOnly"><c>current_setting('transaction_read_only')</c>.</param>
internal sealed record GateSixObservedSession(string Database, string? ServerAddress, int? ServerPort, string TransactionReadOnly);

/// <summary>A refusal to evaluate the store. Always raised before the step it guards.</summary>
internal sealed class GateSixStoreTargetRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// The fail-closed boundary that decides whether the gated store evaluation may read a store at all.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Three checks, each before the step it protects.</strong>
/// <see cref="RequireExplicitReadOnlyTarget"/> runs before any service or connection exists: an explicit
/// <c>Database__ConnectionString</c> must be present in the process environment, name exactly one literal host, a port
/// and a database, and request <c>-c default_transaction_read_only=on</c> with no contrary setting.
/// <see cref="RequireEffectiveTargetIsExplicit"/> runs after the host has resolved its database context and before any
/// connection is opened: the connection string the context will actually use must be that explicit string, so a user
/// secret, a stored user environment or any other configuration source can never become the target silently.
/// <see cref="VerifySession"/> runs after the connection is opened and before any evaluation read: the session itself
/// must report the expected database, the expected server address and port, and <c>transaction_read_only = on</c>.
/// </para>
/// <para>
/// <strong>What it deliberately does not do.</strong> It never discovers, infers or substitutes a target, keeps no
/// list of known databases, and does no name resolution: a host that is neither an IP literal nor <c>localhost</c> is
/// refused because its identity could not be verified without resolving it. It holds no connection, reads no
/// environment itself (callers pass a reader), and has no clock.
/// </para>
/// </remarks>
internal static class GateSixStoreTargetGuard
{
    public const string GateVariable = "AIINV_GATE6_FAULT2_EVALUATION";

    public const string ConnectionStringVariable = "Database__ConnectionString";

    public const string ReadOnlySetting = "default_transaction_read_only";

    /// <summary>The gate is open only when the variable is exactly <c>1</c>.</summary>
    public static bool IsGateOpen(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return string.Equals(environment(GateVariable), "1", StringComparison.Ordinal);
    }

    /// <summary>Phase 1: the explicit, read-only target, or a refusal. No service, provider or connection is touched.</summary>
    public static GateSixStoreTarget RequireExplicitReadOnlyTarget(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var explicitConnectionString = environment(ConnectionStringVariable);

        if (string.IsNullOrWhiteSpace(explicitConnectionString))
        {
            throw Refuse($"No explicit {ConnectionStringVariable} is supplied. The store evaluation never falls back to a "
                + "user secret, a stored user environment or any default configuration.");
        }

        NpgsqlConnectionStringBuilder builder;

        try
        {
            builder = new NpgsqlConnectionStringBuilder(explicitConnectionString);
        }
        catch (ArgumentException)
        {
            throw Refuse($"The explicit {ConnectionStringVariable} is not a readable connection string.");
        }

        var host = builder.Host?.Trim();

        if (string.IsNullOrEmpty(host) || host.Contains(',', StringComparison.Ordinal))
        {
            throw Refuse("The explicit target must name exactly one host.");
        }

        if (!IsLiteralHost(host))
        {
            throw Refuse($"The explicit host '{host}' is neither an IP address nor localhost; its identity cannot be verified "
                + "without resolving it, so it is refused.");
        }

        if (string.IsNullOrWhiteSpace(builder.Database))
        {
            throw Refuse("The explicit target must name its database.");
        }

        if (builder.Port <= 0)
        {
            throw Refuse("The explicit target must name a port.");
        }

        RequireReadOnlyOption(builder.Options);

        return new GateSixStoreTarget(host, builder.Port, builder.Database!);
    }

    /// <summary>
    /// Phase 2: the connection string the database context will actually use must be the explicit one. Called before
    /// any connection is opened.
    /// </summary>
    public static void RequireEffectiveTargetIsExplicit(string? explicitConnectionString, string? effectiveConnectionString)
    {
        if (string.IsNullOrWhiteSpace(explicitConnectionString)
            || !string.Equals(explicitConnectionString, effectiveConnectionString, StringComparison.Ordinal))
        {
            throw Refuse("The connection string the store context would use is not the explicit one; another configuration "
                + "source has taken precedence. Nothing is opened.");
        }
    }

    /// <summary>
    /// Phase 3: the opened session must be the expected database on the expected server, with read-only transactions.
    /// Returns the verified server identity. Called before any evaluation read.
    /// </summary>
    public static string VerifySession(GateSixStoreTarget expected, GateSixObservedSession observed)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(observed);

        if (!string.Equals(observed.Database, expected.Database, StringComparison.Ordinal))
        {
            throw Refuse($"The session is connected to '{observed.Database}', not the explicit target '{expected.Database}'.");
        }

        if (observed.ServerAddress is null || observed.ServerPort is null)
        {
            throw Refuse("The session reports no TCP server address; its server identity cannot be verified.");
        }

        if (observed.ServerPort != expected.Port)
        {
            throw Refuse(string.Create(CultureInfo.InvariantCulture,
                $"The session's server port {observed.ServerPort} is not the explicit port {expected.Port}."));
        }

        if (!AddressMatches(expected.Host, observed.ServerAddress))
        {
            throw Refuse($"The session's server address '{observed.ServerAddress}' is not the explicit host '{expected.Host}'.");
        }

        if (!string.Equals(observed.TransactionReadOnly, "on", StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse($"The session's transaction_read_only is '{observed.TransactionReadOnly}', not 'on'.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{observed.ServerAddress}:{observed.ServerPort}");
    }

    /// <summary>
    /// Every <c>default_transaction_read_only</c> setting in the libpq-style options must be <c>on</c>, and there must be
    /// at least one. An options string that cannot be read token by token is refused rather than guessed at.
    /// </summary>
    private static void RequireReadOnlyOption(string? options)
    {
        if (string.IsNullOrWhiteSpace(options))
        {
            throw Refuse($"The explicit target does not request read-only transactions (Options=-c {ReadOnlySetting}=on).");
        }

        if (options.Contains('\\', StringComparison.Ordinal) || options.Contains('\'', StringComparison.Ordinal) || options.Contains('"', StringComparison.Ordinal))
        {
            throw Refuse("The explicit Options use escaping or quoting that is not read here; they are refused.");
        }

        var tokens = options.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var readOnlyValues = new List<string>();

        for (var i = 0; i < tokens.Length; i++)
        {
            string setting;

            if (tokens[i] == "-c")
            {
                if (i + 1 >= tokens.Length)
                {
                    throw Refuse("The explicit Options end with '-c' and no setting.");
                }

                setting = tokens[++i];
            }
            else if (tokens[i].StartsWith("--", StringComparison.Ordinal))
            {
                setting = tokens[i][2..];
            }
            else if (tokens[i].StartsWith("-c", StringComparison.Ordinal))
            {
                setting = tokens[i][2..];
            }
            else
            {
                throw Refuse($"The explicit Options contain '{tokens[i]}', which is not a '-c name=value' setting.");
            }

            var separator = setting.IndexOf('=', StringComparison.Ordinal);

            if (separator <= 0)
            {
                throw Refuse($"The explicit Options setting '{setting}' has no value.");
            }

            var name = setting[..separator].Replace('-', '_').ToLowerInvariant();

            if (name == ReadOnlySetting)
            {
                readOnlyValues.Add(setting[(separator + 1)..]);
            }
        }

        if (readOnlyValues.Count == 0)
        {
            throw Refuse($"The explicit Options do not set {ReadOnlySetting}=on.");
        }

        if (readOnlyValues.Any(v => !string.Equals(v, "on", StringComparison.OrdinalIgnoreCase)))
        {
            throw Refuse($"The explicit Options set {ReadOnlySetting} to something other than 'on'.");
        }
    }

    private static bool IsLiteralHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out _);

    private static bool AddressMatches(string expectedHost, string observedAddress)
    {
        if (!IPAddress.TryParse(observedAddress, out var observed))
        {
            return false;
        }

        if (string.Equals(expectedHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.IsLoopback(observed);
        }

        return IPAddress.TryParse(expectedHost, out var expected) && expected.Equals(observed);
    }

    private static GateSixStoreTargetRefusedException Refuse(string message) => new(message);
}
