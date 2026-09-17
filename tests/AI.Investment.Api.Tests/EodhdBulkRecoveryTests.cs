using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the DOM-3G bulk recovery stayed inside its authorisation and recorded what actually happened.
/// </summary>
/// <remarks>
/// <para>
/// <strong>377 targets, 377 dispatches, zero retries.</strong> The count is measured rather than
/// asserted: a handler on every HTTP client in the composition observed each request, so the number
/// in the declaration is what the socket saw and an auxiliary call made by something else would have
/// been in it too.
/// </para>
/// <para>
/// <strong>222 came back byte-for-byte and 155 did not.</strong> The 155 are new evidence with their
/// own addresses and they close nothing — they are the reason
/// <c>EodhdStillMissingOriginals</c> is 155 rather than 0, and the reason the loss ledger is
/// unchanged.
/// </para>
/// </remarks>
public sealed class EodhdBulkRecoveryTests
{
    private const string RecoveryPath = "declarations/raw-evidence-recovery-dom3g-eodhd.json";
    private const string CandidatesPath = "declarations/eodhd-bulk-recovery-candidates.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";
    private const string Dom3ePath = "declarations/raw-evidence-recovery-dom3e.json";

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

    // ---- authorisation --------------------------------------------------------------------------

    /// <summary>Every recovered target was on the authorised allowlist, and nothing else was.</summary>
    /// <remarks>
    /// The candidate declaration is the authorisation. A result for a target it does not name would
    /// mean the run widened its own scope, which is the failure this stage most needs to exclude.
    /// </remarks>
    [Fact]
    public void Every_result_belongs_to_the_authorised_candidate_set()
    {
        var authorised = Entries(CandidatesPath, "Candidates")
            .Select(entry => entry.GetProperty("ExpectedSha256").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var results = Entries(RecoveryPath, "Entries");

        Assert.Equal(377, authorised.Count);
        Assert.Equal(377, results.Count);

        foreach (var entry in results)
        {
            Assert.Contains(entry.GetProperty("ExpectedSha256").GetString()!, authorised);
        }

        // And every authorised target has exactly one result: none skipped, none duplicated.
        Assert.Equal(
            authorised,
            results.Select(entry => entry.GetProperty("ExpectedSha256").GetString()!).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The candidate declaration still hashes to the digest the run bound to.</summary>
    [Fact]
    public void The_candidate_digest_the_run_bound_to_still_reproduces()
    {
        var candidates = Read(CandidatesPath);
        var ordered = candidates.GetProperty("Candidates").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("ExpectedSha256").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("eodhd-bulk-recovery-candidates@1").Append('\n');
        builder.Append(candidates.GetProperty("EodhdBulkRecoveryCandidateCount").GetInt32()).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("ExpectedSha256").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Source").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Category").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Subject").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("WindowFromUtc").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("WindowToUtc").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();

        Assert.Equal(candidates.GetProperty("EodhdBulkCandidateManifestDigest").GetString(), digest);
        Assert.Equal(digest, Read(RecoveryPath).GetProperty("CandidateManifestDigest").GetString());
    }

    /// <summary>Only EODHD market prices were in scope, and only EODHD market prices were requested.</summary>
    [Fact]
    public void No_sec_or_foreign_target_was_in_scope_or_requested()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            Assert.Equal("eodhd-eod", entry.GetProperty("Source").GetString());
            Assert.Equal("MarketPrices", entry.GetProperty("Category").GetString());
        }

        var paths = Read(RecoveryPath).GetProperty("HttpRequestHostsAndPaths").GetString()!;

        Assert.Contains("eodhd.com/api/eod/", paths, StringComparison.Ordinal);
        Assert.DoesNotContain("sec.gov", paths, StringComparison.OrdinalIgnoreCase);
    }

    // ---- network accounting ---------------------------------------------------------------------

    /// <summary>At most one dispatch per target, and no retry.</summary>
    [Fact]
    public void Dispatches_never_exceeded_one_per_target_and_nothing_was_retried()
    {
        var recovery = Read(RecoveryPath);

        var dispatches = recovery.GetProperty("DispatchCount").GetInt32();
        var http = recovery.GetProperty("HttpRequestCount").GetInt32();

        Assert.InRange(dispatches, 0, 377);
        Assert.Equal(dispatches, http);
        Assert.Equal(0, recovery.GetProperty("RetryCount").GetInt32());

        // The observed HTTP count equals the number of targets that actually reached the provider.
        var attempted = Entries(RecoveryPath, "Entries")
            .Count(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "NewEvidenceDifferentBytes");

        Assert.Equal(attempted, http);
    }

