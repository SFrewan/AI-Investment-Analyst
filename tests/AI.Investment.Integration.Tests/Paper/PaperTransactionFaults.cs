using System.Data.Common;
using System.Text.RegularExpressions;
using AI.Investment.Tests.PaperSoak;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>Thrown by the PAPER-HARDENING-1A transaction fault injectors. Never caught by shipping code.</summary>
public sealed class InjectedTransactionFaultException(string point) : Exception("injected transaction fault: " + point)
{
    public string Point { get; } = point;
}

/// <summary>
/// PAPER-HARDENING-1A: fails a save at a chosen point INSIDE its one transaction - before or after the command that writes
/// a named table, or just before COMMIT - so a test can prove nothing partial is ever durable. Test-side only: an EF
/// interceptor added to a test's own context options, never a shipping seam.
/// </summary>
public sealed partial class TransactionFault : DbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly string? _table;
    private readonly bool _after;
    private readonly bool _beforeCommit;
    private readonly Func<Exception> _create;

    private TransactionFault(string? table, bool after, bool beforeCommit, Func<Exception>? create)
    {
        _table = table;
        _after = after;
        _beforeCommit = beforeCommit;
        _create = create ?? (() => new InjectedTransactionFaultException(Describe()));
    }

    /// <summary>Fails before the first write command of the save runs, whatever its table.</summary>
    public static TransactionFault BeforeFirstWrite(Func<Exception>? create = null) => new(null, after: false, beforeCommit: false, create);

    /// <summary>Fails before the first command that inserts into, or updates, <paramref name="table"/> runs.</summary>
    public static TransactionFault Before(string table, Func<Exception>? create = null) => new(table, after: false, beforeCommit: false, create);

    /// <summary>Fails after the first command that inserts into, or updates, <paramref name="table"/> has run.</summary>
    public static TransactionFault After(string table, Func<Exception>? create = null) => new(table, after: true, beforeCommit: false, create);

    /// <summary>Fails immediately before COMMIT, after every command ran.</summary>
    public static TransactionFault BeforeCommit(Func<Exception>? create = null) => new(null, after: false, beforeCommit: true, create);

    /// <summary>How many times it fired.</summary>
    public int Fired { get; private set; }

    public string Describe() => _beforeCommit ? "before COMMIT" : _table is null ? "before the first write" : (_after ? "after " : "before ") + _table + " SQL";

    private bool Matches(DbCommand command) =>
        !_beforeCommit && Fired == 0 && WriteTo().Matches(command.CommandText).Any(m => _table is null || string.Equals(m.Groups["t"].Value, _table, StringComparison.Ordinal));

    private Exception Fire()
    {
        Fired++;

        return _create();
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
        !_after && Matches(command) ? throw Fire() : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        !_after && Matches(command) ? throw Fire() : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
        _after && Matches(command) ? throw Fire() : base.ReaderExecutedAsync(command, eventData, result, cancellationToken);

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default) =>
        _after && Matches(command) ? throw Fire() : base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);

    public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
        _beforeCommit && Fired == 0 ? throw Fire() : ValueTask.FromResult(result);

    [GeneratedRegex(@"(?:INSERT INTO|UPDATE)\s+""?(?<t>[a-z_]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex WriteTo();
}

/// <summary>The soak's in-transaction BeforeRisk seam: fails as the risk_assessments insert is about to run.</summary>
public static class SoakTransactionFaults
{
    public static TransactionFault BeforeRisk() => TransactionFault.Before("risk_assessments", () => new InjectedSoakFaultException(SoakFault.BeforeRisk));
}
