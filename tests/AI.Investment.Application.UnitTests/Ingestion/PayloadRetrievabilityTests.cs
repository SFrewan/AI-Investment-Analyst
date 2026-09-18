using System.Runtime.CompilerServices;
using System.Text;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Application.UnitTests.Fakes;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Application.UnitTests.Ingestion;

/// <summary>
/// A run may not say <c>Succeeded</c> about evidence it cannot produce again.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the INT-1C′ defect, pinned.</strong> That stage's 24-target SEC acquisition
/// recorded 24 <c>Succeeded</c> runs, 24 <c>normalization.payload-missing@1</c> quarantines and
/// zero observations. <see cref="IRawResponseArchive.StoreAsync"/> returns the content hash of the
/// bytes it was handed whether or not the object ended up anywhere the reader will look, so
/// "stored" and "retrievable" were two different facts and the gateway only checked the first.
/// </para>
/// <para>
/// Scaled to 363 companies that is a completed backfill holding nothing - a report of coverage the
/// platform does not have. The fix is one read-back at the one seam every acquisition passes
/// through, and these tests are what stop it being optimised away.
/// </para>
/// </remarks>
public sealed class PayloadRetrievabilityTests
{
    private static readonly DateTime Now = new(2026, 9, 19, 12, 0, 0, DateTimeKind.Utc);

    private static readonly SourceId Source = SourceId.Create("sec-edgar");

    /// <summary>
    /// An archive that accepts bytes, reports their hash, and keeps nothing.
    /// </summary>
    /// <remarks>
    /// Not a contrived double. This is precisely what the real archive did in INT-1C′ when its
    /// write root and its read root had been configured apart: every call returned the correct
    /// hash, and every subsequent read found nothing.
    /// </remarks>
    private sealed class WriteOnlyArchive : IRawResponseArchive
    {
        public int StoreCount { get; private set; }

        public int RetrieveCount { get; private set; }

        public Task<ContentHash> StoreAsync(
            SourceId sourceId,
            ReadOnlyMemory<byte> payload,
            string mediaType,
            DateTime retrievedAtUtc,
            CancellationToken cancellationToken = default)
        {
            StoreCount++;

            return Task.FromResult(ContentHash.Compute(payload.Span));
        }

        public Task<byte[]?> RetrieveAsync(ContentHash hash, CancellationToken cancellationToken = default)
        {
            RetrieveCount++;

            return Task.FromResult<byte[]?>(null);
        }

        public Task<bool> ExistsAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<ArchivedPayload?> DescribeAsync(
            ContentHash hash,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ArchivedPayload?>(null);

        public async IAsyncEnumerable<ContentHash> EnumerateAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);

            yield break;
        }

        public Task DeleteAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    /// <summary>
    /// An archive that keeps something, but not what it was given.
    /// </summary>
    /// <remarks>
    /// The subtler half. An existence probe passes here and the evidence is still wrong, which is
    /// why the gateway rehashes what comes back instead of asking whether a path exists.
    /// </remarks>
    private sealed class CorruptingArchive : IRawResponseArchive
    {
        public Task<ContentHash> StoreAsync(
            SourceId sourceId,
            ReadOnlyMemory<byte> payload,
            string mediaType,
            DateTime retrievedAtUtc,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ContentHash.Compute(payload.Span));

        public Task<byte[]?> RetrieveAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>([0x00, 0x01, 0x02]);

        public Task<bool> ExistsAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<ArchivedPayload?> DescribeAsync(
            ContentHash hash,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ArchivedPayload?>(null);

        public async IAsyncEnumerable<ContentHash> EnumerateAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);

            yield break;
        }

        public Task DeleteAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private static IngestionRequest Request() => IngestionRequest.Create(
        Source,
        DataCategory.FinancialStatements,
        Region.UnitedStates,
        IngestionSubject.Create("Company", "0000320193"),
        CorrelationId.Create("payload-retrievability"),
        Now);

