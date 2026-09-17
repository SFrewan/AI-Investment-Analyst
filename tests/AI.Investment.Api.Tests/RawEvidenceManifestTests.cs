using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the master manifest describes the archive exactly, and the loss ledger describes the gap
/// honestly.
/// </summary>
/// <remarks>
/// <para>
/// The two documents answer different questions and must not be allowed to blur. The manifest says
/// what this repository holds; the ledger says what it held and no longer holds. Between them they
/// account for every raw document any ingestion run names, and nothing may appear in both.
/// </para>
/// <para>
/// <strong>The ledger is not a payload store.</strong> It carries hashes, sources, subjects and the
/// windows the runs asked for - never bytes, never a reconstruction, never a substitute. A future
/// reacquisition that returns matching bytes can close an entry; one that returns different bytes
/// is new evidence with its own address and closes nothing.
/// </para>
/// </remarks>
public sealed class RawEvidenceManifestTests
{
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";

    /// <summary>Field names that would mean the ledger had started holding content.</summary>
    private static readonly string[] PayloadBearingNames =
        ["Payload", "Bytes", "Content", "Replacement", "Substitute"];

    private static JsonElement Read(string relative)
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    // ---- the master manifest -------------------------------------------------------------------

    /// <summary>Every object the manifest names is present, the right size and the right bytes.</summary>
    [Fact]
    public void Every_manifest_object_is_present_and_hashes_correctly()
    {
        var manifest = Read(ManifestPath);
        var root = RawArchiveRoot.Resolve(manifest.GetProperty("DurableRoot").GetString()!);
        var objects = manifest.GetProperty("Objects").EnumerateArray().ToList();

        Assert.Equal(manifest.GetProperty("ObjectCount").GetInt32(), objects.Count);
        Assert.NotEmpty(objects);

        var total = 0L;

        foreach (var entry in objects)
        {
            var relative = entry.GetProperty("ArchiveRelativePath").GetString()!;
            var sha = entry.GetProperty("Sha256").GetString()!;
            var size = entry.GetProperty("SizeBytes").GetInt32();
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(File.Exists(path), relative);

            var bytes = File.ReadAllBytes(path);

            Assert.Equal(size, bytes.Length);
            Assert.Equal(sha, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            Assert.Equal(sha, Path.GetFileNameWithoutExtension(relative));

            total += size;
        }

        Assert.Equal(manifest.GetProperty("TotalBytes").GetInt64(), total);
    }

    /// <summary>The manifest's own stated rule, applied to its own entries, reproduces its digest.</summary>
    [Fact]
    public void The_master_manifest_digest_reproduces_from_its_own_entries()
    {
        var manifest = Read(ManifestPath);

        var ordered = manifest.GetProperty("Objects").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Sha256").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-manifest@1").Append('\n');
        builder.Append(manifest.GetProperty("ObjectCount").GetInt32()).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("ArchiveRelativePath").GetString())
                .Append('\t')
                .Append(ordered[index].GetProperty("SizeBytes").GetInt32())
                .Append('\t')
                .Append(ordered[index].GetProperty("Sha256").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            manifest.GetProperty("MasterRawEvidenceManifestDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());
    }

    /// <summary>The manifest binds the split archive and the loss ledger by digest, not by hope.</summary>
    [Fact]
    public void The_master_manifest_binds_the_split_archive_and_the_loss_ledger()
    {
        var manifest = Read(ManifestPath);

        Assert.Equal(
            Read(DurableSplitArchive.ManifestRelativePath).GetProperty("SourceArchiveManifestDigest").GetString(),
            manifest.GetProperty("BoundSplitArchiveManifestDigest").GetString());

        Assert.Equal(
            Read(LedgerPath).GetProperty("LossLedgerDigest").GetString(),
            manifest.GetProperty("BoundLossLedgerDigest").GetString());
    }

    /// <summary>
    /// No canonical declaration names a machine.
    /// </summary>
    /// <remarks>
    /// Checked as text over the whole file rather than field by field, because the failure this
    /// guards against is a path leaking into a field nobody thought to check.
    /// </remarks>
    [Fact]
    public void No_declaration_contains_a_machine_specific_absolute_path()
    {
        foreach (var relative in new[] { ManifestPath, LedgerPath, DurableSplitArchive.ManifestRelativePath })
        {
            var text = File.ReadAllText(Path.Combine(
                DurableSplitArchive.Anchor(),
                relative.Replace('/', Path.DirectorySeparatorChar)));

            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/home/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Users\\\\", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Nothing durable lives under a directory a build regenerates.</summary>
    [Fact]
    public void The_durable_root_the_manifest_names_is_durable()
    {
        var manifest = Read(ManifestPath);
        var configured = manifest.GetProperty("DurableRoot").GetString()!;

        Assert.Equal(DurableEvidenceRoot.RepositoryRelativePath, configured);
        Assert.True(DurableEvidenceRoot.IsDurable(RawArchiveRoot.Resolve(configured)));
    }

    // ---- the loss ledger -----------------------------------------------------------------------

    /// <summary>The ledger's own rule reproduces its own digest.</summary>
    [Fact]
    public void The_loss_ledger_digest_reproduces_from_its_own_entries()
    {
        var ledger = Read(LedgerPath);

        var ordered = ledger.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("ContentHash").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-loss-ledger@1").Append('\n');
        builder.Append(ledger.GetProperty("MissingCount").GetInt32()).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("ContentHash").GetString())
                .Append('\t')
                .Append(ordered[index].GetProperty("Source").GetString())
                .Append('\t')
                .Append(ordered[index].GetProperty("Category").GetString())
                .Append('\t')
                .Append(ordered[index].GetProperty("Subject").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(ordered.Count, ledger.GetProperty("MissingCount").GetInt32());
        Assert.Equal(
            ledger.GetProperty("LossLedgerDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());
    }

    /// <summary>
    /// A ledger entry is a statement of absence and holds no bytes.
    /// </summary>
    /// <remarks>
    /// The temptation this forecloses is a well-meant one: filling the gap with a later download,
    /// or with a re-serialisation of the observations that were normalised from the original. Both
    /// would turn a truthful record of loss into a false record of possession.
    /// </remarks>
    [Fact]
    public void No_ledger_entry_carries_a_payload_or_a_substitute()
    {
        var ledger = Read(LedgerPath);

        foreach (var entry in ledger.GetProperty("Entries").EnumerateArray())
        {
            Assert.Equal("MissingOriginalBytes", entry.GetProperty("RecoveryStatus").GetString());

            foreach (var property in entry.EnumerateObject())
            {
                Assert.DoesNotContain(property.Name, PayloadBearingNames);
            }
        }

        Assert.Equal("OriginalBytesNotFoundInKnownStorage", ledger.GetProperty("SearchStatement").GetString());
        Assert.NotEmpty(ledger.GetProperty("SearchedLocations").EnumerateArray());
    }

    /// <summary>
    /// Nothing is both held and lost.
    /// </summary>
    /// <remarks>
    /// The strongest single check on both documents. A hash in the manifest is a document whose
    /// bytes are on disk; a hash in the ledger is one whose bytes are not. An overlap would mean one
    /// of the two is lying, and it would not be visible from either document alone.
    /// </remarks>
    [Fact]
    public void The_manifest_and_the_ledger_never_claim_the_same_document()
    {
        var held = Read(ManifestPath).GetProperty("Objects").EnumerateArray()
            .Select(entry => entry.GetProperty("Sha256").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var lost = Read(LedgerPath).GetProperty("Entries").EnumerateArray()
            .Select(entry => entry.GetProperty("ContentHash").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(held.Intersect(lost, StringComparer.Ordinal));
    }

    /// <summary>The exact-recovery rule is stated, because a future stage will act on it.</summary>
    [Fact]
    public void The_exact_recovery_rule_is_recorded_in_the_ledger()
    {
        var rule = Read(LedgerPath).GetProperty("ExactRecoveryRule").GetString()!;

        Assert.Contains("ExactRecoveredOriginalContent", rule, StringComparison.Ordinal);
        Assert.Contains("NEW evidence", rule, StringComparison.Ordinal);
        Assert.Contains("never replace", rule, StringComparison.OrdinalIgnoreCase);
    }
}