    /// <summary>The storage preflight passed before the first request.</summary>
    [Fact]
    public void The_storage_preflight_passed_before_any_dispatch()
    {
        var recovery = Read(RecoveryPath);

        Assert.True(recovery.GetProperty("StoragePreflightPassed").GetBoolean());

        var checks = recovery.GetProperty("StoragePreflightChecks").EnumerateArray().ToList();

        Assert.All(checks, check => Assert.True(check.GetProperty("Passed").GetBoolean(), check.GetProperty("Name").GetString()));

        foreach (var required in new[] { "external root configured", "write probe", "read-back probe", "hash verification", "capacity" })
        {
            Assert.Contains(checks, check => check.GetProperty("Name").GetString() == required);
        }
    }

    // ---- classification -------------------------------------------------------------------------

    /// <summary>Every target has exactly one outcome and the totals reconcile to 377.</summary>
    [Fact]
    public void All_three_hundred_and_seventy_seven_targets_reconcile()
    {
        var recovery = Read(RecoveryPath);
        var entries = Entries(RecoveryPath, "Entries");

        var exact = recovery.GetProperty("ExactRecovered").GetInt32();
        var different = recovery.GetProperty("DifferentBytes").GetInt32();
        var failed = recovery.GetProperty("Failed").GetInt32();
        var unreconstructible = recovery.GetProperty("NotReconstructible").GetInt32();

        Assert.Equal(377, exact + different + failed + unreconstructible);
        Assert.Equal(377, entries.Count);

        Assert.Equal(exact, entries.Count(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery"));
        Assert.Equal(different, entries.Count(entry => entry.GetProperty("Outcome").GetString() == "NewEvidenceDifferentBytes"));
        Assert.Equal(failed, entries.Count(entry => entry.GetProperty("Outcome").GetString() == "RequestFailed"));
        Assert.Equal(unreconstructible, entries.Count(entry => entry.GetProperty("Outcome").GetString() == "RequestNotReconstructible"));
    }

    /// <summary>An exact recovery is byte equality and never anything else.</summary>
    [Fact]
    public void An_exact_recovery_is_byte_equality()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            var exact = entry.GetProperty("Outcome").GetString() == "ExactRecovery";

            Assert.Equal(exact, entry.GetProperty("ByteEquivalent").GetString() == "YES");

            if (exact)
            {
                Assert.Equal(
                    entry.GetProperty("ExpectedSha256").GetString(),
                    entry.GetProperty("ReturnedSha256").GetString());
            }
        }
    }

    /// <summary>A different-byte response is new evidence and closes nothing.</summary>
    [Fact]
    public void A_different_byte_response_remains_a_loss()
    {
        var different = Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("Outcome").GetString() == "NewEvidenceDifferentBytes")
            .ToList();

        Assert.NotEmpty(different);

        var stillMissing = Read(RecoveryPath).GetProperty("EodhdStillMissingOriginals").GetInt32();
        var exact = Read(RecoveryPath).GetProperty("ExactRecovered").GetInt32();

        // Different bytes reduce nothing: the remainder is exactly the targets that did not match.
        Assert.Equal(377 - exact, stillMissing);
        Assert.Equal(different.Count, stillMissing);

