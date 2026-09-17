using System.Text;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That an acquisition is refused before it is dispatched when its bytes could not be kept.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The ordering is the whole point.</strong> A metered provider request that succeeds and
/// then cannot be retained is worse than one that never happened: the unit is spent, the bytes are
/// gone, and the system has learned nothing it can verify. DOM-3E's probe cost 25 requests, and
/// DOM-3G's may cost 377, so the check that they can be stored belongs before the first one.
/// </para>
/// <para>
/// Every test here uses a disposable root and synthetic bytes. No provider is contacted.
/// </para>
/// </remarks>
public sealed class AcquisitionStoragePreflightTests : IDisposable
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

    private static AcquisitionStoragePreflight Preflight(RawEvidenceOptions options)
    {
        var wrapped = Options.Create(options);

        return new AcquisitionStoragePreflight(new ExternalRawEvidenceStore(wrapped), wrapped);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A configured, writable root passes every check.</summary>
    [Fact]
    public async Task A_configured_writable_root_passes()
    {
        var result = await Preflight(new RawEvidenceOptions
        {
            ExternalRootPath = _root,
            CapacityReserveBytes = 0,
        }).RunAsync(declaredByteBudget: 1024);

        Assert.True(result.Passed, result.Describe());
        Assert.All(result.Checks, check => Assert.True(check.Passed, check.Name + ": " + check.Detail));
        Assert.Contains(result.Checks, check => check.Name == "write probe");
        Assert.Contains(result.Checks, check => check.Name == "read-back probe");
        Assert.Contains(result.Checks, check => check.Name == "hash verification");
        Assert.Contains(result.Checks, check => check.Name == "capacity");
    }

    /// <summary>The probe object is not left behind as though it were evidence.</summary>
    [Fact]
    public async Task The_preflight_leaves_no_probe_object_behind()
    {
        await Preflight(new RawEvidenceOptions { ExternalRootPath = _root, CapacityReserveBytes = 0 })
            .RunAsync(declaredByteBudget: 0);

        Assert.Empty(Directory.GetFiles(_root, "*.raw", SearchOption.AllDirectories));
    }

    /// <summary>An unconfigured root fails, and fails on the first check rather than the last.</summary>
    [Fact]
    public async Task An_unconfigured_root_fails_before_anything_is_attempted()
    {
        var result = await Preflight(new RawEvidenceOptions { ExternalRootPath = string.Empty })
            .RunAsync(declaredByteBudget: 0);

        Assert.False(result.Passed);
        Assert.Equal("external root configured", Assert.Single(result.Failures).Name);
        Assert.DoesNotContain(result.Checks, check => check.Name == "write probe");
    }

    /// <summary>A volatile root fails, whichever volatile directory it is.</summary>
    [Fact]
    public async Task A_volatile_root_fails()
    {
        foreach (var segment in new[] { "bin", "obj", "artifacts", "TestResults" })
        {
            var path = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "evidence", segment, "store");

            var result = await Preflight(new RawEvidenceOptions { ExternalRootPath = path })
                .RunAsync(declaredByteBudget: 0);

            Assert.False(result.Passed, path);
            Assert.Contains(segment, result.Describe(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A root that is a file, not a directory, fails.</summary>
    [Fact]
    public async Task A_root_that_is_a_file_fails()
    {
        Directory.CreateDirectory(_root);

        var file = Path.Combine(_root, "occupied");

        await File.WriteAllTextAsync(file, "not a directory");

        var result = await Preflight(new RawEvidenceOptions { ExternalRootPath = file })
            .RunAsync(declaredByteBudget: 0);

        Assert.False(result.Passed);
        Assert.Contains("file", result.Describe(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A budget the volume cannot hold blocks the acquisition.
    /// </summary>
    /// <remarks>
    /// Tested with a synthetic reserve rather than by filling a disk: the guard compares free space
    /// against budget plus reserve, so an impossible reserve exercises exactly the same comparison an
    /// impossible budget would.
    /// </remarks>
    [Fact]
    public async Task A_capacity_shortfall_blocks_the_acquisition()
    {
        var result = await Preflight(new RawEvidenceOptions
        {
            ExternalRootPath = _root,
            CapacityReserveBytes = long.MaxValue / 2,
        }).RunAsync(declaredByteBudget: 0);

        Assert.False(result.Passed);
        Assert.Contains(result.Failures, check => check.Name == "capacity");

        // And it says the numbers, because "not enough space" without them is unactionable.
        Assert.Contains("required", result.Describe(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A budget within the volume's free space passes.</summary>
    [Fact]
    public async Task A_budget_the_volume_can_hold_passes()
    {
        var result = await Preflight(new RawEvidenceOptions
        {
            ExternalRootPath = _root,
            CapacityReserveBytes = 0,
        }).RunAsync(declaredByteBudget: 1);

        Assert.True(result.Passed, result.Describe());
    }

    /// <summary>
    /// With external storage as the default and no store composed, the archive refuses to write.
    /// </summary>
    /// <remarks>
    /// This is DOM-3F §18 at the point it matters: no silent fallback to the repository, and no
    /// silent fallback to build output. The refusal names both, because both have happened.
    /// </remarks>
    [Fact]
    public async Task The_archive_refuses_to_write_when_external_storage_is_unavailable()
    {
        var archive = new FileSystemRawResponseArchive(
            Options.Create(new RawArchiveOptions
            {
                RootPath = DurableEvidenceRoot.RepositoryRelativePath,
                SyntheticFixtureArchive = false,
            }),
            external: new ExternalRawEvidenceStore(Options.Create(new RawEvidenceOptions
            {
                ExternalRootPath = string.Empty,
            })),
            evidence: Options.Create(new RawEvidenceOptions
            {
                ExternalRootPath = string.Empty,
                DefaultStorageClass = RawEvidenceStorageClass.ExternalDurable,
            }));

        await Assert.ThrowsAsync<RawEvidenceStoreUnavailableException>(() => archive.StoreAsync(
            SourceId.Create("eodhd-eod"),
            Encoding.UTF8.GetBytes("""{"never":"written"}"""),
            "application/json",
            DateTime.UtcNow));
    }

    /// <summary>
    /// With external storage configured, a real acquisition's bytes land there and not in the repository.
    /// </summary>
    [Fact]
    public async Task An_acquisition_writes_to_the_external_store_by_default()
    {
        var evidence = Options.Create(new RawEvidenceOptions
        {
            ExternalRootPath = _root,
            DefaultStorageClass = RawEvidenceStorageClass.ExternalDurable,
        });

        var store = new ExternalRawEvidenceStore(evidence);

        var archive = new FileSystemRawResponseArchive(
            Options.Create(new RawArchiveOptions
            {
                RootPath = DurableEvidenceRoot.RepositoryRelativePath,
                SyntheticFixtureArchive = false,
            }),
            store,
            evidence);

        var payload = Encoding.UTF8.GetBytes("""{"acquired":"externally"}""");
        var hash = await archive.StoreAsync(SourceId.Create("eodhd-eod"), payload, "application/json", DateTime.UtcNow);

        // In the external store...
        Assert.True(store.Exists(RawEvidenceAddress.External(hash)));
        Assert.Equal(payload, await store.ReadAsync(RawEvidenceAddress.External(hash)));

        // ...and readable through the one archive abstraction, which tries both classes.
        Assert.Equal(payload, await archive.RetrieveAsync(hash));

        // ...and NOT committed to the repository archive.
        var tracked = Path.Combine(
            RawArchiveRoot.Resolve(DurableEvidenceRoot.RepositoryRelativePath),
            hash.Value[..2],
            hash.Value[2..4],
            hash.Value + ".bin");

        Assert.False(File.Exists(tracked));
    }

    /// <summary>A synthetic fixture is never routed to the operator's evidence store.</summary>
    [Fact]
    public async Task A_synthetic_fixture_is_never_routed_externally()
    {
        var fixtureRoot = Path.Combine(_root, "fixture");
        var evidence = Options.Create(new RawEvidenceOptions
        {
            ExternalRootPath = Path.Combine(_root, "external"),
            DefaultStorageClass = RawEvidenceStorageClass.ExternalDurable,
        });

        var archive = new FileSystemRawResponseArchive(
            Options.Create(new RawArchiveOptions { RootPath = fixtureRoot, SyntheticFixtureArchive = true }),
            new ExternalRawEvidenceStore(evidence),
            evidence);

        var payload = Encoding.UTF8.GetBytes("""{"fixture":"bytes"}""");
        var hash = await archive.StoreAsync(SourceId.Create("eodhd-eod"), payload, "application/json", DateTime.UtcNow);

        Assert.True(File.Exists(Path.Combine(fixtureRoot, hash.Value[..2], hash.Value[2..4], hash.Value + ".bin")));
        Assert.False(Directory.Exists(Path.Combine(_root, "external", "sha256")));
    }
}
