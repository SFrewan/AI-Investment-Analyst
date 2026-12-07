using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// REPRO-SEAL-1, ungated: the replay manifests, their agreement with the repository, the refusal of every
/// broken binding, order invariance, and the Schedule 13 selection rule. No evidence store is read.
/// </summary>
public sealed partial class SemanticReplayTests : IDisposable
{
    private static readonly string[] ManifestNames = SemanticReplayInputBuildTests.ManifestNames;

    private static readonly string[] EvidenceRoots = ["Evidence", "Repository"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "repro-seal-1-" + Guid.NewGuid().ToString("N"));

    public SemanticReplayTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [GeneratedRegex(@"[A-Za-z]:\\|AIInvestmentEvidence|\\Users\\|/Users/|localadmin", RegexOptions.IgnoreCase)]
    private static partial Regex MachinePath();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|password|Username=", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();

    private static JsonObject Node(string name) => JsonNode.Parse(File.ReadAllText(
        Universe.RepositoryPath("declarations", "reproducibility", name)))!.AsObject();

    private static JsonElement E(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement;

    // ---- the manifests ---------------------------------------------------------------------------------

    /// <summary>Every manifest names the recipe, carries no machine path or secret, and binds by content.</summary>
    [Fact]
    public void Manifests_are_path_free_and_bound_to_the_recipe()
    {
        foreach (var name in ManifestNames.Append("post-security-semantic-replay.json"))
        {
            var text = File.ReadAllText(Universe.RepositoryPath("declarations", "reproducibility", name));

            Assert.DoesNotMatch(MachinePath(), text);
            Assert.DoesNotMatch(Secret(), text);
        }

        foreach (var manifest in ManifestNames.Select(SemanticReplayInputBuildTests.Manifest))
        {
            Assert.Equal("semantic-replay-manifest@1", manifest.GetProperty("Schema").GetString());
            Assert.Equal(SemanticReplay.ProcedureId, manifest.GetProperty("ProcedureId").GetString());
            Assert.All(manifest.GetProperty("Evidence").EnumerateArray(), e =>
            {
                Assert.Contains(e.GetProperty("Root").GetString(), EvidenceRoots);
                Assert.Matches("^[0-9a-f]{64}$", e.GetProperty("Sha256").GetString()!);
            });
            Assert.All(manifest.GetProperty("Inputs").EnumerateArray(), i =>
                Assert.Equal(SemanticReplay.InputFile[i.GetProperty("Name").GetString()!], i.GetProperty("File").GetString()));
        }
    }

    /// <summary>Every definition and declaration a manifest binds equals the repository's, checked by the replay's own verifier.</summary>
    [Fact]
    public void Manifest_definitions_and_declarations_equal_the_repository()
    {
        foreach (var name in ManifestNames)
        {
            var manifest = Node(name);
            manifest["Evidence"] = new JsonArray();

            SemanticReplay.Verify(E(manifest), _root, Universe.RepositoryPath(), SemanticReplayInputBuildTests.Definitions());
        }
    }

    /// <summary>The expected results are the historically sealed values, read from the code that sealed them.</summary>
    [Fact]
    public void Expected_results_are_the_historically_sealed_values()
    {
        var debt = SemanticReplayInputBuildTests.Manifest("total-debt-v3-replay-manifest.json").GetProperty("ExpectedResults");
        var rule = SemanticReplayInputBuildTests.Manifest("rule344-v2-replay-manifest.json").GetProperty("ExpectedResults");
        var marketCap = SemanticReplayInputBuildTests.Manifest("market-cap-replay-manifest.json");

        Assert.Equal(TotalDebtV2BulkTests.V1SealedResultDigest, debt.GetProperty("TotalDebtV1ResultDigest").GetString());
        Assert.Equal(TotalDebtEvidencePolicy.V2SealedResultDigest, debt.GetProperty("TotalDebtV2ResultDigest").GetString());
        Assert.Equal("778e6430dd7e78e6e296e67ce77865b4e15f03495720fb5609bcec0e9c6f6a5b", debt.GetProperty("TotalDebtV3ResultDigest").GetString());
        Assert.Equal(1348, debt.GetProperty("V3").GetProperty("Computable").GetInt32());
        Assert.Equal(794, debt.GetProperty("V3").GetProperty("Pass").GetInt32());
        Assert.Equal(554, debt.GetProperty("V3").GetProperty("Fail").GetInt32());
        Assert.Equal(728, debt.GetProperty("V3").GetProperty("Refused").GetInt32());

        Assert.Equal(NpiResidualAuthorityBulkTests.ResultV1Digest, rule.GetProperty("Rule344ResearchResultV1Digest").GetString());
        Assert.Equal(NpiResidualAuthorityBulkTests.ResultV2Digest, rule.GetProperty("Rule344ResearchResultV2Digest").GetString());
        Assert.Equal(NpiResearchInterpretationTests.InterpretationDigest, rule.GetProperty("OwnerNpiResearchInterpretationDigest").GetString());
        Assert.Equal(0, rule.GetProperty("V2").GetProperty("Pass").GetInt32());
        Assert.Equal(55, rule.GetProperty("V2").GetProperty("Fail").GetInt32());
        Assert.Equal(4525, rule.GetProperty("V2").GetProperty("Refused").GetInt32());

        Assert.Equal("e09f9c846806720b39e796d7f0d43cf35e4fea854bfbca77877cb931aae76ed2",
            marketCap.GetProperty("Receipts").EnumerateArray().Single(r => r.GetProperty("Name").GetString() == "marketcap").GetProperty("Sha256").GetString());
        Assert.Equal(2076, marketCap.GetProperty("ExpectedCounts").GetProperty("MarketCapReadyPairs").GetInt32());
    }

    /// <summary>
    /// The manifests agree with one another: an input has one digest everywhere, every consumed receipt is
    /// produced by an upstream manifest with the same digest, and no manifest consumes a receipt nobody produces.
    /// </summary>
    [Fact]
    public void Manifests_are_mutually_consistent()
    {
        var manifests = ManifestNames.Select(SemanticReplayInputBuildTests.Manifest).ToList();

        Assert.All(manifests.SelectMany(m => m.GetProperty("Inputs").EnumerateArray())
                .GroupBy(i => i.GetProperty("Name").GetString()),
            g => Assert.Single(g.Select(i => i.GetProperty("CanonicalDigest").GetString()).Distinct()));

        var produced = manifests.SelectMany(m => m.GetProperty("Receipts").EnumerateArray())
            .ToDictionary(r => r.GetProperty("Name").GetString()!, r => r, StringComparer.Ordinal);

        foreach (var consumed in manifests.Where(m => m.TryGetProperty("ConsumesReceipts", out _))
            .SelectMany(m => m.GetProperty("ConsumesReceipts").EnumerateArray()))
        {
            var source = produced[consumed.GetProperty("Name").GetString()!];
            var key = consumed.TryGetProperty("Sha256", out _) ? "Sha256" : "CanonicalDigest";

            Assert.Equal(source.GetProperty(key).GetString(), consumed.GetProperty(key).GetString());
        }
    }

    /// <summary>
    /// The post-security declaration records no disagreement: every expected value equals its actual value,
    /// no Rule 3/4/4 V3 exists, nothing was written and Gate 6 did not change.
    /// </summary>
    [Fact]
    public void Post_security_declaration_records_exact_reproduction()
    {
        var declaration = JsonNode.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "reproducibility", "post-security-semantic-replay.json")))!.AsObject();

        static IEnumerable<JsonObject> Objects(JsonNode? node) => node switch
        {
            JsonObject o => new[] { o }.Concat(o.SelectMany(kv => Objects(kv.Value))),
            JsonArray a => a.SelectMany(Objects),
            _ => [],
        };

        var pairs = 0;

        foreach (var o in Objects(declaration))
        {
            foreach (var (key, value) in o.Where(kv => kv.Key.StartsWith("Expected", StringComparison.Ordinal)))
            {
                var actualKey = "Actual" + key["Expected".Length..];
                Assert.True(o.ContainsKey(actualKey), actualKey);
                Assert.Equal(value!.ToJsonString(), o[actualKey]!.ToJsonString());
                pairs++;
            }

            if (o.ContainsKey("Expected") && o.ContainsKey("Actual"))
            {
                Assert.Equal(o["Expected"]!.ToJsonString(), o["Actual"]!.ToJsonString());
                pairs++;
            }
        }

        Assert.True(pairs >= 12, "expected/actual pairs " + pairs);
        Assert.False(declaration["Rule344"]!["V3Created"]!.GetValue<bool>());
        Assert.False(declaration["Production"]!["Write"]!.GetValue<bool>());
        Assert.False(declaration["Gate6Changed"]!.GetValue<bool>());
        Assert.Equal(0, declaration["Network"]!["SecNetworkDispatches"]!.GetValue<int>());
        Assert.Equal(0, declaration["Network"]!["ProviderNetworkDispatches"]!.GetValue<int>());
        Assert.Equal(3, declaration["ReplayConfirmations"]!.AsArray().Count);
    }

    // ---- failure injections ---------------------------------------------------------------------------

    private static JsonObject Synthetic(string definitionValue, string evidenceLocator, string evidenceSha)
    {
        var manifest = new JsonObject
        {
            ["Definitions"] = new JsonObject { ["TotalDebtV1DefinitionDigest"] = definitionValue },
            ["Declarations"] = new JsonArray(),
            ["Evidence"] = new JsonArray(new JsonObject
            {
                ["Id"] = "fixture-object",
                ["Root"] = "Evidence",
                ["Locator"] = evidenceLocator,
                ["Sha256"] = evidenceSha,
            }),
        };

        return manifest;
    }

    private string Fixture(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return SemanticReplay.FileSha256(path);
    }

    private static SemanticReplayFailure FailureOf(Action act) => Assert.Throws<SemanticReplayException>(act).Failure;

    /// <summary>§13: a required object that is absent refuses as RequiredEvidenceObjectMissing - never skipped.</summary>
    [Fact]
    public void A_missing_required_object_refuses()
    {
        var digest = Fixture("present.json", "{}");
        File.Delete(Path.Combine(_root, "present.json"));

        Assert.Equal(SemanticReplayFailure.RequiredEvidenceObjectMissing, FailureOf(() =>
            SemanticReplay.Verify(E(Synthetic(TotalDebtDefinition.V1Digest, "present.json", digest)), _root, Universe.RepositoryPath(),
                SemanticReplayInputBuildTests.Definitions())));

        Assert.Equal(SemanticReplayFailure.RequiredEvidenceObjectMissing, FailureOf(() =>
            SemanticReplay.VerifyObjectSet("fixture", [digest], d => Path.Combine(_root, d + ".raw"), SemanticReplay.SetDigest("fixture", [digest]))));
    }

    /// <summary>The real MarketCap manifest, pointed at an empty evidence root, refuses on its first required object.</summary>
    [Fact]
    public void The_real_manifest_refuses_when_a_durable_object_is_hidden()
    {
        var manifest = Node("market-cap-replay-manifest.json");

        var failure = Assert.Throws<SemanticReplayException>(() =>
            SemanticReplay.Verify(E(manifest), _root, Universe.RepositoryPath(), SemanticReplayInputBuildTests.Definitions()));

        Assert.Equal(SemanticReplayFailure.RequiredEvidenceObjectMissing, failure.Failure);
        Assert.Contains("provider-active-symbol-list", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>§14: a wrong expected evidence digest refuses before any calculation.</summary>
    [Fact]
    public void A_wrong_evidence_digest_refuses()
    {
        Fixture("object.json", "{\"a\":1}");

        Assert.Equal(SemanticReplayFailure.EvidenceDigestMismatch, FailureOf(() =>
            SemanticReplay.Verify(E(Synthetic(TotalDebtDefinition.V1Digest, "object.json", new string('0', 64))), _root, Universe.RepositoryPath(),
                SemanticReplayInputBuildTests.Definitions())));

        var digest = Fixture(new string('a', 64) + ".raw", "tampered");
        Assert.Equal(SemanticReplayFailure.EvidenceDigestMismatch, FailureOf(() =>
            SemanticReplay.VerifyObjectSet("fixture", [new string('a', 64)], d => Path.Combine(_root, d + ".raw"), "unused")));
        Assert.NotEqual(new string('a', 64), digest);
    }

    /// <summary>§15: a manifest expecting a different definition digest refuses, first, and is never migrated.</summary>
    [Fact]
    public void A_definition_mismatch_refuses_first()
    {
        var digest = Fixture("object.json", "{}");

        Assert.Equal(SemanticReplayFailure.DefinitionDigestMismatch, FailureOf(() =>
            SemanticReplay.Verify(E(Synthetic(new string('f', 64), "missing.json", digest)), _root, Universe.RepositoryPath(),
                SemanticReplayInputBuildTests.Definitions())));

        var unknown = Synthetic(TotalDebtDefinition.V1Digest, "object.json", digest);
        unknown["Definitions"]!["NotARepositoryDefinition"] = new string('1', 64);
        Assert.Equal(SemanticReplayFailure.DefinitionDigestMismatch, FailureOf(() =>
            SemanticReplay.Verify(E(unknown), _root, Universe.RepositoryPath(), SemanticReplayInputBuildTests.Definitions())));
    }

    /// <summary>A declaration whose content no longer matches the sealed digest refuses.</summary>
    [Fact]
    public void A_changed_declaration_refuses()
    {
        var manifest = Node("rule344-v2-replay-manifest.json");
        manifest["Evidence"] = new JsonArray();
        manifest["Declarations"]![0]!["Sha256"] = new string('0', 64);

        Assert.Equal(SemanticReplayFailure.DeclarationDigestMismatch, FailureOf(() =>
            SemanticReplay.Verify(E(manifest), _root, Universe.RepositoryPath(), SemanticReplayInputBuildTests.Definitions())));
    }

    // ---- order invariance and the canonical form --------------------------------------------------------

    /// <summary>§12: canonical and set digests do not depend on line or member order, and do depend on content.</summary>
    [Fact]
    public void Canonical_digests_are_order_invariant()
    {
        string[] lines = ["b|2021-01-01T00:00:00Z|2021-01-02T00:00:00Z|1", "a|2021-01-01T00:00:00Z|2021-01-02T00:00:00Z|2", "c|x|y|3"];

        Assert.Equal(SemanticReplay.CanonicalDigest("px", lines), SemanticReplay.CanonicalDigest("px", lines.Reverse().Append("")));
        Assert.Equal(SemanticReplay.SetDigest("s", ["x", "y"]), SemanticReplay.SetDigest("s", ["y", "x", "x"]));
        Assert.NotEqual(SemanticReplay.CanonicalDigest("px", lines), SemanticReplay.CanonicalDigest("debt", lines));
        Assert.NotEqual(SemanticReplay.CanonicalDigest("px", lines), SemanticReplay.CanonicalDigest("px", lines.Take(2)));
        Assert.Equal("2021-09-01T20:00:00Z", SemanticReplay.Instant(new DateTimeOffset(2021, 9, 1, 23, 0, 0, TimeSpan.FromHours(3)).UtcDateTime));
    }

    /// <summary>A declaration digest ignores the checkout's line endings.</summary>
    [Fact]
    public void Declaration_digest_ignores_line_endings()
    {
        File.WriteAllText(Path.Combine(_root, "lf.json"), "{\n  \"a\": 1\n}\n");
        File.WriteAllText(Path.Combine(_root, "crlf.json"), "{\r\n  \"a\": 1\r\n}\r\n");

        Assert.Equal(SemanticReplay.DeclarationDigest(Path.Combine(_root, "lf.json")), SemanticReplay.DeclarationDigest(Path.Combine(_root, "crlf.json")));
    }

    // ---- the Schedule 13 recipe --------------------------------------------------------------------------

    private static SemanticReplay.ScheduleCandidate C(string cik, string accession, string at, string form = "SC 13G") => new(cik, accession, form, at);

    /// <summary>
    /// The selection: earliest overall (outside the window), earliest and latest inside it, a tie resolved to
    /// the ordinally smallest accession, a duplicate from a second feed version collapsed, a non-member ignored.
    /// </summary>
    [Fact]
    public void Schedule_selection_follows_the_sealed_rule()
    {
        SemanticReplay.ScheduleCandidate[] candidates =
        [
            C("0000000001", "A-1", "2006-01-10T16:10:08.000Z"),
            C("0000000001", "A-2", "2021-10-01T00:00:00.000Z"),
            C("0000000001", "A-3", "2023-01-01T00:00:00.000Z"),
            C("0000000001", "A-5", "2025-06-01T00:00:00.000Z"),
            C("0000000001", "A-4", "2025-06-01T00:00:00.000Z"),
            C("0000000001", "A-3", "2023-01-01T00:00:00.000Z"),
            C("0000000001", "A-9", "2026-09-01T00:00:00.000Z"),
            C("0000000002", "B-1", "2022-01-01T00:00:00.000Z"),
            C("0000000099", "Z-1", "2022-01-01T00:00:00.000Z"),
        ];

        var population = new HashSet<string>(["0000000001", "0000000002"], StringComparer.Ordinal);
        var selected = SemanticReplay.SelectSchedules(candidates, population).Select(c => c.Accession).ToList();

        Assert.Equal(["A-1", "A-2", "A-4", "B-1"], selected);
        Assert.Equal(selected, SemanticReplay.SelectSchedules(candidates.Reverse(), population).Select(c => c.Accession));
    }

    /// <summary>The manifest line format the bulk read consumes; an accession with no stored document is failed.</summary>
    [Fact]
    public void Schedule_manifest_marks_unstored_documents_failed()
    {
        var lines = SemanticReplay.ScheduleManifest(
            [C("0000000001", "A-1", "2006-01-10T16:10:08.000Z"), C("0000000001", "A-2", "2021-10-01T00:00:00.000Z", "SC 13D/A")],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["A-2"] = new string('d', 64) });

        Assert.Equal(
        [
            "0000000001|A-1|SC 13G||2006-01-10T16:10:08.000Z|failed",
            "0000000001|A-2|SC 13D/A|" + new string('d', 64) + "|2021-10-01T00:00:00.000Z|ok",
        ], lines);
    }

    /// <summary>Only filings whose form starts with "SC 13" are candidates, attributed to the feed's own CIK.</summary>
    [Fact]
    public void Feed_candidates_are_schedule_13_forms_only()
    {
        var feed = JsonDocument.Parse("""
            {"cik":"80420","filings":{"recent":{
              "accessionNumber":["1","2","3","4"],
              "form":["10-K","SC 13G/A","SC 13GA","SC TO-T"],
              "acceptanceDateTime":["2021-01-01T00:00:00.000Z","2021-02-01T00:00:00.000Z","2021-03-01T00:00:00.000Z","2021-04-01T00:00:00.000Z"]}}}
            """).RootElement;

        var candidates = SemanticReplay.ScheduleCandidates(feed, "0000080420").ToList();

        Assert.Equal(["2", "3"], candidates.Select(c => c.Accession));
        Assert.All(candidates, c => Assert.Equal("0000080420", c.Cik));
    }

    /// <summary>
    /// SEC-EVENT-AND-STATUS-CONTRACTS-1 section 3: membership is named, never discovered. Unrelated later evidence changes
    /// nothing; a missing, altered, substituted, added or dropped member refuses.
    /// </summary>
    [Fact]
    public void Sealed_membership_ignores_later_evidence_and_refuses_any_change_to_a_member()
    {
        var store = Path.Combine(_root, "sha256");
        string Put(string content)
        {
            var digest = SemanticReplay.Sha256(Encoding.UTF8.GetBytes(content));
            var path = SemanticReplay.StoreObject(store, digest);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return digest;
        }

        SemanticReplayFailure Refused(Action act) => Assert.Throws<SemanticReplayException>(act).Failure;
        const string Recent = ""","filings":{"recent":{"accessionNumber":[],"form":[],"acceptanceDateTime":[]}}}""";
        var held = Put("""{"cik":"2178" """ + Recent);

        // A newer feed for the same company joins the store. The replay still reads only the sealed one.
        var newer = Put("""{"cik":"2178","name":"later" """ + Recent);
        Assert.Equal([(held, "0000002178")], SemanticReplay.SubmissionsFeeds(store, [held]));

        var sealedDigest = SemanticReplay.SetDigest("sec-submissions-feeds", [held]);
        var list = Path.Combine(_root, "members.json");
        void Members(params string[] m) => File.WriteAllText(list, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string[]> { ["sec-submissions-feeds"] = m }));
        IReadOnlyList<string> Read() => SemanticReplay.SealedMembers("sec-submissions-feeds", sealedDigest, list);
        Members(held);
        Assert.Equal([held], Read());
        foreach (var changed in new string[][] { [newer], [held, newer], [held, held], [] })
        {
            Members(changed);
            Assert.Equal(SemanticReplayFailure.EvidenceDigestMismatch, Refused(() => Read()));
        }

        File.AppendAllText(SemanticReplay.StoreObject(store, held), " ");
        Assert.Equal(SemanticReplayFailure.EvidenceDigestMismatch, Refused(() => SemanticReplay.SubmissionsFeeds(store, [held])));
        File.Delete(SemanticReplay.StoreObject(store, held));
        Assert.Equal(SemanticReplayFailure.RequiredEvidenceObjectMissing, Refused(() => SemanticReplay.SubmissionsFeeds(store, [held])));
        Assert.Equal(SemanticReplayFailure.EvidenceDigestMismatch, Refused(() => SemanticReplay.SubmissionsFeeds(store, [Put("""{"facts":{}}""")])));

        Assert.Equal(SemanticReplayFailure.RequiredEvidenceObjectMissing, Refused(() => SemanticReplay.ScheduleDocuments(_root, ["a|1"])));
        File.WriteAllText(Path.Combine(_root, "idx-a.txt"), "2");
        File.WriteAllText(Path.Combine(_root, "idx-b.txt"), "9");
        Assert.Equal(SemanticReplayFailure.EvidenceDigestMismatch, Refused(() => SemanticReplay.ScheduleDocuments(_root, ["a|1"])));
        Assert.Equal("2", Assert.Single(SemanticReplay.ScheduleDocuments(_root, ["a|2"])).Value);
    }

    /// <summary>The tracked lists reproduce the digests REPRO-SEAL-1 sealed, and no replay step scans the store.</summary>
    [Fact]
    public void The_tracked_members_reproduce_the_historical_set_digests()
    {
        var sets = SemanticReplayInputBuildTests.Manifest("market-cap-replay-manifest.json").GetProperty("ObjectSets").EnumerateArray().ToDictionary(s => s.GetProperty("Id").GetString()!, s => s);

        foreach (var id in new[] { "sec-submissions-feeds", "sec-schedule13-index" })
        {
            Assert.Equal(sets[id].GetProperty("Count").GetInt32(), SemanticReplay.SealedMembers(id, sets[id].GetProperty("SetDigest").GetString()!).Count);
        }

        Assert.Equal(414, SemanticReplay.SealedMembers("sec-companyfacts", SemanticReplay.CompanyFactsSetDigest).Count);

        foreach (var source in new[] { "Reproducibility/SemanticReplay.cs", "Reproducibility/SemanticReplayInputBuildTests.cs", "TotalDebtV2BulkTests.cs", "TotalDebtV3BulkTests.cs", "ScheduleThirteenBulkReadTests.cs", "MarketCapitalisationBulkTests.cs" })
        {
            var text = File.ReadAllText(Path.Combine(Universe.RepositoryPath("tests", "AI.Investment.Api.Tests"), source));
            Assert.DoesNotContain("SearchOption.AllDirectories", text, StringComparison.Ordinal);
            Assert.DoesNotContain("sec-acquisition-", text, StringComparison.Ordinal);
        }
    }
}
