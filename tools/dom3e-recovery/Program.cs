using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application;
using AI.Investment.Application.Abstractions;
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

namespace AI.Investment.Tools.Dom3eRecovery;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom3e-recovery";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}

/// <summary>One lost original this probe is allowed to ask about.</summary>
internal sealed record Target(
    string ExpectedSha256,
    string Source,
    string Category,
    string Subject,
    string SubjectKind,
    string Region,
    string? WindowFromUtc,
    string? WindowToUtc);

/// <summary>One historical request. Several targets can share one, and for SEC most do.</summary>
internal sealed record Dispatch(string Source, string Subject, string? From, string? To, List<Target> Targets)
{
    internal string Key => string.Create(CultureInfo.InvariantCulture, $"{Source}|{Subject}|{From}|{To}");
}

internal static class Program
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The scope, fixed by DOM-3E §2 and not derived from anything this tool reads.</summary>
    private const int AuthorisedTargets = 43;

    private const int MaxDispatches = 43;

    /// <summary>The identity this repository presents to SEC EDGAR. Not a secret.</summary>
    private const string SecApplicationName = "AI-Investment-Analyst";

    /// <summary>A database this tool must never reach. The composition is real; the store is not.</summary>
    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom3e_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var targetsPath = Argument(args, "--targets") ?? throw new InvalidOperationException("--targets is required.");
        var outPath = Argument(args, "--out") ?? throw new InvalidOperationException("--out is required.");
        var execute = args.Contains("--execute", StringComparer.Ordinal);

        Console.WriteLine("DOM-3E exact recovery probe");
        Console.WriteLine("  mode          : " + (execute ? "EXECUTE (provider requests will be sent)" : "DRY RUN (no network)"));

        // ---- 1. the sealed target manifest, re-verified from its own rule ---------------------

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(targetsPath));
        var root = document.RootElement;

        var targets = root.GetProperty("Targets").EnumerateArray()
            .Select(entry => new Target(
                entry.GetProperty("ExpectedSha256").GetString()!,
                entry.GetProperty("Source").GetString()!,
                entry.GetProperty("Category").GetString()!,
                entry.GetProperty("Subject").GetString()!,
                entry.GetProperty("SubjectKind").GetString()!,
                entry.GetProperty("Region").GetString()!,
                Text(entry, "WindowFromUtc"),
                Text(entry, "WindowToUtc")))
            .ToList();

        var declared = root.GetProperty("RecoveryTargetManifestDigest").GetString()!;
        var recomputed = TargetDigest(targets);

        Console.WriteLine("  targets       : " + targets.Count);
        Console.WriteLine("  digest        : " + recomputed);

        if (!string.Equals(declared, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The target manifest does not hash to the digest it declares.");
            return 2;
        }

        if (targets.Count != AuthorisedTargets)
        {
            Console.WriteLine($"STOPPING. DOM-3E authorises exactly {AuthorisedTargets} targets; this manifest holds {targets.Count}.");
            return 3;
        }

        // ---- 2. the dispatch plan ---------------------------------------------------------------

        var dispatches = targets
            .GroupBy(target => (target.Source, target.Subject, target.WindowFromUtc, target.WindowToUtc))
            .Select(group => new Dispatch(
                group.Key.Source,
                group.Key.Subject,
                group.Key.WindowFromUtc,
                group.Key.WindowToUtc,
                [.. group]))
            .OrderBy(dispatch => dispatch.Key, StringComparer.Ordinal)
            .ToList();

        Console.WriteLine("  dispatches    : " + dispatches.Count + " (cap " + MaxDispatches + ")");

        if (dispatches.Count > MaxDispatches)
        {
            Console.WriteLine("STOPPING. The plan exceeds the authorised dispatch budget.");
            return 4;
        }

        foreach (var dispatch in dispatches)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"    {dispatch.Source,-12} {dispatch.Subject,-12} {dispatch.From ?? "-",-10} {dispatch.To ?? "-",-10} covers {dispatch.Targets.Count} lost version(s)"));
        }

        if (!execute)
        {
            Console.WriteLine("DRY RUN complete. No provider was contacted. Re-run with --execute to send the plan.");
            await WriteAsync(outPath, declared, dispatches, [], executed: false);
            return 0;
        }

        // ---- 3. the real composition -------------------------------------------------------------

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
                // Unreachable on purpose: DOM-3E §13 forbids normalisation and §25 forbids any
                // production write, and the cheapest way to guarantee both is a composition that
                // cannot open a connection at all.
                ["Database:ConnectionString"] = UnreachableDatabase,

                // The durable archive. Every byte this tool obtains is evidence from the moment it
                // arrives, so it goes where evidence goes.
                ["RawArchive:RootPath"] = DurableEvidenceRoot.RepositoryRelativePath,

                // Both connectors, because the target set names both sources. DOM-3E authorises
                // exactly these requests and no others.
                ["Providers:Eodhd:Enabled"] = "true",
                ["Providers:SecEdgar:Enabled"] = "true",

                // SEC fair access requires every request to identify its origin. The name is this
                // repository's own, and it is the same one SecBackfillTests and
                // UniverseAcquisitionTests use - which is to say the same one that identified the
                // runs that originally fetched these very documents. The contact address is NOT
                // here: it arrives through Providers__SecEdgar__ContactEmail, set by the operator
                // invoking this tool and never written into source.
                ["Providers:SecEdgar:ApplicationName"] = SecApplicationName,
            })
            .Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new ToolEnvironment { ContentRootPath = apiDirectory });
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        AI.Investment.Infrastructure.Ingestion.AcquisitionSourceGuard.AddAcquisitionSourceGuard(services);

        await using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;

        var providers = sp.GetServices<IDataProvider>().ToList();
        var archive = sp.GetRequiredService<IRawResponseArchive>();
        var limiter = sp.GetRequiredService<IProviderRateLimiter>();

        Console.WriteLine("  connectors    : " + string.Join(", ", providers.Select(p => p.SourceId.Value)));

        // ---- 4. one request each, no retry -------------------------------------------------------

        var results = new List<Dictionary<string, object?>>();
        var sent = 0;

        foreach (var dispatch in dispatches)
        {
            var provider = providers.FirstOrDefault(p => string.Equals(p.SourceId.Value, dispatch.Source, StringComparison.Ordinal));

            if (provider is null)
            {
                Record(results, dispatch, "RequestFailed", null, null, $"no connector is registered for {dispatch.Source}");
                continue;
            }

            if (sent >= MaxDispatches)
            {
                Record(results, dispatch, "RequestFailed", null, null, "the authorised dispatch budget was exhausted");
                continue;
            }

            var request = BuildRequest(dispatch);

            if (request is null)
            {
                Record(results, dispatch, "RequestNotReconstructible", null, null,
                    "the historical request parameters could not be rebuilt from preserved evidence");
                continue;
            }

            // Waiting for a permit is not a retry: nothing has been sent yet. It is how §6's
            // "preserve rate limiting" is honoured without turning a refusal into a second request.
            if (!await WaitForPermitAsync(limiter, provider))
            {
                Record(results, dispatch, "RequestFailed", null, null, "a rate-limit permit could not be obtained");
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
                // Recorded, never repeated.
                Record(results, dispatch, "RequestFailed", null, null, exception.GetType().Name + ": " + Summarise(exception.Message));
                continue;
            }

            // Bytes first: durable storage and hash verification before anything looks at content.
            ContentHash stored;

            try
            {
                stored = await archive.StoreAsync(
                    provider.SourceId, response.Payload, response.MediaType, response.RetrievedAtUtc);
            }
            catch (Exception exception)
            {
                Record(results, dispatch, "RequestFailed", null, null,
                    "durable storage refused the response: " + exception.GetType().Name);
                continue;
            }

            var onDisk = await archive.RetrieveAsync(stored);

            if (onDisk is null || Convert.ToHexString(SHA256.HashData(onDisk)).ToLowerInvariant() != stored.Value)
            {
                Record(results, dispatch, "RequestFailed", null, null, "the stored bytes did not verify from disk");
                continue;
            }

            foreach (var target in dispatch.Targets)
            {
                var exact = string.Equals(target.ExpectedSha256, stored.Value, StringComparison.Ordinal);

                Record(
                    results,
                    dispatch,
                    exact ? "ExactRecovery" : "NewEvidenceDifferentBytes",
                    stored.Value,
                    onDisk.Length,
                    exact ? null : "the provider returned a document that is not the lost original",
                    target);
            }

            Console.WriteLine(FormattableString.Invariant(
                $"    sent {sent,2}/{dispatches.Count}: {dispatch.Source} {dispatch.Subject} -> {stored.Value[..12]} ({onDisk.Length} bytes)"));
        }

        Console.WriteLine("  dispatches sent: " + sent);

        await WriteAsync(outPath, declared, dispatches, results, executed: true);

        Console.WriteLine("  results       : " + outPath);

        return 0;
    }

    /// <summary>Builds the historical request, or null when it cannot be rebuilt honestly.</summary>
    /// <remarks>
    /// DOM-3E §4 forbids guessing. A SEC companyfacts request is fully determined by the CIK, which
    /// the ingestion run preserved. An EODHD price request additionally needs the window, which the
    /// run also preserved - and if it had not, this returns null rather than substituting a default.
    /// </remarks>
    private static IngestionRequest? BuildRequest(Dispatch dispatch)
    {
        var category = dispatch.Targets[0].Category switch
        {
            "FinancialStatements" => DataCategory.FinancialStatements,
            "MarketPrices" => DataCategory.MarketPrices,
            _ => DataCategory.Unknown,
        };

        if (category == DataCategory.Unknown || string.IsNullOrWhiteSpace(dispatch.Subject) || dispatch.Subject == "-")
        {
            return null;
        }

        DateRange? window = null;

        if (category == DataCategory.MarketPrices)
        {
            if (dispatch.From is null || dispatch.To is null)
            {
                return null;
            }

            window = DateRange.Create(
                DateTime.SpecifyKind(DateTime.ParseExact(dispatch.From, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Utc),
                DateTime.SpecifyKind(DateTime.ParseExact(dispatch.To, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Utc));
        }

        var region = string.Equals(dispatch.Targets[0].Region, "GLOBAL", StringComparison.OrdinalIgnoreCase)
            ? Region.Global
            : Region.Create(dispatch.Targets[0].Region);

        return IngestionRequest.Create(
            SourceId.Create(dispatch.Source),
            category,
            region,
            IngestionSubject.Create(dispatch.Targets[0].SubjectKind, dispatch.Subject),
            CorrelationId.New(),
            DateTime.UtcNow,
            window);
    }

    /// <summary>Waits for a quota permit, briefly and a bounded number of times.</summary>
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
        Dispatch dispatch,
        string outcome,
        string? returnedHash,
        int? byteLength,
        string? note,
        Target? single = null)
    {
        foreach (var target in single is null ? dispatch.Targets : [single])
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
                ["ReturnedSha256"] = returnedHash,
                ["ReturnedByteLength"] = byteLength,
                ["DurableRelativePath"] = returnedHash is null
                    ? null
                    : $"{DurableEvidenceRoot.RepositoryRelativePath}/{returnedHash[..2]}/{returnedHash[2..4]}/{returnedHash}.bin",
                ["Note"] = note,
            });
        }
    }

    private static async Task WriteAsync(
        string path,
        string targetDigest,
        List<Dispatch> dispatches,
        List<Dictionary<string, object?>> results,
        bool executed)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "raw-evidence-recovery-probe@1",
            ["Stage"] = "DOM-3E",
            ["Executed"] = executed,
            ["RecoveryTargetManifestDigest"] = targetDigest,
            ["PlannedDispatches"] = dispatches.Count,
            ["Results"] = results,
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });

        await File.WriteAllTextAsync(path, json.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
    }

    private static string TargetDigest(List<Target> targets)
    {
        var ordered = targets.OrderBy(target => target.ExpectedSha256, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();

        builder.Append("raw-evidence-recovery-targets@1").Append('\n');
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

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()
            : null;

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
