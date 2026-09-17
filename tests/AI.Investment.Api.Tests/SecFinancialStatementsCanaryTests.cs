using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the DOM-3I canary measured what it claims, inside the scope it was given.
/// </summary>
/// <remarks>
/// <para>
/// <strong>FinancialStatements was the last category described by projection rather than
/// measurement.</strong> Twenty-four companyfacts requests replaced the projection: a median
/// document is 3,573,448 bytes, roughly twenty-two times a CompanyProfile one, so the remaining 379
/// are a gigabyte-scale commitment rather than a hundred-megabyte one.
/// </para>
/// <para>
/// <strong>Twenty-two of 24 came back byte-for-byte and two did not recover anything.</strong> The
/// two are the interesting result. companyfacts regenerates from everything a filer has filed to
/// date, so once DOM-3E had already recovered a CIK's current document, the older version still
/// recorded against that CIK cannot be returned by any live request. The run's first classification
/// called those two incidental recoveries, which would have double-counted them into the global
/// total; the assertions here exist so a returned hash can never again be credited to two stages.
/// </para>
/// </remarks>
public sealed class SecFinancialStatementsCanaryTests
{
    private const string RecoveryPath = "declarations/raw-evidence-recovery-dom3i-sec-financialstatements.json";
    private const string CandidatesPath = "declarations/raw-evidence-candidate-dom3i-sec-financialstatements.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";

    private static readonly string[] EarlierRecoveries =
    [
        "declarations/raw-evidence-recovery-dom3e.json",
        "declarations/raw-evidence-recovery-dom3g-eodhd.json",
        "declarations/raw-evidence-recovery-dom3h-sec-companyprofile.json",
    ];

    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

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

    private static IEnumerable<string> Strings(JsonElement entry, string property) =>
        entry.GetProperty(property).EnumerateArray().Select(value => value.GetString()!);

    // ---- authorisation ----------------------------------------------------------------------------

