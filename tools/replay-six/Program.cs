using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AI.Investment.Application;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.Investment.Tools.ReplaySix;

/// <summary>Development, as the acquisitions and the five recoveries ran under. Checked again through the policy context.</summary>
internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "replay-six";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}

/// <summary>
/// The six-member Category-E replay (F8.14, hardened in F8.16). NOT the five-member recovery: tools/replay-recover is untouched.
/// </summary>
/// <remarks>
/// Modes (exactly one):
/// <c>--verify-inputs --repository &lt;root&gt;</c> - database-free: the 12 durable files and the normaliser's counts.
/// <c>--census --repository &lt;root&gt; [--out &lt;file&gt;]</c> - read-only, single-snapshot census of the explicit target.
/// <c>--execute --phase rehearsal|real --repository &lt;root&gt; --authorization &lt;file&gt; --authorization-digest &lt;hex&gt;</c> -
/// the ordered replay, only after every guard in ReplaySixContract.cs passes. Evidence goes to the fixed, digest-keyed
/// tools/replay-six/evidence/&lt;digest&gt;/. The target comes only from AIINV_REPLAY_TARGET. This tool creates no authorisation,
/// no backup and no restore.
/// Exit codes: 0 all six executed; 2 usage; 5 refused before any write; 6 stopped without a recovery state; 7 recovery required.
/// </remarks>
internal static class Program
{
    private static readonly string LockPath = Path.Combine(Path.GetTempPath(), "aiinv-replay-six.lock");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        Console.WriteLine("replay-six: six-member Category-E replay tool. No provider. No acquisition. No backup.");

        var command = ReplayCommandLineParser.Parse(args);

        if (command is null)
        {
            Console.WriteLine("usage: replay-six --verify-inputs --repository <root>");
            Console.WriteLine("       replay-six --census --repository <root> [--out <file>]   (read-only; target from AIINV_REPLAY_TARGET)");
            Console.WriteLine("       replay-six --execute --phase rehearsal|real --repository <root> --authorization <file> --authorization-digest <hex>");

            return 2;
        }

        var repository = Path.GetFullPath(command.Repository);

        if (!File.Exists(Path.Combine(repository, "AI-Investment-Analyst.sln")))
        {
            Console.WriteLine("STOP: --repository is not the repository root.");

            return 2;
        }

