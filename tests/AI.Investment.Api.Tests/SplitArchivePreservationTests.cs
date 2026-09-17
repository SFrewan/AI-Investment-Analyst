using System.Security.Cryptography;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the archived split evidence is still there, still the same bytes, and still somewhere a
/// build cannot remove.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These are the assertions DOM-3C was created to make possible.</strong> The seventy-four
/// documents that state the exact split ratios existed only under
/// <c>tests/AI.Investment.Api.Tests/bin/Release/net8.0/archive</c> - a directory git ignores and a
/// rebuild removes - so nothing could assert anything about them that would survive a clean. They
/// are now tracked, and every claim the manifest makes about them is checked here against the bytes.
/// </para>
/// <para>
/// <strong>Nothing here is skippable.</strong> There is no database, no provider and no network;
/// the only way any of it can fail is that the evidence changed or went missing, and neither is a
/// condition to pass over quietly.
/// </para>
/// </remarks>
public sealed class SplitArchivePreservationTests
{
    /// <summary>The count the manifest declares, and the count on disk, are both seventy-four.</summary>
    [Fact]
    public void The_durable_archive_holds_every_document_the_manifest_declares()
    {
        var archive = DurableSplitArchive.Read();

        Assert.Equal(74, archive.DocumentCount);
        Assert.Equal(74, archive.Documents.Count);
        Assert.Equal(74, archive.Documents.Select(document => document.Sha256).Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// Every document hashes to its own name and to the manifest's record of it.
    /// </summary>
    /// <remarks>
    /// <see cref="DurableSplitArchive.Read"/> throws on a mismatch, so reaching this assertion is
    /// already most of the proof; the hashes are recomputed here as well so the failure message
    /// names the document rather than the reader.
    /// </remarks>
    [Fact]
    public void Every_document_hashes_to_its_own_name()
    {
        var archive = DurableSplitArchive.Read();
        var root = DurableSplitArchive.Location();

        foreach (var document in archive.Documents)
        {
            var path = Path.Combine(root, document.ArchiveRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var bytes = File.ReadAllBytes(path);

            Assert.Equal(document.SizeBytes, bytes.Length);
            Assert.Equal(document.Sha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            Assert.Equal(document.Sha256, Path.GetFileNameWithoutExtension(document.ArchiveRelativePath));
        }
    }

    /// <summary>The manifest's own rule, applied to its own entries, reproduces its own digest.</summary>
    /// <remarks>
    /// A manifest whose stated digest rule does not reproduce its stated digest is not verifiable
    /// evidence, only a document that looks like it. The rule this recomputes is the one written in
    /// the manifest's <c>DigestRule</c> field in words.
    /// </remarks>
    [Fact]
    public void The_manifest_digest_reproduces_from_the_documents()
    {
        var archive = DurableSplitArchive.Read();

        Assert.Equal(archive.SourceArchiveManifestDigest, archive.RecomputedDigest);
        Assert.Equal(
            "712772ee90422e0b3ca12dcda430a7c29b54030a1f955bcb236d062d57b4b95f",
            archive.SourceArchiveManifestDigest);
    }

    /// <summary>
    /// Git is told, narrowly, not to touch these bytes.
    /// </summary>
    /// <remarks>
    /// The archive survived <c>* text=auto</c> until now only by git's binary heuristic, and ten of
    /// the eighteen documents already tracked contain LF - so the protection was incidental rather
    /// than stated. The rule asserted here is the smallest one that states it, and the test also
    /// checks that the repository-wide behaviour was not changed to get it: <c>* text=auto</c> must
    /// still be there.
    /// </remarks>
    [Fact]
    public void The_archive_is_marked_binary_without_changing_repository_line_endings()
    {
        var attributes = File.ReadAllLines(Path.Combine(DurableSplitArchive.Anchor(), ".gitattributes"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();

        Assert.Contains("src/AI.Investment.Api/archive/** -text", attributes);
        Assert.Contains("* text=auto", attributes);
    }

    /// <summary>
    /// The evidence does not live anywhere a build can remove.
    /// </summary>
    /// <remarks>
    /// This is the whole of the clean/build survival claim that can be asserted from inside a test:
    /// a directory outside every disposable location cannot be emptied by cleaning or rebuilding.
    /// The clean itself was executed once, in DOM-3C, with the build-output copy deleted and all
    /// seventy-four documents re-verified afterwards.
    /// </remarks>
    [Fact]
    public void The_archive_lives_outside_every_disposable_location()
    {
        var location = DurableSplitArchive.Location();
        var anchor = DurableSplitArchive.Anchor();

        Assert.StartsWith(anchor, location, StringComparison.Ordinal);

        var relative = Path.GetRelativePath(anchor, location).Replace('\\', '/');

        Assert.Equal("src/AI.Investment.Api/archive", relative);

        foreach (var segment in relative.Split('/'))
        {
            Assert.NotEqual("bin", segment);
            Assert.NotEqual("obj", segment);
            Assert.NotEqual("artifacts", segment);
            Assert.NotEqual("TestResults", segment);
        }
    }

    /// <summary>
    /// Seventy-four documents, seventy-three symbols, ninety-five split entries, one empty response.
    /// </summary>
    /// <remarks>
    /// The arithmetic is the point. A document that answered "this symbol has no splits" is the
    /// two-byte body <c>[]</c>, and because the archive is content-addressed every such answer is
    /// the same document - so the counts only reconcile if the empty one is bound to no symbol at
    /// all. Asserting the reconciliation catches a future binding that quietly attached it to one.
    /// </remarks>
    [Fact]
    public void The_documents_reconcile_with_the_landed_split_corpus()
    {
        var archive = DurableSplitArchive.Read();

        var bound = archive.Documents.Where(document => document.SubjectIdentifier is not null).ToList();

        Assert.Equal(73, bound.Count);
        Assert.Equal(73, bound.Select(document => document.SubjectIdentifier!).Distinct(StringComparer.Ordinal).Count());
        Assert.Single(archive.Documents, document => document.SubjectIdentifier is null);
        Assert.Equal(95, archive.Splits.Count);
        Assert.Equal(95, bound.Sum(document => document.Entries.Count));
    }

    /// <summary>
    /// Every archived ratio is a pair of exact halves, and every one of them is usable.
    /// </summary>
    /// <remarks>
    /// The halves are parsed by the production <c>@2</c> parser, so this also asserts that the
    /// parser still accepts every form the vendor actually used - including the six-decimal
    /// trailing zeros it writes, which must not change the canonical text.
    /// </remarks>
    [Fact]
    public void Every_archived_ratio_states_two_usable_halves()
    {
        foreach (var (symbol, effective, ratio) in DurableSplitArchive.Read().Splits)
        {
            Assert.True(ratio.Numerator > 0m, $"{symbol} {effective}");
            Assert.True(ratio.Denominator > 0m, $"{symbol} {effective}");
            Assert.NotEqual(ratio.Numerator, ratio.Denominator);
            Assert.DoesNotContain(".000000", ratio.Canonical, StringComparison.Ordinal);
        }
    }
}
