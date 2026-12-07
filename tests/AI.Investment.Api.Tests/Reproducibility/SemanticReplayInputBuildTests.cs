using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// REPRO-SEAL-1: rebuilds the replay inputs of the MarketCap, Debt and Rule 3/4/4 receipts into a
/// workspace, after verifying every binding the three replay manifests declare.
/// </summary>
/// <remarks>
/// <para>
/// Gated, because it reads the durable evidence store and read-only Production. The verification and
/// selection rules it applies are covered by ungated tests in <see cref="SemanticReplayTests"/>.
/// </para>
/// <para>
/// <strong>No acquisition and no write.</strong> The Production session must report itself read-only
/// before any row is read. The rebuilt inputs are then consumed by the existing gated bulk tests, in
/// order, by <c>scripts/run-semantic-replay.ps1</c>.
/// </para>
/// </remarks>
public sealed class SemanticReplayInputBuildTests
{
    internal const string GateVariable = "AIINV_REPLAY_BUILD";

    internal const string EvidenceRootVariable = "AIINV_EVIDENCE_ROOT";

    internal const string ProductionVariable = "AIINV_REPLAY_PRODUCTION_DB";

    internal const string ReverseVariable = "AIINV_REPLAY_REVERSE";

    internal static readonly string[] ManifestNames =
        ["market-cap-replay-manifest.json", "total-debt-v3-replay-manifest.json", "rule344-v2-replay-manifest.json"];

    private readonly ITestOutputHelper _output;

    public SemanticReplayInputBuildTests(ITestOutputHelper output) => _output = output;