        return command.Mode switch
        {
            ReplayToolMode.Execute => await ExecuteAsync(command, repository).ConfigureAwait(false),
            ReplayToolMode.Census => await CensusModeAsync(command, repository).ConfigureAwait(false),
            _ => await VerifyInputsAsync(repository).ConfigureAwait(false),
        };
    }

    // ---- database-free input verification ---------------------------------------------------------------------------

    private static async Task<int> VerifyInputsAsync(string repository)
    {
        var archiveRoot = DurableRoot(repository);
        var failures = ReplayArchive.CheckRoot(repository, archiveRoot).ToList();

        // A container with no reachable database: the connection string names port 1 and is never opened here.
        await using var provider = BuildProvider(repository, archiveRoot, "Host=127.0.0.1;Port=1;Database=replay_six_no_database;Username=none;Password=none;Timeout=1;Pooling=false");

        foreach (var member in ReplaySixMembers.Ordered())
        {
            var (payloadPath, sidecarPath) = ReplayArchive.PathsFor(archiveRoot, member.ContentHash);
            var payload = File.Exists(payloadPath) ? await File.ReadAllBytesAsync(payloadPath).ConfigureAwait(false) : null;
            var sidecar = File.Exists(sidecarPath) ? await File.ReadAllBytesAsync(sidecarPath).ConfigureAwait(false) : null;
            var memberFailures = ReplayInputVerification.Verify(member, payload, sidecar).ToList();

            if (payload is not null)
            {
                var probe = await ProbeAsync(provider, member, payload).ConfigureAwait(false);

                if (probe.Quarantined || probe.Admitted != member.ExpectedObservations || probe.Rejected != member.ExpectedRejectedRows)
                {
                    memberFailures.Add(member.Symbol + ": normaliser " + probe.Admitted.ToString(CultureInfo.InvariantCulture) + "/"
                        + probe.Rejected.ToString(CultureInfo.InvariantCulture) + " is not the pinned count");
                }
            }

            Console.WriteLine(FormattableString.Invariant($"  {member.Order}. {member.Symbol,-8} run {member.RunId}  expect +{member.ExpectedObservations}  {(memberFailures.Count == 0 ? "inputs verified" : "FAILED")}"));
            failures.AddRange(memberFailures);
        }

        foreach (var failure in failures)
        {
            Console.WriteLine("  FAIL " + failure);
        }

        Console.WriteLine("input set digest " + ReplaySixMembers.InputSetDigest());

        return failures.Count == 0 ? 0 : 1;
    }

    // ---- read-only census --------------------------------------------------------------------------------------------

    /// <summary>O-3 steps 3, 6 and 11: the deterministic census, read-only and in one snapshot.</summary>
    private static async Task<int> CensusModeAsync(ReplayCommandLine command, string repository)
    {
        var (target, failures) = ReplayTargetGuard.RequireCensusTarget(Environment.GetEnvironmentVariable);
        var refusals = failures.ToList();
        refusals.AddRange(ReplayEnvironmentGuard.CheckVariables(ProcessEnvironment()));

        if (target is null || refusals.Count > 0)
        {
            return Refuse(refusals);
        }

        await using var provider = BuildProvider(repository, DurableRoot(repository), target.ConnectionFor(readOnly: true));

        var session = await DatabasePort.ObserveSessionAsync(provider).ConfigureAwait(false);
        var sessionFailures = ReplayTargetGuard.VerifySession(target, session, expectReadOnly: true);

        if (sessionFailures.Count > 0)
        {
            return Refuse(sessionFailures);
        }

        var census = await DatabasePort.CensusAsync(provider).ConfigureAwait(false);
        var digest = census.Digest();

        foreach (var (table, row) in census.Tables.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            Console.WriteLine(FormattableString.Invariant($"  {table,-40} {row.Rows,12} {row.Checksum}"));
        }

        Console.WriteLine("census digest " + digest + " (" + target.Database + " at " + session.Address + ":" + session.Port?.ToString(CultureInfo.InvariantCulture) + " as " + session.CurrentUser + ", read-only)");

        if (command.Out is not null)
        {
            await using var stream = new FileStream(Path.GetFullPath(command.Out), FileMode.CreateNew, FileAccess.Write);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                Schema = "replay-census@1",
                Database = target.Database,
                Server = session.Address + ":" + session.Port?.ToString(CultureInfo.InvariantCulture),
                User = session.CurrentUser,
                TakenAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Digest = digest,
                census.RelationsDigest,
                census.ColumnsDigest,
                census.MigrationsDigest,
                Tables = census.Tables.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => new { Table = t.Key, t.Value.Rows, Checksum = t.Value.Checksum.ToString(CultureInfo.InvariantCulture) }),
            }, Json))).ConfigureAwait(false);
        }

        return 0;
    }

    // ---- execution --------------------------------------------------------------------------------------------------

    private static async Task<int> ExecuteAsync(ReplayCommandLine command, string repository)
    {
        var phase = command.Phase!.Value;
        var refusals = new List<string>();

        // 1. explicit target: the ONLY variable read for a connection.
        var (target, targetFailures) = ReplayTargetGuard.Require(Environment.GetEnvironmentVariable, phase);

        if (target is null)
        {
            return Refuse(targetFailures);
        }

        // 2. the complete written owner authorisation, bound by its canonical digest. Never created here.
        var authorizationPath = Path.GetFullPath(command.Authorization!);
        var document = File.Exists(authorizationPath) ? await File.ReadAllBytesAsync(authorizationPath).ConfigureAwait(false) : null;
        var (authorization, authorizationFailures) = ReplayAuthorizationGuard.Validate(document, command.AuthorizationDigest, DateTime.UtcNow, phase, target);

        if (authorization is null)
        {
            return Refuse(authorizationFailures);
        }

        // 3. F-07: the running binary's embedded build revision, the checkout, the lock.
        // F8.24 (M-1): the changed paths come from git diff --no-renames --name-status -z, so a move is a deletion plus an addition.
        var metadata = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);

        refusals.AddRange(ReplayRevisionGuard.Check(
            ReplayGit.RevisionFacts(
                repository,
                authorization.ToolCommit,
                metadata.GetValueOrDefault("ReplaySixSourceRevision"),
                metadata.GetValueOrDefault("ReplaySixSourceDirty"),
                File.Exists(LockPath)),
            authorization.ToolCommit));

        // 4. F-05: digest-keyed single use, and for a real phase the committed rehearsal it depends on.
        var evidenceRoot = Path.Combine(repository, "tools", "replay-six", "evidence");
        var existing = Directory.Exists(evidenceRoot)
            ? Directory.EnumerateDirectories(evidenceRoot).Select(d => (Path.GetFileName(d), StartMarkerAuthorizationId(d))).ToList()
            : [];

        refusals.AddRange(ReplayEvidenceLocation.CheckUnconsumed(existing, authorization.AuthorizationDigest, authorization.AuthorizationId));

        // 4b. F8.22/F8.24 check A: backup real identity (no reparse point, final path from the opened handle, one hard link,
        // outside the repository's real path) with size and streamed SHA-256 from that handle; for a real phase the EvidenceCommit
        // with its committed rehearsal evidence read from git objects. Before the lock and any connection. The runner repeats it
        // (check B) immediately before consumption and then holds the backup handle until this method returns.
        using var preconsumption = new ReplayPreconsumption(repository, authorization);

        refusals.AddRange(VerifyPreconsumption(preconsumption));

        // 5. archive root, composition, environment, kill switch, capability, providers (M2) - before any connection.
        var archiveRoot = DurableRoot(repository);
        refusals.AddRange(ReplayArchive.CheckRoot(repository, archiveRoot));

        await using var writeProvider = BuildProvider(repository, archiveRoot, target.ConnectionFor(readOnly: false));
        await using var readProvider = BuildProvider(repository, archiveRoot, target.ConnectionFor(readOnly: true));

        var configuration = writeProvider.GetRequiredService<IConfiguration>();
        var policy = await writeProvider.GetRequiredService<IPolicyContextProvider>().GetAsync().ConfigureAwait(false);
        var ingestionEnabled = policy.TryGetPolicy(Capability.DataIngestion, out var ingestion) && ingestion is { Enabled: true };

        refusals.AddRange(ReplayEnvironmentGuard.Check(new ReplayEnvironmentFacts(
            ProcessEnvironment(),
            policy.EnvironmentName,
            policy.KillSwitch,
            ingestionEnabled,
            writeProvider.GetServices<IDataProvider>().Count(),
            configuration["Providers:Eodhd:Enabled"],
            configuration["Providers:SecEdgar:Enabled"])));

        if (refusals.Count > 0)
        {
            return Refuse(refusals);
        }

        // 6. the lock, then both session identities. Nothing has been written.
        try
        {
            await using var lockStream = new FileStream(LockPath, FileMode.CreateNew, FileAccess.Write);
            await lockStream.WriteAsync(Encoding.UTF8.GetBytes(authorization.AuthorizationDigest)).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return Refuse(["a replay runner lock appeared; another runner is active"]);
        }

        var sessionFailures = new List<string>();

