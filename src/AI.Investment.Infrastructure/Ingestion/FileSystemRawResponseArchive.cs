using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Configuration;
using Microsoft.Extensions.Options;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>
/// A content-addressed archive of provider responses on the local filesystem.
/// </summary>
/// <remarks>
/// <para>
/// The bytes are named by their own SHA-256, which gives three properties for free. Writes are
/// idempotent, so a daily poll of an unchanged document costs one file rather than one per day.
/// Tampering is detectable, because altered bytes no longer answer to the name a claim recorded.
/// And replay is exact: an analysis that recorded a hash can be re-run against the same bytes it
/// originally read, which is what the phase's exit criterion asks for.
/// </para>
/// <para>
/// <strong>Writes are atomic.</strong> Content is written to a temporary file and then moved into
/// place. A process killed mid-write leaves a temporary file, not a truncated payload sitting under
/// a hash that no longer describes it - which would be worse than losing the payload, because it
/// would be silently wrong.
/// </para>
/// <para>
/// Files are fanned out two levels by hash prefix. A single flat directory holding hundreds of
/// thousands of entries is slow to enumerate on most filesystems and unpleasant on all of them.
/// </para>
/// <para>
/// A sidecar records the media type, the source and the retrieval time. It is metadata about the
/// fetch, kept beside the payload rather than inside it, so the archived bytes stay exactly what
/// the provider returned. <strong>No request detail is written</strong> - no URL, no headers, no
/// query string - because those can carry an API key and this store is long-lived and read during
/// investigations.
/// </para>
/// </remarks>
public sealed class FileSystemRawResponseArchive : IRawResponseArchive
{
    private const string PayloadExtension = ".bin";
    private const string MetadataExtension = ".json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    private readonly string _rootPath;
    private readonly ExternalRawEvidenceStore? _external;
    private readonly RawEvidenceStorageClass _defaultStorageClass;

    /// <summary>
    /// Resolves the root and refuses it if it cannot hold evidence durably.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The check happens here, before anything is fetched.</strong> DOM-3C's loss was not a
    /// write that failed - every write succeeded - it was writes that succeeded into a directory a
    /// rebuild removes. Nothing downstream can detect that, because the bytes are present for as
    /// long as anyone looks. The only place it is detectable is the moment the root is chosen.
    /// </para>
    /// <para>
    /// A deliberately disposable archive stays legal, and says so:
    /// <see cref="RawArchiveOptions.SyntheticFixtureArchive"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="VolatileEvidenceRootException">The root is disposable and was not declared so.</exception>
    public FileSystemRawResponseArchive(IOptions<RawArchiveOptions> options)
        : this(options, external: null, evidence: null)
    {
    }

    /// <summary>
    /// The composed form: the tracked archive, plus the external store new evidence defaults to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>DOM-3F routes writes; it moves nothing.</strong> The 118 objects already committed
    /// keep the addresses they have and are still read from here. What changes is where the next
    /// object goes: bulk provider responses default to
    /// <see cref="RawEvidenceStorageClass.ExternalDurable"/>, because DOM-3E measured what the
    /// alternative costs - 19 SEC documents, 78 MB, and 401 more still missing.
    /// </para>
    /// <para>
    /// <strong>A synthetic fixture is never routed.</strong> Its whole purpose is a throwaway
    /// directory of its own, and sending its bytes to the operator's evidence store would be the
    /// exact mistake <c>TestArchiveRoot</c> exists to prevent, in the other direction.
    /// </para>
    /// </remarks>
    public FileSystemRawResponseArchive(
        IOptions<RawArchiveOptions> options,
        ExternalRawEvidenceStore? external,
        IOptions<RawEvidenceOptions>? evidence)
    {
        ArgumentNullException.ThrowIfNull(options);

        _rootPath = RawArchiveRoot.Resolve(options.Value.RootPath);
        IsSyntheticFixtureArchive = options.Value.SyntheticFixtureArchive;
        _external = external;

        _defaultStorageClass = IsSyntheticFixtureArchive || evidence is null
            ? RawEvidenceStorageClass.TrackedRepository
            : evidence.Value.DefaultStorageClass;

        if (!IsSyntheticFixtureArchive && DurableEvidenceRoot.Refuse(_rootPath) is { } refusal)
        {
            throw new VolatileEvidenceRootException(
                $"The raw evidence archive was pointed at '{options.Value.RootPath}', which resolves to a directory "
                + $"that cannot hold evidence durably: {refusal}. Raw provider bytes are the only copy of what a "
                + "source actually returned, and writing them somewhere a build removes is how DOM-3C lost roughly "
                + "1,580 archived documents. Configure a durable root such as "
                + $"'{DurableEvidenceRoot.RepositoryRelativePath}', or set "
                + $"'{DurableEvidenceRoot.SyntheticFixtureKey}' to true if this archive really is a throwaway "
                + "fixture whose contents are not evidence.");
        }
    }