    /// <summary>The repository's current definition digests, by the name a manifest binds them under.</summary>
    internal static IReadOnlyDictionary<string, string> Definitions() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ResearchPriceIdentityBindingDefinitionDigest"] = ResearchPriceIdentityBindingSet.DefinitionDigest(),
        ["TotalDebtV1DefinitionDigest"] = TotalDebtDefinition.V1Digest,
        ["TotalDebtV2DefinitionDigest"] = TotalDebtDefinition.V2Digest,
        ["TotalDebtEvidencePolicyV3Digest"] = TotalDebtEvidencePolicy.V3Digest,
        ["NonPermissibleIncomeDefinitionDigest"] = NonPermissibleIncomeDefinitions.NumeratorDigest,
        ["TotalIncomeDefinitionDigest"] = NonPermissibleIncomeDefinitions.DenominatorDigest,
        ["Rule344DefinitionDigest"] = NonPermissibleIncomeDefinitions.RuleDigest,
        ["NpiCompletenessDefinitionDigest"] = NpiResidualCompleteness.CompletenessDefinitionDigest,
        ["DenominatorIntegrityDefinitionDigest"] = NpiResidualCompleteness.DenominatorIntegrityDefinitionDigest,
    };

    internal static JsonElement Manifest(string name) => JsonDocument.Parse(File.ReadAllText(
        Universe.RepositoryPath("declarations", "reproducibility", name))).RootElement;

    /// <summary>The digests of the filings the business-evidence declaration lists - every one is required.</summary>
    internal static IReadOnlyList<string> DeclaredFilings() => JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shar-data-1a-business-evidence-acquisition.json")))
        .RootElement.GetProperty("Documents").EnumerateArray()
        .Select(line => (line.GetString() ?? string.Empty).Split('|'))
        .Where(p => p.Length == 6)
        .Select(p => p[4])
        .Distinct(StringComparer.Ordinal)
        .ToList();

    /// <summary>
    /// SEC-TARGETED-ACQUISITION-1: documents a later stage added to the shared store. The sealed inputs predate them. The sealed
    /// set digest is unchanged, so leaving out one document too many or too few still refuses.
    /// </summary>
    private static HashSet<string> AcquiredAfterTheSeal() =>
        Directory.EnumerateFiles(Universe.RepositoryPath("declarations", "reference"), "sec-acquisition-*.json")
            .SelectMany(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("Documents").EnumerateArray().Select(d => d.GetString()!.Split('|')[0]))
            .ToHashSet(StringComparer.Ordinal);

    [SkippableFact]
    public async Task Replay_inputs_are_rebuilt_from_durable_evidence_and_read_only_production()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The semantic replay input build is off. Set {GateVariable}=1.");

        var evidenceRoot = Environment.GetEnvironmentVariable(EvidenceRootVariable)!;
        var production = Environment.GetEnvironmentVariable(ProductionVariable)!;
        var workspace = Environment.GetEnvironmentVariable(MarketCapitalisationBulkTests.ScratchVariable)!;
        var reverse = string.Equals(Environment.GetEnvironmentVariable(ReverseVariable), "1", StringComparison.Ordinal);

        Assert.False(string.IsNullOrWhiteSpace(evidenceRoot), EvidenceRootVariable);
        Assert.False(string.IsNullOrWhiteSpace(production), ProductionVariable);
        Assert.False(string.IsNullOrWhiteSpace(workspace), MarketCapitalisationBulkTests.ScratchVariable);
        Assert.Contains("default_transaction_read_only=on", production, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(workspace);

        var repository = Universe.RepositoryPath();
        var sha256Root = Path.Combine(evidenceRoot, "sha256");
        var scheduleRoot = Path.Combine(evidenceRoot, "sec-schedule13");
        var manifests = ManifestNames.ToDictionary(n => n, Manifest, StringComparer.Ordinal);
        var marketCap = manifests["market-cap-replay-manifest.json"];

        // ---- 1. every binding, before any calculation --------------------------------------------
        foreach (var (name, manifest) in manifests)
        {
            SemanticReplay.Verify(manifest, evidenceRoot, repository, Definitions());
            Line("verified " + name);
        }

        var sets = marketCap.GetProperty("ObjectSets").EnumerateArray().ToDictionary(s => s.GetProperty("Id").GetString()!, StringComparer.Ordinal);
        var documents = SemanticReplay.ScheduleDocuments(scheduleRoot);
        var later = AcquiredAfterTheSeal();
        var feeds = SemanticReplay.SubmissionsFeeds(sha256Root).Where(f => !later.Contains(f.Digest)).ToList();
        var filings = DeclaredFilings();

        SemanticReplay.VerifyObjectSet("sec-schedule13-documents", [.. documents.Values],
            d => Path.Combine(scheduleRoot, d + ".raw"), sets["sec-schedule13-documents"].GetProperty("SetDigest").GetString()!);
        Assert.Equal(sets["sec-schedule13-index"].GetProperty("SetDigest").GetString(),
            SemanticReplay.SetDigest("sec-schedule13-index", documents.Select(kv => kv.Key + "|" + kv.Value)));
        SemanticReplay.VerifyObjectSet("sec-submissions-feeds", [.. feeds.Select(f => f.Digest)],
            d => SemanticReplay.StoreObject(sha256Root, d), sets["sec-submissions-feeds"].GetProperty("SetDigest").GetString()!);
        SemanticReplay.VerifyObjectSet("declared-filings", filings,
            d => SemanticReplay.StoreObject(sha256Root, d), sets["declared-filings"].GetProperty("SetDigest").GetString()!);

        Line(FormattableString.Invariant($"object sets verified: schedule documents {documents.Count}, feeds {feeds.Count}, declared filings {filings.Count}"));

        // ---- 2. the Schedule 13 manifest, from the held submissions feeds ------------------------
        var population = MarketCapitalisationBulkTests.ResearchPopulation();
        var candidates = new List<SemanticReplay.ScheduleCandidate>();

        foreach (var (digest, cik) in feeds)
        {
            using var feed = JsonDocument.Parse(File.ReadAllBytes(SemanticReplay.StoreObject(sha256Root, digest)));
            candidates.AddRange(SemanticReplay.ScheduleCandidates(feed.RootElement, cik));
        }

        var selected = SemanticReplay.SelectSchedules(candidates, population.ToHashSet(StringComparer.Ordinal));
        var inputs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["sched13-manifest"] = SemanticReplay.ScheduleManifest(selected, documents),
        };

        // ---- 3. read-only Production -------------------------------------------------------------
        await using (var connection = new NpgsqlConnection(production))
        {
            await connection.OpenAsync();

            foreach (var source in new[] { "px", "splits", "debt", "revenue" })
            {
                inputs[source] = await SemanticReplay.ExportAsync(connection, source, population);
            }
        }

        // ---- 4. canonical digests against the sealed recipe, then write ------------------------
        var expected = manifests.Values
            .SelectMany(m => m.GetProperty("Inputs").EnumerateArray())
            .GroupBy(i => i.GetProperty("Name").GetString()!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(i => i.GetProperty("CanonicalDigest").GetString()!).Distinct().Single(), StringComparer.Ordinal);

        foreach (var (name, lines) in inputs)
        {
            var digest = SemanticReplay.CanonicalDigest(name, lines);
            Line(FormattableString.Invariant($"input {name,-16} rows {lines.Count,7}  canonical {digest}"));

            if (!expected.TryGetValue(name, out var sealedDigest) || sealedDigest != digest)
            {
                throw new SemanticReplayException(SemanticReplayFailure.InputDigestMismatch, name);
            }

            File.WriteAllText(Path.Combine(workspace, SemanticReplay.InputFile[name]),
                string.Join('\n', reverse ? lines.Reverse() : lines) + "\n");
        }

        Line(reverse ? "inputs written in REVERSED line order" : "inputs written in canonical line order");
    }

    /// <summary>
    /// After the bulk chain has run over the rebuilt inputs: the intermediate receipts it produced must equal
    /// the sealed ones - canonically for the cross-binding receipts, byte-for-byte for the MarketCap and Debt
    /// V3 receipts, which the chain itself writes in a fixed form.
    /// </summary>
    [SkippableFact]
    public void Replay_receipts_equal_the_sealed_receipts()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(VerifyGateVariable), "1", StringComparison.Ordinal),
            $"The semantic replay receipt check is off. Set {VerifyGateVariable}=1.");

        var workspace = Environment.GetEnvironmentVariable(MarketCapitalisationBulkTests.ScratchVariable)!;
        Assert.False(string.IsNullOrWhiteSpace(workspace), MarketCapitalisationBulkTests.ScratchVariable);

        foreach (var manifest in ManifestNames.Select(Manifest))
        {
            foreach (var receipt in manifest.GetProperty("Receipts").EnumerateArray())
            {
                var name = receipt.GetProperty("Name").GetString()!;
                var path = Path.Combine(workspace, receipt.GetProperty("File").GetString()!.Replace('/', Path.DirectorySeparatorChar));

                if (!File.Exists(path))
                {
                    throw new SemanticReplayException(SemanticReplayFailure.RequiredEvidenceObjectMissing, name);
                }

                var actual = receipt.TryGetProperty("CanonicalDigest", out var canonical)
                    ? SemanticReplay.CanonicalDigest(name, File.ReadAllLines(path))
                    : SemanticReplay.FileSha256(path);
                var sealedDigest = canonical.ValueKind == JsonValueKind.String ? canonical.GetString() : receipt.GetProperty("Sha256").GetString();

                Line(FormattableString.Invariant($"receipt {name,-26} {actual}"));
                Assert.Equal(sealedDigest, actual);
            }
        }
    }

    internal const string VerifyGateVariable = "AIINV_REPLAY_VERIFY";

    private void Line(string text) => _output.WriteLine(text);
}