#pragma warning disable CA1031 // Deliberate: a session probe failure refuses the run; nothing has been written.
        try
        {
            sessionFailures.AddRange(ReplayTargetGuard.VerifySession(target, await DatabasePort.ObserveSessionAsync(readProvider).ConfigureAwait(false), expectReadOnly: true));
            sessionFailures.AddRange(ReplayTargetGuard.VerifySession(target, await DatabasePort.ObserveSessionAsync(writeProvider).ConfigureAwait(false), expectReadOnly: false));
        }
        catch (Exception exception)
        {
            sessionFailures.Add("the session identity could not be read: " + exception.GetType().FullName);
        }
#pragma warning restore CA1031

        if (sessionFailures.Count > 0)
        {
            File.Delete(LockPath);

            return Refuse(sessionFailures);
        }

        // 7. the ordered run. The runner classifies its own exceptions; anything escaping it is treated as recovery required.
        var evidenceDirectory = ReplayEvidenceLocation.DirectoryFor(repository, authorization.AuthorizationDigest);
        var port = new DatabasePort(readProvider, writeProvider, archiveRoot, authorization, authorizationPath, evidenceDirectory, preconsumption);
        ReplaySixRunResult result;

#pragma warning disable CA1031 // Deliberate (F-01): an escaping exception is recovery required, never success.
        try
        {
            result = await ReplaySixRunner.RunAsync(port, authorization).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            result = new ReplaySixRunResult(false, true, true, null, [], null, ["the runner itself failed: " + exception.GetType().FullName], 0);
        }
