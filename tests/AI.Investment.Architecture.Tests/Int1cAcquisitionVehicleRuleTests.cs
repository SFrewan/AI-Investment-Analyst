using System.Reflection;
using System.Xml.Linq;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// INT-1C″'s rules: an acquisition that can keep what it obtains, and cannot pretend otherwise.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Each of these corresponds to something that actually happened.</strong> INT-1C′ ran an
/// acquisition from a test assembly and the assembly's archive isolation sent 56 MB of SEC evidence
/// into build output; a seven-check storage preflight passed while the writer used a different
/// store; and twenty-four ingestion runs recorded <c>Succeeded</c> beside twenty-four
/// <c>payload-missing</c> quarantines and no observations.
/// </para>
/// <para>
/// The guards are written against the compiled assemblies and the project files rather than
/// against source text, so a rename, a new overload or an indirect reference is caught as readily
/// as a literal one.
/// </para>
/// </remarks>
public sealed class Int1cAcquisitionVehicleRuleTests
{
    private static string Repository() => RawArchiveRoot.Anchor();

    private static string ToolProject() =>
        Path.Combine(Repository(), "tools", "int1c-acquisition", "int1c-acquisition.csproj");

    // ---- the vehicle is outside the test assemblies -------------------------------------------

    /// <summary>The operational acquisition tool exists, outside every test assembly.</summary>
    /// <remarks>
    /// The whole architectural correction. A tool has no <c>[ModuleInitializer]</c> pinning its
    /// archive into build output, because it is not a test assembly and nothing in one can reach
    /// it.
    /// </remarks>
    [Fact]
    public void The_operational_acquisition_vehicle_is_a_tool_and_not_a_test()
    {
        Assert.True(File.Exists(ToolProject()), "tools/int1c-acquisition/int1c-acquisition.csproj");

        var path = ToolProject().Replace('\\', '/');

        Assert.Contains("/tools/", path, StringComparison.Ordinal);
        Assert.DoesNotContain("/tests/", path, StringComparison.Ordinal);
    }

    /// <summary>
    /// The tool references no test assembly, directly or transitively.
    /// </summary>
    /// <remarks>
    /// Read out of the project reference graph rather than asserted. A tool that referenced a test
    /// project would inherit its module initialisers - which is precisely how the archive root got
    /// redirected in the first place - and the reference would look harmless in a diff.
    /// </remarks>
    [Fact]
    public void The_operational_tool_references_no_test_assembly()
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offenders = new List<string>();

        Walk(ToolProject(), visited, offenders);

        Assert.True(visited.Count > 1, "the reference walk found nothing, so it is not looking");
        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    private static void Walk(string project, HashSet<string> visited, List<string> offenders)
    {
        if (!visited.Add(Path.GetFullPath(project)) || !File.Exists(project))
        {
            return;
        }

        var name = Path.GetFileNameWithoutExtension(project);

        if (name.Contains("Test", StringComparison.OrdinalIgnoreCase))
        {
            offenders.Add(name);
            return;
        }

        var directory = Path.GetDirectoryName(project)!;

        foreach (var reference in XDocument.Load(project)
            .Descendants("ProjectReference")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            Walk(Path.GetFullPath(Path.Combine(directory, reference!.Replace('\\', Path.DirectorySeparatorChar))),
                visited,
                offenders);
        }
    }

