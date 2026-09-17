using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That raw provider bytes cannot land somewhere a build removes, and cannot be believed unverified.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every test here is a DOM-3C post-mortem.</strong> 1,654 archived documents lived in a
/// test assembly's output folder because the configured archive root happened to resolve there.
/// Every write succeeded. Every read succeeded. Nothing was detectably wrong until a build-output
/// wipe removed them, and then 1,569 documents that ingestion runs still name were gone.
/// </para>
/// <para>
/// The only moment that failure is detectable is the moment the root is chosen, so that is where
/// the guard is, and this is what proves it is there.
/// </para>
/// </remarks>
public sealed class DurableRawEvidenceTests
{
    private static readonly SourceId Source = SourceId.Create("eodhd-eod");
    private static readonly DateTime Retrieved = new(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);

    // ---- the root policy -----------------------------------------------------------------------

    [Fact]
    public void A_root_under_a_regenerated_directory_is_refused()
    {
        foreach (var segment in new[] { "bin", "obj", "artifacts", "TestResults", "Temp", "tmp", ".vs" })
        {
            var path = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "repo", segment, "archive");

            Assert.False(DurableEvidenceRoot.IsDurable(path), path);
            Assert.Contains(segment, DurableEvidenceRoot.Refuse(path)!, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A whole-segment match, so an ordinary directory is not caught by a prefix.</summary>
    [Fact]
    public void A_directory_that_merely_starts_with_a_volatile_name_is_allowed()
    {
        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;

        Assert.True(DurableEvidenceRoot.IsDurable(Path.Combine(root, "repo", "binaries", "archive")));
        Assert.True(DurableEvidenceRoot.IsDurable(Path.Combine(root, "repo", "objects", "archive")));
        Assert.True(DurableEvidenceRoot.IsDurable(Path.Combine(root, "repo", "temporal", "archive")));
    }

    /// <summary>The specific trap: the running assembly's own output directory.</summary>
    [Fact]
    public void The_running_assemblys_output_directory_is_refused()
    {
        var inside = Path.Combine(AppContext.BaseDirectory, "archive");

        Assert.False(DurableEvidenceRoot.IsDurable(inside));
        Assert.NotNull(DurableEvidenceRoot.Refuse(inside));
    }

    [Fact]
    public void A_root_that_was_never_resolved_is_refused()
    {
        Assert.False(DurableEvidenceRoot.IsDurable(null));
        Assert.False(DurableEvidenceRoot.IsDurable("   "));
    }

    /// <summary>The shipped durable root passes its own policy, and is the one the settings name.</summary>
    [Fact]
    public void The_shipped_durable_root_is_durable()
    {
        var resolved = RawArchiveRoot.Resolve(DurableEvidenceRoot.RepositoryRelativePath);

        Assert.True(DurableEvidenceRoot.IsDurable(resolved), DurableEvidenceRoot.Refuse(resolved));
        Assert.Equal(TestArchiveRoot.DurableRootPath, DurableEvidenceRoot.RepositoryRelativePath);
        Assert.True(Directory.Exists(resolved));
    }

    // ---- the writer ----------------------------------------------------------------------------

    /// <summary>A volatile root is refused at construction, before anything can be fetched.</summary>
    [Fact]
    public void An_archive_pointed_at_build_output_refuses_to_exist()
    {
        var refusal = Assert.Throws<VolatileEvidenceRootException>(
            () => Archive(Path.Combine(AppContext.BaseDirectory, "archive"), synthetic: false));

        Assert.Contains("durably", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(DurableEvidenceRoot.SyntheticFixtureKey, refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>A throwaway fixture is still allowed - once it says so.</summary>
    [Fact]
    public void A_declared_synthetic_fixture_may_use_a_disposable_root()
    {
        var archive = Archive(TemporaryRoot(), synthetic: true);

        Assert.True(archive.IsSyntheticFixtureArchive);
    }

    [Fact]
    public async Task Bytes_are_stored_under_their_own_hash_and_read_back_identically()
    {
        var root = TemporaryRoot();

        try
        {
            var archive = Archive(root, synthetic: true);
            var payload = Encoding.UTF8.GetBytes("""[{"date":"2026-09-17","close":1.25}]""");

            var hash = await archive.StoreAsync(Source, payload, "application/json", Retrieved);

            Assert.Equal(Sha256(payload), hash.Value);

            var path = Path.Combine(root, hash.Value[..2], hash.Value[2..4], hash.Value + ".bin");

            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.Equal(payload, await archive.RetrieveAsync(hash));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>Identical bytes are one object, stored once and reused.</summary>
    [Fact]
    public async Task An_identical_payload_reuses_the_object_it_already_has()
    {
        var root = TemporaryRoot();

        try
        {
            var archive = Archive(root, synthetic: true);
            var payload = Encoding.UTF8.GetBytes("""{"same":"bytes"}""");

            var first = await archive.StoreAsync(Source, payload, "application/json", Retrieved);
            var again = await archive.StoreAsync(Source, payload, "application/json", Retrieved.AddDays(1));

            Assert.Equal(first.Value, again.Value);
            Assert.Single(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// A corrupt object is reported, never silently reused and never overwritten.
    /// </summary>
    /// <remarks>
    /// The previous writer returned early on <see cref="File.Exists(string)"/>. That is sound while
    /// nothing has damaged the file - and an archive whose entire value is that it can be trusted
    /// years later is exactly the thing that should check rather than reason.
    /// </remarks>
    [Fact]
    public async Task A_stored_object_whose_bytes_no_longer_match_its_address_is_refused()
    {
        var root = TemporaryRoot();

        try
        {
            var archive = Archive(root, synthetic: true);
            var payload = Encoding.UTF8.GetBytes("""{"real":"payload"}""");
            var hash = Sha256(payload);
            var path = Path.Combine(root, hash[..2], hash[2..4], hash + ".bin");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("different bytes entirely"));

            var refusal = await Assert.ThrowsAsync<RawEvidencePersistenceException>(
                () => archive.StoreAsync(Source, payload, "application/json", Retrieved));

            Assert.Contains(hash, refusal.Message, StringComparison.Ordinal);

            // And the impostor is left exactly as it was: nothing overwrites bytes it cannot explain.
            Assert.Equal("different bytes entirely", await File.ReadAllTextAsync(path));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// A failed persistence throws, so nothing downstream can normalise from bytes that are not there.
    /// </summary>
    /// <remarks>
    /// This is the ordering DOM-3D §12 fixes in code rather than in a comment: bytes, then hash,
    /// then normalisation. A database fact derived from evidence nobody holds is exactly the state
    /// 1,569 documents left behind, and the only way to prevent it is for the store to refuse to
    /// return an address it cannot stand behind.
    /// </remarks>
    [Fact]
    public async Task A_store_that_cannot_persist_refuses_to_return_an_address()
    {
        var root = TemporaryRoot();

        try
        {
            var archive = Archive(root, synthetic: true);
            var payload = Encoding.UTF8.GetBytes("""{"blocked":true}""");
            var hash = Sha256(payload);
            var path = Path.Combine(root, hash[..2], hash[2..4], hash + ".bin");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // A directory where the payload belongs: the write cannot land and cannot be verified.
            Directory.CreateDirectory(path);

            await Assert.ThrowsAnyAsync<Exception>(
                () => archive.StoreAsync(Source, payload, "application/json", Retrieved));

            Assert.Null(await archive.RetrieveAsync(ContentHash.Create(hash)));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>Two different payloads are two objects; neither can displace the other.</summary>
    [Fact]
    public async Task Different_bytes_never_share_an_address()
    {
        var root = TemporaryRoot();

        try
        {
            var archive = Archive(root, synthetic: true);

            var first = await archive.StoreAsync(Source, Encoding.UTF8.GetBytes("one"), "application/json", Retrieved);
            var second = await archive.StoreAsync(Source, Encoding.UTF8.GetBytes("two"), "application/json", Retrieved);

            Assert.NotEqual(first.Value, second.Value);
            Assert.Equal(2, Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Length);
        }
        finally
        {
            Delete(root);
        }
    }

    private static FileSystemRawResponseArchive Archive(string root, bool synthetic) =>
        new(Options.Create(new RawArchiveOptions { RootPath = root, SyntheticFixtureArchive = synthetic }));

    private static string TemporaryRoot() =>
        Path.Combine(Path.GetTempPath(), "dom3d-" + Guid.NewGuid().ToString("n"));

    private static string Sha256(byte[] payload) =>
        Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
