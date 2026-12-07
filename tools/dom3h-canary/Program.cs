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

namespace AI.Investment.Tools.Dom3hCanary;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom3h-canary";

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

/// <summary>One authorised CIK, and every still-missing hash recorded against it.</summary>
internal sealed record Target(string Cik, string RequestPath, List<string> MissingExpectedHashes, List<string> OtherMissingForSubject);

internal static class Program
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The identity this repository presents to SEC EDGAR. Not a secret.</summary>
    private const string SecApplicationName = "AI-Investment-Analyst";

    /// <summary>The scope, fixed by DOM-3H §5.</summary>
    private const int AuthorisedCiks = 24;

    private const int MaxDispatches = 24;

    /// <summary>
    /// 512 MiB of returned bytes, total.
    /// </summary>
    /// <remarks>
    /// Deliberately generous. The reason this stage exists is that nobody knows how large a
    /// submissions document is - DOM-3F projected it from companyfacts and DOM-3G showed that method
    /// understating by a factor of two - so a tight ceiling would risk stopping the measurement
    /// before it measured anything. "Nobody knows" is still not a reason to let a run fill a disk.
    /// </remarks>
    private const long OperationByteCeiling = 512L * 1024 * 1024;

    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom3h_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var candidatesPath = Argument(args, "--candidates") ?? throw new InvalidOperationException("--candidates is required.");
        var ledgerPath = Argument(args, "--ledger") ?? throw new InvalidOperationException("--ledger is required.");
        var externalRoot = Argument(args, "--external-root") ?? throw new InvalidOperationException("--external-root is required.");
        var outPath = Argument(args, "--out") ?? throw new InvalidOperationException("--out is required.");
        var execute = args.Contains("--execute", StringComparer.Ordinal);

        Console.WriteLine("DOM-3H SEC CompanyProfile exact-recovery canary");
        Console.WriteLine("  mode          : " + (execute ? "EXECUTE (provider requests will be sent)" : "DRY RUN (no network)"));

        // ---- 1. the sealed candidate declaration, re-verified from its own rule -------------------

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(candidatesPath));
        var root = document.RootElement;

        // Every still-missing hash in the ledger, by subject, so a returned document can be checked
        // against everything recorded for that CIK rather than only the row that selected it.
        var missingBySubject = await MissingBySubjectAsync(ledgerPath);

        var targets = root.GetProperty("Targets").EnumerateArray()
            .Select(entry =>
            {
                var cik = entry.GetProperty("Cik").GetString()!;

                var primary = entry.GetProperty("MissingExpectedHashes").EnumerateArray()
                    .Select(value => value.GetString()!)
                    .ToList();

                var others = missingBySubject.TryGetValue(cik, out var all)
                    ? all.Where(hash => !primary.Contains(hash, StringComparer.Ordinal)).ToList()
                    : [];

                return new Target(cik, entry.GetProperty("RequestPath").GetString()!, primary, others);
            })
            .ToList();

        var declaredDigest = root.GetProperty("SecCompanyProfileCanaryManifestDigest").GetString()!;
        var recomputed = CandidateDigest(root);

        Console.WriteLine("  targets       : " + targets.Count);
        Console.WriteLine("  digest        : " + recomputed);

        if (!string.Equals(declaredDigest, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The candidate declaration does not hash to the digest it declares.");
            return 2;
        }

        if (targets.Count != AuthorisedCiks)
        {
            Console.WriteLine($"STOPPING. DOM-3H authorises exactly {AuthorisedCiks} CIKs; this declaration holds {targets.Count}.");
            return 3;
        }

        var malformed = targets
            .Where(target => target.RequestPath != $"submissions/CIK{target.Cik}.json" || target.Cik.Length != 10 || !target.Cik.All(char.IsAsciiDigit))
            .ToList();

        if (malformed.Count > 0)
        {
            Console.WriteLine($"STOPPING. {malformed.Count} target(s) are not a ten-digit CIK on the submissions endpoint.");
            return 4;
        }

        var hashesRepresented = targets.Sum(target => target.MissingExpectedHashes.Count);

        Console.WriteLine("  hashes represented : " + hashesRepresented);
        Console.WriteLine("  other missing for the same subjects : " + targets.Sum(target => target.OtherMissingForSubject.Count));

        var executionDigest = ExecutionDigest(targets);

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
                // to go - the mirror image of DOM-3G.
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
            Console.WriteLine("STOPPING. An EODHD connector is registered and DOM-3H authorises no EODHD request.");
            return 5;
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
            return 6;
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
            return 7;
        }

        // ---- 4. one request per CIK, sequential, no retry --------------------------------------------

        var results = new List<Dictionary<string, object?>>();
        var sent = 0;
        var acquired = 0L;

        foreach (var target in targets)
        {
            if (sent >= MaxDispatches)
            {
                Record(results, target, "RequestFailed", null, null, "the authorised dispatch budget was exhausted");
                continue;
            }

            if (acquired >= OperationByteCeiling)
            {
                Record(results, target, "RequestFailed", null, null, "the operation byte ceiling was reached");
                continue;
            }

            var request = IngestionRequest.Create(
                SourceId.Create("sec-edgar"),
                DataCategory.CompanyProfile,
                Region.UnitedStates,
                IngestionSubject.Create("Company", target.Cik),
                CorrelationId.New(),
                DateTime.UtcNow);

            // Waiting for a permit is not a retry: nothing has been sent.
            if (!await WaitForPermitAsync(limiter, provider))
            {
                Record(results, target, "RequestFailed", null, null, "a rate-limit permit could not be obtained");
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
                Record(results, target, "RequestFailed", null, null, exception.GetType().Name + ": " + Summarise(exception.Message), requestedAt);
                continue;
            }

            RawEvidenceWriteResult stored;

            try
            {
                stored = await archive.WriteAsync(response.Payload, "sec-edgar", "CompanyProfile");
            }
            catch (Exception exception)
            {
                Record(results, target, "RequestFailed", null, null, "durable storage refused the response: " + exception.GetType().Name, requestedAt);
                continue;
            }

            byte[] onDisk;

            try
            {
                onDisk = await archive.ReadAsync(stored.Address);
            }
            catch (Exception exception)
            {
                Record(results, target, "RequestFailed", null, null, "the stored bytes did not verify from disk: " + exception.GetType().Name, requestedAt);
                continue;
            }

            acquired += onDisk.Length;

            // Checked against every hash recorded for this CIK, not only the one that selected it.
            var returned = stored.Address.ContentHash.Value;

            var outcome = target.MissingExpectedHashes.Contains(returned, StringComparer.Ordinal)
                ? "ExactRecovery"
                : target.OtherMissingForSubject.Contains(returned, StringComparer.Ordinal)
                    ? "IncidentalExactRecovery"
                    : "NewEvidenceDifferentBytes";

            Record(
                results,
                target,
                outcome,
                stored.Address,
                onDisk.Length,
                outcome == "NewEvidenceDifferentBytes" ? "the document the endpoint serves today is not the lost original" : null,
                requestedAt,
                stored.Outcome);

            Console.WriteLine(FormattableString.Invariant(
                $"    {sent,2}/{targets.Count} CIK {target.Cik} -> {returned[..12]} {onDisk.Length,9:N0} bytes  {outcome}"));
        }

        Console.WriteLine(FormattableString.Invariant($"  dispatches sent : {sent}   bytes {acquired:N0}"));
        Console.WriteLine(FormattableString.Invariant($"  http requests   : {counter.Count}"));

        await WriteAsync(outPath, declaredDigest, executionDigest, results, storage, counter, executed: true);

        Console.WriteLine("  results       : " + outPath);

        return 0;
    }

    /// <summary>Every still-missing ledger hash, grouped by the subject it was recorded against.</summary>
    /// <remarks>
    /// Read from the ledger rather than taken from the candidate declaration, because the point is to
    /// catch a match the selection did not anticipate. A hash already recovered by an earlier stage is
    /// excluded: it is not missing, so returning it would recover nothing.
    /// </remarks>
    private static async Task<Dictionary<string, List<string>>> MissingBySubjectAsync(string ledgerPath)
    {
        using var ledger = JsonDocument.Parse(await File.ReadAllBytesAsync(ledgerPath));

        var bySubject = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var entry in ledger.RootElement.GetProperty("Entries").EnumerateArray())
        {
            var subject = entry.GetProperty("Subject").GetString();

            if (string.IsNullOrWhiteSpace(subject))
            {
                continue;
            }

            if (!bySubject.TryGetValue(subject, out var hashes))
            {
                hashes = [];
                bySubject[subject] = hashes;
            }

            hashes.Add(entry.GetProperty("ContentHash").GetString()!);
        }

        return bySubject;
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
        RawEvidenceAddress? address,
        int? byteLength,
        string? note,
        DateTime? requestedAt = null,
        RawEvidenceWriteOutcome? storeOutcome = null)
    {
        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Cik"] = target.Cik,
            ["Source"] = "sec-edgar",
            ["Category"] = "CompanyProfile",
            ["RequestPath"] = target.RequestPath,
            ["MissingExpectedHashes"] = target.MissingExpectedHashes,
            ["OtherMissingForSubject"] = target.OtherMissingForSubject,
            ["Outcome"] = outcome,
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
            ["Schema"] = "raw-evidence-recovery-dom3h@1",
            ["Stage"] = "DOM-3H",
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
            .OrderBy(entry => entry.GetProperty("Cik").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("sec-companyprofile-canary@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var hashes = ordered[index].GetProperty("MissingExpectedHashes").EnumerateArray()
                .Select(value => value.GetString()!);

            builder
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RequestPath").GetString()).Append('\t')
                .Append(string.Join(',', hashes)).Append('\t')
                .Append(ordered[index].GetProperty("SelectionHash").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>The frozen execution manifest: what this run may ask for, and how.</summary>
    private static string ExecutionDigest(List<Target> targets)
    {
        var ordered = targets.OrderBy(target => target.Cik, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();

        builder.Append("dom3h-execution-manifest@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].Cik).Append('\t')
                .Append("sec-edgar").Append('\t')
                .Append("CompanyProfile").Append('\t')
                .Append(ordered[index].RequestPath).Append('\t')
                .Append(string.Join(',', ordered[index].MissingExpectedHashes)).Append('\t')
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
