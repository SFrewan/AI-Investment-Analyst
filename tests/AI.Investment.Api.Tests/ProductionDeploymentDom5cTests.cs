using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The sealed DOM-5C deployment manifest, the runbooks that go with it, and everything it must refuse.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A manifest is only worth sealing if it can refuse.</strong> Its purpose is to make the
/// production write mechanically checkable: the pre-state it names must be production as it stands, the
/// migration graph it names must be the one on disk, the inputs it binds must be the files there, and
/// the post-state it promises must be what a rehearsal actually produced. These tests check the parts
/// that can be checked without touching a database - the bindings, the internal arithmetic, and the
/// stop conditions - so a drifted manifest fails here rather than halfway through a deployment.
/// </para>
/// <para>
/// <strong>And the flags cannot be talked up.</strong> DOM-4G measured all 23 remaining events as
/// behaviourally neutral and DOM-5B reproduced that with the foreign key in place. That is not coverage
/// completeness, and a manifest that said it was would pass every other check in this file, so it is
/// checked explicitly.
/// </para>
/// </remarks>
public sealed class ProductionDeploymentDom5cTests
{
    private const string ManifestPath = "declarations/production-deployment-dom5c.json";

    private const string BackfillRunbookPath = "docs/Runbooks/DOM-5C-PRODUCTION-BACKFILL.md";

    private const string RestoreRunbookPath = "docs/Runbooks/DOM-5B-PRODUCTION-RESTORE.md";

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

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(entry => entry.GetString()!).ToArray();

    /// <summary>
    /// The manifest's own content digest, pinned so any change to it is a deliberate, visible act.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The manifest binds its inputs; this is what binds the manifest.</strong> Every other
    /// test here checks that the manifest is internally consistent, and a manifest can be edited into
    /// a different but equally consistent shape - a pre-state relaxed, a stop condition dropped, a
    /// count adjusted to match whatever a run produced. That edit would pass everything else in this
    /// file and would change what DOM-5C is authorised to do.
    /// </para>
    /// <para>
    /// Pinning the digest here rather than inside the manifest keeps it from being self-referential and
    /// puts it where a reviewer looks: a manifest change now arrives as a test change beside it, in the
    /// same commit, and cannot arrive alone.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_manifest_has_the_content_digest_the_deployment_is_authorised_against()
    {
        Assert.Equal(
            "9b3ce63b157cd7de09ece8f6b93e59c24ea97343a89ac3493b541d080d082213",
            FileDigest(ManifestPath));

        // And the manifest says a deployment must stop when this value is not the one it was
        // authorised against, so the pin and the rule it enforces are stated in both places.
        Assert.Contains(
            "content digest differs from the one the deployment was authorised against",
            string.Join('\n', Strings(Manifest().GetProperty("StopConditions"))),
            StringComparison.Ordinal);
    }

    // ---- bindings ----------------------------------------------------------------------------------

    /// <summary>
    /// Every bound input digest is the file on disk, so drift in an input stops the deployment.
    /// </summary>
    /// <remarks>
    /// This is the check that makes the manifest a seal rather than a summary. If someone regenerates a
    /// declaration the deployment reads, this fails, and DOM-5C is required to stop rather than deploy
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

    // ---- the migration graph -----------------------------------------------------------------------