    /// <summary>
    /// A gateway wired to a stated archive and otherwise to the ordinary doubles.
    /// </summary>
    /// <remarks>
    /// Everything except the archive is admitting: the source is registered and active, the
    /// connector is capable, the rate limiter has room, the policy engine executes. That is
    /// deliberate - each test below must fail for the archive's reason and no other, and a harness
    /// that could refuse for four unrelated reasons would not prove which one fired.
    /// </remarks>
    private static IngestionGateway Gateway(IRawResponseArchive archive)
    {
        var source = DataSource.Register(
            Source,
            "SEC EDGAR",
            SourceType.RegulatoryAuthority,
            SourceAuthority.Primary,
            Region.UnitedStates,
            [DataCategory.FinancialStatements],
            UpdateCadence.EventDriven,
            LicensingTerms.OpenData(),
            VerificationPolicy.Authoritative,
            Now);

        source.Activate(Now);

        var registry = new InMemorySourceRegistry();

        registry.Add(source);

        var catalogue = new StubProviderCatalogue();

        catalogue.Add(new FakeDataProvider(
            Source,
            ProviderCapabilities.Create(
                [DataCategory.FinancialStatements],
                [Region.UnitedStates],
                ["Company"],
                supportsWindow: false,
                null,
                null),
            [ProviderResponse.Create(
                Encoding.UTF8.GetBytes("""{"cik":320193,"facts":{}}"""),
                "application/json",
                Now)]));

        return new IngestionGateway(
            registry,
            catalogue,
            new StubRateLimiter(allow: true),
            archive,
            new RecordingRunStore(),
            new StubActionGateway(ActionOutcomeStatus.Executed),
            new FixedClock(Now));
    }

    // ---- the invariant -----------------------------------------------------------------------

    /// <summary>An archive that keeps nothing produces a failed run, not a successful one.</summary>
    [Fact]
    public async Task A_payload_that_cannot_be_read_back_fails_the_run()
    {
        var archive = new WriteOnlyArchive();
        var run = await Gateway(archive).IngestAsync(Request());

        Assert.Equal(IngestionOutcome.Failed, run.Outcome);
        Assert.NotEqual(IngestionOutcome.Succeeded, run.Outcome);

        Assert.Contains(IngestionGateway.PayloadRetrievableRule, run.Reason!, StringComparison.Ordinal);
        Assert.Contains("could not be read back", run.Reason!, StringComparison.Ordinal);

        // It was stored and it was checked. Both halves matter: a gateway that skipped the read
        // would pass this test by never having tried.
        Assert.Equal(1, archive.StoreCount);
        Assert.Equal(1, archive.RetrieveCount);
    }

    /// <summary>Bytes that come back different are not the payload either.</summary>
    [Fact]
    public async Task A_payload_that_reads_back_with_different_content_fails_the_run()
    {
        var run = await Gateway(new CorruptingArchive()).IngestAsync(Request());

        Assert.Equal(IngestionOutcome.Failed, run.Outcome);
        Assert.Contains(IngestionGateway.PayloadRetrievableRule, run.Reason!, StringComparison.Ordinal);
    }

    /// <summary>
    /// A failed run records no artifact, so nothing downstream normalises from it.
    /// </summary>
    /// <remarks>
    /// The second half of the INT-1C′ defect. <c>DataAcquisitionService</c> attempts normalisation
    /// when a run carries artifacts, and a run that recorded a hash it cannot produce sent the
    /// normaliser looking for a payload that was not there - which is what raised 24
    /// <c>normalization.payload-missing@1</c> quarantines beside 24 successes.
    /// </remarks>
    [Fact]
    public async Task A_failed_retrieval_records_no_artifact_to_normalise()
    {
        var run = await Gateway(new WriteOnlyArchive()).IngestAsync(Request());

        Assert.Empty(run.Artifacts);
    }

    /// <summary>The ordinary path is untouched: a real archive round-trips and succeeds.</summary>
    /// <remarks>
    /// The control. A gate that refused everything would also pass the tests above, and this is
    /// what distinguishes a correctness fix from a blanket refusal.
    /// </remarks>
    [Fact]
    public async Task An_archive_that_keeps_what_it_was_given_still_succeeds()
    {
        var archive = new RecordingArchive();

        var run = await Gateway(archive).IngestAsync(Request());

        Assert.Equal(IngestionOutcome.Succeeded, run.Outcome);
        Assert.Single(run.Artifacts);
        Assert.Single(archive.Hashes);
    }
}
