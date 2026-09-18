using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The sealed DOM-5B deployment manifest, and the runbook that goes with it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A manifest is only worth sealing if it can refuse.</strong> Its purpose is to make a future
/// production write mechanically checkable: the pre-state it names must be production as it stands, the
/// inputs it binds must be the files on disk, and the post-state it promises must be what a rehearsal
/// actually produced. These tests check the parts that can be checked without touching a database - the
/// bindings, the internal arithmetic, and the stop conditions - so a drifted manifest fails here rather
/// than halfway through a deployment.
/// </para>
/// <para>
/// <strong>And the flags cannot be talked up.</strong> DOM-4G measured all 23 remaining events as
/// behaviourally neutral. That is not coverage completeness, and a manifest that said it was would pass
/// every other check in this file, so it is checked explicitly.
/// </para>
/// </remarks>
public sealed class ProductionDeploymentDom5bTests
{
    private const string ManifestPath = "declarations/production-deployment-dom5b.json";

    private const string RunbookPath = "docs/Runbooks/DOM-5B-PRODUCTION-BACKFILL.md";

    private static readonly string[] SecretMarkers =
    [
        "password", "api_token", "apikey", "api-key", "bearer ", "host=", "username=",
    ];

    /// <summary>Tables the deployment must leave empty. Each has real foreign keys of its own.</summary>
    private static readonly string[] NotRequired =
    [
        "venues", "listings", "listing_events", "universes", "universe_memberships", "determinations",
    ];

    private static JsonElement Manifest() => Dom4dLandingSet.Read(ManifestPath);