    /// <summary>Whether this archive was declared a throwaway fixture rather than evidence.</summary>
    /// <remarks>
    /// Exposed so a caller, a diagnostic or a test can tell the two apart without re-deriving the
    /// answer from the path. Nothing in this class behaves differently because of it except the
    /// root check: a fixture's bytes are verified exactly as carefully as evidence, because a
    /// fixture that silently corrupts is a test that lies.
    /// </remarks>
    public bool IsSyntheticFixtureArchive { get; }

    /// <summary>
    /// Exactly where this archive will put the next authoritative payload.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Resolved from the same fields the write path uses, so it cannot describe a
    /// different store from the one it writes to.</strong> That is the whole point: INT-1C′ ran a
    /// storage preflight that verified one store while this class wrote through another, and
    /// nothing in the system was able to notice because neither side could state its destination
    /// in comparable terms.
    /// </para>
    /// <para>
    /// The root reported is the effective one for the class in force - the external store's root
    /// when writes are routed externally, this archive's own root otherwise - because the
    /// configured value and the directory bytes land in are not always the same thing.
    /// </para>
    /// </remarks>
    public EffectiveStorageDescriptor Describe()
    {
        var external = _defaultStorageClass == RawEvidenceStorageClass.ExternalDurable;

        // A misconfigured external store has no root to report. Describing it as empty rather than
        // throwing keeps this usable by the gate, which is precisely the caller that needs to
        // refuse rather than crash.
        var root = external
            ? _external is { IsConfigured: true } ? _external.Root() : string.Empty
            : _rootPath;

        return new EffectiveStorageDescriptor(
            _defaultStorageClass,
            root,
            IsSyntheticFixtureArchive,
            IsContentAddressed: true);
    }

    /// <summary>
    /// Stores bytes durably and does not return until they are on disk and verified.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Persist, verify, then return - in that order.</strong> The caller's next step is
    /// normalisation, which produces database facts that outlive this process. If the bytes are not
    /// really there, those facts become claims about evidence nobody holds, which is precisely the
    /// state 43 <c>quarantined_payloads</c> rows are in today. So the write is read back and hashed
    /// before the address is handed out, and a failure throws rather than returning a hash.
    /// </para>
    /// <para>
    /// <strong>An existing object is verified, not assumed.</strong> The previous form returned
    /// early on <see cref="File.Exists(string)"/> alone. Content addressing makes that sound - equal
    /// names mean equal bytes - but only while nothing has damaged the file, and an archive whose
    /// whole value is that it can be trusted years later should check rather than reason. A file
    /// present under the right name with the wrong bytes is corruption, and it is reported as such
    /// instead of being silently reused.
    /// </para>
    /// </remarks>
    /// <exception cref="RawEvidencePersistenceException">The bytes are not durably and verifiably stored.</exception>
    public async Task<ContentHash> StoreAsync(
        SourceId sourceId,
        ReadOnlyMemory<byte> payload,
        string mediaType,
        DateTime retrievedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);

        var hash = ContentHash.Compute(payload.Span);

        if (_defaultStorageClass == RawEvidenceStorageClass.ExternalDurable)
        {
            // Bulk provider bytes go outside the repository, and if they cannot they are not written
            // anywhere else instead. The store raises RawEvidenceStoreUnavailableException, which the
            // caller is meant to hit during preflight rather than after spending a request.
            if (_external is null)
            {
                throw new RawEvidenceStoreUnavailableException(
                    "New raw evidence defaults to external durable storage and no external store is composed. "
                    + "Nothing is written to the repository archive instead: a silent fallback is how bulk payloads "
                    + "end up committed, and how they once ended up in build output.");
            }

            var written = await _external
                .WriteAsync(payload, sourceId.Value, mediaType, cancellationToken)
                .ConfigureAwait(false);

            // The receipt, beside the object. Without it an external payload can be retrieved and
            // never described, and NormalizationPipeline asks for the description first - so every
            // externally stored document was quarantined as payload-missing and produced no
            // observations at all, while its run recorded Succeeded. That is how INT-1C′ obtained
            // 24 SEC documents and derived nothing from any of them.
            //
            // The same ArchivedResponseMetadata shape the tracked archive writes, so there is one
            // metadata format rather than two, and so a document moved between storage classes is
            // described identically. Content identity stays the hash; this is operational metadata
            // about where and when, and it is deliberately not part of any semantic digest.
            await WriteAtomicAsync(
                    ExternalMetadataPath(written.Address),
                    JsonSerializer.SerializeToUtf8Bytes(
                        new ArchivedResponseMetadata(
                            sourceId.Value,
                            mediaType,
                            retrievedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                            payload.Length),
                        JsonOptions),
                    cancellationToken)
                .ConfigureAwait(false);

            return hash;
        }

