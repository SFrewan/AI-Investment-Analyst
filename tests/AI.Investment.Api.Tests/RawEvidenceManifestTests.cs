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

    /// <summary>
    /// Every object the manifest names is accounted for: tracked ones on disk, external ones by address.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The two classes are checked differently, and have to be.</strong> A TrackedRepository
    /// object is in this checkout, so its bytes are hashed here. An ExternalDurable object lives in a
    /// directory the operator configures, which a test run does not have and must not require - so
    /// what is asserted is everything the manifest can be held to without it: the address is
    /// well formed, it names its own hash, it is not resolvable inside the repository, and its size
    /// is recorded.
    /// </para>
    /// <para>
    /// Verifying external bytes against a real root is DOM-3G's external object audit, which ran with
    /// one configured and checked all 377.
    /// </para>
    /// </remarks>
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
            var sha = entry.GetProperty("Sha256").GetString()!;
            var size = entry.GetProperty("SizeBytes").GetInt32();
            var relative = entry.GetProperty("RelativeObjectPath").GetString()!;

            total += size;

            Assert.False(Path.IsPathRooted(relative), relative);
            Assert.DoesNotContain("..", relative, StringComparison.Ordinal);
            Assert.Equal(sha, Path.GetFileNameWithoutExtension(relative));

            if (entry.GetProperty("StorageClass").GetString() == "ExternalDurable")
            {
                Assert.Equal(JsonValueKind.Null, entry.GetProperty("ArchiveRelativePath").ValueKind);
                Assert.StartsWith("sha256/", relative, StringComparison.Ordinal);
                Assert.False(File.Exists(Path.Combine(root, sha[..2], sha[2..4], sha + ".bin")), sha);

                continue;
            }

            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(File.Exists(path), relative);

            var bytes = File.ReadAllBytes(path);

            Assert.Equal(size, bytes.Length);
            Assert.Equal(sha, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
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

        builder.Append("raw-evidence-manifest@2").Append('\n');
        builder.Append(manifest.GetProperty("ObjectCount").GetInt32()).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("RelativeObjectPath").GetString())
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
    /// Nothing is both held and lost without a recorded recovery saying why.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The strongest single check on both documents. A hash in the manifest is a document whose
    /// bytes are on disk; a hash in the ledger is one whose bytes were not. An unexplained overlap
    /// means one of the two is lying, and it would not be visible from either document alone.
    /// </para>
    /// <para>
    /// <strong>DOM-3E made overlap legitimate, and only in one shape.</strong> As written for DOM-3D
    /// this forbade overlap outright, which was right while nothing had ever been recovered; the
    /// probe then recovered originals byte-for-byte and the assertion began failing on a state that
    /// is true. The rule is narrowed rather than dropped: an overlap is permitted exactly when
    /// <c>declarations/raw-evidence-recovery-dom3e.json</c> records that hash as an
    /// <c>ExactRecovery</c>. That is the additive model made enforceable - the ledger keeps saying
    /// the bytes were missing at DOM-3D, which stays true, and the only way a document may also be
    /// held is if a recovery record explains it.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_manifest_and_the_ledger_only_overlap_where_a_recovery_explains_it()
    {
        var held = Read(ManifestPath).GetProperty("Objects").EnumerateArray()
            .Select(entry => entry.GetProperty("Sha256").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var lost = Read(LedgerPath).GetProperty("Entries").EnumerateArray()
            .Select(entry => entry.GetProperty("ContentHash").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var recoveryPath = Path.Combine(
            DurableSplitArchive.Anchor(),
            "declarations",
            "raw-evidence-recovery-dom3e.json");

        var recovered = new HashSet<string>(StringComparer.Ordinal);

        if (File.Exists(recoveryPath))
        {
            var recovery = JsonDocument.Parse(File.ReadAllBytes(recoveryPath)).RootElement;

            foreach (var entry in recovery.GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery"))
            {
                recovered.Add(entry.GetProperty("ExpectedSha256").GetString()!);
            }

            // An incidental recovery is a ledger entry that came back byte-for-byte inside a
            // document fetched for a different target. It cost no extra request, and it explains an
            // overlap exactly as well as a targeted one does.
            foreach (var entry in recovery.GetProperty("IncidentalExactRecoveries").EnumerateArray())
            {
                recovered.Add(entry.GetProperty("ContentHash").GetString()!);
            }
        }

        // DOM-3G recovered 222 more, into the external store. They explain an overlap exactly as a
        // DOM-3E one does: the ledger still says the bytes were missing at DOM-3D, and a recovery
        // record says they were obtained again afterwards.
        var bulkPath = Path.Combine(
            DurableSplitArchive.Anchor(),
            "declarations",
            "raw-evidence-recovery-dom3g-eodhd.json");

        if (File.Exists(bulkPath))
        {
            foreach (var entry in JsonDocument.Parse(File.ReadAllBytes(bulkPath)).RootElement
                .GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery"))
            {
                recovered.Add(entry.GetProperty("ExpectedSha256").GetString()!);
            }
        }

        // DOM-3H's SEC canary likewise. It records the recovered hash as the RETURNED one, because a
        // response is checked against every missing hash for its CIK rather than only the row that
        // selected it - so an incidental match is closed under the hash that actually came back.
        var canaryPath = Path.Combine(
            DurableSplitArchive.Anchor(),
            "declarations",
            "raw-evidence-recovery-dom3h-sec-companyprofile.json");

        if (File.Exists(canaryPath))
        {
            foreach (var entry in JsonDocument.Parse(File.ReadAllBytes(canaryPath)).RootElement
                .GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery"))
            {
                recovered.Add(entry.GetProperty("ReturnedSha256").GetString()!);
            }
        }

        // DOM-3I's companyfacts canary, on the same rule. Its DuplicateOfExistingRecovery outcome is
        // deliberately NOT included: those responses matched hashes an earlier stage had already
        // recovered, so the earlier record is what explains the overlap and counting them here would
        // say two stages recovered one document.
        var factsPath = Path.Combine(
            DurableSplitArchive.Anchor(),
            "declarations",
            "raw-evidence-recovery-dom3i-sec-financialstatements.json");

        if (File.Exists(factsPath))
        {
            foreach (var entry in JsonDocument.Parse(File.ReadAllBytes(factsPath)).RootElement
                .GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery"))
            {
                recovered.Add(entry.GetProperty("ReturnedSha256").GetString()!);
            }
        }

        // DOM-3J's market-wide frames, on the same rule. A frame is keyed by the returned hash for the
        // same reason DOM-3H and DOM-3I are: a response is checked against every still-missing original
        // in the category, not only the target that asked for it.
        var framesPath = Path.Combine(
            DurableSplitArchive.Anchor(),
            "declarations",
            "raw-evidence-recovery-dom3j-market-wide-disclosure.json");

        if (File.Exists(framesPath))
        {
            foreach (var entry in JsonDocument.Parse(File.ReadAllBytes(framesPath)).RootElement
                .GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery"))
            {
                recovered.Add(entry.GetProperty("ReturnedSha256").GetString()!);
            }
        }

        // DOM-4A held six lost originals WITHOUT recovering them, and the distinction is the point.
        // It asked eleven issuers for their filing indexes to obtain pointers for identity work; six
        // of those documents came back byte-identical to a lost CompanyProfile original. The bytes are
        // held and the match is exact, so the overlap is real - but the recovery campaign is paused,
        // those CIKs were chosen for identity reasons rather than by any recovery rule, and DOM-4A has
        // no mandate to move a category remainder. Crediting them here would have inflated the
        // recovered total by six on the strength of a coincidence nobody authorised. So they are
        // listed in the identity evidence as incidentally held, they close nothing, and this rule
        // accepts an overlap that a declaration explains rather than only one a recovery claims.
        var incidentallyHeld = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relative in new[]
        {
            "security-identity-evidence-dom4a.json",
            "security-identity-evidence-dom4b.json",
        })
        {
            var incidentalPath = Path.Combine(DurableSplitArchive.Anchor(), "declarations", relative);

            if (!File.Exists(incidentalPath))
            {
                continue;
            }

            var evidence = JsonDocument.Parse(File.ReadAllBytes(incidentalPath)).RootElement;

            if (evidence.TryGetProperty("IncidentallyHeldLostOriginals", out var incidental))
            {
                foreach (var entry in incidental.EnumerateArray())
                {
                    incidentallyHeld.Add(entry.GetProperty("Sha256").GetString()!);
                }
            }
        }

        var unexplained = held.Intersect(lost, StringComparer.Ordinal)
            .Where(hash => !incidentallyHeld.Contains(hash))
            .Where(hash => !recovered.Contains(hash))
            .ToList();

        Assert.True(
            unexplained.Count == 0,
            "A document cannot be both held and lost unless a recovery record says it was recovered "
            + "exactly. Unexplained: " + string.Join(", ", unexplained));

        // And the converse: every recorded exact recovery really is held now.
        Assert.All(recovered, hash => Assert.Contains(hash, held));

        // The incidental six are held and are NOT recovered. If a later stage decides to credit them
        // it must say so in a recovery declaration, and this assertion is what will notice.
        Assert.All(incidentallyHeld, hash => Assert.DoesNotContain(hash, recovered));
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