    /// <summary>
    /// The test-archive isolation is still a test-assembly concern and reaches nothing shipped.
    /// </summary>
    /// <remarks>
    /// The repair isolates operational code from the test behaviour; it does not weaken the test
    /// behaviour. A <c>TestArchiveRoot</c> that had migrated into a shipped assembly would be
    /// aiming every host at build output.
    /// </remarks>
    [Fact]
    public void The_test_archive_isolation_lives_only_in_a_test_assembly()
    {
        foreach (var assembly in new[]
        {
            typeof(FileSystemRawResponseArchive).Assembly,
            typeof(IngestionGateway).Assembly,
        })
        {
            Assert.DoesNotContain(
                assembly.GetTypes(),
                type => type.Name.Contains("TestArchiveRoot", StringComparison.Ordinal));

            Assert.DoesNotContain(
                assembly.GetReferencedAssemblies(),
                reference => reference.Name?.Contains("Tests", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    // ---- storage is one resolved target, shared -----------------------------------------------------

    /// <summary>
    /// Both the preflight and the archive writer can state their destination in the same terms.
    /// </summary>
    /// <remarks>
    /// This is what makes the comparison possible at all. Before it, neither side could say where
    /// it would write in a form the other could be checked against.
    /// </remarks>
    [Fact]
    public void The_preflight_and_the_writer_both_describe_an_effective_store()
    {
        foreach (var type in new[] { typeof(AcquisitionStoragePreflight), typeof(FileSystemRawResponseArchive) })
        {
            var describe = type.GetMethod("Describe", BindingFlags.Public | BindingFlags.Instance);

            Assert.NotNull(describe);
            Assert.Equal(typeof(EffectiveStorageDescriptor), describe!.ReturnType);
            Assert.Empty(describe.GetParameters());
        }
    }

    /// <summary>Authoritative acquisition requires the external durable store, and nothing else.</summary>
    [Fact]
    public void Only_an_external_durable_non_fixture_store_is_authoritative()
    {
        foreach (var storageClass in Enum.GetValues<RawEvidenceStorageClass>())
        {
            foreach (var synthetic in new[] { true, false })
            {
                var descriptor = new EffectiveStorageDescriptor(
                    storageClass, @"C:\AIInvestmentEvidence", synthetic, IsContentAddressed: true);

                Assert.Equal(
                    storageClass == RawEvidenceStorageClass.ExternalDurable && !synthetic,
                    descriptor.IsAuthoritative);
            }
        }
    }

    /// <summary>The gate refuses a mismatch, and its rules are named rather than anonymous.</summary>
    [Fact]
    public void Provider_dispatch_is_blocked_on_a_storage_mismatch()
    {
        var verified = new EffectiveStorageDescriptor(
            RawEvidenceStorageClass.ExternalDurable, @"C:\Evidence", false, true);

        var writer = verified with { EffectiveRoot = @"C:\Elsewhere" };

        Assert.False(AuthoritativeAcquisitionGate.Permits(verified, writer, preflightPassed: true));
        Assert.True(AuthoritativeAcquisitionGate.Permits(verified, verified, preflightPassed: true));
        Assert.False(AuthoritativeAcquisitionGate.Permits(verified, verified, preflightPassed: false));
    }

    // ---- success means the evidence was kept -----------------------------------------------------------

    /// <summary>
    /// The gateway names a rule for an unretrievable payload, and reads the payload back.
    /// </summary>
    /// <remarks>
    /// Asserted on the compiled IL: the store call must be followed by a retrieve call in the same
    /// method, because a read-back that was deleted as redundant would restore the exact defect
    /// this stage exists to close.
    /// </remarks>
    [Fact]
    public void A_terminal_success_requires_a_retrievable_payload()
    {
        Assert.False(string.IsNullOrWhiteSpace(IngestionGateway.PayloadRetrievableRule));

        var archive = typeof(IRawResponseArchive);

        var store = archive.GetMethod(nameof(IRawResponseArchive.StoreAsync))!.MetadataToken;
        var retrieve = archive.GetMethod(nameof(IRawResponseArchive.RetrieveAsync))!.MetadataToken;

        // Both calls must appear in one compiled body: the state machine the fetch loop compiles
        // into. Checking the type as a whole would pass if the read-back had been moved somewhere
        // that never runs on the store path.
        var storesAndRetrieves = Bodies(typeof(IngestionGateway))
            .Select(body => CallTokens(body).ToHashSet())
            .Any(tokens => tokens.Contains(store) && tokens.Contains(retrieve));

        Assert.True(
            storesAndRetrieves,
            "No compiled body in IngestionGateway both stores a payload and reads it back. A run "
            + "that archives without verifying retrieval is the INT-1C′ defect: 24 Succeeded "
            + "runs, 24 payload-missing quarantines and no observations.");
    }

    /// <summary>Every compiled method body of a type, including the async state machines.</summary>
    /// <remarks>
    /// Nested types matter here. An <c>async</c> method's real body lives in a compiler-generated
    /// state machine struct, so a scan of the declaring type alone would find an empty stub.
    /// </remarks>
    private static IEnumerable<byte[]> Bodies(Type type)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var candidate in type.GetNestedTypes(All).Prepend(type))
        {
            foreach (var method in candidate.GetMethods(All).Cast<MethodBase>()
                .Concat(candidate.GetConstructors(All)))
            {
                if (method.GetMethodBody()?.GetILAsByteArray() is { } il)
                {
                    yield return il;
                }
            }
        }
    }

    /// <summary>Every metadata token a call instruction in this IL refers to.</summary>
    private static IEnumerable<int> CallTokens(byte[] il)
    {
        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] is 0x28 or 0x6F or 0x73)
            {
                yield return BitConverter.ToInt32(il, i + 1);
            }
        }
    }
}
