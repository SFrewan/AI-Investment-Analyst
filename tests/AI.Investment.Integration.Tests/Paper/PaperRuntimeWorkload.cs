using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Infrastructure.Policy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-ROLLOUT-1: everything the shipping paper runtime does to the database, driven through the real stores and read
/// sources, with every command captured. The privilege matrix is derived from what this issues - never from table names.
/// </summary>
/// <remarks>
/// The workload: a first save (inserts), an incremental save (header advance and order progress), a mismatched
/// reconciliation with an account state change (the remaining header and order columns), a reload, an RK-1 assessment
/// append and read, the dashboard's paper and risk sources, the runtime environment descriptor and the kill switch.
/// </remarks>
internal static partial class PaperRuntimeWorkload
{
    public const string AccountId = "rollout-derivation";

    /// <summary>Runs the workload on <paramref name="connectionString"/>; returns every command text issued.</summary>
    public static async Task<IReadOnlyList<string>> RunAsync(string connectionString)
    {
        var capture = new CommandCapture();
        var authorization = new ScopedWriteAuthorization();

        AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).AddInterceptors(capture).Options, authorization);

        var account = new PaperAccount(AccountId, Usd);
        account.Fund(M(100_000m), T0);
        var buy = Admit(account, Intent(AccountId, A, "AAA", RiskSide.Buy, 100m, "k-buy", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, buy, 100m, 40m, T0.AddMinutes(2));

        await SaveAsync(Context, authorization, account, "first save");

        FillFrom(account, buy, 100m, 100m, T0.AddMinutes(3));
        await SaveAsync(Context, authorization, account, "incremental save");

        account.Reconcile(new ExternalStatement([new ExternalOrderRecord(buy.Intent.OrderIntentId, 1m)], [new ExternalPositionRecord(A, 1m)], M(1m)), T0.AddMinutes(4));
        account.ChangeState(AccountExecutionState.NoNewPositions, T0.AddMinutes(5), "reconciliation mismatch");
        await SaveAsync(Context, authorization, account, "reconciliation save");

        await using (var db = Context())
        {
            var reloaded = await new EfPaperAccountStore(db).LoadAsync(AccountId) ?? throw new InvalidOperationException("reload found nothing");

            if (reloaded.Snapshot().StateDigest != account.Snapshot().StateDigest)
            {
                throw new InvalidOperationException("the reloaded account does not reproduce the saved one");
            }
        }

        await using (var db = Context())
        {
            var assessment = new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), A, T0, RiskDecision.Accepted,
                [new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 1001m, 50_000m, "USD", RiskReasonCode.None, "within")],
                "rollout@1", "p", "o", "m", "i");

            if (!await new EfRiskAssessmentStore(db).AppendAsync(new RecordedRiskAssessment(assessment, null)))
            {
                throw new InvalidOperationException("risk append refused");
            }
        }

        // PAPER-HARDENING-1A: the runtime's own path - the account and its RK-1 assessment in ONE save - and both consistency checks.
        var atomic = new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), A, T0.AddMinutes(6), RiskDecision.Accepted,
            [new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 1001m, 50_000m, "USD", RiskReasonCode.None, "within")],
            "rollout@1", "p", "o", "m", "i");
        account.RecordDecision(PaperAuditKind.RiskAssessed, T0.AddMinutes(6), "k-atomic", "Accepted|assessment=" + atomic.AssessmentId.ToString("D") + "|policyDigest=p|digest=" + atomic.Digest());

        await using (var db = Context())
        {
            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
            {
                if ((await new EfPaperAccountStore(db).SaveAsync(account, new RecordedRiskAssessment(atomic, null))).Outcome != PaperSaveOutcome.Saved)
                {
                    throw new InvalidOperationException("the atomic save did not commit");
                }
            }
        }

        await using (var db = Context())
        {
            var bounded = await new EfRiskAssessmentSource(db).ConsistencyAsync();
            var full = await new RiskProjectionConsistencyChecker(db).CheckAsync(AccountId, verifyLimitDigests: true);

            if (full.State != RiskProjectionConsistency.Healthy || bounded.State == RiskProjectionConsistency.NotChecked || bounded.MissingAssessmentRows != 0)
            {
                throw new InvalidOperationException($"consistency checks did not answer: account {full.State}, global {bounded.State}");
            }
        }

        await using (var db = Context())
        {
            var risk = await new EfRiskAssessmentSource(db).RecentAsync(10);
            var paper = await new EfPaperExecutionStateSource(db, new EfPaperAccountStore(db), Options.Create(new PaperPersistenceOptions { ObservedAccountId = AccountId })).ReadAsync();
            var environment = await new ConfiguredRuntimeEnvironment(new ConfigurationBuilder().Build(), db).DescribeAsync();
            var killSwitch = await new DatabaseAndEnvironmentKillSwitch(db, new StaticSafety(), NullLogger<DatabaseAndEnvironmentKillSwitch>.Instance).ReadAsync();

            if (risk.State != RiskRecordState.Available || risk.Assessments.Count != 2 || paper.Persistence != PaperPersistenceState.Persisted
                || environment.MigrationState != "Migration17Applied" || killSwitch == Domain.Enums.KillSwitchState.Unknown)
            {
                throw new InvalidOperationException($"read sources did not answer: risk {risk.State}, paper {paper.Persistence}, migration {environment.MigrationState}, kill switch {killSwitch}");
            }
        }

        return capture.Commands;
    }

    private static async Task SaveAsync(Func<AppDbContext> context, ScopedWriteAuthorization authorization, PaperAccount account, string step)
    {
        await using var db = context();

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            var result = await new EfPaperAccountStore(db).SaveAsync(account);

            if (result.Outcome != PaperSaveOutcome.Saved)
            {
                throw new InvalidOperationException(step + ": " + result.Outcome + " " + result.Detail);
            }
        }
    }

    // ---- derivation --------------------------------------------------------------------------------------------

    /// <summary>One table's use: read, inserted, and which columns an UPDATE sets.</summary>
    public sealed record TableUse(bool Select, bool Insert, SortedSet<string> UpdateColumns, bool Delete);

    /// <summary>(table → use) from captured command texts. Catalogue reads (pg_catalog, information_schema) are not table use.</summary>
    public static SortedDictionary<string, TableUse> Derive(IEnumerable<string> commands)
    {
        var uses = new SortedDictionary<string, TableUse>(StringComparer.Ordinal);

        TableUse Use(string table) => uses.TryGetValue(table, out var u) ? u : uses[table] = new TableUse(false, false, new SortedSet<string>(StringComparer.Ordinal), false);

        foreach (var statement in commands.SelectMany(c => c.Split(";", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (Insert().Match(statement) is { Success: true } insert)
            {
                uses[insert.Groups["t"].Value] = Use(insert.Groups["t"].Value) with { Insert = true };
            }
            else if (Update().Match(statement) is { Success: true } update)
            {
                var use = Use(update.Groups["t"].Value);

                foreach (Match column in SetColumn().Matches(update.Groups["set"].Value))
                {
                    use.UpdateColumns.Add(column.Groups["c"].Value);
                }
            }
            else if (Delete().Match(statement) is { Success: true } delete)
            {
                uses[delete.Groups["t"].Value] = Use(delete.Groups["t"].Value) with { Delete = true };
            }

            foreach (Match read in Read().Matches(statement))
            {
                var table = read.Groups["t"].Value;

                if (!read.Groups["schema"].Success || read.Groups["schema"].Value == "public")
                {
                    uses[table] = Use(table) with { Select = true };
                }
            }

            // An UPDATE's WHERE and an INSERT's RETURNING read the table too; SELECT on it is required by PostgreSQL.
            foreach (var t in uses.Where(u => u.Value.UpdateColumns.Count > 0 && !u.Value.Select).Select(u => u.Key).ToList())
            {
                uses[t] = uses[t] with { Select = true };
            }
        }

        return uses;
    }

    /// <summary>The declaration's grants in the same shape.</summary>
    public static SortedDictionary<string, TableUse> Declared(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new SortedDictionary<string, TableUse>(StringComparer.Ordinal);

        foreach (var t in document.RootElement.GetProperty("Tables").EnumerateArray())
        {
            var columns = new SortedSet<string>(t.GetProperty("UpdateColumns").EnumerateArray().Select(c => c.GetString()!), StringComparer.Ordinal);
            var use = new TableUse(t.GetProperty("Select").GetBoolean(), t.GetProperty("Insert").GetBoolean(), columns, false);

            if (use.Select || use.Insert || use.UpdateColumns.Count > 0)
            {
                result[t.GetProperty("Table").GetString()!] = use;
            }
        }

        return result;
    }

    public static string Describe(IReadOnlyDictionary<string, TableUse> uses) => string.Join("\n", uses.Select(u =>
        $"{u.Key}|{(u.Value.Select ? "S" : "-")}{(u.Value.Insert ? "I" : "-")}{(u.Value.Delete ? "D" : "-")}|{string.Join(',', u.Value.UpdateColumns)}"));

    [GeneratedRegex(@"^\s*INSERT\s+INTO\s+""?(?<t>[A-Za-z_][A-Za-z0-9_]*)""?", RegexOptions.IgnoreCase)]
    private static partial Regex Insert();

    [GeneratedRegex(@"^\s*UPDATE\s+""?(?<t>[A-Za-z_][A-Za-z0-9_]*)""?\s+SET\s+(?<set>.+?)\s+WHERE\s", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Update();

    [GeneratedRegex(@"""?(?<c>[A-Za-z_][A-Za-z0-9_]*)""?\s*=\s*@")]
    private static partial Regex SetColumn();

    [GeneratedRegex(@"^\s*DELETE\s+FROM\s+""?(?<t>[A-Za-z_][A-Za-z0-9_]*)""?", RegexOptions.IgnoreCase)]
    private static partial Regex Delete();

    [GeneratedRegex(@"\b(?:FROM|JOIN)\s+(?:""?(?<schema>[A-Za-z_]+)""?\.)?""?(?<t>[A-Za-z_][A-Za-z0-9_]*)""?", RegexOptions.IgnoreCase)]
    private static partial Regex Read();

    private sealed class CommandCapture : DbCommandInterceptor
    {
        private readonly List<string> _commands = [];

        public IReadOnlyList<string> Commands
        {
            get
            {
                lock (_commands)
                {
                    return [.. _commands];
                }
            }
        }

        private void Add(DbCommand command)
        {
            lock (_commands)
            {
                _commands.Add(command.CommandText);
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Add(command); return result; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Add(command); return ValueTask.FromResult(result); }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { Add(command); return result; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Add(command); return ValueTask.FromResult(result); }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { Add(command); return result; }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) { Add(command); return ValueTask.FromResult(result); }
    }

    private sealed class StaticSafety : IOptionsMonitor<SafetyOptions>
    {
        public SafetyOptions CurrentValue { get; } = new();

        public SafetyOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<SafetyOptions, string?> listener) => null;
    }
}
