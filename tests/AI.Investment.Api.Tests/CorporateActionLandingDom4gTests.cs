using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-4G's landing declaration: the increment, bound to what came before it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>An increment has to name its base.</strong> The declaration carries DOM-4D's landing digest
/// alongside its own, so "sixty-eight" is not a number somebody wrote down: it is sixty-five with a
/// named digest plus three entries with their own.
/// </para>
/// <para>
/// <strong>And the scope is cross-checked against DOM-4F.</strong> The three entries must be exactly
/// the candidates the identity evidence says were newly proven. Two independent derivations, one from
/// the resolver and one from the evidence, and the declaration is only believable where they agree.
/// </para>
/// </remarks>
public sealed class CorporateActionLandingDom4gTests
{
    private const string LandingPath = "declarations/corporate-action-landing-dom4g.json";

    private const string PriorPath = "declarations/corporate-action-landing-dom4d.json";

    private static readonly string[] SecretMarkers =
    [
        "password", "api_token", "apikey", "api-key", "secret", "bearer ", "connectionstring",
    ];

    private static JsonElement Read(string relative) => Dom4dLandingSet.Read(relative);

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static List<JsonElement> Ordered() =>
        [.. Read(LandingPath).GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ThenBy(entry => entry.GetProperty("EffectiveDate").GetString(), StringComparer.Ordinal)];

    /// <summary>The increment is three, and it is the three DOM-4F proved.</summary>
    [Fact]
    public void The_increment_is_exactly_what_dom4f_proved()
    {
        var landing = Read(LandingPath);
        var entries = Ordered();

        Assert.Equal(3, entries.Count);
        Assert.Equal(3, landing.GetProperty("IncrementalCandidateCount").GetInt32());

        var keys = entries
            .Select(entry => string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.GetProperty("VendorSymbol").GetString()}|{entry.GetProperty("EffectiveDate").GetString()}"))
            .ToList();

        Assert.Equal(["AIMD.US|2023-12-14", "AIMD.US|2025-06-30", "HIPO.US|2022-09-30"], keys);
        Assert.Equal(Dom4dLandingSet.Dom4fProvenCandidates(), keys);

        // Every entry credits the stage that proved its identity, and none is a re-landing.
        Assert.All(entries, entry => Assert.Equal("DOM-4F", entry.GetProperty("IdentityStage").GetString()));

        var prior = Read(PriorPath).GetProperty("Entries").EnumerateArray()
            .Select(entry => string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.GetProperty("VendorSymbol").GetString()}|{entry.GetProperty("EffectiveDate").GetString()}"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(keys.Intersect(prior, StringComparer.Ordinal));
    }

    /// <summary>The declaration binds the base it increments, by digest.</summary>
    [Fact]
    public void The_increment_names_the_landing_it_extends()
    {
        var landing = Read(LandingPath);
        var prior = Read(PriorPath);

        Assert.Equal(PriorPath, landing.GetProperty("PriorLandingDeclaration").GetString());

        Assert.Equal(
            prior.GetProperty("DOM4DLandingDeclarationDigest").GetString(),
            landing.GetProperty("PriorLandingDeclarationDigest").GetString());

        Assert.Equal(65, landing.GetProperty("PriorLandedCount").GetInt32());
        Assert.Equal(prior.GetProperty("Entries").GetArrayLength(), landing.GetProperty("PriorLandedCount").GetInt32());

        // Sixty-five plus three, stated as an addition rather than as a total somebody typed.
        Assert.Equal(
            landing.GetProperty("PriorLandedCount").GetInt32() + landing.GetProperty("IncrementalCandidateCount").GetInt32(),
            landing.GetProperty("CumulativeCorporateActions").GetInt32());
    }

    /// <summary>Both digests recompute from the rules the declaration states.</summary>
    [Fact]
    public void The_digests_recompute()
    {
        var landing = Read(LandingPath);
        var entries = Ordered();

        var set = new StringBuilder();

        set.Append("dom4g-incremental-candidate-set@1").Append('\n');
        set.Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        set.Append(string.Join('\n', entries.Select(entry => string.Join(
            '\t',
            entry.GetProperty("VendorSymbol").GetString(),
            entry.GetProperty("EffectiveDate").GetString(),
            entry.GetProperty("RatioNumerator").GetString(),
            entry.GetProperty("RatioDenominator").GetString(),
            entry.GetProperty("RawEvidenceSha256").GetString()))));

        Assert.Equal(landing.GetProperty("DOM4GIncrementalCandidateSetDigest").GetString(), Digest(set.ToString()));

        var declaration = new StringBuilder();

        declaration.Append("corporate-action-landing-dom4g@1").Append('\n');
        declaration.Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        declaration.Append(string.Join('\n', entries.Select(entry => string.Join(
            '\t',
            entry.GetProperty("VendorSymbol").GetString(),
            entry.GetProperty("EffectiveDate").GetString(),
            entry.GetProperty("RatioNumerator").GetString(),
            entry.GetProperty("RatioDenominator").GetString(),
            entry.GetProperty("RawEvidenceSha256").GetString(),
            entry.GetProperty("LandingOutcome").GetString()))));

        Assert.Equal(landing.GetProperty("DOM4GLandingDeclarationDigest").GetString(), Digest(declaration.ToString()));
    }

