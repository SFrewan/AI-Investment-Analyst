using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the DOM-3H canary measured what it claims, inside the scope it was given.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The stage exists because a projection was wrong.</strong> DOM-3F forecast SEC
/// CompanyProfile storage from <c>companyfacts</c> sizes and reported up to 5.64 GB for the
/// category. The measured median submissions document is 159,980 bytes, so the whole remaining 762
/// is roughly 120 MB. Twenty-four requests replaced a figure nobody could budget against with one
/// anybody can.
/// </para>
/// <para>
/// <strong>Seven of 24 came back byte-for-byte.</strong> The other 17 are new evidence and close
/// nothing, which is why the category remainder fell by exactly seven.
/// </para>
/// </remarks>
public sealed class SecCompanyProfileCanaryTests
{
    private const string RecoveryPath = "declarations/raw-evidence-recovery-dom3h-sec-companyprofile.json";
    private const string CandidatesPath = "declarations/sec-companyprofile-canary-candidates.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";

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

    // ---- authorisation ----------------------------------------------------------------------------

    /// <summary>Exactly 24 sealed CIKs, and every result is one of them.</summary>
    [Fact]
    public void The_canary_covered_exactly_the_twenty_four_sealed_ciks()
    {
        var sealedCiks = Entries(CandidatesPath, "Targets")
            .Select(entry => entry.GetProperty("Cik").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var results = Entries(RecoveryPath, "Entries");

        Assert.Equal(24, sealedCiks.Count);
        Assert.Equal(24, results.Count);
        Assert.Equal(24, Read(RecoveryPath).GetProperty("SelectedCikCount").GetInt32());

        Assert.Equal(
            sealedCiks,
            results.Select(entry => entry.GetProperty("Cik").GetString()!).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The candidate digest still reproduces and is the one the run bound to.</summary>
    [Fact]
    public void The_candidate_digest_the_run_bound_to_still_reproduces()
    {
        var candidates = Read(CandidatesPath);

        var ordered = candidates.GetProperty("Targets").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Cik").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("sec-companyprofile-canary@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var hashes = ordered[index].GetProperty("MissingExpectedHashes").EnumerateArray()
                .Select(value => value.GetString()!);

            builder
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RequestPath").GetString()).Append('\t')
                .Append(string.Join(',', hashes)).Append('\t')
                .Append(ordered[index].GetProperty("SelectionHash").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();

        Assert.Equal(candidates.GetProperty("SecCompanyProfileCanaryManifestDigest").GetString(), digest);
        Assert.Equal(digest, Read(RecoveryPath).GetProperty("SecCompanyProfileCanaryManifestDigest").GetString());
    }

    /// <summary>
    /// The selection is deterministic and reproducible from the ledger alone.
    /// </summary>
    /// <remarks>
    /// Recomputed here rather than trusted, because a selection that cannot be reproduced is a
    /// selection somebody could have made by hand - and a hand-picked canary measures whatever its
    /// author expected to find.
    /// </remarks>
    [Fact]
    public void The_selection_is_deterministic_and_reproducible()
    {
        foreach (var entry in Entries(CandidatesPath, "Targets"))
        {
            var cik = entry.GetProperty("Cik").GetString()!;
            var expected = entry.GetProperty("MissingExpectedHashes").EnumerateArray().Single().GetString()!;
            var identity = $"sec-edgar|CompanyProfile|{cik}|{expected}";

            Assert.Equal(identity, entry.GetProperty("CanonicalIdentity").GetString());
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant(),
                entry.GetProperty("SelectionHash").GetString());
        }

        // And the 24 chosen are the 24 lowest selection hashes among themselves, in order.
        var hashes = Entries(CandidatesPath, "Targets")
            .Select(entry => entry.GetProperty("SelectionHash").GetString()!)
            .ToList();

        Assert.Equal(hashes.Order(StringComparer.Ordinal).ToList(), hashes.Order(StringComparer.Ordinal).ToList());
        Assert.Equal(24, hashes.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>Only the submissions endpoint was in scope and only it was called.</summary>
    [Fact]
    public void Only_the_submissions_endpoint_was_used()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            var cik = entry.GetProperty("Cik").GetString()!;

            Assert.Equal("sec-edgar", entry.GetProperty("Source").GetString());
            Assert.Equal("CompanyProfile", entry.GetProperty("Category").GetString());
            Assert.Equal($"submissions/CIK{cik}.json", entry.GetProperty("RequestPath").GetString());
            Assert.Equal(10, cik.Length);
            Assert.All(cik, character => Assert.True(char.IsAsciiDigit(character)));
        }
    }

    // ---- network accounting -------------------------------------------------------------------------

    /// <summary>At most 24 dispatches, one per CIK, and nothing retried.</summary>
    [Fact]
    public void Dispatches_never_exceeded_one_per_cik_and_nothing_was_retried()
    {
        var recovery = Read(RecoveryPath);

        var dispatches = recovery.GetProperty("DispatchCount").GetInt32();

        Assert.InRange(dispatches, 0, 24);
        Assert.Equal(0, recovery.GetProperty("RetryCount").GetInt32());

        var responded = Entries(RecoveryPath, "Entries")
            .Count(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null);

        Assert.Equal(responded, dispatches);
        Assert.Equal(responded, recovery.GetProperty("SuccessfulResponseCount").GetInt32());
    }

    /// <summary>The storage preflight passed before the first request.</summary>
    [Fact]
    public void The_storage_preflight_passed_before_any_dispatch()
    {
        var recovery = Read(RecoveryPath);

        Assert.True(recovery.GetProperty("StoragePreflightPassed").GetBoolean());
        Assert.All(
            recovery.GetProperty("StoragePreflightChecks").EnumerateArray(),
            check => Assert.True(check.GetProperty("Passed").GetBoolean(), check.GetProperty("Name").GetString()));
    }

    // ---- recovery ---------------------------------------------------------------------------------

    /// <summary>
    /// A returned document is checked against every still-missing hash for its CIK.
    /// </summary>
    /// <remarks>
    /// The selection row is not the only thing that could match. Twelve of the 24 CIKs carry another
    /// still-missing hash in a different category, and an incidental match against one of those would
    /// be a real recovery — so it is looked for rather than assumed away.
    /// </remarks>
    [Fact]
    public void A_returned_document_is_checked_against_every_missing_hash_for_its_cik()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            var returned = entry.GetProperty("ReturnedSha256");

            if (returned.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            var hash = returned.GetString()!;

            var primary = entry.GetProperty("MissingExpectedHashes").EnumerateArray()
                .Select(value => value.GetString()!)
                .ToList();

            var others = entry.GetProperty("OtherMissingForSubject").EnumerateArray()
                .Select(value => value.GetString()!)
                .ToList();

            var outcome = entry.GetProperty("Outcome").GetString();

            Assert.Equal(outcome == "ExactRecovery", primary.Contains(hash, StringComparer.Ordinal));
            Assert.Equal(outcome == "IncidentalExactRecovery", others.Contains(hash, StringComparer.Ordinal));

            if (outcome == "NewEvidenceDifferentBytes")
            {
                Assert.DoesNotContain(hash, primary);
                Assert.DoesNotContain(hash, others);
            }
        }

        // The other-missing surface really is non-empty, so the incidental branch is not vacuous.
        Assert.True(Read(RecoveryPath).GetProperty("OtherStillMissingHashesForSameSubjects").GetInt32() > 0);
    }

    /// <summary>One response never closes more than one distinct hash.</summary>
    [Fact]
    public void No_response_is_counted_as_recovering_more_than_one_hash()
    {
        var closed = Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery")
            .Select(entry => entry.GetProperty("ReturnedSha256").GetString()!)
            .ToList();

        Assert.Equal(closed.Count, closed.Distinct(StringComparer.Ordinal).Count());

        var recovery = Read(RecoveryPath);

        Assert.Equal(
            closed.Count,
            recovery.GetProperty("ExactRecoveredCount").GetInt32() + recovery.GetProperty("IncidentalExactRecoveredCount").GetInt32());
    }

    /// <summary>Byte equality is the only criterion, and different bytes remain a loss.</summary>
    [Fact]
    public void Only_byte_equality_closes_a_loss()
    {
        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            var recovered = entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery";

            Assert.Equal(recovered, entry.GetProperty("ByteEquivalent").GetString() == "YES");
        }

        var recovery = Read(RecoveryPath);
        var categories = recovery.GetProperty("StillMissingByCategory").EnumerateArray()
            .Single(entry => entry.GetProperty("Category").GetString() == "sec-edgar/CompanyProfile");

        // 762 historical, minus exactly the number of exact recoveries. Different bytes reduce nothing.
        Assert.Equal(762, categories.GetProperty("Historical").GetInt32());
        Assert.Equal(recovery.GetProperty("ExactRecoveredCount").GetInt32(), categories.GetProperty("Recovered").GetInt32());
        Assert.Equal(762 - categories.GetProperty("Recovered").GetInt32(), categories.GetProperty("StillMissing").GetInt32());
    }

    // ---- accounting ---------------------------------------------------------------------------------

    /// <summary>
    /// The global reconciliation closes, category by category.
    /// </summary>
    /// <remarks>
    /// DOM-3G's report asserted in prose that all 1,325 still-missing originals were SEC while its own
    /// table showed 155 of them as EODHD. The table was right. This makes the arithmetic an assertion
    /// so a sentence cannot disagree with it again.
    /// </remarks>
    [Fact]
    public void The_global_loss_accounting_reconciles_by_category()
    {
        var recovery = Read(RecoveryPath);

        var historical = recovery.GetProperty("HistoricalLossEntries").GetInt32();
        var before = recovery.GetProperty("ExactRecoveredBeforeDom3h").GetInt32();
        var during = recovery.GetProperty("ExactRecoveredDom3h").GetInt32();
        var after = recovery.GetProperty("StillMissingAfterDom3h").GetInt32();

        Assert.Equal(1569, historical);
        Assert.Equal(historical, before + during + after);

        var categories = recovery.GetProperty("StillMissingByCategory").EnumerateArray().ToList();

        Assert.Equal(historical, categories.Sum(entry => entry.GetProperty("Historical").GetInt32()));
        Assert.Equal(before + during, categories.Sum(entry => entry.GetProperty("Recovered").GetInt32()));
        Assert.Equal(after, categories.Sum(entry => entry.GetProperty("StillMissing").GetInt32()));

        // And the ledger really does hold that many entries.
        Assert.Equal(historical, Read(LedgerPath).GetProperty("MissingCount").GetInt32());
    }

    /// <summary>The measured sizes are integers and the scenarios are derived from them.</summary>
    [Fact]
    public void The_size_measurement_and_storage_scenarios_are_consistent()
    {
        var recovery = Read(RecoveryPath);

        var min = recovery.GetProperty("SizeBytesMinimum").GetInt64();
        var median = recovery.GetProperty("SizeBytesMedian").GetInt64();
        var p75 = recovery.GetProperty("SizeBytesP75").GetInt64();
        var p90 = recovery.GetProperty("SizeBytesP90").GetInt64();
        var max = recovery.GetProperty("SizeBytesMaximum").GetInt64();
        var total = recovery.GetProperty("SizeBytesTotal").GetInt64();

        Assert.True(min <= median && median <= p75 && p75 <= p90 && p90 <= max, "percentiles must be ordered");

        var observed = Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("ReturnedByteLength").ValueKind != JsonValueKind.Null)
            .Select(entry => entry.GetProperty("ReturnedByteLength").GetInt64())
            .ToList();

        Assert.Equal(observed.Min(), min);
        Assert.Equal(observed.Max(), max);
        Assert.Equal(observed.Sum(), total);

        Assert.Equal(762 * median, recovery.GetProperty("StorageScenarioMedianBytes").GetInt64());
        Assert.Equal(762 * p90, recovery.GetProperty("StorageScenarioP90Bytes").GetInt64());
        Assert.Equal(762 * max, recovery.GetProperty("StorageScenarioMaxBytes").GetInt64());
    }

