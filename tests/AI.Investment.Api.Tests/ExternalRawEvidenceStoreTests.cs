using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The external durable store, exercised against a disposable root with synthetic bytes.
/// </summary>
/// <remarks>
/// <para>
/// <strong>No provider is contacted and nothing here is evidence.</strong> Every byte is invented by
/// the test and every root is a temporary directory this class creates and removes. That is the only
/// honest way to test a store whose job is to keep things forever.
/// </para>
/// <para>
/// <strong>What is being proved is that the store fails closed.</strong> A store that returns bytes
/// it has not verified, reuses an object it has not checked, or writes outside its root is worse than
/// no store: it would let the system believe it holds evidence it does not hold, which is exactly the
/// condition DOM-3D had to write a 1,569-entry ledger to describe.
/// </para>
/// </remarks>
public sealed class ExternalRawEvidenceStoreTests : IDisposable
{
    private readonly string _root = DisposableRoot();
    /// <summary>
    /// A disposable root that is nonetheless a legitimate place for evidence.
    /// </summary>
    /// <remarks>
    /// Not <see cref="Path.GetTempPath"/>: the durable-root policy refuses a machine temporary
    /// directory, and rightly - Windows empties it. This is the conventional home for machine-local
    /// application data, which is what a real operator root looks like, and the test removes it.
    /// </remarks>
    private static string DisposableRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ai-investment-dom3f",
        Guid.NewGuid().ToString("n"));

    private ExternalRawEvidenceStore Store(string? root = null, long reserve = 0) =>
        new(Options.Create(new RawEvidenceOptions
        {
            ExternalRootPath = root ?? _root,
            CapacityReserveBytes = reserve,
        }));

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Sha(byte[] payload) => Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ---- write and read --------------------------------------------------------------------------

    [Fact]
    public async Task Bytes_are_written_read_back_and_addressed_by_their_own_hash()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"one"}""");

        var written = await store.WriteAsync(payload, "eodhd-eod", "MarketPrices");

        Assert.Equal(RawEvidenceWriteOutcome.Created, written.Outcome);
        Assert.Equal(Sha(payload), written.Address.ContentHash.Value);
        Assert.Equal(RawEvidenceStorageClass.ExternalDurable, written.Address.StorageClass);
        Assert.Equal(payload.Length, written.SizeBytes);

        Assert.Equal(payload, await store.ReadAsync(written.Address));
        Assert.True(store.Exists(written.Address));
    }

    /// <summary>The layout is deterministic, and the full hash is in the filename.</summary>
    [Fact]
    public async Task The_object_lands_at_the_deterministic_content_addressed_path()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"layout"}""");
        var hash = Sha(payload);

        var written = await store.WriteAsync(payload);

        Assert.Equal($"sha256/{hash[..2]}/{hash[2..4]}/{hash}.raw", written.Address.RelativeObjectPath);
        Assert.True(File.Exists(Path.Combine(_root, "sha256", hash[..2], hash[2..4], hash + ".raw")));
    }

    /// <summary>Identical bytes converge on one object rather than accumulating copies.</summary>
    [Fact]
    public async Task Identical_bytes_are_one_object_and_the_second_write_reuses_it()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"duplicate"}""");

        var first = await store.WriteAsync(payload);
        var again = await store.WriteAsync(payload);

        Assert.Equal(RawEvidenceWriteOutcome.Created, first.Outcome);
        Assert.Equal(RawEvidenceWriteOutcome.Reused, again.Outcome);
        Assert.Equal(first.Address.ContentHash.Value, again.Address.ContentHash.Value);
        Assert.Single(Directory.GetFiles(_root, "*.raw", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Different_bytes_are_different_objects_and_neither_displaces_the_other()
    {
        var store = Store();

        var first = await store.WriteAsync(Bytes("one"));
        var second = await store.WriteAsync(Bytes("two"));

        Assert.NotEqual(first.Address.ContentHash.Value, second.Address.ContentHash.Value);
        Assert.Equal(2, Directory.GetFiles(_root, "*.raw", SearchOption.AllDirectories).Length);
        Assert.Equal(Bytes("one"), await store.ReadAsync(first.Address));
        Assert.Equal(Bytes("two"), await store.ReadAsync(second.Address));
    }

    /// <summary>A write leaves no temporary file behind once it has finalised.</summary>
    [Fact]
    public async Task A_finalised_write_leaves_no_temporary_debris()
    {
        var store = Store();

        await store.WriteAsync(Bytes("""{"probe":"atomic"}"""));

        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*", SearchOption.AllDirectories));
    }

    // ---- failure modes ----------------------------------------------------------------------------

    /// <summary>A corrupt object is refused on read, not returned and not repaired.</summary>
    [Fact]
    public async Task A_corrupt_object_is_refused_rather_than_returned()
    {
        var store = Store();
        var written = await store.WriteAsync(Bytes("""{"probe":"corrupt"}"""));
        var path = written.Address.ResolveAgainst(_root);

        await File.WriteAllBytesAsync(path, Bytes("tampered"));

        await Assert.ThrowsAsync<RawEvidencePersistenceException>(() => store.ReadAsync(written.Address));
    }

    /// <summary>A corrupt object is not silently reused by a later write of the real bytes.</summary>
    [Fact]
    public async Task A_corrupt_object_is_not_reused_by_a_later_write()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"reuse-corrupt"}""");
        var written = await store.WriteAsync(payload);

        await File.WriteAllBytesAsync(written.Address.ResolveAgainst(_root), Bytes("tampered"));

        await Assert.ThrowsAsync<RawEvidencePersistenceException>(() => store.WriteAsync(payload));
    }

    /// <summary>A missing object is an explicit failure, never an empty result.</summary>
    [Fact]
    public async Task A_missing_object_fails_explicitly()
    {
        var store = Store();
        var address = RawEvidenceAddress.External(ContentHash.Compute(Bytes("never stored")));

        Assert.False(store.Exists(address));
        await Assert.ThrowsAsync<MissingRawEvidenceException>(() => store.ReadAsync(address));
    }

    /// <summary>An unconfigured root fails closed, and says what to configure.</summary>
    [Fact]
    public async Task An_unconfigured_root_fails_closed()
    {
        var store = Store(root: string.Empty);

        Assert.False(store.IsConfigured);
        Assert.Contains(ExternalEvidenceRoot.ConfigurationKey, store.ConfigurationRefusal!, StringComparison.Ordinal);
        await Assert.ThrowsAsync<RawEvidenceStoreUnavailableException>(() => store.WriteAsync(Bytes("x")));
    }

    // ---- root safety ------------------------------------------------------------------------------

    [Fact]
    public void A_root_under_a_volatile_directory_is_refused()
    {
        var drive = Path.GetPathRoot(AppContext.BaseDirectory)!;

        foreach (var segment in new[] { "bin", "obj", "artifacts", "TestResults" })
        {
            var path = Path.Combine(drive, "evidence", segment, "store");

            Assert.False(ExternalEvidenceRoot.IsAcceptable(path), path);
        }

        Assert.False(ExternalEvidenceRoot.IsAcceptable(Path.Combine(AppContext.BaseDirectory, "store")));
    }

    [Fact]
    public void A_relative_or_file_root_is_refused()
    {
        Assert.False(ExternalEvidenceRoot.IsAcceptable("evidence/store"));
        Assert.False(ExternalEvidenceRoot.IsAcceptable(null));
        Assert.False(ExternalEvidenceRoot.IsAcceptable("   "));

        var file = Path.Combine(_root, "not-a-directory");

        Directory.CreateDirectory(_root);
        File.WriteAllText(file, "x");

        Assert.False(ExternalEvidenceRoot.IsAcceptable(file));
    }

    [Fact]
    public void A_disposable_root_outside_every_volatile_location_is_accepted()
    {
        // The temporary directory itself is refused by the durable-root policy - deliberately, since
        // it is machine-temporary - so the accepted case is asserted with an ordinary absolute path.
        var accepted = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "ai-investment-evidence");

        Assert.True(ExternalEvidenceRoot.IsAcceptable(accepted), ExternalEvidenceRoot.Refuse(accepted));
    }

    // ---- address safety ---------------------------------------------------------------------------

    /// <summary>No address form may leave its root.</summary>
    /// <remarks>
    /// A manifest is a file and a file can be edited. Each of these is a way an edited object path
    /// would turn a read into arbitrary filesystem access and a write into arbitrary overwrite.
    /// </remarks>
    [Fact]
    public void An_address_that_could_escape_its_root_is_refused()
    {
        string[] unsafePaths =
        [
            "../outside.raw",
            "sha256/../../outside.raw",
            "sha256/ab/../../../outside.raw",
            @"..\outside.raw",
            "/etc/passwd",
            @"C:\Windows\System32\drivers\etc\hosts",
            @"\\server\share\object.raw",
            "//server/share/object.raw",
            "./object.raw",
            "",
            "   ",
        ];

        foreach (var path in unsafePaths)
        {
            Assert.NotNull(RawEvidenceAddress.RefuseRelativePath(path));
        }

        var hash = ContentHash.Compute(Bytes("escape"));

        var address = new RawEvidenceAddress(
            hash, null, null, RawEvidenceStorageClass.ExternalDurable, "../escaped.raw");

        Assert.Throws<RawEvidenceAddressException>(() => address.ResolveAgainst(_root));
    }

    [Fact]
    public void A_well_formed_address_resolves_inside_its_root()
    {
        var address = RawEvidenceAddress.External(ContentHash.Compute(Bytes("inside")));
        var resolved = address.ResolveAgainst(_root);

        Assert.StartsWith(Path.GetFullPath(_root), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.Null(RawEvidenceAddress.RefuseRelativePath(address.RelativeObjectPath));
    }

    /// <summary>The store hashes the bytes itself and never believes a caller's address.</summary>
    [Fact]
    public async Task A_callers_hash_is_never_trusted()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"authority"}""");

        // Nothing in the write API accepts a hash: the address comes back, it is not passed in.
        var written = await store.WriteAsync(payload);

        Assert.Equal(Sha(payload), written.Address.ContentHash.Value);

        // And a read under someone else's address finds nothing rather than returning these bytes.
        var wrong = RawEvidenceAddress.External(ContentHash.Compute(Bytes("a different document")));

        await Assert.ThrowsAsync<MissingRawEvidenceException>(() => store.ReadAsync(wrong));
    }

    // ---- durability ---------------------------------------------------------------------------------

    /// <summary>
    /// A fresh instance built from configuration reads what a disposed one wrote.
    /// </summary>
    /// <remarks>
    /// The point is that persistence is on disk rather than in a field. A store that remembered its
    /// objects in memory would pass every test above and lose everything on restart.
    /// </remarks>
    [Fact]
    public async Task A_fresh_instance_reads_what_an_earlier_one_wrote()
    {
        var payload = Bytes("""{"probe":"restart"}""");
        RawEvidenceAddress address;

        {
            var writer = Store();

            address = (await writer.WriteAsync(payload)).Address;
        }

        var reader = Store();

        Assert.Equal(payload, await reader.ReadAsync(address));
    }

    /// <summary>
    /// A manifest entry and a configured root are enough; nothing else is consulted.
    /// </summary>
    /// <remarks>
    /// DOM-3F §16's gate. The address is rebuilt from the two fields a manifest carries - the content
    /// hash and the relative object path - with no database, no acquisition context, no build output
    /// and no absolute path from the manifest.
    /// </remarks>
    [Fact]
    public async Task An_object_resolves_from_a_manifest_entry_and_a_root_alone()
    {
        var payload = Bytes("""{"probe":"manifest-only"}""");
        var written = await Store().WriteAsync(payload, "eodhd-eod", "MarketPrices");

        // Everything a manifest would record, and nothing else.
        var manifestSha = written.Address.ContentHash.Value;
        var manifestPath = written.Address.RelativeObjectPath;

        Assert.DoesNotContain(_root, manifestPath, StringComparison.OrdinalIgnoreCase);

        var rebuilt = new RawEvidenceAddress(
            ContentHash.Create(manifestSha), null, null, RawEvidenceStorageClass.ExternalDurable, manifestPath);

        Assert.Equal(payload, await Store().ReadAsync(rebuilt));
    }

    /// <summary>Concurrent writers of identical bytes converge on one uncorrupted object.</summary>
    [Fact]
    public async Task Concurrent_identical_writes_converge_on_one_object()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"concurrent"}""");

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.WriteAsync(payload)));

        Assert.All(results, result => Assert.Equal(Sha(payload), result.Address.ContentHash.Value));
        Assert.Single(Directory.GetFiles(_root, "*.raw", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*", SearchOption.AllDirectories));
        Assert.Equal(payload, await store.ReadAsync(results[0].Address));
    }

    /// <summary>
    /// A temporary file left by an interrupted write is harmless and is not mistaken for an object.
    /// </summary>
    /// <remarks>
    /// DOM-3F §21 permits orphans and forbids cleaning them up in this stage. What matters is that an
    /// orphan is never enumerated as evidence and never satisfies a read.
    /// </remarks>
    [Fact]
    public async Task Debris_from_an_interrupted_write_is_not_evidence()
    {
        var store = Store();
        var payload = Bytes("""{"probe":"debris"}""");
        var address = RawEvidenceAddress.External(ContentHash.Compute(payload));
        var destination = address.ResolveAgainst(_root);

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllBytesAsync(destination + ".tmp-abandoned", payload);

        Assert.False(store.Exists(address));
        await Assert.ThrowsAsync<MissingRawEvidenceException>(() => store.ReadAsync(address));
        Assert.Empty(store.Enumerate());

        // And a later real write still succeeds beside it.
        Assert.Equal(RawEvidenceWriteOutcome.Created, (await store.WriteAsync(payload)).Outcome);
        Assert.Single(store.Enumerate());
    }
}