    /// <summary>Exactly the 24 sealed CIKs were requested, and no others.</summary>
    [Fact]
    public void The_canary_covered_exactly_the_twenty_four_sealed_ciks()
    {
        var sealedCiks = Entries(CandidatesPath, "Targets")
            .Select(entry => entry.GetProperty("Cik").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var results = Results();

        Assert.Equal(24, sealedCiks.Count);
        Assert.Equal(24, results.Count);
        Assert.Equal(24, Read(RecoveryPath).GetProperty("SelectedCikCount").GetInt32());

        Assert.Equal(
            sealedCiks,
            results.Select(entry => entry.GetProperty("Cik").GetString()!).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The candidate digest still reproduces, and it is the one the run bound to.</summary>
    [Fact]
    public void The_candidate_digest_the_run_bound_to_still_reproduces()
    {
        var candidates = Read(CandidatesPath);

        var ordered = candidates.GetProperty("Targets").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Cik").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("sec-financialstatements-canary@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RequestPath").GetString()).Append('\t')
                .Append(string.Join(',', Strings(ordered[index], "MissingExpectedHashes"))).Append('\t')
                .Append(ordered[index].GetProperty("SelectionHash").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();

        Assert.Equal(candidates.GetProperty("SecFinancialStatementsCanaryManifestDigest").GetString(), digest);
        Assert.Equal(digest, Read(RecoveryPath).GetProperty("SecFinancialStatementsCanaryManifestDigest").GetString());
    }

    /// <summary>
    /// The selection is reproducible from the ledger alone, so nobody chose these CIKs by hand.
    /// </summary>
    [Fact]
    public void The_selection_is_deterministic_and_reproducible()
    {
        foreach (var entry in Entries(CandidatesPath, "Targets"))
        {
            var cik = entry.GetProperty("Cik").GetString()!;
            var expected = Strings(entry, "MissingExpectedHashes").First();
            var identity = $"sec-edgar|FinancialStatements|{cik}|{expected}";

            Assert.Equal(identity, entry.GetProperty("CanonicalIdentity").GetString());
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant(),
                entry.GetProperty("SelectionHash").GetString());
        }

        var hashes = Entries(CandidatesPath, "Targets")
            .Select(entry => entry.GetProperty("SelectionHash").GetString()!)
            .ToList();

        Assert.Equal(24, hashes.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>Only companyfacts was in scope, and only companyfacts was called.</summary>
    [Fact]
    public void Only_the_companyfacts_endpoint_was_used()
    {
        foreach (var entry in Results())
        {
            var cik = entry.GetProperty("Cik").GetString()!;

            Assert.Equal("sec-edgar", entry.GetProperty("Source").GetString());
            Assert.Equal("FinancialStatements", entry.GetProperty("Category").GetString());
            Assert.Equal($"api/xbrl/companyfacts/CIK{cik}.json", entry.GetProperty("RequestPath").GetString());
            Assert.Equal(10, cik.Length);
            Assert.All(cik, character => Assert.True(char.IsAsciiDigit(character)));
        }

        // The submissions endpoint belongs to DOM-3H and the frames endpoint to nothing yet. Only
        // the request paths are read: the declaration's prose names those endpoints to say they
        // were out of scope, and a rule that cannot tell a request from a disclaimer would punish
        // the file for being explicit.
        var paths = Results()
            .Select(entry => entry.GetProperty("RequestPath").GetString()!)
            .ToList();

        Assert.All(paths, path => Assert.DoesNotContain("submissions", path, StringComparison.OrdinalIgnoreCase));
        Assert.All(paths, path => Assert.DoesNotContain("frames", path, StringComparison.OrdinalIgnoreCase));
        Assert.All(paths, path => Assert.DoesNotContain("eodhd", path, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(24, paths.Distinct(StringComparer.Ordinal).Count());

        // And the run's own measured request log agrees with the declaration, endpoint for endpoint.
        Assert.Equal(paths.Count, Read(RecoveryPath).GetProperty("DispatchCount").GetInt32());
    }

    // ---- network accounting -------------------------------------------------------------------------

    /// <summary>One dispatch per CIK, nothing retried, and the count is measured not asserted.</summary>
    [Fact]
    public void Dispatches_never_exceeded_one_per_cik_and_nothing_was_retried()
    {
        var recovery = Read(RecoveryPath);
        var dispatches = recovery.GetProperty("DispatchCount").GetInt32();

        Assert.InRange(dispatches, 0, 24);
        Assert.Equal(0, recovery.GetProperty("RetryCount").GetInt32());

        var responded = Results()
            .Count(entry => entry.GetProperty("ReturnedSha256").ValueKind != JsonValueKind.Null);

        Assert.Equal(responded, dispatches);
        Assert.Equal(responded, recovery.GetProperty("SuccessfulResponseCount").GetInt32());
        Assert.Equal(0, recovery.GetProperty("FailureCount").GetInt32());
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

        // The whole run had to fit inside the declared ceiling, or the preflight proved nothing.
        Assert.True(
            recovery.GetProperty("SizeBytesTotal").GetInt64() <= recovery.GetProperty("ByteCeiling").GetInt64(),
            "the returned bytes must fit the budget the preflight cleared");
    }

    // ---- recovery ---------------------------------------------------------------------------------

    /// <summary>Every outcome follows from hashes alone, and the five are exhaustive.</summary>
    [Fact]
    public void Each_outcome_follows_from_the_hashes_the_declaration_records()
    {
        var earlier = EarlierRecoveredHashes();

        foreach (var entry in Results())
        {
            var returned = entry.GetProperty("ReturnedSha256");

            if (returned.ValueKind == JsonValueKind.Null)
            {
                Assert.Equal("RequestFailed", entry.GetProperty("Outcome").GetString());

                continue;
            }

            var hash = returned.GetString()!;
            var primary = Strings(entry, "MissingExpectedHashes").ToList();
            var others = Strings(entry, "OtherStillMissingForSubject").ToList();
            var outcome = entry.GetProperty("Outcome").GetString();

            var expected = primary.Contains(hash, StringComparer.Ordinal) ? "ExactRecovery"
                : others.Contains(hash, StringComparer.Ordinal) ? "IncidentalExactRecovery"
                : earlier.Contains(hash) ? "DuplicateOfExistingRecovery"
                : "NewEvidenceDifferentBytes";

            Assert.Equal(expected, outcome);
        }
    }

    /// <summary>
    /// A hash an earlier stage already recovered is never credited to DOM-3I.
    /// </summary>
    /// <remarks>
    /// This is the assertion the stage was missing. The tool's doc comment said it filtered
    /// already-recovered hashes out of each CIK's missing set; the code did not, so two responses
    /// matched hashes DOM-3E had closed and were reported as incidental recoveries. Nothing was
    /// still missing for them to close. Counted, they would have moved the global recovered total to
    /// 275 against a ledger that can only support 273.
    /// </remarks>
    [Fact]
    public void A_hash_recovered_by_an_earlier_stage_closes_nothing_here()
    {
        var earlier = EarlierRecoveredHashes();

        var duplicates = Results()
            .Where(entry => entry.GetProperty("Outcome").GetString() == "DuplicateOfExistingRecovery")
            .ToList();

        Assert.Equal(
            Read(RecoveryPath).GetProperty("DuplicateOfExistingRecoveryCount").GetInt32(),
            duplicates.Count);

        foreach (var entry in duplicates)
        {
            var hash = entry.GetProperty("ReturnedSha256").GetString()!;

            Assert.Contains(hash, earlier);
            Assert.Equal("NO", entry.GetProperty("ByteEquivalent").GetString());

            // Not in this CIK's still-missing set under either heading: nothing here to close.
            Assert.DoesNotContain(hash, Strings(entry, "MissingExpectedHashes"));
            Assert.DoesNotContain(hash, Strings(entry, "OtherStillMissingForSubject"));
        }

        // And no hash DOM-3I claims to have recovered was already recovered by anybody else.
        foreach (var entry in Results()
            .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery"))
        {
            Assert.DoesNotContain(entry.GetProperty("ReturnedSha256").GetString()!, earlier);
        }
    }

    /// <summary>One response never closes more than one distinct hash.</summary>
    [Fact]
    public void No_response_is_counted_as_recovering_more_than_one_hash()
    {
        var closed = Results()
            .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery")
            .Select(entry => entry.GetProperty("ReturnedSha256").GetString()!)
            .ToList();

        Assert.Equal(closed.Count, closed.Distinct(StringComparer.Ordinal).Count());

        var recovery = Read(RecoveryPath);

        Assert.Equal(
            closed.Count,
            recovery.GetProperty("ExactRecoveredCount").GetInt32()
                + recovery.GetProperty("IncidentalExactRecoveredCount").GetInt32());
    }

    /// <summary>Byte equality is the only thing that closes a loss.</summary>
    [Fact]
    public void Only_byte_equality_closes_a_loss()
    {
        foreach (var entry in Results())
        {
            var recovered = entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery";

            Assert.Equal(recovered, entry.GetProperty("ByteEquivalent").GetString() == "YES");
        }
    }

    // ---- accounting ---------------------------------------------------------------------------------

    /// <summary>
    /// The global reconciliation closes, category by category, derived rather than subtracted.
    /// </summary>
    /// <remarks>
    /// The category table is recomputed here from the ledger and all four recovery declarations, so
    /// a figure typed into the declaration cannot disagree with the evidence it summarises. Note how
    /// DOM-3E's incidental recovery is read: it is a top-level record, not a field on an entry, and
    /// a pass that walks entries alone silently loses it and shifts every downstream total by one.
    /// </remarks>
    [Fact]
    public void The_global_loss_accounting_reconciles_by_category()
    {
        var recovery = Read(RecoveryPath);

        var historical = recovery.GetProperty("HistoricalLossEntries").GetInt32();
        var before = recovery.GetProperty("ExactRecoveredBeforeDom3i").GetInt32();
        var during = recovery.GetProperty("ExactRecoveredDom3i").GetInt32();
        var after = recovery.GetProperty("StillMissingAfterDom3i").GetInt32();

        Assert.Equal(1569, historical);
        Assert.Equal(historical, before + during + after);
        Assert.Equal(historical, Read(LedgerPath).GetProperty("MissingCount").GetInt32());

        var ledger = Entries(LedgerPath, "Entries");
        var recovered = EarlierRecoveredHashes();

        foreach (var entry in Results()
            .Where(entry => entry.GetProperty("Outcome").GetString() is "ExactRecovery" or "IncidentalExactRecovery"))
        {
            recovered.Add(entry.GetProperty("ReturnedSha256").GetString()!);
        }

        Assert.Equal(before + during, recovered.Count);

        var observed = ledger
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
            Assert.Equal(
                observed[key].Historical - observed[key].Recovered,
                row.GetProperty("StillMissing").GetInt32());
        }

        Assert.Equal(historical, declared.Sum(row => row.GetProperty("Historical").GetInt32()));
        Assert.Equal(before + during, declared.Sum(row => row.GetProperty("Recovered").GetInt32()));
        Assert.Equal(after, declared.Sum(row => row.GetProperty("StillMissing").GetInt32()));

        // Every DOM-3I recovery is a FinancialStatements loss, and the category headline agrees.
        var facts = declared.Single(row => row.GetProperty("Category").GetString() == "sec-edgar/FinancialStatements");

        Assert.Equal(
            facts.GetProperty("StillMissing").GetInt32(),
            recovery.GetProperty("FinancialStatementsStillMissingAfter").GetInt32());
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

        Assert.True(min <= median && median <= p75 && p75 <= p90 && p90 <= max, "percentiles must be ordered");

        var observed = Results()
            .Where(entry => entry.GetProperty("ReturnedByteLength").ValueKind != JsonValueKind.Null)
            .Select(entry => entry.GetProperty("ReturnedByteLength").GetInt64())
            .ToList();

        Assert.Equal(observed.Min(), min);
        Assert.Equal(observed.Max(), max);
        Assert.Equal(observed.Sum(), recovery.GetProperty("SizeBytesTotal").GetInt64());

        var remaining = recovery.GetProperty("FinancialStatementsStillMissingAfter").GetInt64();

        Assert.Equal(remaining * median, recovery.GetProperty("StorageScenarioMedianBytes").GetInt64());
        Assert.Equal(remaining * p90, recovery.GetProperty("StorageScenarioP90Bytes").GetInt64());
        Assert.Equal(remaining * max, recovery.GetProperty("StorageScenarioMaxBytes").GetInt64());
    }

    // ---- storage and history --------------------------------------------------------------------------

    /// <summary>
    /// Every returned byte is external-durable and safely addressed, and only the duplicates are
    /// also present in the tracked archive.
    /// </summary>
    [Fact]
    public void Every_returned_object_is_external_and_only_duplicates_are_also_tracked()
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

            // A tracked copy exists exactly when an earlier stage committed these same bytes.
            var tracked = File.Exists(Path.Combine(trackedRoot, hash[..2], hash[2..4], hash + ".bin"));

            Assert.Equal(entry.GetProperty("Outcome").GetString() == "DuplicateOfExistingRecovery", tracked);
        }
    }

    /// <summary>
    /// Every returned object is manifest-bound, once, under the class that can be verified.
    /// </summary>
    /// <remarks>
    /// DOM-3G left the cross-class question open when one hash first landed in both stores. DOM-3I
    /// settles it: the manifest lists a content hash once, and where both copies exist the tracked
    /// one is listed, because a checkout can verify that one without an external root.
    /// </remarks>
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
            Assert.Equal("sha256:" + hash, held[hash][0].GetProperty("LogicalIdentity").GetString());

            var expectedClass = entry.GetProperty("Outcome").GetString() == "DuplicateOfExistingRecovery"
                ? "TrackedRepository"
                : "ExternalDurable";

            Assert.Equal(expectedClass, held[hash][0].GetProperty("StorageClass").GetString());
        }

        var recovery = Read(RecoveryPath);

        Assert.Equal(
            recovery.GetProperty("DOM3IRecoveryDeclarationDigest").GetString(),
            manifest.GetProperty("BoundDom3iRecoveryDeclarationDigest").GetString());

        // NOT compared against the manifest's CURRENT digest. This assertion was written that way and
        // DOM-3J broke it within one stage, correctly: the manifest advances every time evidence is
        // recovered, so a stage that pins the live digest is asserting that it was the last stage. What
        // is invariant is the chain - this stage's "after" is the next stage's "before" - and that is
        // checked from the successor's side, where the knowledge belongs.
        Assert.Equal(
            "72fdb8544944464608be732d62702d1d2c987e2f58a5d2c846fe374a42c935e5",
            recovery.GetProperty("MasterRawEvidenceManifestDigestAfter").GetString());

        // The manifest grew by exactly the objects that were not already listed.
        Assert.Equal(
            24,
            recovery.GetProperty("ManifestObjectsAdded").GetInt32()
                + recovery.GetProperty("ManifestObjectsSuppressedAsAlreadyHeld").GetInt32());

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

        Assert.All(
            ledger.GetProperty("Entries").EnumerateArray(),
            entry => Assert.Equal("MissingOriginalBytes", entry.GetProperty("RecoveryStatus").GetString()));

        var byHash = ledger.GetProperty("Entries").EnumerateArray()
            .ToDictionary(
                entry => entry.GetProperty("ContentHash").GetString()!,
                entry => entry.GetProperty("Subject").GetString(),
                StringComparer.Ordinal);

        foreach (var entry in Results())
        {
            foreach (var expected in Strings(entry, "MissingExpectedHashes")
                .Concat(Strings(entry, "OtherStillMissingForSubject")))
            {
                Assert.True(byHash.ContainsKey(expected), expected);
                Assert.Equal(byHash[expected], entry.GetProperty("Cik").GetString());
            }
        }
    }

    /// <summary>The declaration's own digest reproduces, and nothing leaks a secret or a root.</summary>
    [Fact]
    public void The_declaration_digest_reproduces_and_nothing_leaks()
    {
        var recovery = Read(RecoveryPath);

        var ordered = recovery.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Cik").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("raw-evidence-recovery-dom3i@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var returned = ordered[index].GetProperty("ReturnedSha256");
            var length = ordered[index].GetProperty("ReturnedByteLength");

            builder
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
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
            recovery.GetProperty("DOM3IRecoveryDeclarationDigest").GetString(),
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

    /// <summary>
    /// Every hash closed by DOM-3E, DOM-3G or DOM-3H, read in each declaration's own shape.
    /// </summary>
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
                // DOM-3E and DOM-3G key a recovery by the hash that was expected; DOM-3H by the hash
                // that came back, because it checks a response against every missing hash for its CIK.
                var property = entry.TryGetProperty("ExpectedSha256", out var expected) && expected.ValueKind != JsonValueKind.Null
                    ? expected
                    : entry.GetProperty("ReturnedSha256");

                recovered.Add(property.GetString()!);
            }

            // DOM-3E records its one incidental recovery at the top level, not on an entry.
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
