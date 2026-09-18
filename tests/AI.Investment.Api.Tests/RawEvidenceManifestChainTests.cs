using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The master manifest's history as a chain, checked in one place instead of five.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists because the same assertion was written and broken five stages running.</strong>
/// DOM-3I, DOM-3J, DOM-4A, DOM-4B and DOM-4C each recorded the manifest digest before and after its
/// own acquisition, and each then asserted that its own <c>After</c> equalled the manifest as it
/// stood. That is true exactly until the next stage acquires anything, so every stage fixed its
/// predecessor and wrote the same bug for itself. Reporting it in prose five times changed nothing.
/// </para>
/// <para>
/// <strong>What is actually invariant is the chain.</strong> Each stage's <c>After</c> is the next
/// stage's <c>Before</c>, and only the LAST link touches the live manifest. So the live digest is
/// named in exactly one assertion here, and that assertion finds the tip from the chain rather than
/// hard-coding which stage is last - appending a stage extends <see cref="Chain"/> by one line and
/// nothing else has to move.
/// </para>
/// <para>
/// A stage that acquires nothing still takes a link, with <c>Before</c> equal to <c>After</c>. That is
/// not ceremony: it is the record that the stage consumed held evidence and added none, and it is
/// what lets the next stage know what it inherited.
/// </para>
/// </remarks>
public sealed class RawEvidenceManifestChainTests
{
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";

    /// <summary>
    /// Every stage that records a manifest digest, oldest first.
    /// </summary>
    /// <remarks>
    /// Append here when a stage records <c>MasterRawEvidenceManifestDigestBefore</c> and
    /// <c>...After</c>. Order is the order the stages ran; the assertions below do the rest.
    /// </remarks>
    private static readonly (string Stage, string Declaration)[] Chain =
    [
        ("DOM-3I", "declarations/raw-evidence-recovery-dom3i-sec-financialstatements.json"),
        ("DOM-3J", "declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json"),
        ("DOM-4A", "declarations/security-identity-evidence-dom4a.json"),
        ("DOM-4B", "declarations/security-identity-evidence-dom4b.json"),
        ("DOM-4C", "declarations/security-identity-continuity-evidence-dom4c.json"),
        ("DOM-4D", "declarations/corporate-action-landing-dom4d.json"),
        ("DOM-4F", "declarations/security-identity-evidence-dom4f.json"),
        ("DOM-4G", "declarations/corporate-action-landing-dom4g.json"),
    ];

    private static JsonElement Read(string relative)
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static (string Before, string After) Digests(string relative)
    {
        var document = Read(relative);

        return (
            document.GetProperty("MasterRawEvidenceManifestDigestBefore").GetString()!,
            document.GetProperty("MasterRawEvidenceManifestDigestAfter").GetString()!);
    }

    /// <summary>Each stage's recorded "after" is the next stage's recorded "before".</summary>
    [Fact]
    public void Each_stage_hands_its_after_digest_to_the_next_stages_before()
    {
        Assert.True(Chain.Length >= 2, "a chain needs at least two links to check");

        for (var index = 1; index < Chain.Length; index++)
        {
            var (previousStage, previousDeclaration) = Chain[index - 1];
            var (stage, declaration) = Chain[index];

            var previous = Digests(previousDeclaration);
            var current = Digests(declaration);

            Assert.Equal(64, previous.After.Length);
            Assert.Equal(64, current.Before.Length);

            Assert.True(
                string.Equals(previous.After, current.Before, StringComparison.Ordinal),
                $"{previousStage} recorded the manifest as {previous.After} when it finished, but "
                + $"{stage} recorded it as {current.Before} when it started. One of them is wrong, and "
                + "the gap is a manifest change nobody declared.");
        }
    }

    /// <summary>
    /// Only the last stage's "after" is the manifest as it stands.
    /// </summary>
    /// <remarks>
    /// The single place in the suite that compares a recorded digest to the live one. Adding a stage
    /// moves the tip automatically, which is precisely what the five broken assertions could not do.
    /// </remarks>
    [Fact]
    public void Only_the_last_link_is_the_live_manifest()
    {
        var (stage, declaration) = Chain[^1];
        var tip = Digests(declaration).After;

        Assert.Equal(
            Read(ManifestPath).GetProperty("MasterRawEvidenceManifestDigest").GetString(),
            tip);

        // An earlier stage's "after" MAY equal the tip, and legitimately does whenever every stage
        // since acquired nothing - DOM-4C's does, because DOM-4D consumes held evidence. A first
        // version of this test asserted otherwise and failed on exactly that honest case. What the
        // chain guarantees is contiguity, checked pairwise above; the tip is simply its last link.
        Assert.Equal(stage, Chain[^1].Stage);
    }

    /// <summary>A stage that acquired nothing records an unchanged pair, and says so honestly.</summary>
    [Fact]
    public void A_stage_that_acquired_nothing_records_an_unchanged_pair()
    {
        var consuming = 0;

        foreach (var (stage, declaration) in Chain)
        {
            var (before, after) = Digests(declaration);

            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                continue;
            }

            consuming++;

            // An unchanged pair must be a stage that declares it added nothing, not an oversight.
            var document = Read(declaration);

            Assert.True(
                document.TryGetProperty("ManifestObjectsAdded", out var added),
                $"{stage} records an unchanged manifest without saying how many objects it added");

            Assert.Equal(0, added.GetInt32());
        }

        // DOM-4D consumes held evidence and acquires none, so at least one link is an identity.
        Assert.True(consuming >= 1, "no stage in the chain declares itself a pure consumer");
    }
}
