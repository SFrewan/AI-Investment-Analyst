using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Application.Operators;
using AI.Investment.Application.Sources.ActivateSource;
using AI.Investment.Application.Sources.RegisterKnownSources;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Sources;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Ingestion.Providers;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Hosts the real application with the SEC connector enabled and pointed at a stated target.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The existing connector, unchanged.</strong> No second SEC client is introduced and no
/// throttle is loosened: the request rate stays at the five per second earlier acquisitions used,
/// half the SEC's published ten-per-second fair-access ceiling, and every request carries the
/// identifying User-Agent the policy requires.
/// </para>
/// <para>
/// The database is whatever <c>AIINV_INGEST_INT1CPRIME_DB</c> names, and
/// <see cref="Int1cAcquisitionTarget"/> has already decided whether that is allowed.
/// </para>
/// </remarks>
public sealed class Int1cAcquisitionFactory : WebApplicationFactory<Program>
{
    public const string OperatorId = "int1c-fundamental-coverage@operator.local";

    public const string ApplicationName = "AI-Investment-Analyst";

    public const string ContactVariable = "AIINV_SEC_CONTACT";

    /// <summary>
    /// The operator-configured durable evidence root. Required; never defaulted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Without this the bytes would land in the tracked repository archive.</strong> That
    /// archive holds 236 committed objects and is the right home for small sealed reference
    /// evidence; 363 CompanyFacts documents at roughly 3.8 MB each are not that, and putting 1.4 GB
    /// of provider bytes into the working tree would either bloat the history or leave authoritative
    /// evidence somewhere nobody meant to keep it.
    /// </para>
    /// <para>
    /// So the run routes writes the way DOM-3F established and the DOM-3G/H/I tools already use:
    /// <c>RawEvidence:ExternalRootPath</c> plus
    /// <c>RawEvidence:DefaultStorageClass=ExternalDurable</c>, through the same
    /// <c>FileSystemRawResponseArchive</c>. Nothing new is introduced and nothing is moved.
    /// </para>
    /// </remarks>
    public const string EvidenceRootVariable = "AIINV_EVIDENCE_ROOT";

    /// <summary>Half the SEC's published ceiling, and the rate earlier acquisitions used.</summary>
    public const int RequestsPerSecond = 5;

    public static string? Contact => Environment.GetEnvironmentVariable(ContactVariable);

    public static string? EvidenceRoot => Environment.GetEnvironmentVariable(EvidenceRootVariable);

    /// <summary>
    /// Publishes this run's settings as environment variables, before the host is built.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>An in-memory configuration source alone is too late, and the failure is silent.</strong>
    /// <c>Program</c> calls <c>AddInfrastructure(builder.Configuration)</c> while composing the
    /// container, and <c>AddSecEdgar</c> reads <c>Providers:SecEdgar:Enabled</c> right there,
    /// during registration. A <c>WebApplicationFactory</c>'s <c>ConfigureAppConfiguration</c>
    /// callback runs after that point under minimal hosting, so the in-memory <c>true</c> arrives
    /// once the decision has already been made against the <c>false</c> in appsettings. The
    /// connector is then simply absent, and every request is refused by
    /// <c>ingestion.provider-available@1</c> - a refusal that reads like a policy decision and is
    /// really a composition-order bug.
    /// </para>
    /// <para>
    /// The default configuration builder reads environment variables during
    /// <c>WebApplication.CreateBuilder</c>, which is early enough. This constructor runs before the
    /// host is built, so setting them here is what actually reaches the registration. The in-memory
    /// collection below is kept as well: it is what anything resolved later reads, and having the
    /// two agree is cheaper than reasoning about which one won.
    /// </para>
    /// </remarks>
    public Int1cAcquisitionFactory()
    {
        foreach (var (key, value) in RegistrationSettings())
        {
            Environment.SetEnvironmentVariable(key.Replace(":", "__", StringComparison.Ordinal), value);
        }
    }

