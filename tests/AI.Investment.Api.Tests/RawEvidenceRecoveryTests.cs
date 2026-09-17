using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the DOM-3E recovery probe recorded what actually happened, and could not have recorded
/// anything else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One criterion, and it is arithmetic.</strong> A returned document is the lost original
/// when its SHA-256 equals the hash the loss ledger recorded, and in no other circumstance. The
/// probe found 21 of 43 that way. It also found a document that matches the original's derived
/// observations exactly by count and by date range and is still not the original, which is the case
/// these tests exist to keep separate: semantic equivalence is reported, never promoted.
/// </para>
/// <para>
/// <strong>Nothing historical moved.</strong> The loss ledger is untouched - byte for byte, digest
/// for digest - and the recovery declaration sits beside it rather than editing it. An entry saying
/// both "MissingOriginalBytes" and "recovered" would contradict itself, and the historical fact that
/// these bytes were missing at DOM-3D stays true whatever a provider returned afterwards.
/// </para>
/// </remarks>
public sealed class RawEvidenceRecoveryTests
{
    private const string RecoveryPath = "declarations/raw-evidence-recovery-dom3e.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";

    /// <summary>Words that would mean a credential had reached a tracked declaration.</summary>
    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

    private static JsonElement Read(string relative)
    {
        var path = Path.Combine(DurableSplitArchive.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static List<JsonElement> Entries(string relative, string property) =>
        [.. Read(relative).GetProperty(property).EnumerateArray()];

    // ---- accounting ----------------------------------------------------------------------------

    /// <summary>Every authorised target is accounted for exactly once, under exactly one outcome.</summary>
    [Fact]
    public void All_forty_three_targets_are_accounted_for()
    {
        var recovery = Read(RecoveryPath);
        var entries = Entries(RecoveryPath, "Entries");

        Assert.Equal(43, recovery.GetProperty("TargetCount").GetInt32());
        Assert.Equal(43, entries.Count);
        Assert.Equal(43, entries.Select(entry => entry.GetProperty("ExpectedSha256").GetString()).Distinct(StringComparer.Ordinal).Count());

        var exact = recovery.GetProperty("ExactRecovered").GetInt32();
        var different = recovery.GetProperty("DifferentBytes").GetInt32();
        var failed = recovery.GetProperty("Failed").GetInt32();
        var unreconstructible = recovery.GetProperty("RequestNotReconstructible").GetInt32();

        Assert.Equal(43, exact + different + failed + unreconstructible);

        Assert.Equal(exact, Count(entries, "ExactRecovery"));
        Assert.Equal(different, Count(entries, "NewEvidenceDifferentBytes"));
        Assert.Equal(failed, Count(entries, "RequestFailed"));
        Assert.Equal(unreconstructible, Count(entries, "RequestNotReconstructible"));

        Assert.Equal(37, entries.Count(entry => entry.GetProperty("Source").GetString() == "sec-edgar"));
        Assert.Equal(6, entries.Count(entry => entry.GetProperty("Source").GetString() == "eodhd-eod"));
    }

    /// <summary>Dispatches never exceeded the authorised budget, and nothing was retried.</summary>
    [Fact]
    public void The_probe_stayed_inside_its_authorised_budget()
    {
        var recovery = Read(RecoveryPath);

        Assert.InRange(recovery.GetProperty("DispatchesSent").GetInt32(), 0, 43);
        Assert.Equal(0, recovery.GetProperty("Retries").GetInt32());
    }

    // ---- the one criterion ---------------------------------------------------------------------

    /// <summary>An exact recovery is byte equality and is never anything else.</summary>
    [Fact]
    public void An_exact_recovery_is_byte_equality()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery"))
        {
            Assert.Equal(
                entry.GetProperty("ExpectedSha256").GetString(),
                entry.GetProperty("ReturnedSha256").GetString());

            Assert.Equal("YES", entry.GetProperty("ByteEquivalent").GetString());
        }
    }

    /// <summary>
    /// A different-byte response stays a loss, however similar it looks.
    /// </summary>
    /// <remarks>
    /// The probe returned one document whose record count and date range match the original's
    /// derived observations exactly. It is still recorded as new evidence, and this is the
    /// assertion that keeps it that way.
    /// </remarks>
    [Fact]
    public void A_different_byte_response_is_new_evidence_and_never_a_recovery()
    {
        var different = Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("Outcome").GetString() == "NewEvidenceDifferentBytes")
            .ToList();

        Assert.NotEmpty(different);

        foreach (var entry in different)
        {
            Assert.NotEqual(
                entry.GetProperty("ExpectedSha256").GetString(),
                entry.GetProperty("ReturnedSha256").GetString());

            Assert.Equal("NO", entry.GetProperty("ByteEquivalent").GetString());
            Assert.NotNull(entry.GetProperty("DurableRelativePath").GetString());
        }

        // At least one is semantically equivalent, and it is still not a recovery. That is the point.
        Assert.Contains(different, entry => entry.GetProperty("SemanticallyEquivalent").GetString() == "YES");
    }

    /// <summary>Semantic equivalence never upgrades a mismatched hash.</summary>
    [Fact]
    public void Semantic_equivalence_never_becomes_exact_recovery()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            var byteEquivalent = entry.GetProperty("ByteEquivalent").GetString();
            var outcome = entry.GetProperty("Outcome").GetString();

