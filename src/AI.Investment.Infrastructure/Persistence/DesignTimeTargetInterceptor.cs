using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AI.Investment.Infrastructure.Persistence;

/// <summary>
/// Re-checks the targeting policy against the connection the EF tooling is actually opening.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why a second check, when <see cref="DesignTimeDbContextFactory"/> already refuses.</strong>
/// Because the factory's decision can be overridden after it has been made. The EF tooling accepts a
/// <c>--connection</c> argument, and it applies it by calling <c>SetConnectionString</c> on the
/// context the factory just produced. The factory never sees that argument, so a guard that only
/// inspects the string the factory resolved is checking a value that is no longer in force.
/// </para>
/// <para>
/// This is not theoretical; it was measured. With the factory resolving
/// <c>ai_investment_tests</c> - a database holding all 13 migrations, which must therefore report
/// nothing pending - <c>dotnet ef migrations list --connection &lt;other database&gt;</c> reported all
/// 13 as pending, which is only possible if the override was in force. The same override on
/// <c>database update</c> would have applied schema to whatever <c>--connection</c> named, with the
/// factory's guard satisfied by a harmless target.
/// </para>
/// <para>
/// So the last word belongs to whatever is about to be opened. By the time a connection opens, the
/// question "did the operator choose this deliberately" is already settled - passing
/// <c>--connection</c> is nothing but deliberate - so what remains to check is the acknowledgement.
/// A protected database without the exact token is refused here, whatever the factory concluded
/// earlier.
/// </para>
/// <para>
/// Design-time only: this interceptor is attached by <see cref="DesignTimeDbContextFactory"/> and by
/// nothing else, so no connection opened by the running application passes through it.
/// </para>
/// </remarks>
public sealed class DesignTimeTargetInterceptor : DbConnectionInterceptor
{
    /// <summary>
    /// Returns a refusal message for a connection about to be opened, or <c>null</c> to allow it.
    /// </summary>
    /// <remarks>
    /// Pure, so the matrix can be driven without a database. <paramref name="database"/> is what the
    /// driver itself reports it is connected to, which is a stronger fact than re-parsing a
    /// connection string - though the string is used as a fallback when the driver has not yet
    /// resolved a name.
    /// </remarks>
    public static string? Refuse(string? database, string? connectionString, string? acknowledgement)
    {
        var name = string.IsNullOrWhiteSpace(database)
            ? DesignTimeTargetPolicy.ReadDatabaseName(connectionString)
            : database.Trim();

        if (!DesignTimeTargetPolicy.IsProtected(name))
        {
            return null;
        }

        if (DesignTimeTargetPolicy.IsAcknowledged(acknowledgement))
        {
            return null;
        }

        return
            "REFUSED: the EF design-time tooling may not open a connection to this database." +
            Environment.NewLine + Environment.NewLine +
            $"'{name}' is the evidence database. Set " +
            $"{DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable}=" +
            $"{DesignTimeTargetPolicy.AcknowledgementToken} to allow it." +
            Environment.NewLine + Environment.NewLine +
            "This check runs on the connection actually being opened, so it still applies when the " +
            "target was supplied with the tooling's --connection argument rather than resolved from " +
            "configuration." +
            Environment.NewLine +
            $"  refusal code: {DesignTimeTargetPolicy.ExitProtectedWithoutAcknowledgement}";
    }

    private static void Guard(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var refusal = Refuse(
            connection.Database,
            connection.ConnectionString,
            Environment.GetEnvironmentVariable(DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable));

        if (refusal is not null)
        {
            throw new InvalidOperationException(refusal);
        }
    }

    /// <inheritdoc />
    public override InterceptionResult ConnectionOpening(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result)
    {
        Guard(connection);
        return base.ConnectionOpening(connection, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        Guard(connection);
        return base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
    }
}
