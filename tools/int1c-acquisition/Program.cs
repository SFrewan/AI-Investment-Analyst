using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Application.Operators;
using AI.Investment.Application.Sources.ActivateSource;
using AI.Investment.Application.Sources.RegisterKnownSources;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Ingestion.Providers;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.Investment.Tools.Int1cAcquisition;

/// <summary>
/// The operational vehicle for SEC CompanyFacts acquisition and offline replay.
/// </summary>
/// <remarks>
/// <para>
/// Two modes. <c>replay</c> serves held bytes out of the durable store and opens no socket;
/// <c>acquire</c> uses the shipped SEC connector. Both drive the identical pipeline - the ingestion
/// gateway's four admission gates, the action and policy seam, the archive with its read-back
/// receipt, the normalisation pipeline and the observation writer - so what replay proves about the
/// path is true of acquisition too.
/// </para>
/// <para>
/// <strong>The storage gate runs before either.</strong> INT-1C′ passed a seven-check storage
/// preflight and then wrote 56 MB of evidence somewhere else, because nothing compared the store
/// that was verified with the store that would be written. Here both sides describe themselves and
/// <see cref="AuthoritativeAcquisitionGate"/> refuses on any difference, before a dispatch.
/// </para>
/// </remarks>
internal static class Program
{
    private const string CompanySubjectKind = "Company";

    private const string OperatorId = "int1c-acquisition@operator.local";

    private const string ApplicationName = "AI-Investment-Analyst";

    /// <summary>Half the SEC's published ceiling. Not a tuning knob.</summary>
    private const int RequestsPerSecond = 5;

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var mode = Argument(args, "--mode") ?? "replay";
        var manifestPath = Argument(args, "--manifest") ?? throw new InvalidOperationException("--manifest is required.");
        var externalRoot = Argument(args, "--external-root") ?? throw new InvalidOperationException("--external-root is required.");
        var database = Argument(args, "--database") ?? throw new InvalidOperationException("--database is required.");
        var outPath = Argument(args, "--out");

        Console.WriteLine("INT-1C″ SEC CompanyFacts acquisition vehicle");
        Console.WriteLine("  mode          : " + mode);
        Console.WriteLine("  external root : " + externalRoot);

        if (mode is not ("replay" or "acquire"))
        {
            Console.WriteLine("STOPPING. --mode must be 'replay' (no network) or 'acquire'.");
            return 2;
        }

