using System.Reflection;
using AI.Investment.Application.Abstractions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep raw provider bytes durable, and keep fixtures out of the evidence store.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Written from an incident, not from a principle.</strong> DOM-3C wiped build output to
/// prove the split archive survives it. Every other archived document lived only there, and 1,569
/// documents that ingestion runs still name went with it. Nothing in the codebase had said that
/// build output was the wrong place, because nothing had ever been asked.
/// </para>
/// <para>
/// These say it, in the form that fails a build rather than a review.
/// </para>
/// </remarks>
public sealed class RawEvidenceRuleTests
{
    private static readonly Assembly InfrastructureAssembly = typeof(FileSystemRawResponseArchive).Assembly;

    /// <summary>
    /// The archive resolves its root from configuration, never from where the assembly happens to sit.
    /// </summary>
    /// <remarks>
    /// <c>AppContext.BaseDirectory</c> is the mechanism behind the loss: under <c>dotnet test</c> it
    /// is the test assembly's output folder, and a root derived from it is stable for exactly as
    /// long as nobody rebuilds. <see cref="RawArchiveRoot"/> may consult it as an anchor of last
    /// resort for a published application, and <see cref="DurableEvidenceRoot"/> may consult it to
    /// refuse it - but the store itself must not reach for it.
    /// </remarks>
    [Fact]
    public void The_raw_archive_does_not_derive_its_root_from_the_assembly_location()
    {
        var offenders = InfrastructureAssembly.GetTypes()
            .Where(type => typeof(IRawResponseArchive).IsAssignableFrom(type) && !type.IsInterface)
            .Where(type => SourceOf(type) is { } source
                && source.Contains("AppContext.BaseDirectory", StringComparison.Ordinal))
            .Select(type => type.FullName!)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A raw evidence store must take its root from configuration and have that root checked, not read the "
            + "directory it was loaded from. Found: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// The durable root the code names is not under anything a build regenerates.
    /// </summary>
    /// <remarks>
    /// Asserted against the policy rather than against a literal, so the two cannot drift: if the
    /// constant is ever pointed somewhere disposable, the policy that refuses disposable roots is
    /// what says so.
    /// </remarks>
    [Fact]
    public void The_declared_durable_root_is_not_build_output()
    {
        Assert.Equal("src/AI.Investment.Api/archive", DurableEvidenceRoot.RepositoryRelativePath);

        foreach (var segment in DurableEvidenceRoot.RepositoryRelativePath.Split('/'))
        {
            Assert.DoesNotContain(segment, DurableEvidenceRoot.VolatileSegments, StringComparer.OrdinalIgnoreCase);
        }

        Assert.True(DurableEvidenceRoot.IsDurable(RawArchiveRoot.Resolve(DurableEvidenceRoot.RepositoryRelativePath)));
    }

    /// <summary>
    /// A disposable archive exists only when something declares it, and the default declares nothing.
    /// </summary>
    /// <remarks>
    /// This is the whole of §14's separation. There is one store type and one configuration shape;
    /// what distinguishes a synthetic fixture from the evidence archive is a flag that defaults to
    /// off, so the failure mode is a refusal rather than a quiet write into build output.
    /// </remarks>
    [Fact]
    public void A_synthetic_fixture_archive_must_be_declared_and_is_never_the_default()
    {
        Assert.False(new RawArchiveOptions().SyntheticFixtureArchive);

        var property = typeof(RawArchiveOptions).GetProperty(nameof(RawArchiveOptions.SyntheticFixtureArchive));

        Assert.NotNull(property);
        Assert.Equal(typeof(bool), property!.PropertyType);

        Assert.Equal(
            $"{RawArchiveOptions.SectionName}:{nameof(RawArchiveOptions.SyntheticFixtureArchive)}",
            DurableEvidenceRoot.SyntheticFixtureKey);
    }

    /// <summary>
    /// The store persists and verifies before it returns an address.
    /// </summary>
    /// <remarks>
    /// <para>
    /// DOM-3D §12's invariant is an ordering - bytes, then hash, then normalisation - and an
    /// ordering is hard to assert by reflection. What can be asserted is the property that makes
    /// the ordering enforceable: <c>StoreAsync</c> can fail, and it fails with a type whose whole
    /// purpose is to stop the caller. A store that could only succeed would leave the caller free
    /// to normalise from bytes that were never written.
    /// </para>
    /// <para>
    /// The exception type existing and being reachable from the store's own assembly is the
    /// structural half; <c>DurableRawEvidenceTests</c> proves it is actually thrown.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_store_can_refuse_to_return_an_address_it_cannot_stand_behind()
    {
        Assert.Equal(InfrastructureAssembly, typeof(RawEvidencePersistenceException).Assembly);
        Assert.Equal(InfrastructureAssembly, typeof(VolatileEvidenceRootException).Assembly);

        var source = SourceOf(typeof(FileSystemRawResponseArchive));

        Assert.NotNull(source);
        Assert.Contains(nameof(RawEvidencePersistenceException), source!, StringComparison.Ordinal);
        Assert.Contains(nameof(VolatileEvidenceRootException), source!, StringComparison.Ordinal);
    }

    /// <summary>
    /// No tool or production path hard-codes the build-output archive any more.
    /// </summary>
    /// <remarks>
    /// Five tools read <c>tests/AI.Investment.Api.Tests/bin/Release/net8.0/archive</c> until
    /// DOM-3D, and after the wipe they read an empty directory. Scanning the sources is crude, and
    /// it is exactly proportionate: the failure was a literal path in a file, so a literal path in
    /// a file is what this looks for.
    /// </remarks>
    [Fact]
    public void No_source_file_points_an_archive_root_at_build_output()
    {
        var repository = RawArchiveRoot.Anchor();

        var offenders = new List<string>();

        foreach (var directory in new[] { "src", "tools" })
        {
            var root = Path.Combine(repository, directory);

            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(repository, file).Replace('\\', '/');

                if (relative.Contains("/bin/", StringComparison.Ordinal)
                    || relative.Contains("/obj/", StringComparison.Ordinal))
                {
                    continue;
                }

                var text = File.ReadAllText(file);

                if (text.Contains("\"bin\", \"Release\"", StringComparison.Ordinal)
                    || text.Contains("\"bin\", \"Debug\"", StringComparison.Ordinal))
                {
                    offenders.Add(relative);
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "An archive root assembled from a bin directory is a root a rebuild empties. Found: "
            + string.Join(", ", offenders));
    }

    /// <summary>Reads a type's source file, when the build kept enough information to find it.</summary>
    /// <remarks>
    /// Source inspection rather than IL inspection, because what these rules forbid is a way of
    /// writing the code, and that is what a reader will see. Returns null when the file cannot be
    /// located, and every caller treats null as "nothing to accuse".
    /// </remarks>
    private static string? SourceOf(Type type)
    {
        var repository = RawArchiveRoot.Anchor();
        var candidate = Path.Combine(
            repository,
            "src",
            type.Assembly.GetName().Name!,
            "Ingestion",
            type.Name + ".cs");

        return File.Exists(candidate) ? File.ReadAllText(candidate) : null;
    }
}