    /// <summary>
    /// The two migrations the manifest names are the two on disk that production has not applied.
    /// </summary>
    /// <remarks>
    /// A deployment that found a third pending migration would be deploying something this manifest
    /// never described. Read off the migration directory rather than from a list kept beside it, so a
    /// migration added later fails here instead of being carried silently into production.
    /// </remarks>
    [Fact]
    public void The_migration_graph_is_exactly_the_two_migrations_after_production()
    {
        var manifest = Manifest();

        var onDisk = Directory
            .GetFiles(Path_("src/AI.Investment.Infrastructure/Persistence/Migrations"), "*.cs")
            .Select(System.IO.Path.GetFileNameWithoutExtension)
            .Where(name => name is not null && !name.EndsWith(".Designer", StringComparison.Ordinal))
            .Where(name => name != "AppDbContextModelSnapshot")
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var applied = manifest.GetProperty("ExpectedProductionPreState").GetProperty("Migrations").GetInt32();
        var last = manifest.GetProperty("ExpectedProductionPreState").GetProperty("LastMigrationId").GetString();

        // PAPER-PERSISTENCE-1: this manifest's graph is the first fifteen migrations. Any migration after them must be
        // declared, in order, by a later deployment manifest - so a migration added without one still fails here, which
        // is what this test exists for. Later manifests are not authorised to deploy by being declared.
        Assert.True(onDisk.Count >= 15, "the DOM-5C migration graph is incomplete");

        using (var later = JsonDocument.Parse(File.ReadAllText(Path_("declarations/paper-persistence-1-deployment-manifest.json"))))
        {
            var migration = later.RootElement.GetProperty("Migration");

            // PAPER-HARDENING-1A: migration 17 is declared by its own manifest, in order after 16; neither authorises Production.
            using var hardening = JsonDocument.Parse(File.ReadAllText(Path_("declarations/deployment/paper-hardening-1a-manifest.json")));

            // PAPER-HARDENING-1B: migration 18 likewise, by its own manifest, in order after 17; it authorises nothing either.
            using var bounded = JsonDocument.Parse(File.ReadAllText(Path_("declarations/deployment/paper-hardening-1b-manifest.json")));

            // PAPER-REAL-READINESS-1: migration 19 likewise, by its own manifest, in order after 18; it authorises nothing either.
            using var readiness = JsonDocument.Parse(File.ReadAllText(Path_("declarations/deployment/paper-real-readiness-1-manifest.json")));

            // PAPER-REAL-READINESS-DEPLOY-PLAN-1: migration 20 likewise, in order after 19; it authorises nothing either.
            using var reference = JsonDocument.Parse(File.ReadAllText(Path_("declarations/deployment/paper-reference-data-1-manifest.json")));

            Assert.Equal(
                [migration.GetProperty("MigrationId").GetString()!, hardening.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString()!,
                    bounded.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString()!, readiness.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString()!,
                    reference.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString()!],
                onDisk.Skip(15).ToList());
            Assert.Equal(19, readiness.RootElement.GetProperty("Migration").GetProperty("Number").GetInt32());
            Assert.Equal(bounded.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString(), readiness.RootElement.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString());
            Assert.False(readiness.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(readiness.RootElement.GetProperty("Migration19AppliedToProduction").GetBoolean());
            Assert.Equal(20, reference.RootElement.GetProperty("Migration").GetProperty("Number").GetInt32());
            Assert.Equal(readiness.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString(), reference.RootElement.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString());
            Assert.False(reference.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(reference.RootElement.GetProperty("Migration20AppliedToProduction").GetBoolean());
            Assert.Equal(18, bounded.RootElement.GetProperty("Migration").GetProperty("Number").GetInt32());
            Assert.Equal(hardening.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString(),
                bounded.RootElement.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString());
            Assert.False(bounded.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(bounded.RootElement.GetProperty("Migration18AppliedToProduction").GetBoolean());
            Assert.Equal(16, migration.GetProperty("Order").GetInt32());
            Assert.Equal(17, hardening.RootElement.GetProperty("Migration").GetProperty("Number").GetInt32());
            Assert.False(later.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(hardening.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(hardening.RootElement.GetProperty("Migration17AppliedToProduction").GetBoolean());
        }

        onDisk = [.. onDisk.Take(15)];

        Assert.Equal(15, onDisk.Count);
        Assert.Equal(13, applied);
        Assert.Equal(onDisk[applied - 1], last);

        // The pending ones, in order, are exactly what the manifest says it will apply.
        var pending = onDisk.Skip(applied).ToList();
        var declared = manifest.GetProperty("Migrations").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Order").GetInt32())
            .Select(entry => entry.GetProperty("MigrationId").GetString()!)
            .ToList();

        Assert.Equal(pending, declared);
        Assert.Equal(["20260916194446_DOM1CorporateActions", "20260918135130_DOM5BCorporateActionSecurityFk"], declared);

        Assert.Equal(
            declared[^1],
            manifest.GetProperty("ExpectedProductionPostState").GetProperty("LastMigrationId").GetString());

        // Neither touches anything outside the one table, and only the second adds a constraint.
        foreach (var migration in manifest.GetProperty("Migrations").EnumerateArray())
        {
            Assert.Equal("corporate_actions", migration.GetProperty("AppliesTable").GetString());
            Assert.Equal(0, migration.GetProperty("SchemaDeltaOutsideCorporateActions").GetInt32());
            Assert.Equal(0, migration.GetProperty("PortableSchemaDeltaRemovedLines").GetInt32());
        }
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
        Assert.Equal(15, post.GetProperty("Migrations").GetInt32());
        Assert.Equal(32, pre.GetProperty("Tables").GetInt32());
        Assert.Equal(33, post.GetProperty("Tables").GetInt32());
        Assert.False(pre.GetProperty("CorporateActionsTablePresent").GetBoolean());
        Assert.True(post.GetProperty("CorporateActionsTablePresent").GetBoolean());

        // Two migrations, and the pre-state plus their line deltas is the post-state.
        var delta = manifest.GetProperty("Migrations").EnumerateArray()
            .Sum(migration => migration.GetProperty("PortableSchemaDeltaLines").GetInt32());

        Assert.Equal(2, manifest.GetProperty("Migrations").GetArrayLength());
        Assert.Equal(
            pre.GetProperty("SchemaFingerprintLines").GetInt32() + delta,
            post.GetProperty("SchemaFingerprintLines").GetInt32());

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

        // And every one of them resolves, now by construction.
        Assert.Equal(0, post.GetProperty("DanglingCorporateActionSecurityIds").GetInt32());
        Assert.Equal(1, post.GetProperty("CorporateActionForeignKeys").GetInt32());
    }

    /// <summary>
    /// The action count is the DOM-4D landing plus the DOM-4G increment, so 67 or 69 is not this set.
    /// </summary>
    [Fact]
    public void The_sixty_eight_is_sixty_five_plus_three_and_nothing_else()
    {
        var dom4d = Dom4dLandingSet.Read("declarations/corporate-action-landing-dom4d.json");
        var dom4g = Dom4dLandingSet.Read("declarations/corporate-action-landing-dom4g.json");

        var derived = dom4d.GetProperty("Entries").GetArrayLength() + dom4g.GetProperty("Entries").GetArrayLength();

        var declared = Manifest().GetProperty("CorporateActionBackfill").GetProperty("Count").GetInt32();

        Assert.Equal(derived, declared);
        Assert.Equal(68, declared);

        // Off-by-one in either direction is a different set, and the manifest says so in words too.
        Assert.NotEqual(67, declared);
        Assert.NotEqual(69, declared);

        Assert.Contains(
            "67 or 69",
            Manifest().GetProperty("CorporateActionBackfill").GetProperty("CountDerivation").GetString(),
            StringComparison.Ordinal);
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

    // ---- referential integrity ---------------------------------------------------------------------

    /// <summary>The graph is minimal, every edge is now enforced, and the delete rule is restrictive.</summary>
    [Fact]
    public void The_dependency_graph_is_minimal_and_fully_enforced()
    {
        var manifest = Manifest();
        var graph = manifest.GetProperty("PrerequisiteDependencyGraph");

        var required = Strings(graph.GetProperty("Required"));
        var notRequired = Strings(graph.GetProperty("NotRequired"));

        Assert.Equal(["companies", "securities", "security_identifiers", "corporate_actions"], required);
        Assert.Equal(NotRequired, notRequired);
        Assert.Empty(required.Intersect(notRequired, StringComparer.Ordinal));

        // The edge DOM-1 left to the architecture is now the database's job.
        Assert.Contains(
            "corporate_actions.security_id -> securities.id",
            Strings(graph.GetProperty("EnforcedByForeignKey")));

        Assert.Empty(Strings(graph.GetProperty("NotEnforcedByForeignKey")));

        var integrity = manifest.GetProperty("ReferentialIntegrity");

        Assert.Equal("REQUIRED", integrity.GetProperty("Decision").GetString());
        Assert.Equal("FK_corporate_actions_securities_security_id", integrity.GetProperty("ConstraintName").GetString());
        Assert.Equal("RESTRICT", integrity.GetProperty("DeleteRule").GetString());
        Assert.NotEqual("CASCADE", integrity.GetProperty("DeleteRule").GetString());
        Assert.NotEqual("SET NULL", integrity.GetProperty("DeleteRule").GetString());

        // The decision is recorded with what it was measured against, not merely asserted.
        var basis = integrity.GetProperty("DecisionBasis").GetString()!;

        Assert.Contains("IdentityUnresolved", basis, StringComparison.Ordinal);
        Assert.Contains("FK_listing_events_listings_security_id_venue_id", basis, StringComparison.Ordinal);
        Assert.Contains("content hash", basis, StringComparison.Ordinal);

        Assert.True(integrity.GetProperty("ProvenBy").GetArrayLength() >= 4);
        Assert.Contains("23503", string.Join(' ', Strings(integrity.GetProperty("ProvenBy"))), StringComparison.Ordinal);

        // The second migration is the one that adds it, and the first adds none.
        var migrations = manifest.GetProperty("Migrations").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("Order").GetInt32())
            .ToList();

        Assert.Empty(migrations[0].GetProperty("CreatesForeignKeys").EnumerateArray());
        Assert.Equal(
            ["FK_corporate_actions_securities_security_id"],
            Strings(migrations[1].GetProperty("CreatesForeignKeys")));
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

    // ---- the backup --------------------------------------------------------------------------------

    /// <summary>
    /// The deployment cannot proceed without a verified backup, and the one recorded is verified.
    /// </summary>
    /// <remarks>
    /// The gap DOM-5A could not close. It is closed here not by asserting a backup exists but by
    /// recording which one, what it hashes to, and what happened when it was restored.
    /// </remarks>
    [Fact]
    public void The_deployment_requires_a_backup_that_has_been_restored_and_compared()
    {
        var backup = Manifest().GetProperty("BackupRequirement");

        Assert.True(backup.GetProperty("Required").GetBoolean());
        Assert.True(backup.GetProperty("MustBeRestoreVerified").GetBoolean());
        Assert.Contains("before", backup.GetProperty("RequiredBefore").GetString(), StringComparison.Ordinal);

        // It goes through the guarded path, named by its real variables.
        Assert.Equal("AIINV_PRODUCTION_BACKUP_DB", backup.GetProperty("TargetVariable").GetString());
        Assert.Equal("AIINV_ALLOW_PRODUCTION_BACKUP", backup.GetProperty("AcknowledgementVariable").GetString());
        Assert.Equal("AIINV_PRODUCTION_BACKUP_DIR", backup.GetProperty("DestinationVariable").GetString());

        var verified = backup.GetProperty("VerifiedBackup");

        Assert.True(verified.GetProperty("RestoreVerified").GetBoolean());
        Assert.True(verified.GetProperty("ReadOnlySession").GetBoolean());
        Assert.Equal(64, verified.GetProperty("Sha256").GetString()!.Length);
        Assert.True(verified.GetProperty("SizeBytes").GetInt64() > 1_000_000);
        Assert.Equal("ai_investment", verified.GetProperty("Database").GetString());

        // The evidence names what was compared, not merely that it passed.
        var evidence = verified.GetProperty("RestoreEvidence").GetString()!;

        Assert.Contains("exit 0", evidence, StringComparison.Ordinal);
        Assert.Contains("64e64999", evidence, StringComparison.Ordinal);
        Assert.Contains("71073b63", evidence, StringComparison.Ordinal);
        Assert.Contains("sha256sum", evidence, StringComparison.Ordinal);

        // A backup older than the last write is not a rollback, and the manifest says so.
        Assert.Contains("own backup", backup.GetProperty("StalenessNote").GetString(), StringComparison.OrdinalIgnoreCase);

        // And it does not record where the file lives: a machine path would be wrong everywhere else.
        Assert.DoesNotContain(@":\", verified.GetProperty("DirectoryNote").GetString(), StringComparison.Ordinal);
    }

    // ---- refusal -----------------------------------------------------------------------------------

    /// <summary>The manifest can refuse: every part of the pre-state it promises is a stop condition.</summary>
    [Fact]
    public void Every_pre_state_promise_is_also_a_stop_condition()
    {
        var manifest = Manifest();

        var stops = string.Join('\n', Strings(manifest.GetProperty("StopConditions")));

        foreach (var required in new[]
        {
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("SchemaFingerprint").GetString()!,
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("CanonicalCensusDigest").GetString()!,
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("Gate6ResultDigest").GetString()!,
            manifest.GetProperty("Migrations").EnumerateArray().First().GetProperty("MigrationId").GetString()!,
        })
        {
            Assert.Contains(required, stops, StringComparison.Ordinal);
        }

        // Every kind of drift the stage names is refused by name.
        Assert.Contains("BoundInputs", stops, StringComparison.Ordinal);
        Assert.Contains("pending migration set", stops, StringComparison.Ordinal);
        Assert.Contains("content digest differs from the one the deployment was authorised", stops, StringComparison.Ordinal);
        Assert.Contains("has no securities row", stops, StringComparison.Ordinal);
        Assert.Contains("backup", stops, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("coverage flag", stops, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("other than 68", stops, StringComparison.Ordinal);

        // And it can abort: the checks and aborts are not empty gestures.
        var aborts = string.Join('\n', Strings(manifest.GetProperty("AbortConditions")));

        Assert.Contains("dangling", aborts, StringComparison.OrdinalIgnoreCase);
        Assert.True(manifest.GetProperty("PostDeploymentChecks").GetArrayLength() >= 10);
        Assert.True(manifest.GetProperty("AbortConditions").GetArrayLength() >= 6);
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
        Assert.False(coverage.GetProperty("NewOnlyBitIdentical").GetBoolean());

        Assert.Equal("68/95", coverage.GetProperty("GlobalKnownSplitCoverage").GetString());
        Assert.Equal("68/91", coverage.GetProperty("Gate6RelevantKnownSplitCoverage").GetString());
        Assert.Equal(23, coverage.GetProperty("RemainingSealedUniverseUnresolved").GetInt32());

        // Behavioural neutrality is stated as bounded, not as a retirement, and a constraint is not a
        // resolution - which is the specific way this stage could have talked the flags up.
        var note = coverage.GetProperty("CoverageNote").GetString()!;

        Assert.Contains("not resolved", note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rule version", note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not resolve an identity", note, StringComparison.Ordinal);
    }

    // ---- the runbooks ------------------------------------------------------------------------------

    /// <summary>Both runbooks exist and are consistent with the manifest they operationalise.</summary>
    [Fact]
    public void The_runbooks_exist_and_agree_with_the_manifest()
    {
        Assert.True(File.Exists(Path_(BackfillRunbookPath)), BackfillRunbookPath);
        Assert.True(File.Exists(Path_(RestoreRunbookPath)), RestoreRunbookPath);

        var backfill = File.ReadAllText(Path_(BackfillRunbookPath));
        var restore = File.ReadAllText(Path_(RestoreRunbookPath));
        var manifest = Manifest();

        // Every digest the backfill runbook asks an operator to check is the one the manifest seals.
        foreach (var digest in new[]
        {
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("SchemaFingerprint").GetString()!,
            manifest.GetProperty("ExpectedProductionPreState").GetProperty("CanonicalCensusDigest").GetString()!,
            manifest.GetProperty("ExpectedProductionPostState").GetProperty("SchemaFingerprint").GetString()!,
            manifest.GetProperty("ExpectedProductionPostState").GetProperty("Gate6ResultDigest").GetString()!,
            manifest.GetProperty("IdentityBackfill").GetProperty("CompanyContentDigest").GetString()!,
            manifest.GetProperty("IdentityBackfill").GetProperty("IdentityContentDigest").GetString()!,
            manifest.GetProperty("CorporateActionBackfill").GetProperty("ContentDigest").GetString()!,
        })
        {
            Assert.Contains(digest, backfill, StringComparison.Ordinal);
        }

        // The restore runbook carries the backup's own identity, so an operator can check the file.
        var verified = manifest.GetProperty("BackupRequirement").GetProperty("VerifiedBackup");

        Assert.Contains(verified.GetProperty("FileName").GetString()!, restore, StringComparison.Ordinal);
        Assert.Contains(verified.GetProperty("Sha256").GetString()!, restore, StringComparison.Ordinal);
        Assert.Contains(verified.GetProperty("SizeBytes").GetInt64().ToString(), restore, StringComparison.Ordinal);

        // It states the one check that makes a backup a backup, and the tokens an operator must supply.
        Assert.Contains("sha256sum", restore, StringComparison.Ordinal);
        Assert.Contains("AIINV_ALLOW_PRODUCTION_BACKUP", restore, StringComparison.Ordinal);
        Assert.Contains("stop", restore, StringComparison.OrdinalIgnoreCase);

        // Both cover each lettered section their stage requires of them.
        foreach (var heading in new[] { "## A.", "## B.", "## C.", "## D.", "## E.", "## F.", "## G.", "## H." })
        {
            Assert.Contains(heading, backfill, StringComparison.Ordinal);
        }

        foreach (var heading in new[] { "## A.", "## B.", "## C.", "## D.", "## E.", "## F.", "## G." })
        {
            Assert.Contains(heading, restore, StringComparison.Ordinal);
        }

        // Restore is authoritative, it is verified, and partial deletion is refused by name.
        var rollback = manifest.GetProperty("Rollback");

        Assert.Equal("restore-from-backup", rollback.GetProperty("Authoritative").GetString());
        Assert.False(rollback.GetProperty("MigrationDownSufficient").GetBoolean());
        Assert.True(rollback.GetProperty("RestoreProcedureVerified").GetBoolean());
        Assert.Equal(RestoreRunbookPath, rollback.GetProperty("Runbook").GetString());

        Assert.Contains("DELETE FROM corporate_actions", backfill, StringComparison.Ordinal);
        Assert.Contains("append-only", backfill, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RENAME TO", restore, StringComparison.Ordinal);
    }

    /// <summary>Nothing in the manifest or either runbook carries a secret or a connection string.</summary>
    [Fact]
    public void Nothing_leaks()
    {
        foreach (var relative in new[] { ManifestPath, BackfillRunbookPath, RestoreRunbookPath })
        {
            var text = File.ReadAllText(Path_(relative));

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@":\", text, StringComparison.Ordinal);
        }
    }
}
