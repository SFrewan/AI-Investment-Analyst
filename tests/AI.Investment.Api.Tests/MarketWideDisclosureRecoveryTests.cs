using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the DOM-3J recovery covered the whole MarketWideDisclosure category, and only it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Five of seven originals came back byte-for-byte, and the two that did not are the two most
/// recent periods.</strong> A frames document is recomputed by the provider from every filing received
/// to date, so a frame stops changing once its filers have reported and their amendments have settled.
/// CY2020 through CY2023 had settled; CY2024Q2 and CY2025Q2 had not. That is a property of how far a
/// period has matured, not of the endpoint, and it is the sort of claim that has to be readable off
/// the declaration rather than argued in prose - hence the assertions here.
/// </para>
/// <para>
/// <strong>The request contract is the other thing worth pinning.</strong> Every path segment comes
/// from the loss ledger's own subject string, so the request that was sent is provably the request
/// that produced the original rather than a nearby endpoint chosen because it looked right.
/// </para>
/// </remarks>
public sealed class MarketWideDisclosureRecoveryTests
{
    private const string RecoveryPath = "declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json";
    private const string CandidatesPath = "declarations/raw-evidence-candidate-dom3j-market-wide-disclosure.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";

    private static readonly string[] EarlierRecoveries =
    [
        "declarations/raw-evidence-recovery-dom3e.json",
        "declarations/raw-evidence-recovery-dom3g-eodhd.json",
        "declarations/raw-evidence-recovery-dom3h-sec-companyprofile.json",
        "declarations/raw-evidence-recovery-dom3i-sec-financialstatements.json",
    ];

    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

    /// <summary>The five outcomes DOM-3J §13 defines, and the only ones an entry may carry.</summary>
    private static readonly string[] Outcomes =
    [
        "ExactRecovery",
        "DuplicateOfExistingRecovery",
        "NewEvidenceDifferentBytes",
        "RequestFailed",
        "RequestNotReconstructible",
    ];

    /// <summary>The two outcomes that leave no bytes behind.</summary>
    private static readonly string[] OutcomesWithoutBytes = ["RequestFailed", "RequestNotReconstructible"];

