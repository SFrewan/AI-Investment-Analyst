using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rule that stops a per-stage test from pinning the live manifest digest again.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Five stages wrote this bug and five reports described it.</strong> DOM-3I, DOM-3J, DOM-4A,
/// DOM-4B and DOM-4C each asserted that its own recorded <c>MasterRawEvidenceManifestDigestAfter</c>
/// equalled the manifest as it stood - true only until the next stage acquired anything. Every stage
/// fixed its predecessor and then wrote it again for itself, which is the clearest evidence available
/// that a warning in prose does not prevent a repeat.
/// </para>
/// <para>
/// So the prohibition is a test. A stage's test file may pin its own recorded constants and may check
/// the link to its predecessor; only <c>RawEvidenceManifestChainTests</c> may name the live digest,
/// and it derives the tip from the chain rather than hard-coding which stage is last.
/// </para>
/// </remarks>
public sealed class ManifestChainRuleTests
{
    private const string TestDirectory = "tests/AI.Investment.Api.Tests";

    /// <summary>The one file allowed to compare a recorded digest with the live manifest.</summary>
    private const string ChainTest = "RawEvidenceManifestChainTests.cs";

    /// <summary>The manifest's own tests legitimately read the live digest to reproduce it.</summary>
    private const string ManifestTest = "RawEvidenceManifestTests.cs";

    private static string Directory_() =>
        Path.Combine(RawArchiveRoot.Anchor(), TestDirectory.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// No stage test asserts its own recorded "after" against the live manifest digest.
    /// </summary>
    /// <remarks>
    /// Detected structurally rather than by name: a file that mentions both the recorded digest field
    /// and a read of the manifest's live digest is doing the thing that broke five times, unless it is
    /// the one file whose job that is.
    /// </remarks>
    [Fact]
    public void No_stage_test_pins_the_live_manifest_digest()
    {
        var directory = Directory_();

        Assert.True(System.IO.Directory.Exists(directory), TestDirectory);

        var offenders = new List<string>();

        foreach (var path in System.IO.Directory.EnumerateFiles(directory, "*.cs"))
        {
            var name = Path.GetFileName(path);

            if (string.Equals(name, ChainTest, StringComparison.Ordinal)
                || string.Equals(name, ManifestTest, StringComparison.Ordinal))
            {
                continue;
            }

            var source = File.ReadAllText(path);

            var recordsOwnDigest = source.Contains("MasterRawEvidenceManifestDigestAfter", StringComparison.Ordinal);

            // The live read: the manifest document's own scalar, not a stage's recorded copy.
            var readsLiveDigest = source.Contains("GetProperty(\"MasterRawEvidenceManifestDigest\")", StringComparison.Ordinal);

            if (recordsOwnDigest && readsLiveDigest)
            {
                offenders.Add(name);
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A stage test may pin its own recorded digests and may check the link to its predecessor, "
            + "but only RawEvidenceManifestChainTests may compare one against the live manifest - that "
            + "assertion is true only while the stage is the last one, and it has broken five times. "
            + "Offending file(s): " + string.Join(", ", offenders));
    }

    /// <summary>The chain test exists, names the live digest once, and derives its own tip.</summary>
    [Fact]
    public void The_chain_test_owns_the_live_comparison_and_finds_its_own_tip()
    {
        var source = File.ReadAllText(Path.Combine(Directory_(), ChainTest));

        // The tip comes from the chain, not from a stage name written into the assertion.
        Assert.Contains("Chain[^1]", source, StringComparison.Ordinal);
        Assert.Contains("GetProperty(\"MasterRawEvidenceManifestDigest\")", source, StringComparison.Ordinal);

        // Exactly one live read, so there is one place to reason about.
        Assert.Equal(
            1,
            source.Split("GetProperty(\"MasterRawEvidenceManifestDigest\")").Length - 1);

        // And the chain really is walked pairwise rather than spot-checked.
        Assert.Contains("Chain[index - 1]", source, StringComparison.Ordinal);
        Assert.Contains("previous.After, current.Before", source, StringComparison.Ordinal);
    }
}
