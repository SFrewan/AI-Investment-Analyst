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
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.Investment.Tools.Dom3gRecovery;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom3g-recovery";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}

/// <summary>
/// Counts and records every outbound HTTP request the composition makes.
/// </summary>
/// <remarks>
/// <para>
/// Installed on every client, not just the one this tool means to use. DOM-3G §18 asks for the
/// dispatch count to be proved rather than assumed, and for auxiliary calls made by something else
/// to be detected - which only works if the counter cannot be bypassed by whoever makes them.
/// </para>
/// <para>
/// <strong>The query string is dropped.</strong> EODHD carries its credential as
/// <c>api_token</c> in the query, so a recorded URI would be a recorded secret. Path and host are
/// enough to say what was asked for.
/// </para>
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

/// <summary>
/// The per-client handler that reports to the shared counter.
/// </summary>
/// <remarks>
/// A fresh instance per client, because a <see cref="DelegatingHandler"/> owns its inner handler and
/// the factory refuses a reused one. The counting state is shared; only the pipeline link is not.
/// </remarks>
internal sealed class DispatchCounterHandler(DispatchCounter counter) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        counter.Observe(request);

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>One authorised target: a lost original this stage may ask about exactly once.</summary>
internal sealed record Target(
    string ExpectedSha256,
    string Source,
    string Category,
    string Subject,
    string WindowFromUtc,
    string WindowToUtc);