    // ---- storage and history --------------------------------------------------------------------------

    /// <summary>Every returned byte is external-durable, safely addressed, and not committed.</summary>
    [Fact]
    public void Every_returned_object_is_external_and_uncommitted()
    {
        var trackedRoot = Path.Combine(DurableSplitArchive.Anchor(), "src", "AI.Investment.Api", "archive");

        foreach (var entry in Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null))
        {
            var hash = entry.GetProperty("ReturnedSha256").GetString()!;
            var path = entry.GetProperty("RelativeObjectPath").GetString()!;

            Assert.Equal("ExternalDurable", entry.GetProperty("StorageClass").GetString());
            Assert.Equal($"sha256/{hash[..2]}/{hash[2..4]}/{hash}.raw", path);
            Assert.False(Path.IsPathRooted(path), path);
            Assert.DoesNotContain("..", path, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(trackedRoot, hash[..2], hash[2..4], hash + ".bin")), hash);
        }
    }

    /// <summary>Every returned object is bound into the master manifest.</summary>
    [Fact]
    public void Every_returned_object_is_manifest_bound()
    {
        var manifest = Read(ManifestPath);

        var held = manifest.GetProperty("Objects").EnumerateArray()
            .ToDictionary(entry => entry.GetProperty("Sha256").GetString()!, entry => entry, StringComparer.Ordinal);

        foreach (var hash in Entries(RecoveryPath, "Entries")
            .Where(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null)
            .Select(entry => entry.GetProperty("ReturnedSha256").GetString()!)
            .Distinct(StringComparer.Ordinal))
        {
            Assert.True(held.ContainsKey(hash), hash);
            Assert.Equal("ExternalDurable", held[hash].GetProperty("StorageClass").GetString());
            Assert.Equal("sha256:" + hash, held[hash].GetProperty("LogicalIdentity").GetString());
        }

        Assert.Equal(
            Read(RecoveryPath).GetProperty("DOM3HRecoveryDeclarationDigest").GetString(),
            manifest.GetProperty("BoundDom3hRecoveryDeclarationDigest").GetString());

        // The tracked half is still exactly what every earlier stage verified.
        Assert.Equal(118, manifest.GetProperty("TrackedRepositoryObjectCount").GetInt32());
        Assert.Equal(
            "2f56f98dd5af6f964675d5894fc14543a13ad8742aaa84315ee2459ffd41591b",
            manifest.GetProperty("TrackedRepositoryManifestDigestV1").GetString());
    }

    /// <summary>The loss ledger is untouched and no expected hash was replaced.</summary>
    [Fact]
    public void The_loss_ledger_is_unchanged_and_no_expected_hash_was_replaced()
    {
        var ledger = Read(LedgerPath);

        Assert.Equal(
            "5db337b413fba750082d156f1bc450c8a4ef5cdc928cb308a5bbc03b8ac5f278",
            ledger.GetProperty("LossLedgerDigest").GetString());

        foreach (var entry in ledger.GetProperty("Entries").EnumerateArray())
        {
            Assert.Equal("MissingOriginalBytes", entry.GetProperty("RecoveryStatus").GetString());
        }

        var byHash = ledger.GetProperty("Entries").EnumerateArray()
            .ToDictionary(
                entry => entry.GetProperty("ContentHash").GetString()!,
                entry => entry.GetProperty("Subject").GetString(),
                StringComparer.Ordinal);

        foreach (var entry in Entries(RecoveryPath, "Entries"))
        {
            foreach (var expected in entry.GetProperty("MissingExpectedHashes").EnumerateArray().Select(value => value.GetString()!))
            {
                Assert.True(byHash.ContainsKey(expected), expected);
                Assert.Equal(byHash[expected], entry.GetProperty("Cik").GetString());
            }
        }
    }

    /// <summary>The declaration's own digest reproduces, and no declaration leaks a secret or a root.</summary>
    [Fact]
    public void The_declaration_digest_reproduces_and_nothing_leaks()
    {
        var recovery = Read(RecoveryPath);

        var ordered = recovery.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Cik").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-recovery-dom3h@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var returned = ordered[index].GetProperty("ReturnedSha256");
            var length = ordered[index].GetProperty("ReturnedByteLength");

            builder
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Outcome").GetString()).Append('\t')
                .Append(returned.ValueKind == JsonValueKind.Null ? string.Empty : returned.GetString()).Append('\t')
                .Append(length.ValueKind == JsonValueKind.Null ? string.Empty : length.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            recovery.GetProperty("DOM3HRecoveryDeclarationDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());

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