#pragma warning restore CA1031

        var summary = new ReplayRunSummary(
            ReplayRunSummary.SchemaName,
            authorization.AuthorizationId,
            authorization.AuthorizationDigest,
            phase == ReplayPhase.Real ? "real" : "rehearsal",
            authorization.ToolCommit,
            ReplaySixMembers.InputSetDigest(),
            authorization.BaselineCensusDigest,
            target.Host + ":" + target.Port.ToString(CultureInfo.InvariantCulture) + "/" + target.Database + " as " + target.User,
            result.CompletedAllSix,
            result.RecoveryRequired,
            result.RequiredAction(authorization.BackupSha256),
            result.StoppedAt,
            result.TotalInsertedObservations,
            result.WrittenRecords.Select(r => r.FileName).ToList(),
            result.UnwrittenRecord is null,
            result.Failures);

        var evidenceComplete = result.UnwrittenRecord is null;

        if (result.UnwrittenRecord is not null)
        {
            // The strongest deterministic record available when the evidence file itself could not be written.
            await Console.Error.WriteLineAsync("EVIDENCE NOT WRITTEN - the following record exists only here:").ConfigureAwait(false);
            await Console.Error.WriteLineAsync(result.UnwrittenRecord.ToJson()).ConfigureAwait(false);
        }

        if (result.StartMarkerWritten)
        {
#pragma warning disable CA1031 // Deliberate: a summary that cannot be written is reported on stderr and keeps the run recovery-required.
            try
            {
                Directory.CreateDirectory(evidenceDirectory);
                await using var stream = new FileStream(Path.Combine(evidenceDirectory, ReplayEvidenceLocation.SummaryName), FileMode.CreateNew, FileAccess.Write);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(summary.ToJson())).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                evidenceComplete = false;
                await Console.Error.WriteLineAsync("SUMMARY NOT WRITTEN (" + exception.GetType().FullName + "):").ConfigureAwait(false);
                await Console.Error.WriteLineAsync(summary.ToJson()).ConfigureAwait(false);
            }
