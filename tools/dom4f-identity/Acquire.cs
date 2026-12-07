using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AI.Investment.Application;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.Investment.Tools.Dom4fIdentity;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom4f-identity";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}

/// <summary>Counts every outbound HTTP request the composition makes, on every client.</summary>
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

/// <summary>
/// Sends the sealed DOM-4F plan, and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The plan is sealed before the composition is built.</strong> The target declaration's own
/// digest is recomputed from its own stated rule and the run refuses on any mismatch, so the set of
/// requests cannot be widened between planning and sending - not by editing the file, and not by the
/// tool.
/// </para>
/// <para>
/// <strong>Raw first, every time.</strong> Provider bytes go to the external durable store, are read
/// back, and only then are parsed. Nothing is claimed from a response that was not durably kept.
/// </para>
/// <para>
/// <strong>No retry, at any level.</strong> A failed request is recorded as <c>RequestFailed</c> and
/// the plan moves on. Zero is the authorised retry count and there is no code path that increments it.
/// </para>
/// </remarks>
internal static class Acquire
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The identity this repository presents to SEC EDGAR. Not a secret.</summary>
    private const string SecApplicationName = "AI-Investment-Analyst";

    /// <summary>Where the operator's EDGAR contact address is read from. Machine-local, never committed.</summary>
    private const string ContactVariable = "AIINV_SEC_CONTACT";

    /// <summary>A database this tool must never reach. It writes no domain row.</summary>
    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom4f_no_database;Username=none;Password=none;Timeout=1";

    /// <summary>64 MiB. Fourteen filing documents at DOM-4B's measured ~50 KB is nowhere near it.</summary>
    private const long OperationByteCeiling = 64L * 1024 * 1024;

    internal const string EvidenceDeclaration = "declarations/security-identity-evidence-dom4f.json";

    /// <summary>
    /// Rebuilds the evidence declaration from documents this stage already acquired. Zero dispatches.
    /// </summary>
    /// <remarks>
    /// The store is content-addressed, so the bytes an execution kept are the bytes a rebuild reads;
    /// re-running the judgement therefore costs nothing and contacts nobody. That matters twice: a
    /// change to how a document is read must not be paid for in requests, and the declaration has to be
    /// reproducible by someone who was not there when it was fetched.
    /// </remarks>
    internal static async Task<int> RebuildAsync(string repository, string externalRoot)
    {
        var held = Gap.Read(repository, EvidenceDeclaration);

        var acquired = new List<AcquiredDocument>();

        foreach (var claim in held.GetProperty("Claims").EnumerateArray())
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;
            var cik = claim.GetProperty("Cik").GetString()!;

            foreach (var document in claim.GetProperty("AcquiredDocuments").EnumerateArray())
            {
                var sha = document.GetProperty("Sha256").GetString()!;
                var path = document.GetProperty("RelativeObjectPath").GetString()!;
                var accession = document.GetProperty("Accession").GetString()!;
                var name = document.GetProperty("Document").GetString()!;
                var filingDate = Gap.Date(document.GetProperty("FilingDate").GetString()!);

                var bytes = File.ReadAllBytes(Path.Combine(externalRoot, path.Replace('/', Path.DirectorySeparatorChar)));

                var reading = SecCoverPageInstrumentReader.Read(
                    bytes,
                    ContentHash.Create(sha),
                    cik,
                    filingDate,
                    accession,
                    name,
                    Program.ObservedAtUtc);

                acquired.Add(new AcquiredDocument(
                    new PlannedRequest(
                        symbol,
                        cik,
                        accession,
                        name,
                        document.GetProperty("Form").GetString()!,
                        filingDate,
                        document.GetProperty("Side").GetString()!,
                        Gap.Date(document.GetProperty("ForEvent").GetString()!),
                        "rebuilt from the durable store; no request was sent"),
                    sha,
                    path,
                    bytes.Length,
                    reading.Claims,
                    reading.Contract,
                    reading.TableRefusal,
                    reading.Conflicted,
                    reading.Detail));
            }
        }

        Console.WriteLine();
        Console.WriteLine($"=== rebuild: {acquired.Count} held acquisition(s) re-read, 0 dispatches ===");

        await Evidence.WriteAsync(
            repository,
            externalRoot,
            held.GetProperty("DOM4FTargetManifestDigest").GetString()!,
            held.GetProperty("DOM4FExecutionManifestDigest").GetString()!,
            held.GetProperty("MaximumAuthorisedDispatches").GetInt32(),
            held.GetProperty("DispatchesSent").GetInt32(),
            held.GetProperty("HttpRequestsObserved").GetInt32(),
            acquired,
            [],
            null);

        return 0;
    }

    internal static async Task<int> RunAsync(string repository, string externalRoot, bool execute)
    {
        // ---- 20. the execution manifest, before anything is composed ---------------------------------------------

        var targets = Gap.Read(repository, Program.TargetDeclaration);

        var requests = targets.GetProperty("Requests").EnumerateArray()
            .Select(request => new PlannedRequest(
                request.GetProperty("VendorSymbol").GetString()!,
                request.GetProperty("Cik").GetString()!,
                request.GetProperty("Accession").GetString()!,
                request.GetProperty("Document").GetString()!,
                request.GetProperty("Form").GetString()!,
                Gap.Date(request.GetProperty("FilingDate").GetString()!),
                request.GetProperty("Side").GetString()!,
                Gap.Date(request.GetProperty("ForEvent").GetString()!),
                request.GetProperty("Question").GetString()!))
            .ToList();

        var declared = targets.GetProperty("DOM4FTargetManifestDigest").GetString()!;
        var maxDispatches = targets.GetProperty("MaximumAuthorisedDispatches").GetInt32();

        var manifest = new StringBuilder();

        manifest.Append("dom4f-target-manifest@1").Append('\n');
        manifest.Append(maxDispatches.ToString(CultureInfo.InvariantCulture)).Append('\n');
        manifest.Append(string.Join('\n', requests
            .OrderBy(request => request.VendorSymbol, StringComparer.Ordinal)
            .ThenBy(request => request.FilingDate)
            .Select(request => string.Join(
                '\t',
                request.VendorSymbol,
                request.Cik,
                "filing-document",
                request.Accession,
                request.Document,
                request.Form,
                Gap.Text(request.FilingDate),
                request.Side,
                Gap.Text(request.ForEvent)))));

        var recomputed = Gap.Digest(manifest.ToString());

        Console.WriteLine();
        Console.WriteLine("=== 20. execution manifest ===");
        Console.WriteLine($"  DOM4FTargetManifestDigest  : {declared}");
        Console.WriteLine($"  recomputed                 : {recomputed}");
        Console.WriteLine($"  MaximumAuthorisedDispatches: {maxDispatches}");
        Console.WriteLine($"  HardDispatchCeiling        : {Program.HardDispatchCeiling}");
        Console.WriteLine($"  requests                   : {requests.Count}");

        if (!string.Equals(declared, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The sealed target manifest does not recompute from its own rule.");

            return 4;
        }

        if (requests.Count != maxDispatches)
        {
            Console.WriteLine("STOPPING. The declared ceiling is not the number of requests it seals.");

            return 5;
        }

        if (maxDispatches > Program.HardDispatchCeiling)
        {
            Console.WriteLine($"STOPPING. {maxDispatches} dispatches against a hard ceiling of {Program.HardDispatchCeiling}.");

            return 6;
        }

        var executionManifest = new StringBuilder();

        executionManifest.Append("dom4f-execution-manifest@1").Append('\n');
        executionManifest.Append(declared).Append('\n');
        executionManifest.Append(maxDispatches.ToString(CultureInfo.InvariantCulture)).Append('\n');
        executionManifest.Append(string.Join('\n', requests
            .OrderBy(request => request.Cik, StringComparer.Ordinal)
            .ThenBy(request => request.Accession, StringComparer.Ordinal)
            .Select(request => string.Join(
                '\t',
                request.Cik,
                request.Accession,
                request.Document,
                SecCoverPageInstrumentReader.InlineContractId + "|" + SecCoverPageTableParser.ContractId))));

        var executionDigest = Gap.Digest(executionManifest.ToString());

        Console.WriteLine($"  DOM4FExecutionManifestDigest: {executionDigest}");

        // ---- the real composition --------------------------------------------------------------------------------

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
                ["Database:ConnectionString"] = UnreachableDatabase,
                ["RawEvidence:ExternalRootPath"] = externalRoot,
                ["RawEvidence:DefaultStorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),
                ["Providers:SecEdgar:Enabled"] = "true",
                ["Providers:SecEdgar:ApplicationName"] = SecApplicationName,

                // EDGAR fair access requires every request to name a contact. It is machine-local
                // configuration, read at run time and never written into any declaration.
                ["Providers:SecEdgar:ContactEmail"] = Environment.GetEnvironmentVariable(ContactVariable),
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

        Console.WriteLine("  connectors                  : " + string.Join(", ", providers.Select(provider => provider.SourceId.Value)));

        if (providers.Any(provider => provider.SourceId.Value.StartsWith("eodhd", StringComparison.Ordinal)))
        {
            Console.WriteLine("STOPPING. An EODHD connector is registered and DOM-4F authorises no EODHD request.");

            return 7;
        }

        // ---- 19. external raw preflight, before any provider is dispatched ---------------------------------------

        var storage = await preflight.RunAsync(OperationByteCeiling);

        Console.WriteLine();
        Console.WriteLine("=== 19. external raw preflight ===");
        Console.WriteLine("  " + (storage.Passed ? "PASS" : "FAIL"));

        foreach (var check in storage.Checks)
        {
            Console.WriteLine($"    [{(check.Passed ? "ok  " : "FAIL")}] {check.Name}: {check.Detail}");
        }

        if (!storage.Passed)
        {
            Console.WriteLine("STOPPING. Bytes acquired now could not be durably kept, so none are fetched.");

            return 8;
        }

        if (!execute)
        {
            Console.WriteLine();
            Console.WriteLine("DRY RUN complete. No provider was contacted. Re-run with --execute to send the sealed plan.");

            return 0;
        }

        var provider = providers.FirstOrDefault(entry => entry.SourceId.Value == "sec-edgar");

        if (provider is null)
        {
            Console.WriteLine("STOPPING. The sec-edgar connector is not registered.");

            return 9;
        }

        // ---- 21-22. the sealed requests, raw-first, zero retry ---------------------------------------------------

        Console.WriteLine();
        Console.WriteLine("=== 21-22. acquisition ===");

        var acquired = new List<AcquiredDocument>();
        var failures = new List<(PlannedRequest Request, string Reason)>();
        var sent = 0;
        var bytesAcquired = 0L;

        foreach (var request in requests)
        {
            if (sent >= maxDispatches || bytesAcquired >= OperationByteCeiling)
            {
                failures.Add((request, "the sealed dispatch or byte budget stopped this request"));

                continue;
            }

            if (!await WaitForPermitAsync(limiter, provider))
            {
                failures.Add((request, "a rate-limit permit could not be obtained"));

                continue;
            }

            sent++;

            try
            {
                var subject = $"{request.Cik}|{request.Accession}|{request.Document}";

                var response = await provider.FetchAsync(IngestionRequest.Create(
                    SourceId.Create("sec-edgar"),
                    DataCategory.RegulatoryFilingDocuments,
                    Region.UnitedStates,
                    IngestionSubject.Create("FilingDocument", subject),
                    CorrelationId.New(),
                    DateTime.UtcNow));

                var stored = await archive.WriteAsync(response.Payload, "sec-edgar", "RegulatoryFilingDocuments");
                var bytes = await archive.ReadAsync(stored.Address);

                bytesAcquired += bytes.Length;

                // Only now, with the bytes durable and read back, is anything read out of them.
                var reading = SecCoverPageInstrumentReader.Read(
                    bytes,
                    stored.Address.ContentHash,
                    request.Cik,
                    request.FilingDate,
                    request.Accession,
                    request.Document,
                    Program.ObservedAtUtc);

                acquired.Add(new AcquiredDocument(
                    request,
                    stored.Address.ContentHash.Value,
                    stored.Address.RelativeObjectPath,
                    bytes.Length,
                    reading.Claims,
                    reading.Contract,
                    reading.TableRefusal,
                    reading.Conflicted,
                    reading.Detail));

                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {request.VendorSymbol,-10} {request.Form,-6} {Gap.Text(request.FilingDate)} "
                    + $"{bytes.Length,7} bytes  {reading.Contract,-26} {reading.Detail}"));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures.Add((request, exception.GetType().Name));

                Console.WriteLine($"  {request.VendorSymbol,-10} {request.Form,-6} {Gap.Text(request.FilingDate)} FAILED {exception.GetType().Name}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"  dispatches sent : {sent} (HTTP observed {counter.Count})");
        Console.WriteLine($"  documents kept  : {acquired.Count}");
        Console.WriteLine($"  failures        : {failures.Count}");

        await Evidence.WriteAsync(
            repository, externalRoot, declared, executionDigest, maxDispatches, sent, counter.Count,
            acquired, failures, storage);

        return 0;
    }

    private static async Task<bool> WaitForPermitAsync(IProviderRateLimiter limiter, IDataProvider provider)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            if (await limiter.TryAcquireAsync(provider.SourceId, provider.Capabilities.Quota, DateTime.UtcNow))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        return false;
    }
}

/// <summary>One document this stage acquired, and everything read out of it.</summary>
internal sealed record AcquiredDocument(
    PlannedRequest Request,
    string Sha256,
    string RelativeObjectPath,
    int ByteLength,
    IReadOnlyList<InstrumentEvidenceClaim> Claims,
    InstrumentExtractionContract Contract,
    CoverPageTableRefusal TableRefusal,
    bool Conflicted,
    string Detail);