    /// <summary>
    /// Settings that must be in place before the container is composed.
    /// </summary>
    /// <remarks>
    /// Only these. <c>RawArchive__RootPath</c> is deliberately absent: setting it in the
    /// environment would aim the <em>whole test assembly</em> at a durable root, which is exactly
    /// what <see cref="TestArchiveRoot"/>'s isolation exists to prevent. This run's archive routing
    /// is a per-host decision and is made in configuration, below.
    /// </remarks>
    private static Dictionary<string, string?> RegistrationSettings() => new(StringComparer.Ordinal)
    {
        ["Database:ConnectionString"] =
            Environment.GetEnvironmentVariable(Int1cAcquisitionTarget.ConnectionStringVariable),

        ["Providers:SecEdgar:Enabled"] = "true",
        ["Providers:SecEdgar:ApplicationName"] = ApplicationName,
        ["Providers:SecEdgar:ContactEmail"] = Contact ?? string.Empty,
        ["Providers:SecEdgar:MaxRequestsPerSecond"] =
            RequestsPerSecond.ToString(CultureInfo.InvariantCulture),

        // Nothing else may reach a network in this run.
        ["Providers:Eodhd:Enabled"] = "false",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = RegistrationSettings();

            settings["OperationsHost:RunCycles"] = "false";
            settings["OperationsHost:RunOutboxDispatcher"] = "false";
            settings["DataPlane:RunRetentionSweep"] = "false";
            settings["DataPlane:SeedSourcesOnStartup"] = "false";

            // ---- where authorised evidence is kept ------------------------------------------
            //
            // This is the same opt-out UniverseAcquisitionTests performs for an armed
            // filing-document door, for the same reason and by the same mechanism. The assembly's
            // isolation pins every archive write into build output, because a test's payloads are
            // fixtures. An authorised acquisition's payloads are not fixtures: they are the only
            // copy of what the SEC returned, and build output is the directory whose wipe cost
            // this repository roughly 1,580 documents, 418 of them CompanyFacts.
            //
            // The isolation arrives as an environment variable, so an in-memory source registered
            // here outranks it - which is why the archive routing is set here and not in the
            // constructor above.
            settings[$"{RawArchiveOptions.SectionName}:{nameof(RawArchiveOptions.RootPath)}"] =
                TestArchiveRoot.DurableRootPath;

            // And NOT a synthetic fixture. The flag does two things - it lets DOM-3D's durable-root
            // guard accept a build-output root, and it forces the storage class to
            // TrackedRepository. Leaving it set would silently defeat the external routing below,
            // which is precisely the defect this stage's canary caught.
            settings[$"{RawArchiveOptions.SectionName}:{nameof(RawArchiveOptions.SyntheticFixtureArchive)}"] =
                "false";

            // ExternalDurable, not TrackedRepository. 363 CompanyFacts documents at roughly 3.8 MB
            // each are a gigabyte-scale bulk acquisition, which is the case DOM-3F introduced the
            // external store for; the tracked archive is for small sealed reviewable sets.
            settings[$"{RawEvidenceOptions.SectionName}:{nameof(RawEvidenceOptions.ExternalRootPath)}"] =
                EvidenceRoot;

            settings[$"{RawEvidenceOptions.SectionName}:{nameof(RawEvidenceOptions.DefaultStorageClass)}"] =
                nameof(RawEvidenceStorageClass.ExternalDurable);

            configuration.AddInMemoryCollection(settings);
        });

        builder.ConfigureTestServices(services =>
            services.AddScoped<IOperatorContext, Int1cOperator>());
    }

    private sealed class Int1cOperator : IOperatorContext
    {
        public OperatorIdentity? Current { get; } = OperatorIdentity.Create(
            OperatorId,
            "INT-1C' sealed-universe fundamental coverage extension",
            [OperatorPrivilege.AdministerWatches]);
    }
}

/// <summary>
/// Acquires SEC CompanyFacts for the sealed universe members that lack fundamental evidence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists to remove an acquisition-selection bias, not to add data.</strong> Of the
/// sealed 400, 37 have financial evidence and 363 do not - and the 363 are not missing because the
/// SEC has nothing on them. They are missing because an earlier backfill targeted a different
/// population. A ranking built on the 37 would rank whichever companies happened to be fetched,
/// and no amount of care in the ranking would fix that.
/// </para>
/// <para>
/// <strong>Every target gets the same opportunity, and the outcome of each is recorded.</strong>
/// A member the SEC has no facts for is a different result from a member nobody asked about, and
/// only the first is a finding about the world.
/// </para>
/// <para>
/// <strong>Held bytes before network bytes.</strong> A target already satisfied is skipped without
/// a request; the check is both halves of the ledger - facts present <em>and</em> the run recorded
/// - because a run that succeeded while storing nothing would otherwise bar the retry forever.
/// </para>
/// </remarks>
public sealed class Int1cFundamentalAcquisitionTests : IClassFixture<Int1cAcquisitionFactory>
{
    /// <summary>Which population to acquire: <c>canary</c> or <c>full</c>.</summary>
    internal const string ModeVariable = "AIINV_INGEST_INT1CPRIME_MODE";

