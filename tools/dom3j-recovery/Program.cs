using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.Investment.Tools.Dom3jRecovery;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom3j-recovery";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}

/// <summary>Counts every outbound HTTP request the composition makes, on every client.</summary>
/// <remarks>
/// The query string is dropped. Nothing SEC sends carries a credential in the query today, but the
/// same handler shape is used for providers that do, and a recorder that is safe only for one vendor
/// is one nobody should reuse.
/// </remarks>
internal sealed class DispatchCounter
{
    private int _count;

    internal ConcurrentBag<string> Requests { get; } = [];

    internal int Count => Volatile.Read(ref _count);

    internal void Observe(HttpRequestMessage request)
    {
        Interlocked.Increment(ref _count);

        var uri = request.RequestUri;

        Requests.Add(uri is null
            ? request.Method + " (no uri)"
            : string.Create(CultureInfo.InvariantCulture, $"{request.Method} {uri.Scheme}://{uri.Host}{uri.AbsolutePath}"));
    }
}

/// <summary>The per-client link into the shared counter.</summary>
internal sealed class DispatchCounterHandler(DispatchCounter counter) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        counter.Observe(request);

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>One authorised market-wide frame, and the original its loss record expects back.</summary>
/// <remarks>
/// <see cref="Subject"/> is the whole request. A frame is addressed by
/// <c>taxonomy/concept/unit/period</c> and by nothing else - no CIK, no window, no date - so every
/// segment of the path is read from the loss ledger and none is chosen here.
/// </remarks>
internal sealed record Target(
    string Subject,
    string RequestPath,
    string ExpectedSha256,
    string Reconstructibility);

