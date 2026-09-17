using System.Text;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Auditing;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Options;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// The F7 landing stack against the dedicated test database: the real policy engine, gateway, stores and parser.
/// </summary>
/// <remarks>
/// The archive is a fresh temporary directory unless a root is given, so synthetic documents never touch the
/// repository's archive. The policy context mirrors the development configuration for data ingestion - enabled,
/// auto-executing up to <see cref="RiskTier.Low"/> - rather than permitting everything, so the capability seam is
/// exercised as it is configured.
/// </remarks>
internal sealed class FilingLandingHarness : IAsyncDisposable
{
    internal static readonly DateTime Now = new(2026, 9, 13, 12, 0, 0, DateTimeKind.Utc);

    private readonly string? _temporaryRoot;

    private FilingLandingHarness(
        PostgresFixture fixture,
        PolicyContext policy,
        string? archiveRoot,
        Func<IFilingEvidenceLandingStore, IFilingEvidenceLandingStore>? decorateStore,
        Func<IFilingDocumentEvidenceReader, IFilingDocumentEvidenceReader>? decorateReader)
    {
        Authorization = new ScopedWriteAuthorization();
        Context = fixture.CreateContext(Authorization);

        if (archiveRoot is null)
        {
            _temporaryRoot = Path.Combine(Path.GetTempPath(), "aiinv-f7-archive-" + Guid.NewGuid().ToString("N"));
            archiveRoot = _temporaryRoot;
        }

        Archive = new FileSystemRawResponseArchive(Options.Create(new RawArchiveOptions
        {
            RootPath = archiveRoot,

            // A per-test temporary directory. Declared synthetic so the durable-root guard permits
            // it: nothing this harness writes is evidence, and it must never reach the real archive.
            SyntheticFixtureArchive = true,
        }));
        Store = new EfFilingEvidenceLandingStore(Context);
        Quarantine = new EfQuarantineStore(Context);

        var clock = new FixedClock(Now);

        Gateway = new ActionGateway(
            new PolicyEngine(),
            new FixedPolicyContextProvider(policy),
            new EfAuditSink(Context),
            new EfIdempotencyStore(Context),
            new EfActionExecutionStore(Context),
            Authorization,
            clock);

        IFilingDocumentEvidenceReader reader = new SecFilingDocumentEvidenceReader();

        Landing = new FilingDocumentLanding(
            Archive,
            decorateReader is null ? reader : decorateReader(reader),
            new CompanyRepository(Context),
            decorateStore is null ? Store : decorateStore(Store),
            Quarantine,
            Gateway,
            clock);
    }

    internal AppDbContext Context { get; }

    internal ScopedWriteAuthorization Authorization { get; }

    internal FileSystemRawResponseArchive Archive { get; }

    internal EfFilingEvidenceLandingStore Store { get; }

    internal EfQuarantineStore Quarantine { get; }

    internal ActionGateway Gateway { get; }

    internal FilingDocumentLanding Landing { get; }

    internal static PolicyContext DevelopmentPolicy(bool dataIngestionEnabled = true, KillSwitchState killSwitch = KillSwitchState.Disengaged) =>
        PolicyContext.Create(
            "Integration",
            killSwitch,
            [CapabilityPolicy.Create(Capability.DataIngestion, dataIngestionEnabled, RiskTier.Low)]);

    internal static FilingLandingHarness Create(
        PostgresFixture fixture,
        PolicyContext? policy = null,
        string? archiveRoot = null,
        Func<IFilingEvidenceLandingStore, IFilingEvidenceLandingStore>? decorateStore = null,
        Func<IFilingDocumentEvidenceReader, IFilingDocumentEvidenceReader>? decorateReader = null) =>
        new(fixture, policy ?? DevelopmentPolicy(), archiveRoot, decorateStore, decorateReader);

    internal Task<ContentHash> StoreAsync(string html) =>
        Archive.StoreAsync(SourceId.Create(FilingDocumentEvidence.SourceIdValue), Encoding.UTF8.GetBytes(html), "text/html", Now.AddDays(-1));

    internal Task<FilingLandingOutcome> LandAsync(FilingPointer filing, ContentHash hash, params KnowableBreach[] breaches) =>
        Landing.LandAsync(filing, hash, breaches, CorrelationId.New());

    public async ValueTask DisposeAsync()
    {
        await Context.DisposeAsync().ConfigureAwait(false);

        if (_temporaryRoot is not null && Directory.Exists(_temporaryRoot))
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
    }

    /// <summary>
    /// Reports two held securities for every company without creating any: exercises binding against held securities
    /// while the tests database stays free of security records.
    /// </summary>
    internal sealed class SecuritiesHeldStore(IFilingEvidenceLandingStore inner) : IFilingEvidenceLandingStore
    {
        internal static readonly IReadOnlyList<SecurityId> Held =
        [
            SecurityId.Create(Guid.Parse("f8000000-0000-0000-0000-000000000001")),
            SecurityId.Create(Guid.Parse("f8000000-0000-0000-0000-000000000002")),
        ];

        public Task<IReadOnlyList<Determination>> SealsStatingAsync(string ruleId, IReadOnlyList<string> lines, CancellationToken cancellationToken = default) =>
            inner.SealsStatingAsync(ruleId, lines, cancellationToken);

        public Task<IReadOnlyList<Determination>> WithInputsHashesAsync(IReadOnlyCollection<string> inputsHashes, CancellationToken cancellationToken = default) =>
            inner.WithInputsHashesAsync(inputsHashes, cancellationToken);

        public Task<IReadOnlyList<Observation>> ObservationsOfAsync(IngestionSubject subject, CancellationToken cancellationToken = default) =>
            inner.ObservationsOfAsync(subject, cancellationToken);

        public Task<IReadOnlyList<SecurityId>> SecuritiesOfAsync(CompanyId companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Held);

        public Task RecordAsync(IReadOnlyList<Determination> seals, IReadOnlyList<Observation> observations, CancellationToken cancellationToken = default) =>
            inner.RecordAsync(seals, observations, cancellationToken);
    }

    private sealed class FixedClock : IClock
    {
        internal FixedClock(DateTime now) => UtcNow = now;

        public DateTime UtcNow { get; }
    }

    private sealed class FixedPolicyContextProvider : IPolicyContextProvider
    {
        private readonly PolicyContext _context;

        internal FixedPolicyContextProvider(PolicyContext context) => _context = context;

        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(_context);
    }
}
