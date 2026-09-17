using System.Reflection;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep bulk provider bytes out of the repository and out of build output.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two failures, one shape.</strong> DOM-3C lost 1,569 documents because acquisition wrote
/// somewhere a build regenerates. DOM-3E then showed that the obvious fix - commit everything -
/// costs 78 MB for 19 documents and would cost gigabytes for the rest. Both are the same mistake:
/// where evidence lives was decided by whatever the configuration happened to resolve to rather than
/// by anyone deciding.
/// </para>
/// <para>
/// So DOM-3F made it a decision with a default, and these assert the default is the safe one.
/// </para>
/// </remarks>
public sealed class ExternalEvidenceRuleTests
{
    /// <summary>New provider bytes default to the external store, not to the repository.</summary>
    /// <remarks>
    /// Asserted on the options type's own default rather than on a configuration file, because a
    /// configuration file can be absent and the default is what applies when it is.
    /// </remarks>
    [Fact]
    public void Future_provider_acquisition_defaults_to_external_durable_storage()
    {
        Assert.Equal(RawEvidenceStorageClass.ExternalDurable, new RawEvidenceOptions().DefaultStorageClass);
    }

    /// <summary>An absent external root is a refusal, never a quiet fallback.</summary>
    /// <remarks>
    /// The shipped configuration deliberately names no external root - it is a property of a machine,
    /// not of the system - so the unconfigured case is the ordinary one and must fail loudly.
    /// </remarks>
    [Fact]
    public void An_absent_external_root_is_refused_rather_than_defaulted()
    {
        var options = new RawEvidenceOptions();

        Assert.Equal(string.Empty, options.ExternalRootPath);
        Assert.False(ExternalEvidenceRoot.IsAcceptable(options.ExternalRootPath));
        Assert.Contains(
            ExternalEvidenceRoot.ConfigurationKey,
            ExternalEvidenceRoot.Refuse(options.ExternalRootPath)!,
            StringComparison.Ordinal);
    }

    /// <summary>Both storage classes refuse every volatile location.</summary>
    [Fact]
    public void No_storage_class_may_resolve_into_build_output()
    {
        var drive = Path.GetPathRoot(AppContext.BaseDirectory)!;

        foreach (var segment in DurableEvidenceRoot.VolatileSegments)
        {
            var path = Path.Combine(drive, "anywhere", segment, "archive");

            Assert.False(DurableEvidenceRoot.IsDurable(path), path);
            Assert.False(ExternalEvidenceRoot.IsAcceptable(path), path);
        }
    }

    /// <summary>
    /// There are exactly two storage classes, and adding a third is a decision rather than a drift.
    /// </summary>
    /// <remarks>
    /// Not pedantry. Each class is a place evidence can be and therefore a place it can be looked for;
    /// every one added multiplies the ways an object can be "somewhere else" and the number of
    /// resolution paths a reader has to trust.
    /// </remarks>
    [Fact]
    public void There_are_exactly_two_storage_classes()
    {
        Assert.Equal(
            new[] { RawEvidenceStorageClass.TrackedRepository, RawEvidenceStorageClass.ExternalDurable },
            Enum.GetValues<RawEvidenceStorageClass>());
    }

    /// <summary>
    /// No canonical manifest may carry an absolute path.
    /// </summary>
    /// <remarks>
    /// An address is a content hash plus a root-relative path, and the root comes from configuration.
    /// A manifest that named a machine would stop being verifiable on any other one, which is the
    /// property DOM-3F §16 turns into a gate.
    /// </remarks>
    [Fact]
    public void No_tracked_declaration_carries_an_absolute_path()
    {
        var declarations = Path.Combine(RawArchiveRoot.Anchor(), "declarations");

        Assert.True(Directory.Exists(declarations));

        string[] names =
        [
            "raw-evidence-manifest.json",
            "raw-evidence-loss-ledger.json",
            "raw-evidence-recovery-dom3e.json",
            "eodhd-bulk-recovery-candidates.json",
            "split-archive-manifest-2021-2026.json",
        ];

        foreach (var name in names)
        {
            var path = Path.Combine(declarations, name);

            Assert.True(File.Exists(path), name);

            var text = File.ReadAllText(path);

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/home/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ExternalRootPath\":", text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The store computes the hash it stores under; it never accepts one.
    /// </summary>
    /// <remarks>
    /// The one way a content-addressed archive can lie is to file one document under another's name.
    /// It cannot here, because no write method takes a hash.
    /// </remarks>
    [Fact]
    public void No_write_path_accepts_a_caller_supplied_content_hash()
    {
        var writes = typeof(ExternalRawEvidenceStore)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.Name.Contains("Write", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(writes);

        foreach (var method in writes)
        {
            Assert.DoesNotContain(
                method.GetParameters(),
                parameter => parameter.ParameterType == typeof(AI.Investment.Domain.Ingestion.ContentHash));
        }
    }

    /// <summary>
    /// Normalisation cannot precede verified persistence, because the store can refuse.
    /// </summary>
    /// <remarks>
    /// The invariant is an ordering and hard to assert directly. What can be asserted is the property
    /// that makes it enforceable: writing can fail, with types whose whole purpose is to stop the
    /// caller, so nothing downstream can proceed on bytes that were never verifiably stored.
    /// </remarks>
    [Fact]
    public void Raw_persistence_can_refuse_and_stop_everything_downstream()
    {
        var assembly = typeof(ExternalRawEvidenceStore).Assembly;

        foreach (var type in new[]
        {
            typeof(RawEvidenceStoreUnavailableException),
            typeof(RawEvidencePersistenceException),
            typeof(MissingRawEvidenceException),
            typeof(RawEvidenceAddressException),
            typeof(VolatileEvidenceRootException),
        })
        {
            Assert.Equal(assembly, type.Assembly);
            Assert.True(typeof(Exception).IsAssignableFrom(type), type.Name);
        }
    }
}
