using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That DOM-4D landed exactly the identity-backed 65, on their own raw evidence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The 30 are not a shortfall.</strong> Each is an evidence-backed refusal carried forward
/// from four identity stages, and the declaration lists them by name so nobody has to infer which
/// candidates were left and why.
/// </para>
/// <para>
/// <strong>53 of the 65 are reverse splits.</strong> That is the population DOM-1 built
/// <c>corporate-action@2</c> for: a quotient cannot represent 1-for-22 or 1-for-30 without losing the
/// value, so every action here carries the archived document's own two halves and nothing divides.
/// </para>
/// </remarks>
public sealed class CorporateActionLandingDom4dTests
{
    private const string LandingPath = "declarations/corporate-action-landing-dom4d.json";
    private const string CorpusPath = "declarations/split-candidate-corpus-2021-2026.json";
    private const string SplitArchivePath = "declarations/split-archive-manifest-2021-2026.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";

    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

    /// <summary>The four identity stages a landed candidate may have come from.</summary>
    private static readonly string[] IdentityStages = ["DOM-3A", "DOM-4A", "DOM-4B", "DOM-4C"];

    private static string Path_(string relative) =>
        Path.Combine(DurableSplitArchive.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

    private static JsonElement Read(string relative)
    {
        var path = Path_(relative);

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static List<JsonElement> Entries() => [.. Read(LandingPath).GetProperty("Entries").EnumerateArray()];

    private static List<JsonElement> Excluded() =>
        [.. Read(LandingPath).GetProperty("ExcludedUnresolvedCandidates").EnumerateArray()];

    private static decimal Decimal_(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    // ---- scope ----------------------------------------------------------------------------------

    /// <summary>65 landed, 30 excluded, 95 accounted for, and the two sets are disjoint.</summary>
    [Fact]
    public void The_landing_scope_is_exactly_the_sixty_five_and_accounts_for_all_ninety_five()
    {
        var landing = Read(LandingPath);
        var entries = Entries();
        var excluded = Excluded();

        Assert.Equal(65, entries.Count);
        Assert.Equal(30, excluded.Count);
        Assert.Equal(95, entries.Count + excluded.Count);

        Assert.Equal(65, landing.GetProperty("CandidateCount").GetInt32());
        Assert.Equal(65, landing.GetProperty("ResolvedCandidates").GetInt32());
        Assert.Equal(30, landing.GetProperty("UnresolvedCandidates").GetInt32());
        Assert.Equal(0, landing.GetProperty("AmbiguousCandidates").GetInt32());
        Assert.Equal("65/30/0", landing.GetProperty("IdentityGate").GetString());

        var landed = entries
            .Select(entry => entry.GetProperty("VendorSymbol").GetString() + "|" + entry.GetProperty("EffectiveDate").GetString())
            .ToHashSet(StringComparer.Ordinal);

        var refused = excluded
            .Select(entry => entry.GetProperty("VendorSymbol").GetString() + "|" + entry.GetProperty("EffectiveDate").GetString())
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(65, landed.Count);
        Assert.Equal(30, refused.Count);
        Assert.Empty(landed.Intersect(refused, StringComparer.Ordinal));

        // And together they are the corpus exactly - no candidate invented, none dropped.
        var corpus = Read(CorpusPath).GetProperty("Candidates").EnumerateArray()
            .Select(entry => entry.GetProperty("VendorSymbol").GetString() + "|" + entry.GetProperty("EventDate").GetString())
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(corpus, landed.Union(refused, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>Every landed candidate names the identity stage and path that resolved it.</summary>
    [Fact]
    public void Every_landed_candidate_names_the_identity_that_resolved_it()
    {
        var stages = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in Entries())
        {
            var stage = entry.GetProperty("IdentityStage").GetString()!;
            var path = entry.GetProperty("IdentityResolutionPath").GetString()!;

            Assert.Contains(stage, IdentityStages);
            Assert.NotEmpty(path);

            // The path is a source and a kind, never a bare ticker.
            Assert.True(
                path.Contains("VendorSymbol", StringComparison.Ordinal)
                    || path.Contains("Ticker", StringComparison.Ordinal),
                path);

            stages[stage] = stages.GetValueOrDefault(stage) + 1;
        }

        Assert.Equal(19, stages["DOM-3A"]);
        Assert.Equal(14, stages["DOM-4A"]);
        Assert.Equal(26, stages["DOM-4B"]);
        Assert.Equal(6, stages["DOM-4C"]);
    }

    // ---- evidence -------------------------------------------------------------------------------

    /// <summary>
    /// Every landed action's halves and evidence hash come from a verified archive document.
    /// </summary>
    /// <remarks>
    /// The halves are checked against the archive's own parsed entries, so a declaration that had
    /// quietly recomputed a ratio from a quotient would disagree here rather than pass.
    /// </remarks>
    [Fact]
    public void Every_landed_action_carries_exact_halves_from_a_verified_archive_document()
    {
        var archive = DurableSplitArchive.Read();

        Assert.Equal(archive.SourceArchiveManifestDigest, archive.RecomputedDigest);

        var byKey = archive.Documents
            .Where(document => document.SubjectIdentifier is not null)
            .SelectMany(document => document.Entries.Select(entry => (
                Key: document.SubjectIdentifier! + "|" + entry.Effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                entry.Ratio,
                document.Sha256)))
            .ToDictionary(row => row.Key, row => (row.Ratio, row.Sha256), StringComparer.Ordinal);

        var reverse = 0;

        foreach (var entry in Entries())
        {
            var key = entry.GetProperty("VendorSymbol").GetString() + "|" + entry.GetProperty("EffectiveDate").GetString();

            Assert.True(byKey.ContainsKey(key), key);

            var (ratio, sha) = byKey[key];

            Assert.Equal(ratio.Numerator, Decimal_(entry.GetProperty("RatioNumerator").GetString()!));
            Assert.Equal(ratio.Denominator, Decimal_(entry.GetProperty("RatioDenominator").GetString()!));
            Assert.Equal(sha, entry.GetProperty("RawEvidenceSha256").GetString());
            Assert.Equal("eodhd-splits", entry.GetProperty("Source").GetString());
            Assert.Equal(
                $"{entry.GetProperty("VendorSymbol").GetString()}:{entry.GetProperty("EffectiveDate").GetString()}",
                entry.GetProperty("SourceRecordId").GetString());

            // Orientation: the declared type follows the halves, never a convention.
            var isReverse = ratio.Numerator < ratio.Denominator;

            Assert.Equal(isReverse ? "ReverseSplit" : "Split", entry.GetProperty("ActionType").GetString());

            if (isReverse)
            {
                reverse++;
            }
        }

        Assert.Equal(53, reverse);
        Assert.Equal(65, Read(LandingPath).GetProperty("RawEvidenceVerifiedCount").GetInt32());
        Assert.Equal(0, Read(LandingPath).GetProperty("RawEvidenceMissingCount").GetInt32());
    }

    /// <summary>The declaration binds the split archive by digest, not by hope.</summary>
    [Fact]
    public void The_landing_binds_the_split_archive_by_digest()
    {
        Assert.Equal(
            Read(SplitArchivePath).GetProperty("SourceArchiveManifestDigest").GetString(),
            Read(LandingPath).GetProperty("BoundSplitArchiveManifestDigest").GetString());

        Assert.Equal("corporate-action@2", Read(LandingPath).GetProperty("EvidenceContract").GetString());
    }

    // ---- accounting -----------------------------------------------------------------------------

    /// <summary>The run accounting reconciles, and the second run added nothing.</summary>
    [Fact]
    public void The_run_accounting_reconciles()
    {
        var landing = Read(LandingPath);

        Assert.Equal(0, landing.GetProperty("CorporateActionsBefore").GetInt32());
        Assert.Equal(65, landing.GetProperty("FirstRunAccepted").GetInt32());
        Assert.Equal(0, landing.GetProperty("FirstRunRefused").GetInt32());
        Assert.Equal(0, landing.GetProperty("FirstRunDuplicates").GetInt32());
        Assert.Equal(65, landing.GetProperty("CorporateActionsAfterFirst").GetInt32());

        Assert.Equal(0, landing.GetProperty("SecondRunAccepted").GetInt32());
        Assert.Equal(65, landing.GetProperty("SecondRunDuplicates").GetInt32());
        Assert.Equal(
            landing.GetProperty("CorporateActionsAfterFirst").GetInt32(),
            landing.GetProperty("CorporateActionsAfterSecond").GetInt32());

        // Accepted plus refused is the candidate set, and the actions are the accepted ones.
        Assert.Equal(
            landing.GetProperty("CandidateCount").GetInt32(),
            landing.GetProperty("AcceptedCount").GetInt32() + landing.GetProperty("RefusedCount").GetInt32());

        Assert.Equal(
            landing.GetProperty("AcceptedCount").GetInt32(),
            landing.GetProperty("CorporateActionCount").GetInt32());

        Assert.All(Entries(), entry => Assert.Equal("Accepted", entry.GetProperty("LandingOutcome").GetString()));

        // One determination per distinct security carrying a landed split, never per action.
        var securities = Entries()
            .Select(entry => entry.GetProperty("VendorSymbol").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .Count();

        Assert.Equal(53, securities);
        Assert.Equal(53, landing.GetProperty("DeterminationCount").GetInt32());
    }

    /// <summary>Landing created no identity and changed nothing outside its own table.</summary>
    [Fact]
    public void Landing_created_no_identity_and_touched_no_production()
    {
        var landing = Read(LandingPath);

        Assert.Equal(0, landing.GetProperty("IdentityEntitiesCreatedByLanding").GetInt32());
        Assert.Equal("65/30/0", landing.GetProperty("GateAfterLanding").GetString());
        Assert.Equal(landing.GetProperty("IdentityGate").GetString(), landing.GetProperty("GateAfterLanding").GetString());

        Assert.False(landing.GetProperty("ProductionWrite").GetBoolean());
        Assert.False(landing.GetProperty("ProductionMigration").GetBoolean());
        Assert.False(landing.GetProperty("ProviderCalls").GetBoolean());
        Assert.False(landing.GetProperty("Gate6Changed").GetBoolean());

        Assert.Equal("ai_investment_tests", landing.GetProperty("MaterializationTarget").GetString());
    }

    /// <summary>
    /// DOM-4D acquired nothing, so the manifest is unchanged and says so on both sides.
    /// </summary>
    [Fact]
    public void The_manifest_is_unchanged_because_nothing_was_acquired()
    {
        var landing = Read(LandingPath);

        Assert.Equal(0, landing.GetProperty("ManifestObjectsAdded").GetInt32());

        var before = landing.GetProperty("MasterRawEvidenceManifestDigestBefore").GetString();
        var after = landing.GetProperty("MasterRawEvidenceManifestDigestAfter").GetString();

        Assert.Equal(before, after);

        // The link to DOM-4C is checked here; the comparison against the LIVE manifest belongs to
        // RawEvidenceManifestChainTests, which owns it for the whole chain.
        Assert.Equal(
            Read("declarations/security-identity-continuity-evidence-dom4c.json")
                .GetProperty("MasterRawEvidenceManifestDigestAfter").GetString(),
            before);
    }

    // ---- digests and leakage -----------------------------------------------------------------------

    /// <summary>The landing digest reproduces from its own stated rule.</summary>
    [Fact]
    public void The_landing_digest_reproduces()
    {
        var landing = Read(LandingPath);

        var ordered = landing.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ThenBy(entry => entry.GetProperty("EffectiveDate").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("corporate-action-landing-dom4d@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("EffectiveDate").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RatioNumerator").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RatioDenominator").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RawEvidenceSha256").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("LandingOutcome").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            landing.GetProperty("DOM4DLandingDeclarationDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());

        // The @2 candidate digest binds the halves to their raw evidence, separately.
        var v2 = new StringBuilder();

        v2.Append("corporate-action-v2-candidates-dom4d@1").Append('\n');
        v2.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            v2
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("EffectiveDate").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RatioNumerator").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RatioDenominator").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("RawEvidenceSha256").GetString());

            if (index < ordered.Count - 1)
            {
                v2.Append('\n');
            }
        }

        Assert.Equal(
            landing.GetProperty("CorporateActionV2CandidateDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(v2.ToString()))).ToLowerInvariant());
    }

    /// <summary>Nothing in the declaration leaks a secret or a machine path.</summary>
    [Fact]
    public void Nothing_leaks()
    {
        foreach (var relative in new[] { LandingPath, CorpusPath, ManifestPath })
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
}