internal static class Program
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The scope, fixed by DOM-3G §5 and not derived from anything this tool reads.</summary>
    private const int AuthorisedTargets = 377;

    /// <summary>One dispatch per target, and never more.</summary>
    private const int MaxDispatches = 377;

    /// <summary>
    /// The operation's returned-byte ceiling: 128 MiB.
    /// </summary>
    /// <remarks>
    /// A safety ceiling, not an expectation. DOM-3F estimated the 377 objects at roughly 22 MB from
    /// held sizes; this is several times that, so reaching it means a response was far larger than any
    /// evidence suggests it should be, and stopping is the right answer to a surprise of that shape.
    /// </remarks>
    private const long OperationByteCeiling = 128L * 1024 * 1024;

    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom3g_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var candidatesPath = Argument(args, "--candidates") ?? throw new InvalidOperationException("--candidates is required.");
        var externalRoot = Argument(args, "--external-root") ?? throw new InvalidOperationException("--external-root is required.");
        var outPath = Argument(args, "--out") ?? throw new InvalidOperationException("--out is required.");
        var execute = args.Contains("--execute", StringComparer.Ordinal);

        Console.WriteLine("DOM-3G bounded EODHD exact-recovery");
        Console.WriteLine("  mode          : " + (execute ? "EXECUTE (provider requests will be sent)" : "DRY RUN (no network)"));

        // ---- 1. the sealed candidate declaration, re-verified from its own rule -----------------

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(candidatesPath));
        var root = document.RootElement;

        var targets = root.GetProperty("Candidates").EnumerateArray()
            .Select(entry => new Target(
                entry.GetProperty("ExpectedSha256").GetString()!,
                entry.GetProperty("Source").GetString()!,
                entry.GetProperty("Category").GetString()!,
                entry.GetProperty("Subject").GetString()!,
                entry.GetProperty("WindowFromUtc").GetString()!,
                entry.GetProperty("WindowToUtc").GetString()!))
            .ToList();

        var declaredDigest = root.GetProperty("EodhdBulkCandidateManifestDigest").GetString()!;
        var recomputed = CandidateDigest(targets);

        Console.WriteLine("  candidates    : " + targets.Count);
        Console.WriteLine("  digest        : " + recomputed);

        if (!string.Equals(declaredDigest, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The candidate declaration does not hash to the digest it declares.");
            return 2;
        }

        if (targets.Count != AuthorisedTargets)
        {
            Console.WriteLine($"STOPPING. DOM-3G authorises exactly {AuthorisedTargets} targets; this declaration holds {targets.Count}.");
            return 3;
        }

        // Every target must be an EODHD market-price target. A SEC or wrong-kind entry is a refusal,
        // not something to skip past: the allowlist is the authorisation.
        var foreign = targets
            .Where(target => target.Source != "eodhd-eod" || target.Category != "MarketPrices")
            .ToList();

        if (foreign.Count > 0)
        {
            Console.WriteLine($"STOPPING. {foreign.Count} target(s) are not eodhd-eod/MarketPrices, which DOM-3G does not authorise.");
            return 4;
        }

        // ---- 2. mechanical re-verification of reconstructibility (§6) ----------------------------

        var reconstructible = targets.Where(IsReconstructible).ToList();
        var unreconstructible = targets.Where(target => !IsReconstructible(target)).ToList();

        Console.WriteLine("  reconstructible   : " + reconstructible.Count);
        Console.WriteLine("  unreconstructible : " + unreconstructible.Count);

        // ---- 3. the execution manifest (§5) --------------------------------------------------------

        var executionDigest = ExecutionDigest(targets);

        Console.WriteLine("  execution digest  : " + executionDigest);
        Console.WriteLine("  byte ceiling      : " + OperationByteCeiling.ToString("N0", CultureInfo.InvariantCulture));
        Console.WriteLine("  external root     : " + externalRoot);

        // ---- 4. the real composition ---------------------------------------------------------------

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
                // Unreachable on purpose: §21 forbids any production mutation, and a composition that
                // cannot open a connection cannot make one.
                ["Database:ConnectionString"] = UnreachableDatabase,

                // DOM-3F's external store. Every byte obtained here is evidence from the moment it
                // arrives, and it goes outside the repository.
                ["RawEvidence:ExternalRootPath"] = externalRoot,
                ["RawEvidence:DefaultStorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),

                // Prices only. The SEC connector is not registered at all, so a SEC request is not
                // refused - it has nowhere to go.
                ["Providers:Eodhd:Enabled"] = "true",
                ["Providers:SecEdgar:Enabled"] = "false",
            })
            .Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new ToolEnvironment { ContentRootPath = apiDirectory });
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        AI.Investment.Infrastructure.Ingestion.AcquisitionSourceGuard.AddAcquisitionSourceGuard(services);

        // Every client, so nothing can make a request this does not see.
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

        if (providers.Any(p => p.SourceId.Value.StartsWith("sec-", StringComparison.Ordinal)))
        {
            Console.WriteLine("STOPPING. A SEC connector is registered and DOM-3G authorises no SEC request.");
            return 5;
        }

        // ---- 5. storage preflight, before any provider is dispatched (§3) ---------------------------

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

        var provider = providers.FirstOrDefault(p => p.SourceId.Value == "eodhd-eod");

        if (provider is null)
        {
            Console.WriteLine("STOPPING. The eodhd-eod connector is not registered.");
            return 7;
        }

        var dispatchesBeforeWork = counter.Count;

        // ---- 6. one request each, sequential, no retry ---------------------------------------------

        var results = new List<Dictionary<string, object?>>();
        var sent = 0;
        var acquired = 0L;
        var exact = 0;
        var different = 0;

        foreach (var target in targets)
        {
            if (!IsReconstructible(target))
            {
                Record(results, target, "RequestNotReconstructible", null, null,
                    "the historical request could not be rebuilt from preserved evidence");
                continue;
            }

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

            var request = BuildRequest(target);

            if (request is null)
            {
                Record(results, target, "RequestNotReconstructible", null, null, "the request could not be constructed");
                continue;
            }

            // Waiting for a quota permit is not a retry: nothing has been sent.
            if (!await WaitForPermitAsync(limiter, provider))
            {
                Record(results, target, "RequestFailed", null, null, "a rate-limit permit could not be obtained");
                continue;
            }

            ProviderResponse response;
            sent++;

            try
            {
                response = await provider.FetchAsync(request);
            }
            catch (Exception exception)
            {
                // Recorded, never repeated. Timeout, 429, 5xx and connection failure all land here.
                Record(results, target, "RequestFailed", null, null, exception.GetType().Name + ": " + Summarise(exception.Message));
                continue;
            }

            // Raw first: durable storage and hash verification before anything looks at content.
            RawEvidenceWriteResult stored;

            try
            {
                stored = await archive.WriteAsync(response.Payload, provider.SourceId.Value, "MarketPrices");
            }
            catch (Exception exception)
            {
                Record(results, target, "RequestFailed", null, null,
                    "durable storage refused the response: " + exception.GetType().Name);
                continue;
            }

            byte[] onDisk;

            try
            {
                onDisk = await archive.ReadAsync(stored.Address);
            }
            catch (Exception exception)
            {
                Record(results, target, "RequestFailed", null, null,
                    "the stored bytes did not verify from disk: " + exception.GetType().Name);
                continue;
            }

            acquired += onDisk.Length;

            var isExact = string.Equals(target.ExpectedSha256, stored.Address.ContentHash.Value, StringComparison.Ordinal);

            if (isExact)
            {
                exact++;
            }
            else
            {
                different++;
            }

            Record(
                results,
                target,
                isExact ? "ExactRecovery" : "NewEvidenceDifferentBytes",
                stored.Address,
                onDisk.Length,
                isExact ? null : "the provider returned a document that is not the lost original",
                stored.Outcome);

            if (sent % 25 == 0 || isExact)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"    {sent,3}/{targets.Count} {target.Subject,-10} -> {stored.Address.ContentHash.Value[..12]} {onDisk.Length,7} bytes  {(isExact ? "EXACT" : "different")}"));
            }
        }

        Console.WriteLine(FormattableString.Invariant(
            $"  dispatches sent : {sent}   exact {exact}   different {different}   bytes {acquired:N0}"));
        Console.WriteLine(FormattableString.Invariant(
            $"  http requests   : {counter.Count} total, {counter.Count - dispatchesBeforeWork} during the target loop"));

        await WriteAsync(outPath, declaredDigest, executionDigest, results, storage, counter, executed: true);

        Console.WriteLine("  results       : " + outPath);

        return 0;
    }

    /// <summary>Whether the historical request can be rebuilt from preserved evidence alone.</summary>
    private static bool IsReconstructible(Target target) =>
        !string.IsNullOrWhiteSpace(target.Subject)
        && target.Subject != "-"
        && DateOnly.TryParseExact(target.WindowFromUtc, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        && DateOnly.TryParseExact(target.WindowToUtc, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>
    /// Builds the historical request, changing nothing about it.
    /// </summary>
    /// <remarks>
    /// Symbol, window, category, region and source come from the preserved record. Nothing is
    /// broadened to obtain some payload: the endpoint, the format and the period are the connector's
    /// own and are the ones the original request used.
    /// </remarks>
    private static IngestionRequest? BuildRequest(Target target)
    {
        if (!IsReconstructible(target))
        {
            return null;
        }

        var window = DateRange.Create(
            DateTime.SpecifyKind(DateTime.ParseExact(target.WindowFromUtc, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Utc),
            DateTime.SpecifyKind(DateTime.ParseExact(target.WindowToUtc, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Utc));

        return IngestionRequest.Create(
            SourceId.Create(target.Source),
            DataCategory.MarketPrices,
            Region.Global,
            IngestionSubject.Create("Security", target.Subject),
            CorrelationId.New(),
            DateTime.UtcNow,
            window);
    }

    private static async Task<bool> WaitForPermitAsync(IProviderRateLimiter limiter, IDataProvider provider)
    {
        for (var attempt = 0; attempt < 180; attempt++)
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
        RawEvidenceWriteOutcome? storeOutcome = null)
    {
        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ExpectedSha256"] = target.ExpectedSha256,
            ["Source"] = target.Source,
            ["Category"] = target.Category,
            ["Subject"] = target.Subject,
            ["WindowFromUtc"] = target.WindowFromUtc,
            ["WindowToUtc"] = target.WindowToUtc,
            ["Outcome"] = outcome,
            ["ReturnedSha256"] = address?.ContentHash.Value,
            ["ReturnedByteLength"] = byteLength,
            ["StorageClass"] = address is null ? null : nameof(RawEvidenceStorageClass.ExternalDurable),
            ["RelativeObjectPath"] = address?.RelativeObjectPath,
            ["LogicalIdentity"] = address is null ? null : "sha256:" + address.ContentHash.Value,
            ["ObjectWasAlreadyHeld"] = storeOutcome is null ? null : storeOutcome == RawEvidenceWriteOutcome.Reused,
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
            ["Schema"] = "raw-evidence-recovery-dom3g@1",
            ["Stage"] = "DOM-3G",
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

    private static string CandidateDigest(List<Target> targets)
    {
        var ordered = targets.OrderBy(target => target.ExpectedSha256, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();

        builder.Append("eodhd-bulk-recovery-candidates@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var target = ordered[index];

            builder
                .Append(target.ExpectedSha256).Append('\t')
                .Append(target.Source).Append('\t')
                .Append(target.Category).Append('\t')
                .Append(target.Subject).Append('\t')
                .Append(target.WindowFromUtc).Append('\t')
                .Append(target.WindowToUtc);

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>
    /// The execution manifest's digest: what this run is authorised to ask for, and how.
    /// </summary>
    /// <remarks>
    /// Distinct from the candidate digest because it binds the request semantics as well as the
    /// identity - source, payload kind, symbol, window and expected hash - so a later reader can tell
    /// not just which originals were targeted but what was actually going to be asked.
    /// </remarks>
    private static string ExecutionDigest(List<Target> targets)
    {
        var ordered = targets.OrderBy(target => target.ExpectedSha256, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();

        builder.Append("dom3g-execution-manifest@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var target = ordered[index];

            builder
                .Append(target.ExpectedSha256).Append('\t')
                .Append("eodhd-eod").Append('\t')
                .Append("MarketPrices").Append('\t')
                .Append(target.Subject).Append('\t')
                .Append(target.WindowFromUtc).Append('\t')
                .Append(target.WindowToUtc).Append('\t')
                .Append("ExternalDurable");

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>Trims a provider message, and never lets a URL carrying a token into the record.</summary>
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