    /// <summary>Where the sealed target manifest is read from.</summary>
    internal const string ManifestVariable = "AIINV_INGEST_INT1CPRIME_MANIFEST";

    /// <summary>Where the run's receipt is written.</summary>
    internal const string ReceiptVariable = "AIINV_INGEST_INT1CPRIME_RECEIPT";

    private const string CompanySubjectKind = "Company";

    /// <summary>
    /// The p95 CompanyFacts document, measured over the 41 this repository already holds.
    /// </summary>
    /// <remarks>
    /// Measured rather than guessed, and the high percentile rather than the median, because the
    /// question capacity asks is how bad it can plausibly get. DOM-3I measured a 3,573,448-byte
    /// median over its own 24; across all 41 held objects the median is 3,848,685 and the p95 is
    /// this value.
    /// </remarks>
    private const long MeasuredP95DocumentBytes = 5_028_478;

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    private readonly Int1cAcquisitionFactory _factory;
    private readonly ITestOutputHelper _output;

    public Int1cFundamentalAcquisitionTests(Int1cAcquisitionFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    /// <summary>Exactly what happened to one target.</summary>
    private enum TargetOutcome
    {
        Unjudged = 0,
        AcquiredAndParsed = 1,
        ExistingDurableRawUsed = 2,
        AlreadySatisfied = 3,
        ProviderNoData = 4,
        ProviderNotFound = 5,
        ProviderTransientFailure = 6,
        ProviderPermanentFailure = 7,
        IdentityMismatch = 8,
        ParsedNoUsableFinancialFacts = 9,
        RefusedByGateway = 10,
    }

    [SkippableFact]
    public async Task The_sealed_targets_are_acquired_and_every_outcome_is_recorded()
    {
        Skip.IfNot(
            Int1cAcquisitionTarget.IsGateOpen(Environment.GetEnvironmentVariable),
            $"The INT-1C' acquisition is off. Set {Int1cAcquisitionTarget.GateVariable}=1 to run it. "
            + "It makes real requests to a U.S. government service - free, but rate-limited and "
            + "subject to a fair-access policy.");

        Skip.If(
            string.IsNullOrWhiteSpace(Int1cAcquisitionFactory.Contact),
            $"{Int1cAcquisitionFactory.ContactVariable} is not set. EDGAR's fair-access policy "
            + "requires every request to carry a contact address, and this run will not invent one.");

        var (database, targetClass) = Int1cAcquisitionTarget.Require(Environment.GetEnvironmentVariable);

        var mode = Environment.GetEnvironmentVariable(ModeVariable) ?? "canary";

        _output.WriteLine($"INT-1C' acquisition: mode={mode}, target={database} ({targetClass})");

        var targets = ReadManifestTargets();

        _output.WriteLine($"sealed targets: {targets.Count}");

        Assert.NotEmpty(targets);

        Skip.If(
            string.IsNullOrWhiteSpace(Int1cAcquisitionFactory.EvidenceRoot),
            $"{Int1cAcquisitionFactory.EvidenceRootVariable} is not set. Provider bytes are the only "
            + "copy of what a source returned, and this run will not write 1.4 GB of them into the "
            + "tracked repository archive by default.");

        var root = _factory.Services;

        // ---- capacity, before a single byte is requested ------------------------------------
        //
        // The repository's own preflight, not a hand-rolled disk check: it proves the external root
        // is configured, acceptable, present, writable, readable back and hash-verifying, and only
        // then that the volume has room. A capacity check that passed while the store was
        // misconfigured would authorise an acquisition with nowhere to put the bytes.
        var budget = targets.Count * MeasuredP95DocumentBytes;

        var preflight = await root.GetRequiredService<AcquisitionStoragePreflight>().RunAsync(budget);

        foreach (var check in preflight.Checks)
        {
            _output.WriteLine($"  preflight {(check.Passed ? "PASS" : "FAIL")} {check.Name}: {check.Detail}");
        }

        Assert.True(
            preflight.Passed,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Storage preflight refused a budget of {budget:N0} bytes - {targets.Count} targets at "
                + $"the measured p95 of {MeasuredP95DocumentBytes:N0} per document. {preflight.Describe()} "
                + $"There is no fallback to transient storage, and a half-written evidence store is "
                + $"worse than none."));
        var started = Stopwatch.StartNew();

        await RegisterAndActivateAsync(root);

        var before = await CensusAsync(root);

        _output.WriteLine($"observations before: {before.Observations:N0}");

        var results = new List<(string Cik, TargetOutcome Outcome, int Observations, string Detail)>();
        var dispatches = 0;

        foreach (var cik in targets)
        {
            using var scope = root.CreateScope();

            var (outcome, observations, detail, dispatched) =
                await AcquireAsync(scope.ServiceProvider, cik);

            if (dispatched)
            {
                dispatches++;
            }

            results.Add((cik, outcome, observations, detail));

            _output.WriteLine($"  {cik}: {outcome} ({observations} observations) {detail}");
        }

        started.Stop();

        var after = await CensusAsync(root);

        // ---- the accounting must close --------------------------------------------------------
        Assert.Equal(targets.Count, results.Count);
        Assert.Equal(targets.Count, results.Select(r => r.Cik).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(results, r => r.Outcome == TargetOutcome.Unjudged);

        var byOutcome = Enum.GetValues<TargetOutcome>()
            .ToDictionary(o => o.ToString(), o => results.Count(r => r.Outcome == o), StringComparer.Ordinal);

        Assert.Equal(targets.Count, byOutcome.Values.Sum());

        foreach (var entry in byOutcome.Where(e => e.Value > 0).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            _output.WriteLine($"  {entry.Key} = {entry.Value}");
        }

        _output.WriteLine($"provider dispatches: {dispatches}");
        _output.WriteLine($"observations after: {after.Observations:N0} (+{after.Observations - before.Observations:N0})");
        _output.WriteLine($"elapsed: {started.Elapsed.TotalSeconds:N1}s");

        // ---- what must hold, whatever the provider returned ---------------------------------------
        //
        // Reference data is untouched by a financial-evidence ingestion. A run that created a
        // company or a security would be writing outside the sealed family this stage authorises.
        Assert.Equal(before.Companies, after.Companies);
        Assert.Equal(before.Securities, after.Securities);
        Assert.Equal(before.CorporateActions, after.CorporateActions);
        Assert.Equal(before.Determinations, after.Determinations);
        Assert.Equal(before.Opportunities, after.Opportunities);

        // Point-in-time, asserted against what was actually stored rather than against a fixture.
        var violations = await OrderingViolationsAsync(root);

        Assert.Equal(0, violations.PublishedBeforePeriod);
        Assert.Equal(0, violations.PublishedAfterRetrieval);

        WriteReceipt(database, targetClass, mode, targets, byOutcome, dispatches, before, after, started.Elapsed);
    }

    // ---- one target --------------------------------------------------------------------------------

    private static async Task<(TargetOutcome Outcome, int Observations, string Detail, bool Dispatched)>
        AcquireAsync(IServiceProvider services, string cik)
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

        // Both halves. A ledger-only check would skip a company whose run succeeded while storing
        // nothing, and report the gap as coverage; a facts-only check would refetch a company whose
        // facts exist, which is the provider request this stage is trying not to make.
        if (alreadyHeld > 0 && await runs.HasCompletedAsync(request.Fingerprint()))
        {
            return (TargetOutcome.AlreadySatisfied, alreadyHeld, "facts held and run recorded", false);
        }

        AcquisitionResult result;

        try
        {
            result = await services.GetRequiredService<IDataAcquisition>().AcquireAsync(request);
        }
        catch (ProviderTransportException transport)
        {
            return (Classify(transport), 0, transport.Message, true);
        }

        if (!result.WasFetched)
        {
            var rule = result.Run.RefusalRuleId ?? "no rule recorded";
            var reason = result.Run.Reason ?? "no reason recorded";

            return (TargetOutcome.RefusedByGateway, 0, $"{rule} - {reason}", false);
        }

        if (result.Run.Outcome == IngestionOutcome.Failed)
        {
            return (
                TargetOutcome.ProviderPermanentFailure,
                0,
                result.Run.Reason ?? "no reason recorded",
                true);
        }

        var landed = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == CompanySubjectKind && o.Subject.Identifier == cik)
            .Where(o => EF.Functions.Like(o.Attribute, FinancialFigures.Prefix + "%"))
            .CountAsync();