    /// <summary>
    /// Every entry's halves are the archived document's own, and all three are reverse splits.
    /// </summary>
    /// <remarks>
    /// Read back out of the durable archive, whose reader verifies every document's size and SHA-256
    /// against the tracked manifest before anything is read out of it. Nothing is reconstructed from a
    /// quotient, which is exactly what <c>corporate-action@2</c> exists to prevent.
    /// </remarks>
    [Fact]
    public void Every_entry_carries_the_archives_own_halves()
    {
        var halves = Dom4dLandingSet.ArchiveHalves();

        foreach (var entry in Ordered())
        {
            var symbol = entry.GetProperty("VendorSymbol").GetString()!;
            var date = DateOnly.Parse(entry.GetProperty("EffectiveDate").GetString()!, CultureInfo.InvariantCulture);
            var key = Dom4dLandingSet.Key(symbol, date);

            Assert.True(halves.ContainsKey(key), key);

            var (ratio, sha) = halves[key];

            Assert.Equal(
                decimal.Parse(entry.GetProperty("RatioNumerator").GetString()!, CultureInfo.InvariantCulture),
                ratio.Numerator);

            Assert.Equal(
                decimal.Parse(entry.GetProperty("RatioDenominator").GetString()!, CultureInfo.InvariantCulture),
                ratio.Denominator);

            Assert.Equal(sha, entry.GetProperty("RawEvidenceSha256").GetString());
            Assert.Equal("eodhd-splits", entry.GetProperty("Source").GetString());
            Assert.Equal($"{symbol}:{entry.GetProperty("EffectiveDate").GetString()}", entry.GetProperty("SourceRecordId").GetString());

            // All three are reverse splits, which is where a quotient loses the value.
            Assert.True(ratio.Numerator < ratio.Denominator, key);
            Assert.Equal("ReverseSplit", entry.GetProperty("ActionType").GetString());
        }
    }

    /// <summary>The determination state is stated as a measurement, and the arithmetic is honest.</summary>
    [Fact]
    public void The_determination_state_is_stated_and_adds_up()
    {
        var landing = Read(LandingPath);

        Assert.Equal(53, landing.GetProperty("DeterminationsBeforeIncrement").GetInt32());
        Assert.Equal(55, landing.GetProperty("DeterminationsAfterIncrement").GetInt32());
        Assert.Equal(65, landing.GetProperty("DeterminationFactorsBeforeIncrement").GetInt32());
        Assert.Equal(68, landing.GetProperty("DeterminationFactorsAfterIncrement").GetInt32());

        // Three actions across two Securities: the plans rise by two, the factors by three.
        Assert.Equal(
            landing.GetProperty("DeterminationFactorsBeforeIncrement").GetInt32()
                + landing.GetProperty("IncrementalCandidateCount").GetInt32(),
            landing.GetProperty("DeterminationFactorsAfterIncrement").GetInt32());

        Assert.True(
            landing.GetProperty("DeterminationsAfterIncrement").GetInt32()
                - landing.GetProperty("DeterminationsBeforeIncrement").GetInt32()
                < landing.GetProperty("IncrementalCandidateCount").GetInt32(),
            "two of the three actions fall on one Security, so the plan count must rise by less than three");
    }

    /// <summary>The identity gate is an input to this stage, and the declaration says it did not move.</summary>
    [Fact]
    public void The_identity_gate_is_unchanged_by_the_landing()
    {
        var landing = Read(LandingPath);

        Assert.Equal("68/27/0", landing.GetProperty("IdentityGate").GetString());
        Assert.Equal("68/27/0", landing.GetProperty("GateAfterLanding").GetString());
        Assert.Equal(0, landing.GetProperty("IdentityEntitiesCreatedByLanding").GetInt32());

        Assert.Equal(95, landing.GetProperty("TotalCandidates").GetInt32());
        Assert.Equal(68, landing.GetProperty("ResolvedCandidates").GetInt32());
        Assert.Equal(27, landing.GetProperty("UnresolvedCandidates").GetInt32());
        Assert.Equal(0, landing.GetProperty("AmbiguousCandidates").GetInt32());

        // The sealed-universe subset is reported separately and never folded into the global one.
        Assert.Equal(91, landing.GetProperty("SealedUniverseCandidates").GetInt32());
        Assert.Equal(68, landing.GetProperty("SealedUniverseResolved").GetInt32());
        Assert.Equal(23, landing.GetProperty("SealedUniverseUnresolved").GetInt32());

        Assert.False(landing.GetProperty("ProductionWrite").GetBoolean());
        Assert.False(landing.GetProperty("ProductionMigration").GetBoolean());
        Assert.False(landing.GetProperty("ProviderCalls").GetBoolean());
        Assert.False(landing.GetProperty("Gate6Changed").GetBoolean());
        Assert.Equal(0, landing.GetProperty("CorporateActionsLandedInProduction").GetInt32());
    }

    /// <summary>
    /// DOM-4G acquired nothing, so the manifest is unchanged and the chain says so on both sides.
    /// </summary>
    [Fact]
    public void The_manifest_is_unchanged_because_nothing_was_acquired()
    {
        var landing = Read(LandingPath);

        Assert.Equal(0, landing.GetProperty("ManifestObjectsAdded").GetInt32());

        var before = landing.GetProperty("MasterRawEvidenceManifestDigestBefore").GetString();
        var after = landing.GetProperty("MasterRawEvidenceManifestDigestAfter").GetString();

        Assert.Equal(before, after);

        // The link to DOM-4F is checked here; the comparison against the LIVE manifest belongs to
        // RawEvidenceManifestChainTests, which owns it for the whole chain.
        Assert.Equal(
            Read("declarations/security-identity-evidence-dom4f.json")
                .GetProperty("MasterRawEvidenceManifestDigestAfter").GetString(),
            before);
    }

    /// <summary>Nothing in the declaration leaks a secret or a machine path.</summary>
    [Fact]
    public void Nothing_leaks()
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            LandingPath.Replace('/', Path.DirectorySeparatorChar));

        var text = File.ReadAllText(path);

        foreach (var marker in SecretMarkers)
        {
            Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
    }
}