    private static string Path_(string relative) => System.IO.Path.Combine(
        DurableSplitArchive.Anchor(),
        relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private static string FileDigest(string relative) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path_(relative))))
            .ToLowerInvariant();

    // ---- bindings ----------------------------------------------------------------------------------

    /// <summary>
    /// Every bound input digest is the file on disk, so drift in an input stops the deployment.
    /// </summary>
    /// <remarks>
    /// This is the check that makes the manifest a seal rather than a summary. If someone regenerates a
    /// declaration the deployment reads, this fails, and DOM-5B is required to stop rather than deploy
    /// from inputs that have moved since they were sealed.
    /// </remarks>
    [Fact]
    public void Every_bound_input_digest_is_the_file_on_disk()
    {
        var bound = Manifest().GetProperty("BoundInputs");

        foreach (var (pathKey, digestKey) in new[]
        {
            ("Dom4dLandingDeclaration", "Dom4dLandingDeclarationFileDigest"),
            ("Dom4gLandingDeclaration", "Dom4gLandingDeclarationFileDigest"),
            ("Dom4fIdentityEvidence", "Dom4fIdentityEvidenceFileDigest"),
            ("SplitCandidateCorpus", "SplitCandidateCorpusFileDigest"),
            ("SplitArchiveManifest", "SplitArchiveManifestFileDigest"),
            ("RawEvidenceManifest", "RawEvidenceManifestFileDigest"),
        })
        {
            var relative = bound.GetProperty(pathKey).GetString()!;

            Assert.True(File.Exists(Path_(relative)), relative);
            Assert.Equal(FileDigest(relative), bound.GetProperty(digestKey).GetString());
        }
    }

    /// <summary>The stated declaration digests are the ones those declarations state about themselves.</summary>
    [Fact]
    public void The_bound_declarations_agree_with_their_own_stated_digests()
    {
        var bound = Manifest().GetProperty("BoundInputs");

        Assert.Equal(
            Dom4dLandingSet.Read("declarations/corporate-action-landing-dom4d.json")
                .GetProperty("DOM4DLandingDeclarationDigest").GetString(),
            bound.GetProperty("Dom4dLandingDeclarationDigest").GetString());

        var dom4g = Dom4dLandingSet.Read("declarations/corporate-action-landing-dom4g.json");

        Assert.Equal(
            dom4g.GetProperty("DOM4GLandingDeclarationDigest").GetString(),
            bound.GetProperty("Dom4gLandingDeclarationDigest").GetString());

        Assert.Equal(
            dom4g.GetProperty("DOM4GIncrementalCandidateSetDigest").GetString(),
            bound.GetProperty("Dom4gIncrementalCandidateSetDigest").GetString());

        Assert.Equal(
            Dom4dLandingSet.Read("declarations/raw-evidence-manifest.json")
                .GetProperty("MasterRawEvidenceManifestDigest").GetString(),
            bound.GetProperty("MasterRawEvidenceManifestDigest").GetString());
    }

    // ---- arithmetic --------------------------------------------------------------------------------

    /// <summary>The post-state is the pre-state plus exactly what the deployment writes.</summary>
    [Fact]
    public void The_post_state_is_the_pre_state_plus_what_is_written()
    {
        var manifest = Manifest();
        var pre = manifest.GetProperty("ExpectedProductionPreState");
        var post = manifest.GetProperty("ExpectedProductionPostState");
        var identity = manifest.GetProperty("IdentityBackfill");
        var actions = manifest.GetProperty("CorporateActionBackfill");

        Assert.Equal(13, pre.GetProperty("Migrations").GetInt32());
        Assert.Equal(14, post.GetProperty("Migrations").GetInt32());
        Assert.Equal(32, pre.GetProperty("Tables").GetInt32());
        Assert.Equal(33, post.GetProperty("Tables").GetInt32());
        Assert.False(pre.GetProperty("CorporateActionsTablePresent").GetBoolean());
        Assert.True(post.GetProperty("CorporateActionsTablePresent").GetBoolean());

        // Everything the deployment writes starts at zero and ends at what the backfill produces.
        Assert.Equal(0, pre.GetProperty("Companies").GetInt32());
        Assert.Equal(0, pre.GetProperty("Securities").GetInt32());
        Assert.Equal(0, pre.GetProperty("SecurityIdentifiers").GetInt32());

        Assert.Equal(identity.GetProperty("Companies").GetInt32(), post.GetProperty("Companies").GetInt32());
        Assert.Equal(identity.GetProperty("Securities").GetInt32(), post.GetProperty("Securities").GetInt32());
        Assert.Equal(identity.GetProperty("SecurityIdentifiers").GetInt32(), post.GetProperty("SecurityIdentifiers").GetInt32());
        Assert.Equal(actions.GetProperty("Count").GetInt32(), post.GetProperty("CorporateActions").GetInt32());

        // The identifier provenance halves add up and never merge.
        Assert.Equal(
            identity.GetProperty("IssuerStatedIdentifiers").GetInt32() + identity.GetProperty("VendorIdentifiers").GetInt32(),
            identity.GetProperty("SecurityIdentifiers").GetInt32());

        Assert.Equal("sec-edgar", identity.GetProperty("IssuerIdentifierSource").GetString());
        Assert.Equal("eodhd-eod", identity.GetProperty("VendorIdentifierSource").GetString());

        // Observations are untouched: the deployment writes no market data.
        Assert.Equal(pre.GetProperty("Observations").GetInt64(), post.GetProperty("Observations").GetInt64());

        // The 68 are 56 reverse and 12 forward, and they fall across fewer securities than actions.
        Assert.Equal(
            actions.GetProperty("ReverseSplits").GetInt32() + actions.GetProperty("ForwardSplits").GetInt32(),
            actions.GetProperty("Count").GetInt32());

        Assert.True(actions.GetProperty("DistinctSecurities").GetInt32() < actions.GetProperty("Count").GetInt32());
        Assert.Equal(actions.GetProperty("DistinctSecurities").GetInt32(), identity.GetProperty("Securities").GetInt32());
    }

    /// <summary>The action count is the DOM-4D landing plus the DOM-4G increment, not a typed total.</summary>
    [Fact]
    public void The_sixty_eight_is_sixty_five_plus_three()
    {
        var dom4d = Dom4dLandingSet.Read("declarations/corporate-action-landing-dom4d.json");
        var dom4g = Dom4dLandingSet.Read("declarations/corporate-action-landing-dom4g.json");

        Assert.Equal(
            dom4d.GetProperty("Entries").GetArrayLength() + dom4g.GetProperty("Entries").GetArrayLength(),
            Manifest().GetProperty("CorporateActionBackfill").GetProperty("Count").GetInt32());
    }

    /// <summary>Gate 6 is legacy before and after, and the digest does not move.</summary>
    [Fact]
    public void Gate_six_is_legacy_and_bit_identical_across_the_deployment()
    {
        var manifest = Manifest();

        Assert.Equal("CurrentLegacy", manifest.GetProperty("Gate6Mode").GetString());
        Assert.Equal(0, manifest.GetProperty("ProviderCalls").GetInt32());

        var pre = manifest.GetProperty("ExpectedProductionPreState");
        var post = manifest.GetProperty("ExpectedProductionPostState");

        Assert.Equal(pre.GetProperty("Gate6InputsDigest").GetString(), post.GetProperty("Gate6InputsDigest").GetString());
        Assert.Equal(pre.GetProperty("Gate6ResultDigest").GetString(), post.GetProperty("Gate6ResultDigest").GetString());
        Assert.Equal(pre.GetProperty("Gate6Counts").GetString(), post.GetProperty("Gate6Counts").GetString());

        Assert.Equal(
            "71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711",
            post.GetProperty("Gate6ResultDigest").GetString());

        Assert.Equal("400/350/108/109/102/5/0", post.GetProperty("Gate6Counts").GetString());
    }

    // ---- the dependency graph ----------------------------------------------------------------------

    /// <summary>The graph is minimal, and the unenforced edge is named as unenforced.</summary>
    [Fact]
    public void The_dependency_graph_is_minimal_and_honest_about_what_the_database_enforces()
    {
        var graph = Manifest().GetProperty("PrerequisiteDependencyGraph");

        var required = graph.GetProperty("Required").EnumerateArray().Select(entry => entry.GetString()).ToList();
        var notRequired = graph.GetProperty("NotRequired").EnumerateArray().Select(entry => entry.GetString()).ToList();

        Assert.Equal(["companies", "securities", "security_identifiers", "corporate_actions"], required);
        Assert.Equal(NotRequired, notRequired);
        Assert.Empty(required.Intersect(notRequired, StringComparer.Ordinal));

        // The one edge the architecture needs and the database does not provide.
        Assert.Contains(
            "corporate_actions.security_id -> securities.id",
            graph.GetProperty("NotEnforcedByForeignKey").EnumerateArray().Select(entry => entry.GetString()));

        Assert.Empty(Manifest().GetProperty("Migration").GetProperty("ForeignKeys").EnumerateArray());
    }

    /// <summary>Split determinations are deliberately not deployed, and the reason is recorded.</summary>
    [Fact]
    public void Split_determinations_are_not_deployed()
    {
        var state = Manifest().GetProperty("SplitAdjustmentState");

        Assert.False(state.GetProperty("PersistInProduction").GetBoolean());
        Assert.Equal(55, state.GetProperty("LogicalPlans").GetInt32());
        Assert.Equal(68, state.GetProperty("LogicalFactors").GetInt32());
        Assert.Contains("no caller under src/", state.GetProperty("Reason").GetString(), StringComparison.Ordinal);

        Assert.Equal(0, Manifest().GetProperty("ExpectedProductionPostState").GetProperty("Determinations").GetInt32());
    }

    // ---- refusal -----------------------------------------------------------------------------------

    /// <summary>The manifest can refuse: every part of the pre-state it promises is a stop condition.</summary>
    [Fact]
    public void Every_pre_state_promise_is_also_a_stop_condition()
    {
        var manifest = Manifest();

        var stops = string.Join('\n', manifest.GetProperty("StopConditions").EnumerateArray().Select(entry => entry.GetString()));

        foreach (var required in new[]
        {
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("SchemaFingerprint").GetString()!,
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("CensusDigest").GetString()!,
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("Gate6ResultDigest").GetString()!,
        })
        {
            Assert.Contains(required, stops, StringComparison.Ordinal);
        }

        Assert.Contains("BoundInputs", stops, StringComparison.Ordinal);
        Assert.Contains("has no securities row", stops, StringComparison.Ordinal);
        Assert.Contains("backup", stops, StringComparison.OrdinalIgnoreCase);

        // And it can abort: the checks and aborts are not empty gestures.
        var aborts = string.Join('\n', manifest.GetProperty("AbortConditions").EnumerateArray().Select(entry => entry.GetString()));

        Assert.Contains("dangling", aborts, StringComparison.OrdinalIgnoreCase);
        Assert.True(manifest.GetProperty("PostDeploymentChecks").GetArrayLength() >= 8);
        Assert.True(manifest.GetProperty("AbortConditions").GetArrayLength() >= 5);
    }

    /// <summary>
    /// The deduplication fingerprints are explicitly not pinned, because they cannot be.
    /// </summary>
    /// <remarks>
    /// <c>ComputeFingerprint</c> includes the SecurityId, which is a surrogate assigned at
    /// materialisation, so the same action fingerprints differently in two deployments. A manifest that
    /// pinned them would make a correct deployment fail, which is worse than not pinning them.
    /// </remarks>
    [Fact]
    public void The_fingerprints_are_not_pinned_and_the_reason_is_recorded()
    {
        var actions = Manifest().GetProperty("CorporateActionBackfill");

        Assert.False(actions.GetProperty("DeduplicationFingerprintsPinned").GetBoolean());
        Assert.Contains("SecurityId", actions.GetProperty("DeduplicationFingerprintNote").GetString(), StringComparison.Ordinal);

        // The stable identity is carried by a content digest over columns that do not include it.
        Assert.Equal(64, actions.GetProperty("ContentDigest").GetString()!.Length);
        Assert.DoesNotContain("security_id", actions.GetProperty("ContentDigestRule").GetString(), StringComparison.Ordinal);
    }

    /// <summary>Coverage incompleteness survives a deployment that changes no coverage.</summary>
    [Fact]
    public void Coverage_flags_cannot_be_promoted_by_a_deployment()
    {
        var coverage = Manifest().GetProperty("Coverage");

        Assert.False(coverage.GetProperty("GlobalIdentityComplete").GetBoolean());
        Assert.False(coverage.GetProperty("Gate6RelevantIdentityComplete").GetBoolean());
        Assert.False(coverage.GetProperty("CorporateActionCoverageComplete").GetBoolean());

        Assert.Equal("68/95", coverage.GetProperty("GlobalKnownSplitCoverage").GetString());
        Assert.Equal("68/91", coverage.GetProperty("Gate6RelevantKnownSplitCoverage").GetString());
        Assert.Equal(23, coverage.GetProperty("RemainingSealedUniverseUnresolved").GetInt32());

        // Behavioural neutrality is stated as bounded, not as a retirement.
        var note = coverage.GetProperty("CoverageNote").GetString()!;

        Assert.Contains("not resolved", note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rule version", note, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the runbook -------------------------------------------------------------------------------

    /// <summary>The runbook exists and is consistent with the manifest it operationalises.</summary>
    [Fact]
    public void The_runbook_exists_and_agrees_with_the_manifest()
    {
        Assert.True(File.Exists(Path_(RunbookPath)), RunbookPath);

        var runbook = File.ReadAllText(Path_(RunbookPath));
        var manifest = Manifest();

        // Every digest the runbook asks an operator to check is the one the manifest seals.
        foreach (var digest in new[]
        {
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("SchemaFingerprint").GetString()!,
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("CensusDigest").GetString()!,
            manifest.GetProperty("ExpectedProductionPostState").GetProperty("SchemaFingerprint").GetString()!,
            manifest.GetProperty("ExpectedProductionPostState").GetProperty("Gate6ResultDigest").GetString()!,
            manifest.GetProperty("IdentityBackfill").GetProperty("CompanyContentDigest").GetString()!,
            manifest.GetProperty("IdentityBackfill").GetProperty("IdentityContentDigest").GetString()!,
            manifest.GetProperty("CorporateActionBackfill").GetProperty("ContentDigest").GetString()!,
        })
        {
            Assert.Contains(digest, runbook, StringComparison.Ordinal);
        }

        // It covers each lettered section the stage requires of it.
        foreach (var heading in new[] { "## A.", "## B.", "## C.", "## D.", "## E.", "## F.", "## G.", "## H." })
        {
            Assert.Contains(heading, runbook, StringComparison.Ordinal);
        }

        // Restore is authoritative and partial deletion is refused by name.
        Assert.Equal("restore-from-backup", manifest.GetProperty("Rollback").GetProperty("Authoritative").GetString());
        Assert.False(manifest.GetProperty("Rollback").GetProperty("MigrationDownSufficient").GetBoolean());
        Assert.Contains("DELETE FROM corporate_actions", runbook, StringComparison.Ordinal);
        Assert.Contains("append-only", runbook, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Neither artifact carries a secret or a connection string.</summary>
    [Fact]
    public void Nothing_leaks()
    {
        foreach (var relative in new[] { ManifestPath, RunbookPath })
        {
            var text = File.ReadAllText(Path_(relative));

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", text, StringComparison.Ordinal);
        }
    }
}