internal static class Program
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The identity this repository presents to SEC EDGAR. Not a secret.</summary>
    private const string SecApplicationName = "AI-Investment-Analyst";

    /// <summary>
    /// The scope, fixed by DOM-3J §5: the whole MarketWideDisclosure loss category.
    /// </summary>
    /// <remarks>
    /// This is the one stage where the authorised set is a complete category rather than a sample,
    /// and that is a fact about the category rather than a widening of ambition: there are seven
    /// originals in it. A canary and a closure attempt are the same run at this size.
    /// </remarks>
    private const int AuthorisedTargets = 7;

    private const int MaxDispatches = 7;

    /// <summary>
    /// 256 MiB of returned bytes, total.
    /// </summary>
    /// <remarks>
    /// Half of DOM-3I's ceiling for a quarter of the request count, because nothing is known about
    /// the size of a market-wide frame. No historical size was preserved for any of the seven - the
    /// loss ledger records no OriginalSizeBytes and the run records carry only a content hash - and
    /// a frame is a cross-section of every filer that reported a concept in a period, so it could
    /// reasonably be far larger than any single-company document measured so far. 256 MiB is
    /// generous against seven objects and still stops a run that has gone wrong.
    /// </remarks>
    private const long OperationByteCeiling = 256L * 1024 * 1024;

    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom3j_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var candidatesPath = Argument(args, "--candidates") ?? throw new InvalidOperationException("--candidates is required.");
        var ledgerPath = Argument(args, "--ledger") ?? throw new InvalidOperationException("--ledger is required.");
        var externalRoot = Argument(args, "--external-root") ?? throw new InvalidOperationException("--external-root is required.");
        var outPath = Argument(args, "--out") ?? throw new InvalidOperationException("--out is required.");
        var execute = args.Contains("--execute", StringComparer.Ordinal);

        Console.WriteLine("DOM-3J SEC market-wide disclosure exact-recovery closure");
        Console.WriteLine("  mode          : " + (execute ? "EXECUTE (provider requests will be sent)" : "DRY RUN (no network)"));

        // ---- 1. the sealed candidate declaration, re-verified from its own rule -------------------

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(candidatesPath));
        var root = document.RootElement;

        var alreadyRecovered = await AlreadyRecoveredAsync(repository);
        var stillMissing = await StillMissingAsync(ledgerPath, alreadyRecovered);

        Console.WriteLine("  already recovered  : " + alreadyRecovered.Count);
        Console.WriteLine("  still missing      : " + stillMissing.Count);

        var targets = root.GetProperty("Targets").EnumerateArray()
            .Select(entry => new Target(
                entry.GetProperty("Subject").GetString()!,
                entry.GetProperty("RequestPath").GetString()!,
                entry.GetProperty("ExpectedSha256").GetString()!,
                entry.GetProperty("Reconstructibility").GetString()!))
            .ToList();

        var declaredDigest = root.GetProperty("MarketWideDisclosureCandidateManifestDigest").GetString()!;
        var recomputed = CandidateDigest(root);

        Console.WriteLine("  targets       : " + targets.Count);
        Console.WriteLine("  digest        : " + recomputed);

        if (!string.Equals(declaredDigest, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The candidate declaration does not hash to the digest it declares.");
            return 2;
        }

        if (targets.Count != AuthorisedTargets)
        {
            Console.WriteLine($"STOPPING. DOM-3J authorises exactly {AuthorisedTargets} targets; this declaration holds {targets.Count}.");
            return 3;
        }

        // Every target's path must be derivable from its own subject and from nothing else. A path
        // that does not rebuild from the four segments is a path somebody wrote by hand.
        var malformed = targets.Where(target => !PathMatchesSubject(target)).ToList();

        if (malformed.Count > 0)
        {
            Console.WriteLine($"STOPPING. {malformed.Count} target(s) carry a request path that does not rebuild from their own subject.");
            return 4;
        }

        // A target whose expected original is no longer missing is not a target: it was recovered
        // already, and asking for it again would spend a request to rediscover that.
        var settled = targets.Where(target => !stillMissing.Contains(target.ExpectedSha256)).ToList();

        if (settled.Count > 0)
        {
            Console.WriteLine($"STOPPING. {settled.Count} target(s) name an original that is no longer still-missing.");
            return 5;
        }

        var dispatchable = targets.Where(target => target.Reconstructibility == "Reconstructible").ToList();

        Console.WriteLine("  reconstructible    : " + dispatchable.Count);
        Console.WriteLine("  not reconstructible: " + (targets.Count - dispatchable.Count));

        var executionDigest = ExecutionDigest(dispatchable);

        Console.WriteLine("  execution digest   : " + executionDigest);
        Console.WriteLine("  byte ceiling       : " + OperationByteCeiling.ToString("N0", CultureInfo.InvariantCulture));

        // ---- 2. the real composition --------------------------------------------------------------

        var apiDirectory = Path.Combine(repository, "src", "AI.Investment.Api");

        var secrets = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "UserSecrets", ApiUserSecretsId, "secrets.json");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(apiDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddJsonFile(secrets, optional: true)
            .AddEnvironmentVariables()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Unreachable: no production mutation is possible from a composition that cannot open
                // a connection.
                ["Database:ConnectionString"] = UnreachableDatabase,

                ["RawEvidence:ExternalRootPath"] = externalRoot,
                ["RawEvidence:DefaultStorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),

                // SEC only. The EODHD connectors are not registered, so a price request has nowhere
                // to go rather than merely being refused.
                ["Providers:SecEdgar:Enabled"] = "true",
                ["Providers:SecEdgar:ApplicationName"] = SecApplicationName,
                ["Providers:Eodhd:Enabled"] = "false",
            })
            .Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new ToolEnvironment { ContentRootPath = apiDirectory });
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        AI.Investment.Infrastructure.Ingestion.AcquisitionSourceGuard.AddAcquisitionSourceGuard(services);

        var counter = new DispatchCounter();

        services.ConfigureHttpClientDefaults(builder => builder.AddHttpMessageHandler(() => new DispatchCounterHandler(counter)));

        await using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;

        var providers = sp.GetServices<IDataProvider>().ToList();
        var archive = sp.GetRequiredService<ExternalRawEvidenceStore>();
        var preflight = sp.GetRequiredService<AcquisitionStoragePreflight>();
        var limiter = sp.GetRequiredService<IProviderRateLimiter>();

        Console.WriteLine("  connectors    : " + string.Join(", ", providers.Select(p => p.SourceId.Value)));

        if (providers.Any(p => p.SourceId.Value.StartsWith("eodhd", StringComparison.Ordinal)))
        {
            Console.WriteLine("STOPPING. An EODHD connector is registered and DOM-3J authorises no EODHD request.");
            return 6;
        }

        // ---- 3. storage preflight, before any provider is dispatched -------------------------------

        var storage = await preflight.RunAsync(OperationByteCeiling);

        Console.WriteLine("  preflight     : " + (storage.Passed ? "PASS" : "FAIL"));

        foreach (var check in storage.Checks)
        {
            Console.WriteLine($"    [{(check.Passed ? "ok  " : "FAIL")}] {check.Name}: {check.Detail}");
        }

        if (!storage.Passed)
        {
            Console.WriteLine("STOPPING. Bytes acquired now could not be durably kept, so none are fetched.");
            await WriteAsync(outPath, declaredDigest, executionDigest, [], storage, counter, executed: false);
            return 7;
        }

        if (!execute)
        {
            Console.WriteLine("DRY RUN complete. No provider was contacted. Re-run with --execute to send the plan.");
            await WriteAsync(outPath, declaredDigest, executionDigest, [], storage, counter, executed: false);
            return 0;
        }

        var provider = providers.FirstOrDefault(p => p.SourceId.Value == "sec-edgar");

        if (provider is null)
        {
            Console.WriteLine("STOPPING. The sec-edgar connector is not registered.");
            return 8;
        }

        // ---- 4. one request per reconstructible target, sequential, no retry -------------------------

        // Every still-missing original in this category, so a response can be checked against the
        // whole relevant set rather than only against the target that asked for it. A frame document
        // is a cross-section, and two targets in the same category could in principle answer to the
        // same bytes; claimed guarantees one hash closes one loss and no more.
        var relevant = targets.ToDictionary(target => target.ExpectedSha256, target => target.Subject, StringComparer.Ordinal);
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        var results = new List<Dictionary<string, object?>>();
        var sent = 0;
        var acquired = 0L;

        foreach (var target in targets)
        {
            if (target.Reconstructibility != "Reconstructible")
            {
                Record(results, target, "RequestNotReconstructible", null, null, null, "the original request semantics could not be rebuilt from held evidence, so nothing was sent");
                continue;
            }

            if (sent >= MaxDispatches)
            {
                Record(results, target, "RequestFailed", null, null, null, "the authorised dispatch budget was exhausted");
                continue;
            }

            if (acquired >= OperationByteCeiling)
            {
                Record(results, target, "RequestFailed", null, null, null, "the operation byte ceiling was reached");
                continue;
            }

            var request = IngestionRequest.Create(
                SourceId.Create("sec-edgar"),
                DataCategory.MarketWideDisclosure,
                Region.UnitedStates,
                IngestionSubject.Create("Period", target.Subject),
                CorrelationId.New(),
                DateTime.UtcNow);

            // Waiting for a permit is not a retry: nothing has been sent.
            if (!await WaitForPermitAsync(limiter, provider))
            {
                Record(results, target, "RequestFailed", null, null, null, "a rate-limit permit could not be obtained");
                continue;
            }

            ProviderResponse response;
            var requestedAt = DateTime.UtcNow;
            sent++;

            try
            {
                response = await provider.FetchAsync(request);
            }
            catch (Exception exception)
            {
                // Recorded, never repeated. Timeout, 429, 5xx and connection failure all land here.
                Record(results, target, "RequestFailed", null, null, null, exception.GetType().Name + ": " + Summarise(exception.Message), requestedAt);
                continue;
            }

            RawEvidenceWriteResult stored;

            try
            {
                stored = await archive.WriteAsync(response.Payload, "sec-edgar", "MarketWideDisclosure");
            }
            catch (Exception exception)
            {
                Record(results, target, "RequestFailed", null, null, null, "durable storage refused the response: " + exception.GetType().Name, requestedAt);
                continue;
            }

            byte[] onDisk;

            try
            {
                onDisk = await archive.ReadAsync(stored.Address);
            }
            catch (Exception exception)
            {
                Record(results, target, "RequestFailed", null, null, null, "the stored bytes did not verify from disk: " + exception.GetType().Name, requestedAt);
                continue;
            }

            acquired += onDisk.Length;

            var returned = stored.Address.ContentHash.Value;

            // Byte equality against a still-missing original is the only thing that closes a loss,
            // and one returned hash may close at most one. A hash we already hold - whether an
            // earlier stage recovered it or an earlier response in this same run claimed it -
            // recovers nothing, and the taxonomy has to be able to say so rather than counting it.
            string outcome;
            string? closed = null;

            if (relevant.TryGetValue(returned, out var closesSubject) && claimed.Add(returned))
            {
                outcome = "ExactRecovery";
                closed = closesSubject;
            }
            else if (alreadyRecovered.Contains(returned) || claimed.Contains(returned))
            {
                outcome = "DuplicateOfExistingRecovery";
            }
            else
            {
                outcome = "NewEvidenceDifferentBytes";
            }

            Record(
                results,
                target,
                outcome,
                closed,
                stored.Address,
                onDisk.Length,
                outcome switch
                {
                    "NewEvidenceDifferentBytes" => "the frame the endpoint serves today is not the lost original; a frame is recomputed from every filing received to date",
                    "DuplicateOfExistingRecovery" => "the endpoint returned a document this system already holds; nothing still-missing was closed",
                    _ => closed == target.Subject
                        ? null
                        : "closed the loss recorded against a different frame in the same category",
                },
                requestedAt,
                stored.Outcome);

            Console.WriteLine(FormattableString.Invariant(
                $"    {sent,2}/{dispatchable.Count} {target.Subject} -> {returned[..12]} {onDisk.Length,11:N0} bytes  {outcome}"));
        }

        Console.WriteLine(FormattableString.Invariant($"  dispatches sent : {sent}   bytes {acquired:N0}"));
        Console.WriteLine(FormattableString.Invariant($"  http requests   : {counter.Count}"));

        await WriteAsync(outPath, declaredDigest, executionDigest, results, storage, counter, executed: true);

        Console.WriteLine("  results       : " + outPath);

        return 0;
    }

    /// <summary>
    /// Whether a target's request path rebuilds from its own subject, segment for segment.
    /// </summary>
    /// <remarks>
    /// The check exists because this is the one category whose request is constructed entirely from a
    /// string in the loss ledger. If that string and the path can drift apart, the tool can be pointed
    /// anywhere under the frames endpoint by editing one field. Rebuilding the path here means the
    /// declaration cannot carry a path its own subject does not imply.
    /// </remarks>
    private static bool PathMatchesSubject(Target target)
    {
        var segments = target.Subject.Split('/');

        if (segments.Length != 4)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || !segment.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                return false;
            }
        }

        return target.RequestPath == FormattableString.Invariant(
            $"api/xbrl/frames/{segments[0]}/{segments[1]}/{segments[2]}/{segments[3]}.json");
    }

    /// <summary>Every ledger hash that is still missing, after removing what earlier stages recovered.</summary>
    private static async Task<HashSet<string>> StillMissingAsync(string ledgerPath, IReadOnlySet<string> alreadyRecovered)
    {
        using var ledger = JsonDocument.Parse(await File.ReadAllBytesAsync(ledgerPath));

        var missing = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in ledger.RootElement.GetProperty("Entries").EnumerateArray())
        {
            var hash = entry.GetProperty("ContentHash").GetString()!;

            if (!alreadyRecovered.Contains(hash))
            {
                missing.Add(hash);
            }
        }

        return missing;
    }

    /// <summary>Every hash an earlier stage recovered exactly, read from the recovery declarations.</summary>
    /// <remarks>
    /// Derived rather than passed in, so a stage cannot be run against a stale idea of what is already
    /// held. Note DOM-3E's shape: its one incidental recovery is a top-level record, not a field on an
    /// entry, and a pass that walks entries alone loses it and shifts every downstream total by one.
    /// </remarks>
    private static async Task<HashSet<string>> AlreadyRecoveredAsync(string repository)
    {
        var recovered = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (file, hashProperty, extra) in new[]
        {
            ("raw-evidence-recovery-dom3e.json", "ExpectedSha256", "IncidentalExactRecoveries"),
            ("raw-evidence-recovery-dom3g-eodhd.json", "ExpectedSha256", null),
            ("raw-evidence-recovery-dom3h-sec-companyprofile.json", "ReturnedSha256", null),
            ("raw-evidence-recovery-dom3i-sec-financialstatements.json", "ReturnedSha256", null),
        })
        {
            var path = Path.Combine(repository, "declarations", file);

            if (!File.Exists(path))
            {
                continue;
            }

            var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path));

            foreach (var entry in document.RootElement.GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery"))
            {
                recovered.Add(entry.GetProperty(hashProperty).GetString()!);
            }

            if (extra is not null && document.RootElement.TryGetProperty(extra, out var incidental))
            {
                foreach (var entry in incidental.EnumerateArray())
                {
                    recovered.Add(entry.GetProperty("ContentHash").GetString()!);
                }
            }
        }

        return recovered;
    }

    private static async Task<bool> WaitForPermitAsync(IProviderRateLimiter limiter, IDataProvider provider)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (await limiter.TryAcquireAsync(provider.SourceId, provider.Capabilities.Quota, DateTime.UtcNow))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        return false;
    }

    private static void Record(
        List<Dictionary<string, object?>> results,
        Target target,
        string outcome,
        string? closedSubject,
        RawEvidenceAddress? address,
        int? byteLength,
        string? note,
        DateTime? requestedAt = null,
        RawEvidenceWriteOutcome? storeOutcome = null)
    {
        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Subject"] = target.Subject,
            ["Source"] = "sec-edgar",
            ["Category"] = "MarketWideDisclosure",
            ["RequestPath"] = target.RequestPath,
            ["ExpectedSha256"] = target.ExpectedSha256,
            ["Reconstructibility"] = target.Reconstructibility,
            ["Outcome"] = outcome,
            ["ClosedLossSubject"] = closedSubject,
            ["ReturnedSha256"] = address?.ContentHash.Value,
            ["ReturnedByteLength"] = byteLength,
            ["StorageClass"] = address is null ? null : nameof(RawEvidenceStorageClass.ExternalDurable),
            ["RelativeObjectPath"] = address?.RelativeObjectPath,
            ["LogicalIdentity"] = address is null ? null : "sha256:" + address.ContentHash.Value,
            ["ObjectWasAlreadyHeld"] = storeOutcome is null ? null : storeOutcome == RawEvidenceWriteOutcome.Reused,
            ["RequestedAtUtc"] = requestedAt?.ToString("O", CultureInfo.InvariantCulture),
            ["Note"] = note,
        });
    }

    private static async Task WriteAsync(
        string path,
        string candidateDigest,
        string executionDigest,
        List<Dictionary<string, object?>> results,
        StoragePreflightResult storage,
        DispatchCounter counter,
        bool executed)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "raw-evidence-recovery-dom3j@1",
            ["Stage"] = "DOM-3J",
            ["Executed"] = executed,
            ["CandidateManifestDigest"] = candidateDigest,
            ["ExecutionManifestDigest"] = executionDigest,
            ["OperationByteCeiling"] = OperationByteCeiling,
            ["StoragePreflightPassed"] = storage.Passed,
            ["StoragePreflightChecks"] = storage.Checks.Select(check => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Name"] = check.Name,
                ["Passed"] = check.Passed,
                ["Detail"] = check.Detail,
            }).ToList(),
            ["HttpRequestCount"] = counter.Count,
            ["HttpRequestPaths"] = counter.Requests.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            ["Results"] = results,
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });

        await File.WriteAllTextAsync(path, json.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
    }

    /// <summary>Recomputes the candidate declaration's digest from its own entries.</summary>
    private static string CandidateDigest(JsonElement root)
    {
        var ordered = root.GetProperty("Targets").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Subject").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("market-wide-disclosure-candidate@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("Subject").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RequestPath").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("ExpectedSha256").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Reconstructibility").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>The frozen execution manifest: what this run may ask for, and how.</summary>
    /// <remarks>
    /// Only the reconstructible targets appear. A target nobody can ask for is not part of what the
    /// run is authorised to send, and including it would let the manifest describe a request that was
    /// never going to happen.
    /// </remarks>
    private static string ExecutionDigest(List<Target> targets)
    {
        var ordered = targets.OrderBy(target => target.Subject, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();

        builder.Append("dom3j-execution-manifest@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].Subject).Append('\t')
                .Append("sec-edgar").Append('\t')
                .Append("MarketWideDisclosure").Append('\t')
                .Append(ordered[index].RequestPath).Append('\t')
                .Append(ordered[index].ExpectedSha256).Append('\t')
                .Append("ExternalDurable");

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string Summarise(string message)
    {
        var cleaned = message.Length > 200 ? message[..200] : message;

        return cleaned.Contains("api_token", StringComparison.OrdinalIgnoreCase)
            ? "(message withheld: it contains a credential)"
            : cleaned;
    }

    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);

        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