        foreach (var entry in different)
        {
            Assert.NotEqual(
                entry.GetProperty("ExpectedSha256").GetString(),
                entry.GetProperty("ReturnedSha256").GetString());

            Assert.Equal("NO", entry.GetProperty("ByteEquivalent").GetString());
        }
    }

    // ---- external storage -------------------------------------------------------------------------

    /// <summary>Every returned byte went to the external store, by a safe relative path.</summary>
    [Fact]
    public void Every_returned_object_is_external_durable_and_safely_addressed()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries").Where(e => e.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null))
        {
            var hash = entry.GetProperty("ReturnedSha256").GetString()!;
            var path = entry.GetProperty("RelativeObjectPath").GetString()!;

            Assert.Equal("ExternalDurable", entry.GetProperty("StorageClass").GetString());
            Assert.Equal("sha256:" + hash, entry.GetProperty("LogicalIdentity").GetString());
            Assert.Equal($"sha256/{hash[..2]}/{hash[2..4]}/{hash}.raw", path);

            Assert.False(Path.IsPathRooted(path), path);
            Assert.DoesNotContain("..", path, StringComparison.Ordinal);
        }
    }

    /// <summary>No DOM-3G byte was committed to the repository archive.</summary>
    /// <remarks>
    /// The whole reason DOM-3F came first. 46 MB of price series would have been survivable; the SEC
    /// categories behind them would not.
    /// </remarks>
    [Fact]
    public void No_recovered_object_was_committed_to_the_repository()
    {
        var trackedRoot = Path.Combine(DurableSplitArchive.Anchor(), "src", "AI.Investment.Api", "archive");

        var manifest = Read(ManifestPath);

        var external = manifest.GetProperty("Objects").EnumerateArray()
            .Where(entry => entry.GetProperty("StorageClass").GetString() == "ExternalDurable")
            .ToList();

        Assert.NotEmpty(external);

        foreach (var entry in external)
        {
            var hash = entry.GetProperty("Sha256").GetString()!;
            var committed = Path.Combine(trackedRoot, hash[..2], hash[2..4], hash + ".bin");

            Assert.False(File.Exists(committed), hash);
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("ArchiveRelativePath").ValueKind);
        }
    }

    /// <summary>
    /// The tracked half of the manifest still hashes to the value every earlier stage verified.
    /// </summary>
    /// <remarks>
    /// The manifest advanced to <c>@2</c> because an external object has no archive-relative path for
    /// the <c>@1</c> rule to key on. <c>TrackedRepositoryManifestDigestV1</c> preserves the old value
    /// over the tracked objects alone, so nothing that bound to it is invalidated and the 118
    /// committed objects are still provably unchanged.
    /// </remarks>
    [Fact]
    public void The_tracked_manifest_digest_is_preserved_across_the_schema_change()
    {
        var manifest = Read(ManifestPath);

        Assert.Equal("raw-evidence-manifest@2", manifest.GetProperty("Schema").GetString());
        Assert.Equal(118, manifest.GetProperty("TrackedRepositoryObjectCount").GetInt32());
        Assert.Equal(
            "2f56f98dd5af6f964675d5894fc14543a13ad8742aaa84315ee2459ffd41591b",
            manifest.GetProperty("TrackedRepositoryManifestDigestV1").GetString());

        var tracked = manifest.GetProperty("Objects").EnumerateArray()
            .Where(entry => entry.GetProperty("StorageClass").GetString() == "TrackedRepository")
            .OrderBy(entry => entry.GetProperty("Sha256").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-manifest@1").Append('\n');
        builder.Append(tracked.Count).Append('\n');

        for (var index = 0; index < tracked.Count; index++)
        {
            builder
                .Append(tracked[index].GetProperty("ArchiveRelativePath").GetString()).Append('\t')
                .Append(tracked[index].GetProperty("SizeBytes").GetInt32()).Append('\t')
                .Append(tracked[index].GetProperty("Sha256").GetString());

            if (index < tracked.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            manifest.GetProperty("TrackedRepositoryManifestDigestV1").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());
    }

    // ---- history ----------------------------------------------------------------------------------

    /// <summary>The loss ledger is untouched, including for the targets now recovered.</summary>
    [Fact]
    public void The_loss_ledger_is_unchanged_by_bulk_recovery()
    {
        var ledger = Read(LedgerPath);

        Assert.Equal(1569, ledger.GetProperty("MissingCount").GetInt32());
        Assert.Equal(
            "5db337b413fba750082d156f1bc450c8a4ef5cdc928cb308a5bbc03b8ac5f278",
            ledger.GetProperty("LossLedgerDigest").GetString());

        foreach (var entry in ledger.GetProperty("Entries").EnumerateArray())
        {
            Assert.Equal("MissingOriginalBytes", entry.GetProperty("RecoveryStatus").GetString());
        }

        Assert.Equal(
            ledger.GetProperty("LossLedgerDigest").GetString(),
            Read(RecoveryPath).GetProperty("BoundLossLedgerDigest").GetString());
    }

    /// <summary>No expected hash was rewritten to match what the provider returned.</summary>
    [Fact]
    public void No_expected_hash_was_replaced_by_a_returned_one()
    {
        var ledger = Read(LedgerPath).GetProperty("Entries").EnumerateArray()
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

    /// <summary>The global arithmetic reconciles across both recovery stages.</summary>
    [Fact]
    public void The_global_recovery_totals_reconcile()
    {
        var recovery = Read(RecoveryPath);
        var dom3e = Read(Dom3ePath);

        var previous = dom3e.GetProperty("ExactRecovered").GetInt32()
            + dom3e.GetProperty("IncidentalExactRecoveryCount").GetInt32();

        Assert.Equal(previous, recovery.GetProperty("PreviouslyRecoveredExact").GetInt32());

        var total = previous + recovery.GetProperty("Dom3gExactRecovered").GetInt32();

        Assert.Equal(total, recovery.GetProperty("TotalExactRecovered").GetInt32());
        Assert.Equal(1569 - total, recovery.GetProperty("GlobalStillMissing").GetInt32());
    }

    /// <summary>No declaration leaks a credential or a machine path.</summary>
    [Fact]
    public void No_declaration_leaks_a_secret_or_an_external_root()
    {
        foreach (var relative in new[] { RecoveryPath, CandidatesPath, ManifestPath })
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
        }
    }
}