        var payloadPath = PathFor(hash, PayloadExtension);

        if (File.Exists(payloadPath))
        {
            await VerifyAsync(payloadPath, hash, cancellationToken).ConfigureAwait(false);

            return hash;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(payloadPath)!);

        await WriteAtomicAsync(payloadPath, payload, cancellationToken).ConfigureAwait(false);
        await VerifyAsync(payloadPath, hash, cancellationToken).ConfigureAwait(false);

        var metadata = JsonSerializer.SerializeToUtf8Bytes(
            new ArchivedResponseMetadata(
                sourceId.Value,
                mediaType,
                retrievedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                payload.Length),
            JsonOptions);

        await WriteAtomicAsync(PathFor(hash, MetadataExtension), metadata, cancellationToken)
            .ConfigureAwait(false);

        return hash;
    }

    /// <summary>Reads the stored payload back and checks it still answers to its own address.</summary>
    private static async Task VerifyAsync(string path, ContentHash expected, CancellationToken cancellationToken)
    {
        byte[] stored;

        try
        {
            stored = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            throw new RawEvidencePersistenceException(
                $"The archived payload {expected.Value} could not be read back after being written, so it is not "
                + "known to be durably stored and nothing may be derived from it.",
                exception);
        }

        var actual = ContentHash.Compute(stored);

        if (actual.Value != expected.Value)
        {
            throw new RawEvidencePersistenceException(
                $"The archived payload at the address {expected.Value} hashes to {actual.Value}. A content-addressed "
                + "object whose bytes do not match its own name is corrupt; it is not overwritten and it is not "
                + "reused, because either the stored bytes or the incoming bytes are wrong and this cannot tell "
                + "which.");
        }
    }

    public async Task<byte[]?> RetrieveAsync(
        ContentHash hash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hash);

        var path = PathFor(hash, PayloadExtension);

        if (File.Exists(path))
        {
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }

        // Then the external store, if one is composed and configured. One address abstraction, two
        // storage classes: a caller asking for a hash does not need to know which answered.
        if (_external is { IsConfigured: true })
        {
            var address = RawEvidenceAddress.External(hash);

            if (_external.Exists(address))
            {
                return await _external.ReadAsync(address, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    public Task<bool> ExistsAsync(ContentHash hash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hash);

        if (File.Exists(PathFor(hash, PayloadExtension)))
        {
            return Task.FromResult(true);
        }

        return Task.FromResult(_external is { IsConfigured: true } && _external.Exists(RawEvidenceAddress.External(hash)));
    }

    public async Task<ArchivedPayload?> DescribeAsync(
        ContentHash hash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hash);

        var metadataPath = PathFor(hash, MetadataExtension);

        if (!File.Exists(metadataPath) || !File.Exists(PathFor(hash, PayloadExtension)))
        {
            // Not in the tracked archive. It may still be in the external store, and describing
            // only one of the two storage classes is what made externally stored evidence
            // unusable: RetrieveAsync and ExistsAsync both consult the external store, this did
            // not, and NormalizationPipeline describes before it retrieves.
            return await DescribeExternalAsync(hash, cancellationToken).ConfigureAwait(false);
        }

        var bytes = await File.ReadAllBytesAsync(metadataPath, cancellationToken).ConfigureAwait(false);
        var metadata = JsonSerializer.Deserialize<ArchivedResponseMetadata>(bytes, JsonOptions);

        if (metadata is null)
        {
            return null;
        }

        return new ArchivedPayload(
            SourceId.Create(metadata.SourceId),
            metadata.MediaType,
            DateTime.Parse(
                metadata.RetrievedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            metadata.ByteLength);
    }

    /// <summary>
    /// Walks the fan-out directories and yields every payload held.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Yields as it walks rather than collecting first, so a sweep's memory does not grow with the
    /// archive. A missing root is an empty archive, not an error: nothing has been fetched yet.
    /// </para>
    /// <para>
    /// A file whose name is not a content hash is skipped rather than thrown on. Temporary files
    /// from an interrupted write live in these directories by design, and a sweep that died on one
    /// would be stopped by exactly the debris it exists to tolerate.
    /// </para>
    /// </remarks>
    public async IAsyncEnumerable<ContentHash> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The filesystem walk below is synchronous, and without this the whole directory tree
        // would be traversed on the caller's thread before the first hash came back. Yielding once
        // makes the enumeration genuinely asynchronous, which is what the signature promises.
        await Task.Yield();

        if (!Directory.Exists(_rootPath))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(
                     _rootPath,
                     "*" + PayloadExtension,
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = Path.GetFileNameWithoutExtension(path);

            if (!ContentHash.TryCreate(name, out var hash))
            {
                continue;
            }

            yield return hash;
        }
    }

    /// <summary>
    /// Permanently removes a payload and its sidecar.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called only by retention enforcement, and only after the Action/Policy seam has authorised
    /// the deletion. Nothing else in this system removes archived evidence.
    /// </para>
    /// <para>
    /// The payload goes first and the sidecar second. If the process dies between them, what
    /// remains is a sidecar describing bytes that are gone - which the next pass treats as "not
    /// archived" and cleans up - rather than bytes with nothing describing where they came from.
    /// </para>
    /// <para>
    /// Deleting what is not there is not an error, so a retry after a partial failure converges.
    /// </para>
    /// </remarks>
    public Task DeleteAsync(ContentHash hash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hash);

        var payloadPath = PathFor(hash, PayloadExtension);

        if (File.Exists(payloadPath))
        {
            File.Delete(payloadPath);
        }

        var metadataPath = PathFor(hash, MetadataExtension);

        if (File.Exists(metadataPath))
        {
            File.Delete(metadataPath);
        }

        return Task.CompletedTask;
    }

    /// <summary>Where an external object's receipt sits: beside the object, same name.</summary>
    /// <remarks>
    /// Derived from the address rather than rebuilt, so the receipt cannot drift away from the
    /// object it describes. The external store owns the layout; this only changes the extension.
    /// </remarks>
    private string ExternalMetadataPath(RawEvidenceAddress address) =>
        Path.ChangeExtension(address.ResolveAgainst(_external!.Root()), MetadataExtension);

    /// <summary>
    /// Describes an object held in the external store, or null when it is not there.
    /// </summary>
    /// <remarks>
    /// Both halves must be present. An object with no receipt cannot say when it was retrieved,
    /// and the retrieval instant is what every resulting observation's provenance is built from -
    /// so describing it from a default would be inventing a timestamp, which is the one thing the
    /// evidence model must never do.
    /// </remarks>
    private async Task<ArchivedPayload?> DescribeExternalAsync(
        ContentHash hash,
        CancellationToken cancellationToken)
    {
        if (_external is not { IsConfigured: true })
        {
            return null;
        }

        var address = RawEvidenceAddress.External(hash);

        if (!_external.Exists(address))
        {
            return null;
        }

        var receiptPath = ExternalMetadataPath(address);

        if (!File.Exists(receiptPath))
        {
            return null;
        }

        var metadata = JsonSerializer.Deserialize<ArchivedResponseMetadata>(
            await File.ReadAllBytesAsync(receiptPath, cancellationToken).ConfigureAwait(false),
            JsonOptions);

        if (metadata is null)
        {
            return null;
        }

        return new ArchivedPayload(
            SourceId.Create(metadata.SourceId),
            metadata.MediaType,
            DateTime.Parse(
                metadata.RetrievedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            metadata.ByteLength);
    }

    private string PathFor(ContentHash hash, string extension) =>
        Path.Combine(
            _rootPath,
            hash.Value[..2],
            hash.Value[2..4],
            hash.Value + extension);

    private static async Task WriteAtomicAsync(
        string destination,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("n");

        try
        {
            await using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);

                // flushToDisk, not just FlushAsync. FlushAsync hands the bytes to the operating
                // system, which is enough for another process to read them and not enough to
                // survive the machine losing power a moment later. Evidence is worth the fsync.
                stream.Flush(flushToDisk: true);
            }

            // overwrite: false - two callers racing on the same content would otherwise each
            // replace the other's identical file for no reason.
            File.Move(temporary, destination, overwrite: false);
        }
        catch (IOException) when (File.Exists(destination))
        {
            // Another caller won the race and wrote the same bytes under the same address. There
            // is nothing to reconcile: content addressing means both wrote the same thing.
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private sealed record ArchivedResponseMetadata(
        string SourceId,
        string MediaType,
        string RetrievedAtUtc,
        int ByteLength);
}