            Assert.Equal(outcome == "ExactRecovery", byteEquivalent == "YES");
        }

        Assert.Contains("only criterion", Read(RecoveryPath).GetProperty("ExactRecoveryRule").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A failed or unattempted target records no bytes and claims nothing.</summary>
    [Fact]
    public void A_failed_or_unattempted_target_claims_nothing()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("Outcome").GetString() is "RequestFailed" or "RequestNotReconstructible"))
        {
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("ReturnedSha256").ValueKind);
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("DurableRelativePath").ValueKind);
            Assert.Equal("NO", entry.GetProperty("ByteEquivalent").GetString());
        }
    }

    // ---- history is untouched --------------------------------------------------------------------

    /// <summary>
    /// The loss ledger still says what it said, about every entry, including the recovered ones.
    /// </summary>
    /// <remarks>
    /// The strongest structural guarantee in this stage. If a recovered entry had been edited to say
    /// so, its digest would move and this would fail - so the historical record cannot be quietly
    /// improved by a later success.
    /// </remarks>
    [Fact]
    public void The_loss_ledger_is_unchanged_by_recovery()
    {
        var ledger = Read(LedgerPath);
        var entries = Entries(LedgerPath, "Entries");

        Assert.Equal(1569, ledger.GetProperty("MissingCount").GetInt32());
        Assert.Equal(1569, entries.Count);

        foreach (var entry in entries)
        {
            Assert.Equal("MissingOriginalBytes", entry.GetProperty("RecoveryStatus").GetString());
        }

        var ordered = entries
            .OrderBy(entry => entry.GetProperty("ContentHash").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-loss-ledger@1").Append('\n');
        builder.Append(ledger.GetProperty("MissingCount").GetInt32()).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("ContentHash").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Source").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Category").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Subject").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();

        Assert.Equal(ledger.GetProperty("LossLedgerDigest").GetString(), digest);
        Assert.Equal(digest, Read(RecoveryPath).GetProperty("BoundLossLedgerDigest").GetString());
    }

    /// <summary>No expected hash was rewritten to match what a provider happened to return.</summary>
    [Fact]
    public void No_original_hash_was_altered()
    {
        var ledger = Entries(LedgerPath, "Entries")
            .ToDictionary(
                entry => entry.GetProperty("ContentHash").GetString()!,
                entry => entry.GetProperty("Subject").GetString(),
                StringComparer.Ordinal);

        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            var expected = entry.GetProperty("ExpectedSha256").GetString()!;

            Assert.True(ledger.ContainsKey(expected), expected);
            Assert.Equal(ledger[expected], entry.GetProperty("Subject").GetString());
        }
    }

    // ---- the manifest ----------------------------------------------------------------------------

    /// <summary>Every byte the probe obtained is durable, manifest-bound and verifiable on disk.</summary>
    [Fact]
    public void Every_returned_document_is_durable_and_in_the_manifest()
    {
        var manifest = Read(ManifestPath);
        var root = RawArchiveRoot.Resolve(manifest.GetProperty("DurableRoot").GetString()!);

        var held = manifest.GetProperty("Objects").EnumerateArray()
            .ToDictionary(entry => entry.GetProperty("Sha256").GetString()!, entry => entry, StringComparer.Ordinal);

        var returned = Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null)
            .Select(entry => entry.GetProperty("ReturnedSha256").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(returned);

        foreach (var hash in returned)
        {
            Assert.True(held.ContainsKey(hash), hash);

            var path = Path.Combine(
                root,
                held[hash].GetProperty("ArchiveRelativePath").GetString()!.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(File.Exists(path), hash);
            Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant());
        }

        Assert.Equal(
            Read(RecoveryPath).GetProperty("RecoveryDeclarationDigest").GetString(),
            manifest.GetProperty("BoundRecoveryDeclarationDigest").GetString());
    }

    /// <summary>Re-deriving the declaration's digest from its own entries reproduces it exactly.</summary>
    [Fact]
    public void The_recovery_declaration_digest_reproduces_and_holds_no_duplicates()
    {
        var recovery = Read(RecoveryPath);

        var ordered = recovery.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("ExpectedSha256").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-recovery@1").Append('\n');
        builder.Append(recovery.GetProperty("TargetCount").GetInt32()).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("ExpectedSha256").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Outcome").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("ReturnedSha256").ValueKind == JsonValueKind.Null
                    ? string.Empty
                    : ordered[index].GetProperty("ReturnedSha256").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            recovery.GetProperty("RecoveryDeclarationDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());
    }

    // ---- hygiene ----------------------------------------------------------------------------------

    /// <summary>No declaration carries a credential or a machine path.</summary>
    [Fact]
    public void No_declaration_leaks_a_secret_or_a_machine_path()
    {
        foreach (var relative in new[] { RecoveryPath, LedgerPath, ManifestPath })
        {
            var text = File.ReadAllText(Path.Combine(
                DurableSplitArchive.Anchor(),
                relative.Replace('/', Path.DirectorySeparatorChar)));

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/home/", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static int Count(List<JsonElement> entries, string outcome) =>
        entries.Count(entry => entry.GetProperty("Outcome").GetString() == outcome);
}