#pragma warning restore CA1031
        }
        else
        {
            Console.WriteLine(summary.ToJson());
        }

        foreach (var failure in result.Failures)
        {
            Console.WriteLine("  STOP " + failure);
        }

        if (result.RecoveryRequired || (result.StartMarkerWritten && !evidenceComplete))
        {
            // The lock stays: a repeat run must stop until the owner restores the verified backup (M4).
            await Console.Error.WriteLineAsync(ReplayEvidenceRecord.RecoveryAction(authorization.BackupSha256)).ConfigureAwait(false);

            return 7;
        }

        File.Delete(LockPath);
        Console.WriteLine(result.CompletedAllSix ? "all six members executed with the authorised deltas" : result.RequiredAction(authorization.BackupSha256));

        return result.CompletedAllSix ? 0 : 6;
    }

    private static int Refuse(IReadOnlyList<string> refusals)
    {
        Console.WriteLine("REFUSED before any write:");

        foreach (var refusal in refusals)
        {
            Console.WriteLine("  - " + refusal);
        }

        return 5;
    }

    private static string? StartMarkerAuthorizationId(string directory)
    {
        var marker = Path.Combine(directory, ReplayEvidenceLocation.StartMarkerName);

        if (!File.Exists(marker))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(marker));

            return document.RootElement.TryGetProperty("AuthorizationId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- composition ------------------------------------------------------------------------------------------------

    private static string DurableRoot(string repository) =>
        Path.GetFullPath(Path.Combine(repository, ReplaySixMembers.DurableArchiveRelativePath));

    /// <summary>The production composition. Configuration is appsettings plus explicit overrides only: no environment source.</summary>
    private static ServiceProvider BuildProvider(string repository, string archiveRoot, string connectionString)
    {
        var apiDirectory = Path.Combine(repository, "src", "AI.Investment.Api");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(apiDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = connectionString,
                ["RawArchive:RootPath"] = archiveRoot,
                ["Providers:Eodhd:Enabled"] = "false",
                ["Providers:SecEdgar:Enabled"] = "false",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new ToolEnvironment { ContentRootPath = apiDirectory });
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);

        return services.BuildServiceProvider();
    }

    internal static async Task<ReplayNormalizerProbe> ProbeAsync(IServiceProvider provider, ReplayMember member, byte[] payload)
    {
        var source = SourceId.Create(ReplayMember.SourceId);
        var normalizer = provider.GetServices<INormalizer>().Single(n => n.CanNormalize(source, DataCategory.MarketPrices));
        var retrievedAt = DateTime.Parse(member.RetrievedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        var result = await normalizer.NormalizeAsync(new NormalizationInput(
            source,
            DataCategory.MarketPrices,
            IngestionSubject.Create(ReplayMember.SubjectKind, member.SubjectIdentifier),
            ContentHash.Create(member.ContentHash),
            payload,
            retrievedAt)).ConfigureAwait(false);

        return new ReplayNormalizerProbe(
            result.IsQuarantined,
            result.Observations.Count,
            result.RejectedRows,
            result.Observations.Select(o => ReplayDigests.ObservationLine(
                o.Provenance.AsOfUtc, o.Provenance.PublishedAtUtc, o.Provenance.RetrievedAtUtc, o.Value.Canonical,
                o.Provenance.SourceId.Value, o.Provenance.SourceRecordId)).ToList());
    }

    private static Dictionary<string, string> ProcessEnvironment()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            map[(string)entry.Key] = entry.Value as string ?? string.Empty;
        }

        return map;
    }

    /// <summary>Check A. An unexpected failure refuses before the lock: nothing is consumed and nothing is written.</summary>
    private static IReadOnlyList<string> VerifyPreconsumption(ReplayPreconsumption preconsumption)
    {
#pragma warning disable CA1031 // Deliberate: any failure of a write-free verification refuses the run.
        try
        {
            return preconsumption.Verify(holdBackup: false);
        }
        catch (Exception exception)
        {
            return ["authorization-invalid: the pre-consumption verification could not complete (" + exception.GetType().FullName + "); nothing was consumed or written"];
        }
#pragma warning restore CA1031
    }
}

/// <summary>
/// The one database-facing port. Reads use the read-only provider (the session must report read-only); the only write is
/// ArchivedPayloadReplayService.ReplayAsync through the writable provider.
/// </summary>
internal sealed class DatabasePort : IReplaySixPort
{
    private readonly ServiceProvider _read;
    private readonly ServiceProvider _write;
    private readonly string _archiveRoot;
    private readonly ReplayAuthorization _authorization;
    private readonly string _authorizationPath;
    private readonly string _evidenceDirectory;
    private readonly ReplayPreconsumption _preconsumption;

    public DatabasePort(ServiceProvider read, ServiceProvider write, string archiveRoot, ReplayAuthorization authorization, string authorizationPath, string evidenceDirectory, ReplayPreconsumption preconsumption)
    {
        _read = read;
        _write = write;
        _archiveRoot = archiveRoot;
        _authorization = authorization;
        _authorizationPath = authorizationPath;
        _evidenceDirectory = evidenceDirectory;
        _preconsumption = preconsumption;
    }

    public DateTime UtcNow() => DateTime.UtcNow;

    /// <summary>
    /// F8.24 check B: backup identity and bytes re-verified and the committed evidence re-read immediately before the start marker;
    /// on success the backup handle stays open (read sharing only) until the run ends. An exception reaches the runner's pre-write catch.
    /// </summary>
    public Task<IReadOnlyList<string>> VerifyBeforeConsumptionAsync() => Task.FromResult(_preconsumption.Verify(holdBackup: true));