        // ---- 1. the sealed target manifest --------------------------------------------------
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath));

        var targets = manifest.RootElement
            .GetProperty("Targets")
            .EnumerateArray()
            .Select(target => target.GetString()!)
            .ToList();

        Console.WriteLine("  targets       : " + targets.Count);

        var malformed = targets.Where(cik => cik.Length != 10 || !cik.All(char.IsAsciiDigit)).ToList();

        if (malformed.Count > 0)
        {
            Console.WriteLine($"STOPPING. {malformed.Count} target(s) are not a ten-digit CIK.");
            return 3;
        }

        // ---- 2. the target database must be disposable unless deliberately not ----------------
        var databaseName = DesignTimeTargetPolicy.ReadDatabaseName(database);

        if (DesignTimeTargetPolicy.IsProtected(databaseName)
            && !DesignTimeTargetPolicy.IsAcknowledged(
                Environment.GetEnvironmentVariable(
                    DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable)))
        {
            Console.WriteLine(
                $"STOPPING. '{databaseName}' is the evidence database and "
                + $"{DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable} is not set to the "
                + "sealed acknowledgement token.");

            return 4;
        }

        Console.WriteLine("  database      : " + databaseName);

        // ---- 3. the composition ---------------------------------------------------------------
        var apiDirectory = Path.Combine(repository, "src", "AI.Investment.Api");

        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Database:ConnectionString"] = database,

            ["OperationsHost:RunCycles"] = "false",
            ["OperationsHost:RunOutboxDispatcher"] = "false",
            ["DataPlane:RunRetentionSweep"] = "false",
            ["DataPlane:SeedSourcesOnStartup"] = "false",

            // The archive's own root still has to satisfy the durable-root guard even though every
            // authoritative write is routed to the external store below. Pointing it at the tracked
            // archive keeps the two consistent and writes nothing there.
            ["RawArchive:RootPath"] = Path.Combine(repository, "src", "AI.Investment.Api", "archive"),
            ["RawArchive:SyntheticFixtureArchive"] = "false",

            ["RawEvidence:ExternalRootPath"] = externalRoot,
            ["RawEvidence:DefaultStorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),

            // Registration-time configuration. AddSecEdgar reads Enabled while the container is
            // being composed, so this dictionary is in the builder before AddInfrastructure rather
            // than layered on afterwards - which is the M1 defect INT-1C' hit from a test host.
            ["Providers:SecEdgar:Enabled"] = mode == "acquire" ? "true" : "false",
            ["Providers:SecEdgar:ApplicationName"] = ApplicationName,
            ["Providers:SecEdgar:ContactEmail"] = Environment.GetEnvironmentVariable("AIINV_SEC_CONTACT") ?? string.Empty,
            ["Providers:SecEdgar:MaxRequestsPerSecond"] = RequestsPerSecond.ToString(CultureInfo.InvariantCulture),

            ["Providers:Eodhd:Enabled"] = "false",
        };

        // The same chain every tool before this one uses. appsettings.Development.json carries the
        // operator's safety posture - the kill-switch position and the enabled capability list -
        // and a composition that loaded only appsettings.json inherits an empty capability set,
        // which the policy engine correctly denies. Fail-closed is right; starting from a posture
        // nobody configured is not the same thing as being denied by one.
        var configuration = new ConfigurationBuilder()
            .SetBasePath(apiDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new ToolEnvironment { ContentRootPath = apiDirectory });
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        AI.Investment.Infrastructure.Ingestion.AcquisitionSourceGuard.AddAcquisitionSourceGuard(services);
        services.AddScoped<IOperatorContext, ToolOperator>();

        var dispatches = new DispatchCounter();

        services.ConfigureHttpClientDefaults(builder =>
            builder.AddHttpMessageHandler(() => new DispatchCounterHandler(dispatches)));

        // The offline provider replaces the SEC connector in replay mode. It is registered as an
        // IDataProvider like any other, so the gateway's admission gates, the rate limiter and the
        // action seam all apply exactly as they would to a network fetch.
        if (mode == "replay")
        {
            services.AddSingleton<IDataProvider>(provider =>
                new DurableReplayProvider(
                    provider.GetRequiredService<ExternalRawEvidenceStore>(),
                    provider.GetRequiredService<IClock>()));
        }

        await using var serviceProvider = services.BuildServiceProvider();

        // ---- 4. the storage gate, before anything is dispatched --------------------------------
        var gateExit = await RunStorageGateAsync(serviceProvider, targets.Count);

        if (gateExit != 0)
        {
            return gateExit;
        }

        // ---- 5. the run ------------------------------------------------------------------------
        using var scope = serviceProvider.CreateScope();

        await scope.ServiceProvider.GetRequiredService<RegisterKnownSourcesHandler>().HandleAsync();
        await scope.ServiceProvider.GetRequiredService<ActivateSourceHandler>().HandleAsync(SecEdgarProvider.Id);

        var before = await ObservationsAsync(serviceProvider);

        Console.WriteLine("  observations before : " + before.ToString("N0", CultureInfo.InvariantCulture));

        // One scan of the durable store for the whole run, so the second evidence axis costs one
        // pass rather than one per target.
        var durableIndex = new DurableCompanyFactsIndex(
            serviceProvider.GetRequiredService<ExternalRawEvidenceStore>());

        Console.WriteLine("  held CompanyFacts subjects : " + durableIndex.BySubject.Count);

        var outcomes = new Dictionary<string, int>(StringComparer.Ordinal);
        var perTarget = new List<object>();

        foreach (var cik in targets)
        {
            using var each = serviceProvider.CreateScope();

            var (outcome, observations, detail) = await AcquireAsync(each.ServiceProvider, cik, durableIndex);

            outcomes[outcome] = outcomes.TryGetValue(outcome, out var count) ? count + 1 : 1;

            perTarget.Add(new { Cik = cik, Outcome = outcome, Observations = observations, Detail = detail });

            Console.WriteLine($"  {cik}: {outcome} ({observations} observations) {detail}");
        }

        var after = await ObservationsAsync(serviceProvider);

        Console.WriteLine("  observations after  : " + after.ToString("N0", CultureInfo.InvariantCulture));
        Console.WriteLine("  observations added  : " + (after - before).ToString("N0", CultureInfo.InvariantCulture));
        Console.WriteLine("  provider dispatches : " + dispatches.Count);

        foreach (var entry in outcomes.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"  {entry.Key} = {entry.Value}");
        }

        if (mode == "replay" && dispatches.Count != 0)
        {
            Console.WriteLine($"STOPPING RED. Replay mode dispatched {dispatches.Count} network requests.");
            return 5;
        }

        if (outPath is not null)
        {
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(
                new
                {
                    Schema = "int1c-acquisition-run@1",
                    Mode = mode,
                    Database = databaseName,
                    ExternalRoot = externalRoot,
                    Targets = targets.Count,
                    ProviderDispatches = dispatches.Count,
                    ObservationsBefore = before,
                    ObservationsAfter = after,
                    ObservationsAdded = after - before,
                    ByOutcome = outcomes.OrderBy(e => e.Key, StringComparer.Ordinal)
                        .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal),
                    PerTarget = perTarget,
                },
                Format));

            Console.WriteLine("  receipt       : " + outPath);
        }

        return 0;
    }

    // ---- the storage gate -------------------------------------------------------------------------

    /// <summary>
    /// Proves the preflight and the writer agree, before a single request is dispatched.
    /// </summary>
    private static async Task<int> RunStorageGateAsync(IServiceProvider services, int targets)
    {
        var preflight = services.GetRequiredService<AcquisitionStoragePreflight>();
        var archive = (FileSystemRawResponseArchive)services.GetRequiredService<IRawResponseArchive>();

        // The p95 CompanyFacts document measured across the 41 this repository holds.
        const long MeasuredP95DocumentBytes = 5_028_478;

        var result = await preflight.RunAsync(targets * MeasuredP95DocumentBytes);

        foreach (var check in result.Checks)
        {
            Console.WriteLine($"  preflight {(check.Passed ? "PASS" : "FAIL")} {check.Name}: {check.Detail}");
        }

        var verified = preflight.Describe();
        var writer = archive.Describe();

        Console.WriteLine("  preflight store : " + verified);
        Console.WriteLine("  writer store    : " + writer);

        var refusals = AuthoritativeAcquisitionGate.Evaluate(verified, writer, result.Passed);

        if (refusals.Length == 0)
        {
            Console.WriteLine("  storage gate    : PASSED");
            return 0;
        }

        foreach (var refusal in refusals)
        {
            Console.WriteLine("  storage gate    : REFUSED " + refusal);
        }

        return 6;
    }

    // ---- one target -------------------------------------------------------------------------------

    private static async Task<(string Outcome, int Observations, string Detail)> AcquireAsync(
        IServiceProvider services,
        string cik,
        DurableCompanyFactsIndex index)
    {
        var context = services.GetRequiredService<AppDbContext>();

        var alreadyHeld = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == CompanySubjectKind && o.Subject.Identifier == cik)
            .Where(o => EF.Functions.Like(o.Attribute, FinancialFigures.Prefix + "%"))
            .CountAsync();

        var request = IngestionRequest.Create(
            SecEdgarProvider.Id,
            DataCategory.FinancialStatements,
            Region.UnitedStates,
            IngestionSubject.Create(CompanySubjectKind, cik),
            CorrelationId.Create($"int1c-facts-{cik}"),
            services.GetRequiredService<IClock>().UtcNow);

        var runs = services.GetRequiredService<IIngestionRunStore>();

        // Both axes, never one. A target is satisfied when its figures are present AND the
        // authoritative bytes behind them are held and verified - which is exactly
        // SubjectEvidenceState.IsFullySatisfied, applied here to a single target.
        //
        // Coverage alone is not enough, and the canary proved it: six of the eighteen targets were
        // CoveredButRawMissing members whose figures exist and whose bytes DOM-3C destroyed, and a
        // coverage-only check skipped all six. That would have left the durability debt untouched
        // by the very stage meant to clear it.
        var durableHeld = index.Holds(cik);

        if (alreadyHeld > 0 && durableHeld && await runs.HasCompletedAsync(request.Fingerprint()))
        {
            return ("AlreadySatisfied", alreadyHeld, "facts held, bytes held and verified, run recorded");
        }

        var result = await services.GetRequiredService<IDataAcquisition>().AcquireAsync(request);

        if (!result.WasFetched)
        {
            return (
                "RefusedByGateway",
                0,
                $"{result.Run.RefusalRuleId ?? "no rule"} - {result.Run.Reason ?? "no reason"}");
        }

        if (result.Run.Outcome == IngestionOutcome.Failed)
        {
            return ("Failed", 0, result.Run.Reason ?? "no reason recorded");
        }

        var landed = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == CompanySubjectKind && o.Subject.Identifier == cik)
            .Where(o => EF.Functions.Like(o.Attribute, FinancialFigures.Prefix + "%"))
            .CountAsync();

        return landed == 0
            ? ("ParsedNoUsableFinancialFacts", 0, $"{result.Run.Outcome}, no financials.* produced")
            : ("AcquiredAndParsed", landed, $"{result.Run.Outcome}, {result.ObservationsRecorded} this run");
    }

    private static async Task<long> ObservationsAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();

        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Observations.AsNoTracking().LongCountAsync();
    }

    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);

        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private sealed class ToolEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "int1c-acquisition";

        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class ToolOperator : IOperatorContext
    {
        public OperatorIdentity? Current { get; } = OperatorIdentity.Create(
            OperatorId,
            "INT-1C″ durable acquisition path repair",
            [OperatorPrivilege.AdministerWatches]);
    }

    private sealed class DispatchCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Increment() => Interlocked.Increment(ref _count);
    }

    /// <summary>
    /// Counts every HTTP request the composition makes, so "no network" is measured.
    /// </summary>
    private sealed class DispatchCounterHandler(DispatchCounter counter) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            counter.Increment();

            return base.SendAsync(request, cancellationToken);
        }
    }
}