    private static string Path_(string relative) =>
        Path.Combine(DurableSplitArchive.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

    private static JsonElement Read(string relative)
    {
        var path = Path_(relative);

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static List<JsonElement> Entries(string relative, string property) =>
        [.. Read(relative).GetProperty(property).EnumerateArray()];

    private static List<JsonElement> Results() => Entries(RecoveryPath, "Entries");

    // ---- authorisation ----------------------------------------------------------------------------

    /// <summary>
    /// The authorised set is exactly the still-missing MarketWideDisclosure category, no more and no
    /// less.
    /// </summary>
    /// <remarks>
    /// Recomputed from the ledger rather than read from the declaration, so an eighth target could not
    /// be added by editing the file: it would have to be a MarketWideDisclosure loss that the ledger
    /// records, and the ledger holds seven.
    /// </remarks>
    [Fact]
    public void The_authorised_set_is_exactly_the_market_wide_disclosure_category()
    {
        var fromLedger = Entries(LedgerPath, "Entries")
            .Where(entry => entry.GetProperty("Category").GetString() == "MarketWideDisclosure")
            .Select(entry => entry.GetProperty("ContentHash").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(7, fromLedger.Count);

        var sealedTargets = Entries(CandidatesPath, "Targets")
            .Select(entry => entry.GetProperty("ExpectedSha256").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var results = Results();

        Assert.Equal(fromLedger, sealedTargets);
        Assert.Equal(7, results.Count);
        Assert.Equal(7, Read(RecoveryPath).GetProperty("TargetCount").GetInt32());

        Assert.Equal(
            fromLedger,
            results.Select(entry => entry.GetProperty("ExpectedSha256").GetString()!).ToHashSet(StringComparer.Ordinal));

        // No other category is present in either declaration.
        Assert.All(results, entry => Assert.Equal("MarketWideDisclosure", entry.GetProperty("PayloadKind").GetString()));
        Assert.All(results, entry => Assert.Equal("sec-edgar", entry.GetProperty("Source").GetString()));
    }

    /// <summary>Nothing from another category was requested, and no EODHD host was contacted.</summary>
    [Fact]
    public void No_other_category_or_provider_appears_in_the_stage()
    {
        var paths = Results().Select(entry => entry.GetProperty("RequestPath").GetString()!).ToList();

        Assert.Equal(7, paths.Distinct(StringComparer.Ordinal).Count());

        foreach (var path in paths)
        {
            Assert.StartsWith("api/xbrl/frames/", path, StringComparison.Ordinal);
            Assert.DoesNotContain("companyfacts", path, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("submissions", path, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("eodhd", path, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The candidate digest still reproduces and is the one the run bound to.</summary>
    [Fact]
    public void The_candidate_digest_the_run_bound_to_still_reproduces()
    {
        var candidates = Read(CandidatesPath);

        var ordered = candidates.GetProperty("Targets").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Subject").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("market-wide-disclosure-candidate@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("Subject").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RequestPath").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("ExpectedSha256").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Reconstructibility").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();

        Assert.Equal(candidates.GetProperty("MarketWideDisclosureCandidateManifestDigest").GetString(), digest);
        Assert.Equal(digest, Read(RecoveryPath).GetProperty("MarketWideDisclosureCandidateManifestDigest").GetString());
    }

    // ---- request contract ---------------------------------------------------------------------------

    /// <summary>
    /// Every request path rebuilds from its own subject, and every subject is a ledger subject.
    /// </summary>
    [Fact]
    public void Every_request_path_rebuilds_from_the_ledger_subject()
    {
        var ledgerSubjects = Entries(LedgerPath, "Entries")
            .Where(entry => entry.GetProperty("Category").GetString() == "MarketWideDisclosure")
            .ToDictionary(
                entry => entry.GetProperty("ContentHash").GetString()!,
                entry => entry.GetProperty("Subject").GetString()!,
                StringComparer.Ordinal);

        foreach (var entry in Results())
        {
            var expected = entry.GetProperty("ExpectedSha256").GetString()!;
            var subject = entry.GetProperty("Subject").GetString()!;

            Assert.True(ledgerSubjects.ContainsKey(expected), expected);
            Assert.Equal(ledgerSubjects[expected], subject);

            var segments = subject.Split('/');

            Assert.Equal(4, segments.Length);
            Assert.All(segments, segment => Assert.NotEmpty(segment));
            Assert.All(segments, segment => Assert.All(segment, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-', segment)));

            Assert.Equal(
                $"api/xbrl/frames/{segments[0]}/{segments[1]}/{segments[2]}/{segments[3]}.json",
                entry.GetProperty("RequestPath").GetString());

            Assert.Equal("Period", entry.GetProperty("SubjectKind").GetString());
            Assert.Equal("US", entry.GetProperty("Region").GetString());
        }
    }

    /// <summary>
    /// Each reconstructed request reproduces the fingerprint the original run recorded.
    /// </summary>
    /// <remarks>
    /// This is what makes the stage a recovery rather than a fresh acquisition that happens to look
    /// similar. <c>IngestionRequest.Fingerprint()</c> is SHA-256 over source, category, region, subject
    /// and window joined by newlines, with <c>-</c> for an absent window. Recomputing it here from the
    /// declaration's own fields reproduces the value production stored in
    /// <c>ingestion_runs.request_fingerprint</c> for all seven, so the request that was sent is
    /// identical in shape to the one that produced the lost original.
    /// </remarks>
    [Fact]
    public void Each_reconstructed_request_reproduces_the_historical_fingerprint()
    {
        foreach (var entry in Results())
        {
            var canonical = string.Join(
                '\n',
                entry.GetProperty("Source").GetString(),
                entry.GetProperty("PayloadKind").GetString(),
                entry.GetProperty("Region").GetString(),
                entry.GetProperty("SubjectKind").GetString() + ":" + entry.GetProperty("Subject").GetString(),
                "-");

            Assert.Equal(
                entry.GetProperty("HistoricalRequestFingerprint").GetString(),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant());
        }
    }

    /// <summary>An unreconstructible target sends no request and closes nothing.</summary>
    [Fact]
    public void An_unreconstructible_target_sends_no_request()
    {
        var recovery = Read(RecoveryPath);

        var unreconstructible = Results()
            .Where(entry => entry.GetProperty("Reconstructibility").GetString() != "Reconstructible")
            .ToList();

        Assert.Equal(recovery.GetProperty("RequestNotReconstructibleCount").GetInt32(), unreconstructible.Count);

        foreach (var entry in unreconstructible)
        {
            Assert.Equal("RequestNotReconstructible", entry.GetProperty("Outcome").GetString());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("ReturnedSha256").ValueKind);
        }

        // The dispatch count can never exceed the reconstructible count.
        Assert.True(
            recovery.GetProperty("DispatchCount").GetInt32() <= recovery.GetProperty("ReconstructibleCount").GetInt32(),
            "a target nobody can ask for cannot have been asked for");
    }

    // ---- network accounting -------------------------------------------------------------------------

    /// <summary>At most seven dispatches, one per reconstructible target, and nothing retried.</summary>
    [Fact]
    public void Dispatches_never_exceeded_one_per_target_and_nothing_was_retried()
    {
        var recovery = Read(RecoveryPath);
        var dispatches = recovery.GetProperty("DispatchCount").GetInt32();

        Assert.InRange(dispatches, 0, 7);
        Assert.Equal(0, recovery.GetProperty("RetryCount").GetInt32());

        var responded = Results()
            .Count(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null);

        Assert.Equal(responded, dispatches);
        Assert.Equal(responded, recovery.GetProperty("SuccessCount").GetInt32());

        // Every outcome is accounted for exactly once, and the five kinds are exhaustive.
        var counts = Results().GroupBy(entry => entry.GetProperty("Outcome").GetString()!)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        Assert.All(counts.Keys, key => Assert.Contains(key, Outcomes));

        Assert.Equal(7, counts.Values.Sum());
        Assert.Equal(counts.GetValueOrDefault("ExactRecovery"), recovery.GetProperty("ExactRecoveryCount").GetInt32());
        Assert.Equal(counts.GetValueOrDefault("DuplicateOfExistingRecovery"), recovery.GetProperty("DuplicateExistingCount").GetInt32());
        Assert.Equal(counts.GetValueOrDefault("NewEvidenceDifferentBytes"), recovery.GetProperty("DifferentBytesCount").GetInt32());
        Assert.Equal(counts.GetValueOrDefault("RequestFailed"), recovery.GetProperty("FailureCount").GetInt32());
    }

    /// <summary>The storage preflight passed before the first request, inside the declared ceiling.</summary>
    [Fact]
    public void The_storage_preflight_passed_before_any_dispatch()
    {
        var recovery = Read(RecoveryPath);

        Assert.True(recovery.GetProperty("StoragePreflightPassed").GetBoolean());
        Assert.All(
            recovery.GetProperty("StoragePreflightChecks").EnumerateArray(),
            check => Assert.True(check.GetProperty("Passed").GetBoolean(), check.GetProperty("Name").GetString()));

        Assert.Equal(256L * 1024 * 1024, recovery.GetProperty("ByteCeiling").GetInt64());
        Assert.True(
            recovery.GetProperty("SizeBytesTotal").GetInt64() <= recovery.GetProperty("ByteCeiling").GetInt64(),
            "the returned bytes must fit the budget the preflight cleared");
    }

    // ---- recovery ---------------------------------------------------------------------------------

    /// <summary>Every outcome follows from the hashes, and only byte equality closes a loss.</summary>
    [Fact]
    public void Each_outcome_follows_from_the_hashes_and_only_byte_equality_closes_a_loss()
    {
        var earlier = EarlierRecoveredHashes();

        var categoryHashes = Entries(LedgerPath, "Entries")
            .Where(entry => entry.GetProperty("Category").GetString() == "MarketWideDisclosure")
            .Select(entry => entry.GetProperty("ContentHash").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var claimed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in Results())
        {
            var returned = entry.GetProperty("ReturnedSha256");
            var outcome = entry.GetProperty("Outcome").GetString();

            if (returned.ValueKind == JsonValueKind.Null)
            {
                Assert.Contains(outcome, OutcomesWithoutBytes);
                Assert.Equal("NO", entry.GetProperty("ByteEquivalent").GetString());

                continue;
            }

            var hash = returned.GetString()!;

            var expected = categoryHashes.Contains(hash) && claimed.Add(hash) ? "ExactRecovery"
                : earlier.Contains(hash) || claimed.Contains(hash) ? "DuplicateOfExistingRecovery"
                : "NewEvidenceDifferentBytes";

            Assert.Equal(expected, outcome);
            Assert.Equal(outcome == "ExactRecovery", entry.GetProperty("ByteEquivalent").GetString() == "YES");

            if (outcome == "ExactRecovery")
            {
                // A recovery closes a named loss, and says which.
                Assert.NotEqual(JsonValueKind.Null, entry.GetProperty("ClosedLossSubject").ValueKind);
            }
            else
            {
                // Different bytes are new evidence: they appear in no loss record at all.
                Assert.DoesNotContain(hash, categoryHashes);
                Assert.Equal(JsonValueKind.Null, entry.GetProperty("ClosedLossSubject").ValueKind);
            }
        }
    }

    /// <summary>One returned hash never closes more than one loss.</summary>
    [Fact]
    public void No_response_is_counted_as_recovering_more_than_one_hash()
    {
        var closed = Results()
            .Where(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery")
            .Select(entry => entry.GetProperty("ReturnedSha256").GetString()!)
            .ToList();

        Assert.Equal(closed.Count, closed.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(closed.Count, Read(RecoveryPath).GetProperty("ExactRecoveryCount").GetInt32());

        // And no hash DOM-3J claims was already closed by an earlier stage.
        var earlier = EarlierRecoveredHashes();

        Assert.All(closed, hash => Assert.DoesNotContain(hash, earlier));
    }

    // ---- accounting ---------------------------------------------------------------------------------

    /// <summary>The category remainder is measured, and the closure verdict follows from it.</summary>
    [Fact]
    public void The_category_remainder_and_closure_verdict_follow_from_the_evidence()
    {
        var recovery = Read(RecoveryPath);

        var historical = recovery.GetProperty("MarketWideDisclosureHistoricalLosses").GetInt32();
        var before = recovery.GetProperty("ExactRecoveredBeforeDom3j").GetInt32();
        var during = recovery.GetProperty("ExactRecoveredDom3j").GetInt32();
        var after = recovery.GetProperty("MarketWideDisclosureStillMissing").GetInt32();

        Assert.Equal(7, historical);
        Assert.Equal(historical, before + during + after);

        Assert.Equal(
            after == 0 ? "YES" : "NO",
            recovery.GetProperty("MarketWideDisclosureOriginalLossCategoryClosed").GetString());

        // What remains is named, not merely counted.
        var remaining = recovery.GetProperty("MarketWideDisclosureRemainingIdentities").EnumerateArray().ToList();

        Assert.Equal(after, remaining.Count);

        var unrecovered = Results()
            .Where(entry => entry.GetProperty("Outcome").GetString() != "ExactRecovery")
            .Select(entry => entry.GetProperty("ExpectedSha256").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            unrecovered,
            remaining.Select(entry => entry.GetProperty("ExpectedSha256").GetString()!).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The global reconciliation closes, category by category, derived not subtracted.</summary>
    [Fact]
    public void The_global_loss_accounting_reconciles_by_category()
    {
        var recovery = Read(RecoveryPath);

        var historical = recovery.GetProperty("HistoricalLossEntries").GetInt32();
        var before = recovery.GetProperty("ExactRecoveredBeforeGlobal").GetInt32();
        var during = recovery.GetProperty("ExactRecoveredDom3j").GetInt32();
        var after = recovery.GetProperty("StillMissingTotal").GetInt32();

        Assert.Equal(1569, historical);
        Assert.Equal(historical, before + during + after);
        Assert.Equal(historical, Read(LedgerPath).GetProperty("MissingCount").GetInt32());

        var recovered = EarlierRecoveredHashes();

        foreach (var entry in Results().Where(entry => entry.GetProperty("Outcome").GetString() == "ExactRecovery"))
        {
            recovered.Add(entry.GetProperty("ReturnedSha256").GetString()!);
        }

        Assert.Equal(before + during, recovered.Count);

        var observed = Entries(LedgerPath, "Entries")
            .GroupBy(entry => entry.GetProperty("Source").GetString() + "/" + entry.GetProperty("Category").GetString())
            .ToDictionary(
                group => group.Key,
                group => (
                    Historical: group.Count(),
                    Recovered: group.Count(entry => recovered.Contains(entry.GetProperty("ContentHash").GetString()!))),
                StringComparer.Ordinal);

        var declared = recovery.GetProperty("StillMissingByCategory").EnumerateArray().ToList();

        Assert.Equal(observed.Count, declared.Count);

        foreach (var row in declared)
        {
            var key = row.GetProperty("Category").GetString()!;

            Assert.True(observed.ContainsKey(key), key);
            Assert.Equal(observed[key].Historical, row.GetProperty("Historical").GetInt32());
            Assert.Equal(observed[key].Recovered, row.GetProperty("Recovered").GetInt32());
            Assert.Equal(observed[key].Historical - observed[key].Recovered, row.GetProperty("StillMissing").GetInt32());
        }

        Assert.Equal(historical, declared.Sum(row => row.GetProperty("Historical").GetInt32()));
        Assert.Equal(before + during, declared.Sum(row => row.GetProperty("Recovered").GetInt32()));
        Assert.Equal(after, declared.Sum(row => row.GetProperty("StillMissing").GetInt32()));

        // The category headline agrees with the category row.
        var frames = declared.Single(row => row.GetProperty("Category").GetString() == "sec-edgar/MarketWideDisclosure");

        Assert.Equal(
            frames.GetProperty("StillMissing").GetInt32(),
            recovery.GetProperty("MarketWideDisclosureStillMissing").GetInt32());
    }

    /// <summary>
    /// The sizes are integers, ordered, and the percentiles use the method the declaration names.
    /// </summary>
    /// <remarks>
    /// Nearest rank - the ceiling(p*n)-th value of the ascending series - which is DOM-3I's method. At
    /// n=7 that makes p90 equal the maximum; the assertion states it rather than hiding it, because a
    /// ninetieth percentile of seven observations is the largest of them and nothing more.
    /// </remarks>
    [Fact]
    public void The_size_measurement_uses_the_method_it_declares()
    {
        var recovery = Read(RecoveryPath);

        var observed = Results()
            .Where(entry => entry.GetProperty("ReturnedByteLength").ValueKind != JsonValueKind.Null)
            .Select(entry => entry.GetProperty("ReturnedByteLength").GetInt64())
            .Order()
            .ToList();

        Assert.NotEmpty(observed);
        Assert.Equal(observed.Count, recovery.GetProperty("SizeObservationCount").GetInt32());

        long NearestRank(double p) => observed[Math.Max(1, (int)Math.Ceiling(p * observed.Count)) - 1];

        Assert.Equal(observed[0], recovery.GetProperty("SizeBytesMinimum").GetInt64());
        Assert.Equal(observed[^1], recovery.GetProperty("SizeBytesMaximum").GetInt64());
        Assert.Equal(observed.Sum(), recovery.GetProperty("SizeBytesTotal").GetInt64());
        Assert.Equal(NearestRank(0.75), recovery.GetProperty("SizeBytesP75").GetInt64());
        Assert.Equal(NearestRank(0.90), recovery.GetProperty("SizeBytesP90").GetInt64());

        var min = recovery.GetProperty("SizeBytesMinimum").GetInt64();
        var median = recovery.GetProperty("SizeBytesMedian").GetInt64();
        var p75 = recovery.GetProperty("SizeBytesP75").GetInt64();
        var p90 = recovery.GetProperty("SizeBytesP90").GetInt64();
        var max = recovery.GetProperty("SizeBytesMaximum").GetInt64();

        Assert.True(min <= median && median <= p75 && p75 <= p90 && p90 <= max, "percentiles must be ordered");
    }

    // ---- storage and history --------------------------------------------------------------------------

    /// <summary>Every returned byte is external-durable, safely addressed, and not in the repository.</summary>
    [Fact]
    public void Every_returned_object_is_external_and_uncommitted()
    {
        var trackedRoot = Path.Combine(DurableSplitArchive.Anchor(), "src", "AI.Investment.Api", "archive");

        foreach (var entry in Results()
            .Where(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null))
        {
            var hash = entry.GetProperty("ReturnedSha256").GetString()!;
            var path = entry.GetProperty("RelativeObjectPath").GetString()!;

            Assert.Equal("ExternalDurable", entry.GetProperty("StorageClass").GetString());
            Assert.Equal($"sha256/{hash[..2]}/{hash[2..4]}/{hash}.raw", path);
            Assert.False(Path.IsPathRooted(path), path);
            Assert.DoesNotContain("..", path, StringComparison.Ordinal);

            // Nothing DOM-3J fetched was committed to the tracked archive.
            Assert.False(File.Exists(Path.Combine(trackedRoot, hash[..2], hash[2..4], hash + ".bin")), hash);
        }
    }

    /// <summary>Every returned object is manifest-bound, once.</summary>
    [Fact]
    public void Every_returned_object_is_manifest_bound_exactly_once()
    {
        var manifest = Read(ManifestPath);

        var held = manifest.GetProperty("Objects").EnumerateArray()
            .GroupBy(entry => entry.GetProperty("Sha256").GetString()!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        foreach (var entry in Results()
            .Where(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null))
        {
            var hash = entry.GetProperty("ReturnedSha256").GetString()!;

            Assert.True(held.ContainsKey(hash), hash);
            Assert.Single(held[hash]);
            Assert.Equal("ExternalDurable", held[hash][0].GetProperty("StorageClass").GetString());
            Assert.Equal("sha256:" + hash, held[hash][0].GetProperty("LogicalIdentity").GetString());
            Assert.Equal("MarketWideDisclosure", held[hash][0].GetProperty("PayloadKind").GetString());
            Assert.Equal(entry.GetProperty("ReturnedByteLength").GetInt64(), held[hash][0].GetProperty("SizeBytes").GetInt64());
        }

        var recovery = Read(RecoveryPath);

        Assert.Equal(
            recovery.GetProperty("DOM3JRecoveryDeclarationDigest").GetString(),
            manifest.GetProperty("BoundDom3jRecoveryDeclarationDigest").GetString());

        // Pinned to the value DOM-3J recorded, NOT to the manifest's current digest. DOM-3I made
        // exactly this mistake and DOM-3J broke it within one stage; DOM-3J made it too and DOM-4A
        // broke it the same way. The manifest advances whenever evidence is acquired, so a stage that
        // pins the live digest is asserting it was the last stage. The chain is what is invariant, and
        // each successor checks its own "before" against its predecessor's "after".
        Assert.Equal(
            "c353cd130aeb30a22325efb5bd700deedd12cae7b28e51675b3f8b8ff3c9e565",
            recovery.GetProperty("MasterRawEvidenceManifestDigestAfter").GetString());

        // The manifest's history is a chain: the previous stage's "after" is this stage's "before".
        // Checked from here rather than from DOM-3I, because a stage cannot know its own successor -
        // DOM-3I's test originally pinned the live digest and this stage broke it by existing.
        Assert.Equal(
            Read("declarations/raw-evidence-recovery-dom3i-sec-financialstatements.json")
                .GetProperty("MasterRawEvidenceManifestDigestAfter").GetString(),
            recovery.GetProperty("MasterRawEvidenceManifestDigestBefore").GetString());

        Assert.Equal(
            recovery.GetProperty("SuccessCount").GetInt32(),
            recovery.GetProperty("ManifestObjectsAdded").GetInt32()
                + recovery.GetProperty("ManifestObjectsSuppressedAsAlreadyHeld").GetInt32());

        // The tracked half is still exactly what every earlier stage verified.
        Assert.Equal(118, manifest.GetProperty("TrackedRepositoryObjectCount").GetInt32());
        Assert.Equal(
            "2f56f98dd5af6f964675d5894fc14543a13ad8742aaa84315ee2459ffd41591b",
            manifest.GetProperty("TrackedRepositoryManifestDigestV1").GetString());
    }

    /// <summary>The loss ledger and every earlier recovery declaration are unchanged.</summary>
    [Fact]
    public void The_loss_ledger_and_earlier_declarations_are_unchanged()
    {
        var ledger = Read(LedgerPath);

        Assert.Equal(
            "5db337b413fba750082d156f1bc450c8a4ef5cdc928cb308a5bbc03b8ac5f278",
            ledger.GetProperty("LossLedgerDigest").GetString());

        Assert.Equal(1569, ledger.GetProperty("MissingCount").GetInt32());
        Assert.All(
            ledger.GetProperty("Entries").EnumerateArray(),
            entry => Assert.Equal("MissingOriginalBytes", entry.GetProperty("RecoveryStatus").GetString()));

        foreach (var (relative, declared) in new[]
        {
            ("declarations/raw-evidence-recovery-dom3e.json", "077476edf1376c796253034eb9d3c43e678f71ef315b083f509a582877062a7d"),
            ("declarations/raw-evidence-recovery-dom3g-eodhd.json", "cff501092c0eb7ce1b8a1eff102e268f02493ec1403e23fdec9942989b0a939b"),
            ("declarations/raw-evidence-recovery-dom3h-sec-companyprofile.json", "1cb5a6ba19aee64c6c852eeb101c6d32a5d5e9fd6d02f4d69d0e85119efa7800"),
            ("declarations/raw-evidence-recovery-dom3i-sec-financialstatements.json", "b6bd6028aa3085d0e87c6c08f6e168aacde065bb9d49d58ffcb755aa8549a3d6"),
        })
        {
            var document = Read(relative);
            var property = document.EnumerateObject()
                .Single(member => member.Name.EndsWith("RecoveryDeclarationDigest", StringComparison.Ordinal));

            Assert.Equal(declared, property.Value.GetString());
        }

        // And no original hash was rewritten: every expected hash is still the ledger's.
        var byHash = ledger.GetProperty("Entries").EnumerateArray()
            .ToDictionary(
                entry => entry.GetProperty("ContentHash").GetString()!,
                entry => entry.GetProperty("Subject").GetString(),
                StringComparer.Ordinal);

        foreach (var entry in Results())
        {
            var expected = entry.GetProperty("ExpectedSha256").GetString()!;

            Assert.True(byHash.ContainsKey(expected), expected);
            Assert.Equal(byHash[expected], entry.GetProperty("Subject").GetString());
        }
    }

    /// <summary>The declaration's own digest reproduces, and nothing leaks a secret or a root.</summary>
    [Fact]
    public void The_declaration_digest_reproduces_and_nothing_leaks()
    {
        var recovery = Read(RecoveryPath);

        var ordered = recovery.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Subject").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-recovery-dom3j@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var returned = ordered[index].GetProperty("ReturnedSha256");
            var length = ordered[index].GetProperty("ReturnedByteLength");

            builder
                .Append(ordered[index].GetProperty("Subject").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Outcome").GetString()).Append('\t')
                .Append(returned.ValueKind == JsonValueKind.Null ? string.Empty : returned.GetString()).Append('\t')
                .Append(length.ValueKind == JsonValueKind.Null
                    ? string.Empty
                    : length.GetInt64().ToString(CultureInfo.InvariantCulture));

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            recovery.GetProperty("DOM3JRecoveryDeclarationDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());

        foreach (var relative in new[] { RecoveryPath, CandidatesPath, ManifestPath })
        {
            var text = File.ReadAllText(Path_(relative));

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
        }
    }

    /// <summary>Every hash closed by DOM-3E, DOM-3G, DOM-3H or DOM-3I, read in each declaration's shape.</summary>
    private static HashSet<string> EarlierRecoveredHashes()
    {
        var recovered = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relative in EarlierRecoveries)
        {
            var path = Path_(relative);

            if (!File.Exists(path))
            {
                continue;
            }

            var document = JsonDocument.Parse(File.ReadAllBytes(path)).RootElement;

            foreach (var entry in document.GetProperty("Entries").EnumerateArray()
                .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery"))
            {
                // DOM-3E and DOM-3G key a recovery by the expected hash; DOM-3H and DOM-3I by the one
                // that came back, because they check a response against every missing hash for a CIK.
                var property = entry.TryGetProperty("ExpectedSha256", out var expected) && expected.ValueKind != JsonValueKind.Null
                    ? expected
                    : entry.GetProperty("ReturnedSha256");

                recovered.Add(property.GetString()!);
            }

            // DOM-3E records its one incidental recovery at the top level, not on an entry. A pass that
            // walks entries alone loses it and shifts every downstream total by one.
            if (document.TryGetProperty("IncidentalExactRecoveries", out var incidental))
            {
                foreach (var entry in incidental.EnumerateArray())
                {
                    recovered.Add(entry.GetProperty("ContentHash").GetString()!);
                }
            }
        }

        return recovered;
    }
}