    public (byte[]? Payload, byte[]? Sidecar) ReadInputs(ReplayMember member)
    {
        var (payload, sidecar) = ReplayArchive.PathsFor(_archiveRoot, member.ContentHash);

        return (File.Exists(payload) ? File.ReadAllBytes(payload) : null, File.Exists(sidecar) ? File.ReadAllBytes(sidecar) : null);
    }

    public Task<ReplayNormalizerProbe> ProbeNormalizerAsync(ReplayMember member, byte[] payload) => Program.ProbeAsync(_read, member, payload);

    public static async Task<ReplaySessionFacts> ObserveSessionAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var connection = await OpenAsync(scope).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_database(), host(inet_server_addr()), inet_server_port(), current_setting('transaction_read_only'), "
            + "current_user::text, current_setting('search_path'), (SELECT count(*) FROM pg_namespace WHERE nspname = current_user)";
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        await reader.ReadAsync().ConfigureAwait(false);

        return new ReplaySessionFacts(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6));
    }

    public async Task<ReplayStoreFacts> ReadStoreFactsAsync(ReplayMember member)
    {
        await using var scope = _read.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var lookup = scope.ServiceProvider.GetRequiredService<IArchivedRunLookup>();
        var hash = ContentHash.Create(member.ContentHash);

        var runs = (await lookup.RunsForArchivedPayloadAsync(hash).ConfigureAwait(false))
            .Select(r => new ReplayRunFact(
                r.Id.Value.ToString(),
                r.Request.Subject.Kind,
                r.Request.Subject.Identifier ?? string.Empty,
                r.Request.SourceId.Value,
                r.Request.Category.ToString(),
                r.Outcome.ToString(),
                r.Artifacts.Select(a => a.Value).ToList(),
                r.Request.CorrelationId.ToString()))
            .ToList();

        var closes = await context.Observations.AsNoTracking()
            .CountAsync(o => o.Subject.Identifier == member.SubjectIdentifier && o.Attribute == ReplaySixMembers.CloseAttribute).ConfigureAwait(false);
        var splits = await context.Observations.AsNoTracking()
            .CountAsync(o => o.Subject.Identifier == member.SubjectIdentifier && o.Attribute == ReplaySixMembers.SplitAttribute).ConfigureAwait(false);
        var claimed = await context.ProcessedActions.AsNoTracking()
            .AnyAsync(p => p.IdempotencyKey == member.IdempotencyKey).ConfigureAwait(false);
        var quarantine = await context.QuarantinedPayloads.AsNoTracking()
            .Where(q => q.Id == hash)
            .Select(q => new { q.RuleId, q.QuarantinedAtUtc })
            .SingleOrDefaultAsync().ConfigureAwait(false);

        var connection = await OpenAsync(scope).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend'";
        var sessions = Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);

        return new ReplayStoreFacts(runs, closes, splits, claimed, quarantine?.RuleId, quarantine?.QuarantinedAtUtc, sessions);
    }

    public Task<ReplayCensus> CensusAsync() => CensusAsync(_read);

    /// <summary>F-08: every census statement in one read-only REPEATABLE READ snapshot.</summary>
    public static async Task<ReplayCensus> CensusAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var connection = await OpenAsync(scope).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead).ConfigureAwait(false);

        var tables = new List<(string Schema, string Name)>();

        await using (var list = connection.CreateCommand())
        {
            list.Transaction = transaction;
            list.CommandText = "SELECT n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace "
                + "WHERE c.relkind IN ('r','p') AND n.nspname NOT IN ('pg_catalog','information_schema','pg_toast') AND n.nspname NOT LIKE 'pg_temp%' ORDER BY 1, 2";
            await using var reader = await list.ExecuteReaderAsync().ConfigureAwait(false);

            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                tables.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        var census = new Dictionary<string, ReplayTableCensus>(StringComparer.Ordinal);

        foreach (var (schema, name) in tables)
        {
            var quoted = "\"" + schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\".\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT count(*), coalesce(sum(('x' || substr(md5(x::text), 1, 15))::bit(60)::bigint), 0)::text FROM " + quoted + " x";
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            await reader.ReadAsync().ConfigureAwait(false);
            census[schema + "." + name] = new ReplayTableCensus(reader.GetInt64(0), decimal.Parse(reader.GetString(1), CultureInfo.InvariantCulture));
        }

        var relations = await ScalarTextAsync(connection, transaction,
            "SELECT coalesce(md5(string_agg(n.nspname || '.' || c.relname || ':' || c.relkind::text, ',' ORDER BY n.nspname, c.relname)), '') FROM pg_class c "
            + "JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname NOT IN ('pg_catalog','information_schema','pg_toast') AND n.nspname NOT LIKE 'pg_temp%' AND n.nspname NOT LIKE 'pg_toast_temp%'").ConfigureAwait(false);
        var columns = await ScalarTextAsync(connection, transaction,
            "SELECT coalesce(md5(string_agg(table_schema || '.' || table_name || '.' || column_name || ':' || data_type, ',' ORDER BY table_schema, table_name, ordinal_position)), '') "
            + "FROM information_schema.columns WHERE table_schema NOT IN ('pg_catalog','information_schema')").ConfigureAwait(false);
        var migrations = await ScalarTextAsync(connection, transaction,
            "SELECT coalesce(md5(string_agg(\"MigrationId\" || ':' || \"ProductVersion\", ',' ORDER BY \"MigrationId\")), '') FROM public.\"__EFMigrationsHistory\"").ConfigureAwait(false);

        await transaction.CommitAsync().ConfigureAwait(false);

        return new ReplayCensus(census, relations, columns, migrations);
    }

    public async Task WriteStartMarkerAsync()
    {
        Directory.CreateDirectory(_evidenceDirectory);
        await using var marker = new FileStream(Path.Combine(_evidenceDirectory, ReplayEvidenceLocation.StartMarkerName), FileMode.CreateNew, FileAccess.Write);
        var text = JsonSerializer.Serialize(new
        {
            _authorization.AuthorizationId,
            _authorization.AuthorizationDigest,
            _authorization.ToolCommit,
            Phase = _authorization.Phase.ToString(),
            AuthorizationFile = _authorizationPath,
            StartedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        });
        await marker.WriteAsync(Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
    }

    public async Task<ReplayInvocationFacts> InvokeAsync(ReplayMember member)
    {
        var before = await CountsAsync().ConfigureAwait(false);
        var started = DateTime.UtcNow.AddSeconds(-1);

        ArchivedReplayStatus? status = null;
        string? exceptionType = null;

        await using (var scope = _write.CreateAsyncScope())
        {
            var replay = scope.ServiceProvider.GetRequiredService<IArchivedPayloadReplay>();

#pragma warning disable CA1031 // Deliberate: any failure inside the replay is classified and recorded, then the run stops. It is never retried.
            try
            {
                status = (await replay.ReplayAsync(ContentHash.Create(member.ContentHash)).ConfigureAwait(false)).Status;
            }
            catch (Exception exception)
            {
                exceptionType = exception.GetType().FullName;
            }
#pragma warning restore CA1031
        }

        var after = await CountsAsync().ConfigureAwait(false);

        await using var read = _read.CreateAsyncScope();
        var context = read.ServiceProvider.GetRequiredService<AppDbContext>();

        var audits = (await context.AuditRecords.AsNoTracking()
                .Where(a => a.OccurredAtUtc >= started && a.ActionType == "normalization.record")
                .ToListAsync().ConfigureAwait(false))
            .Where(a => string.Equals(a.CorrelationId.ToString(), member.CorrelationId, StringComparison.Ordinal))
            .OrderBy(a => a.AuditRecordId)
            .Select(a => new ReplayAuditFact(a.AuditRecordId.ToString("d"), a.EventType, a.Outcome?.ToString()))
            .ToList();

        var executions = (await context.ActionExecutions.AsNoTracking()
                .Where(e => e.IdempotencyKey == member.IdempotencyKey)
                .ToListAsync().ConfigureAwait(false))
            .OrderBy(e => e.ExecutionId)
            .Select(e => new ReplayExecutionFact(e.ExecutionId.ToString("d"), e.Status))
            .ToList();

        var claim = await context.ProcessedActions.AsNoTracking()
            .Where(p => p.IdempotencyKey == member.IdempotencyKey)
            .Select(p => new { p.ClaimedAtUtc })
            .SingleOrDefaultAsync().ConfigureAwait(false);

        var closesAfter = await context.Observations.AsNoTracking()
            .CountAsync(o => o.Subject.Identifier == member.SubjectIdentifier && o.Attribute == ReplaySixMembers.CloseAttribute).ConfigureAwait(false);

        return new ReplayInvocationFacts(
            status,
            exceptionType,
            new ReplayDeltas(
                after["observations"] - before["observations"],
                after["processed_actions"] - before["processed_actions"],
                after["action_executions"] - before["action_executions"],
                after["audit_records"] - before["audit_records"],
                after["ingestion_runs"] - before["ingestion_runs"],
                after["quarantined_payloads"] - before["quarantined_payloads"]),
            audits,
            executions,
            claim is not null,
            claim?.ClaimedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            closesAfter);
    }

    public async Task<ReplayInsertedFacts> ReadInsertedAsync(ReplayMember member)
    {
        await using var scope = _read.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var rows = await context.Observations.AsNoTracking()
            .Where(o => o.Subject.Identifier == member.SubjectIdentifier && o.Attribute == ReplaySixMembers.CloseAttribute)
            .ToListAsync().ConfigureAwait(false);

        var lines = rows.Select(o => ReplayDigests.ObservationLine(
            o.Provenance.AsOfUtc, o.Provenance.PublishedAtUtc, o.Provenance.RetrievedAtUtc, o.Value.Canonical,
            o.Provenance.SourceId.Value, o.Provenance.SourceRecordId)).ToList();

        var duplicateGroups = lines.GroupBy(l => l, StringComparer.Ordinal).Count(g => g.Count() > 1);

        var connection = await OpenAsync(scope).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT coalesce(sum(('x' || substr(md5(x::text), 1, 15))::bit(60)::bigint), 0)::text FROM public.observations x "
            + "WHERE x.subject_identifier = @subject AND x.attribute = @attribute";
        var subject = command.CreateParameter();
        subject.ParameterName = "subject";
        subject.Value = member.SubjectIdentifier;
        command.Parameters.Add(subject);
        var attribute = command.CreateParameter();
        attribute.ParameterName = "attribute";
        attribute.Value = ReplaySixMembers.CloseAttribute;
        command.Parameters.Add(attribute);
        var checksum = decimal.Parse((string)(await command.ExecuteScalarAsync().ConfigureAwait(false))!, CultureInfo.InvariantCulture);

        return new ReplayInsertedFacts(
            rows.Select(o => o.Id.ToString()).ToList(),
            lines,
            checksum,
            rows.Select(o => o.Provenance.RetrievedAtUtc).ToList(),
            duplicateGroups);
    }

    public void WriteEvidence(ReplayEvidenceRecord record)
    {
        using var stream = new FileStream(Path.Combine(_evidenceDirectory, record.FileName), FileMode.CreateNew, FileAccess.Write);
        stream.Write(Encoding.UTF8.GetBytes(record.ToJson()));
    }

    private async Task<Dictionary<string, long>> CountsAsync()
    {
        await using var scope = _read.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["observations"] = await context.Observations.AsNoTracking().LongCountAsync().ConfigureAwait(false),
            ["processed_actions"] = await context.ProcessedActions.AsNoTracking().LongCountAsync().ConfigureAwait(false),
            ["action_executions"] = await context.ActionExecutions.AsNoTracking().LongCountAsync().ConfigureAwait(false),
            ["audit_records"] = await context.AuditRecords.AsNoTracking().LongCountAsync().ConfigureAwait(false),
            ["ingestion_runs"] = await context.IngestionRuns.AsNoTracking().LongCountAsync().ConfigureAwait(false),
            ["quarantined_payloads"] = await context.QuarantinedPayloads.AsNoTracking().LongCountAsync().ConfigureAwait(false),
        };
    }

    private static async Task<DbConnection> OpenAsync(AsyncServiceScope scope)
    {
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await context.Database.OpenConnectionAsync().ConfigureAwait(false);

        return context.Database.GetDbConnection();
    }

    private static async Task<string> ScalarTextAsync(DbConnection connection, DbTransaction transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;

        return Convert.ToString(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