        if (landed == 0)
        {
            // The document arrived and parsed, and it carried no line item this platform reads.
            // A real outcome about that filer, and not the same thing as never having asked.
            return (
                TargetOutcome.ParsedNoUsableFinancialFacts,
                0,
                $"{result.Run.Outcome}, no financials.* produced",
                true);
        }

        return (
            TargetOutcome.AcquiredAndParsed,
            landed,
            $"{result.Run.Outcome}, {result.ObservationsRecorded} recorded this run",
            true);
    }

    /// <summary>
    /// Which kind of provider failure this was.
    /// </summary>
    /// <remarks>
    /// A 404 is a statement about the filer - the SEC has no XBRL facts under that CIK - and a 503
    /// is a statement about the service. Collapsing them would turn an evidence finding into an
    /// operational one, and the coverage audit would attribute a real gap to a flaky network.
    /// </remarks>
    private static TargetOutcome Classify(ProviderTransportException transport) =>
        transport.Message.Contains("[status:404]", StringComparison.Ordinal)
            ? TargetOutcome.ProviderNotFound
            : transport.Message.Contains("[status:5", StringComparison.Ordinal)
                ? TargetOutcome.ProviderTransientFailure
                : TargetOutcome.ProviderPermanentFailure;

    // ---- setup and measurement -----------------------------------------------------------------------

    private static async Task RegisterAndActivateAsync(IServiceProvider root)
    {
        using var scope = root.CreateScope();

        await scope.ServiceProvider.GetRequiredService<RegisterKnownSourcesHandler>().HandleAsync();

        await scope.ServiceProvider.GetRequiredService<ActivateSourceHandler>()
            .HandleAsync(SecEdgarProvider.Id);
    }

    private sealed record Census(
        long Observations, long Companies, long Securities,
        long CorporateActions, long Determinations, long Opportunities);

    private static async Task<Census> CensusAsync(IServiceProvider root)
    {
        using var scope = root.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return new Census(
            await context.Observations.AsNoTracking().LongCountAsync(),
            await context.Companies.AsNoTracking().LongCountAsync(),
            await context.Securities.AsNoTracking().LongCountAsync(),
            await context.CorporateActions.AsNoTracking().LongCountAsync(),
            await context.Determinations.AsNoTracking().LongCountAsync(),
            await context.Opportunities.AsNoTracking().LongCountAsync());
    }

    /// <summary>
    /// How many stored financial observations break the three-timestamp ordering.
    /// </summary>
    /// <remarks>
    /// Measured over everything, not only what this run wrote. A publication instant before the
    /// period it describes, or after the retrieval that fetched it, is the signature of a
    /// fabricated timestamp - and the whole point of this stage is that none was fabricated.
    /// </remarks>
    private static async Task<(int PublishedBeforePeriod, int PublishedAfterRetrieval)>
        OrderingViolationsAsync(IServiceProvider root)
    {
        using var scope = root.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var financials = context.Observations
            .AsNoTracking()
            .Where(o => EF.Functions.Like(o.Attribute, FinancialFigures.Prefix + "%"));

        return (
            await financials.CountAsync(o => o.Provenance.PublishedAtUtc < o.Provenance.AsOfUtc),
            await financials.CountAsync(o => o.Provenance.RetrievedAtUtc < o.Provenance.PublishedAtUtc));
    }

    private static List<string> ReadManifestTargets()
    {
        var path = Environment.GetEnvironmentVariable(ManifestVariable);

        Assert.False(
            string.IsNullOrWhiteSpace(path),
            $"{ManifestVariable} must name the sealed target manifest. This run does not choose its "
            + "own targets: an unsealed target list is how a run acquires something nobody authorised.");

        using var manifest = JsonDocument.Parse(File.ReadAllText(path!));

        return manifest.RootElement
            .GetProperty("Targets")
            .EnumerateArray()
            .Select(target => target.GetString()!)
            .ToList();
    }

    private void WriteReceipt(
        string database,
        Int1cTargetClass targetClass,
        string mode,
        List<string> targets,
        Dictionary<string, int> byOutcome,
        int dispatches,
        Census before,
        Census after,
        TimeSpan elapsed)
    {
        var destination = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        File.WriteAllText(destination, JsonSerializer.Serialize(
            new
            {
                Schema = "int1c-acquisition-receipt@1",
                Database = database,
                TargetClass = targetClass.ToString(),
                Mode = mode,
                Targets = targets.Count,
                ProviderDispatches = dispatches,
                ByOutcome = byOutcome.OrderBy(e => e.Key, StringComparer.Ordinal)
                    .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal),
                ObservationsBefore = before.Observations,
                ObservationsAfter = after.Observations,
                ObservationsAdded = after.Observations - before.Observations,
                CompaniesUnchanged = before.Companies == after.Companies,
                SecuritiesUnchanged = before.Securities == after.Securities,
                CorporateActionsUnchanged = before.CorporateActions == after.CorporateActions,
                ElapsedSeconds = Math.Round(elapsed.TotalSeconds, 1),
            },
            Format));

        _output.WriteLine($"receipt: {destination}");
    }
}
