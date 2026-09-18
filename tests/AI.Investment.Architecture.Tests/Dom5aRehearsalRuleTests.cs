using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Persistence;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-5A's rules: a rehearsal that cannot become a deployment, and a deployment that can refuse.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The rehearsal is the closest anything has come to production, which is why the rules
/// tighten here rather than relax.</strong> Every earlier stage pointed at a copy of the evidence
/// base; this one points at a copy of <em>production</em>, so a mistyped variable is no longer a
/// wasted run but a write to the evidence database. The interlocks that prevent it are the ones
/// already in the repository - <c>DesignTimeTargetPolicy</c> for the migration, the disposable-suffix
/// guard for the target - and these rules check that DOM-5A reuses them instead of inventing a third.
/// </para>
/// <para>
/// <strong>And a sealed manifest is only a seal if it can say no.</strong> The deployment DOM-5A
/// rehearsed is described by <c>declarations/production-deployment-dom5c.json</c>. The rules that
/// matter are the ones that make it stop: a pre-state that differs, an input declaration that has
/// moved, a coverage flag that someone would like to be true.
/// </para>
/// </remarks>
public sealed class Dom5aRehearsalRuleTests
{
    private const string Rehearsal = "tests/AI.Investment.Api.Tests/Gate6Dom5aRehearsalTests.cs";

    private const string Prerequisites = "tests/AI.Investment.Api.Tests/Dom5aPrerequisiteTests.cs";

    private const string Scope = "tests/AI.Investment.Api.Tests/Gate6ShadowScope.cs";

    private const string Target = "tests/AI.Investment.Api.Tests/Gate6ShadowTarget.cs";

    private const string Manifest = "declarations/production-deployment-dom5c.json";

    private const string Runbook = "docs/Runbooks/DOM-5C-PRODUCTION-BACKFILL.md";

    private static string Source(string relative)
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return File.ReadAllText(path);
    }

    // ---- the migration ------------------------------------------------------------------------------

    /// <summary>
    /// A migration cannot reach production without both an explicit target and the exact token.
    /// </summary>
    /// <remarks>
    /// Driven through the real policy rather than asserted about it. The interesting branch is the
    /// third: an operator who explicitly names <c>ai_investment</c> is still refused until the
    /// acknowledgement is present, and an ambient configuration that happens to name it is refused
    /// even then, because nobody chose it when they typed the command.
    /// </remarks>
    [Fact]
    public void The_production_migration_needs_an_explicit_target_and_the_exact_acknowledgement()
    {
        const string production = "Host=h;Database=ai_investment;Username=u;Password=p";

        Assert.Contains("ai_investment", DesignTimeTargetPolicy.ProtectedDatabases);

        // Explicit, protected, unacknowledged: refused, with the code a script can act on.
        var unacknowledged = DesignTimeTargetPolicy.Evaluate(
            production, DesignTimeTargetSource.ExplicitOverride, acknowledgement: null);

        Assert.False(unacknowledged.Allowed);
        Assert.Equal(DesignTimeTargetPolicy.ExitProtectedWithoutAcknowledgement, unacknowledged.ExitCode);
        Assert.True(unacknowledged.IsProtectedDatabase);

        // A half-remembered token is not the token.
        Assert.False(DesignTimeTargetPolicy.Evaluate(
            production,
            DesignTimeTargetSource.ExplicitOverride,
            DesignTimeTargetPolicy.AcknowledgementToken.ToLowerInvariant()).Allowed);

        // Ambient configuration is refused whatever the acknowledgement says, because it was not chosen.
        Assert.False(DesignTimeTargetPolicy.Evaluate(
            production,
            DesignTimeTargetSource.AmbientConfiguration,
            DesignTimeTargetPolicy.AcknowledgementToken).Allowed);

        // Only the deliberate combination is allowed, and that is the path the manifest names.
        Assert.True(DesignTimeTargetPolicy.Evaluate(
            production,
            DesignTimeTargetSource.ExplicitOverride,
            DesignTimeTargetPolicy.AcknowledgementToken).Allowed);

        var manifest = Source(Manifest);

        Assert.Contains(
            DesignTimeDbContextFactory.ConnectionStringEnvironmentVariable, manifest, StringComparison.Ordinal);

        Assert.Contains(
            DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable, manifest, StringComparison.Ordinal);

        // The refusal never echoes what it refused.
        Assert.DoesNotContain("Password", unacknowledged.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host=", unacknowledged.Message, StringComparison.Ordinal);
    }

    /// <summary>The rehearsal target cannot resolve to production, and cannot borrow another stage's.</summary>
    /// <remarks>
    /// DOM-5A's target is a clone of production, so it looks like production in every way the guard
    /// can see except its name. The suffix rule is what separates them, and DOM-5A must go through the
    /// same one rather than reading a connection string of its own.
    /// </remarks>
    [Fact]
    public void The_rehearsal_target_goes_through_the_existing_guard_and_is_its_own()
    {
        var rehearsal = Source(Rehearsal);
        var prerequisites = Source(Prerequisites);
        var target = Source(Target);

        Assert.Contains("Gate6ShadowTarget.RequireDisposableTarget", prerequisites, StringComparison.Ordinal);
        Assert.Contains("Gate6ShadowTarget.Dom5aConnectionStringVariable", prerequisites, StringComparison.Ordinal);
        Assert.Contains("Gate6ShadowTarget.Dom5aGateVariable", prerequisites, StringComparison.Ordinal);

        // The guard is the one P1.1 built: protected names and the disposable suffix, both.
        Assert.Contains("DesignTimeTargetPolicy.IsProtected(database)", target, StringComparison.Ordinal);
        Assert.Contains("RequiredSuffix = \"_tests\"", target, StringComparison.Ordinal);

        // DOM-5A has its own pair, so its assertions never depend on which stage ran first.
        Assert.Contains("AIINV_GATE6_REHEARSAL_DOM5A\"", target, StringComparison.Ordinal);
        Assert.Contains("AIINV_GATE6_REHEARSAL_DOM5A_DB", target, StringComparison.Ordinal);

        var scope = Source(Scope);

        Assert.Contains("Gate6ShadowTarget.Dom5aConnectionStringVariable", scope, StringComparison.Ordinal);

        // Neither file ever names the evidence database or falls back to a configured target.
        foreach (var source in new[] { rehearsal, prerequisites })
        {
            Assert.DoesNotContain("Database=ai_investment;", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Gate6ShadowTarget.ConnectionStringVariable", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Database__ConnectionString", source, StringComparison.Ordinal);
        }
    }

    // ---- the rehearsal ------------------------------------------------------------------------------

    /// <summary>DOM-5A is DOM-4E's driver with a different scope, so the two runs are comparable.</summary>
    /// <remarks>
    /// The whole claim of the rehearsal is that the 68 behave the same from production's starting state
    /// as they did from the evidence base's. A second harness would make the two results similar rather
    /// than comparable, and the claim would evaporate.
    /// </remarks>
    [Fact]
    public void The_rehearsal_reuses_the_one_comparator()
    {
        var source = Source(Rehearsal);

        Assert.Contains("Gate6Dom4eShadowTests.RunAsync(Gate6ShadowScope.Dom5a", source, StringComparison.Ordinal);

        foreach (var forbidden in new[]
        {
            "GateSixFaultTwoEvaluation.Evaluate",
            "GateSixStoreInputMapper.Map",
            "Gate6ShadowModes.Compose",
            "SplitAdjustmentPlan.Build",
            "CorporateActionCandidateV2",
        })
        {
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
        }

        // And it measures the same 68 the incremental landing produced, from the same declaration.
        var scope = Source(Scope);

        Assert.Contains("ExpectedLandings: 68", scope, StringComparison.Ordinal);
    }

    /// <summary>The prerequisite set is derived and checked, never assumed from the database.</summary>
    /// <remarks>
    /// <c>corporate_actions</c> declares no foreign key, so the referential checks here are the only
    /// thing between a deployment and 68 rows pointing at nothing. Each one is anchored so it cannot be
    /// quietly dropped, and the set of tables the deployment must leave alone is anchored with them.
    /// </remarks>
    [Fact]
    public void The_dependency_completeness_checks_are_present_and_the_graph_agrees()
    {
        var source = Source(Prerequisites);

        foreach (var required in new[]
        {
            "where not exists (select 1 from securities s where s.id = ca.security_id)",
            "where not exists (select 1 from securities s where s.id = i.security_id)",
            "where not exists (select 1 from companies c where c.id = s.company_id)",
            "where not exists (select 1 from security_identifiers i where i.security_id = ca.security_id)",
        })
        {
            Assert.Contains(required, source, StringComparison.Ordinal);
        }

        // Idempotency is proven by a second pass creating nothing, not by reasoning about the code.
        Assert.Contains("var created = await MaterializeAsync(connectionString);", source, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal(0, created);", source, StringComparison.Ordinal);

        // The tables the deployment must leave empty are the ones the manifest marks NotRequired.
        var manifest = Source(Manifest);

        foreach (var table in new[]
        {
            "venues", "listings", "listing_events", "universes", "universe_memberships", "determinations",
        })
        {
            Assert.Contains($"\"{table}\"", source, StringComparison.Ordinal);
            Assert.Contains($"\"{table}\"", manifest, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Identity is keyed by CIK and Security, never by a ticker, in the rehearsal and in the manifest.
    /// </summary>
    /// <remarks>
    /// The regression this prevents is the one DOM-4A refused and every stage since has had to keep
    /// refusing: a ticker is a claim with an interval, not a key. A content digest ordered by ticker
    /// would reintroduce it in the one place nobody would look - the thing that decides whether two
    /// deployments produced the same data.
    /// </remarks>
    [Fact]
    public void Nothing_keys_identity_by_ticker()
    {
        var manifest = Source(Manifest);

        var identityRule = manifest[manifest.IndexOf("IdentityContentDigestRule", StringComparison.Ordinal)..];
        var rule = identityRule[..identityRule.IndexOf('\n')];

        Assert.Contains("ordered by cik", rule, StringComparison.Ordinal);
        Assert.Contains("Surrogate ids are deliberately excluded", identityRule, StringComparison.Ordinal);

        // The company digest is ordered by cik too, so it cannot move when a ticker changes.
        var companyRule = manifest[manifest.IndexOf("CompanyContentDigestRule", StringComparison.Ordinal)..];

        Assert.Contains("ordered by cik", companyRule[..companyRule.IndexOf('\n')], StringComparison.Ordinal);

        // And the rehearsal keeps issuer and vendor provenance apart rather than merging them into one.
        var source = Source(Prerequisites);

        Assert.Contains("Assert.Equal(\"sec-edgar\", entry.Source)", source, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal(\"eodhd-eod\", entry.Source)", source, StringComparison.Ordinal);
    }

    /// <summary>Nothing in the rehearsal reaches a provider, a network, or a migration.</summary>
    /// <remarks>
    /// A rehearsal that acquired evidence would be an acquisition stage wearing a rehearsal's name, and
    /// a rehearsal that migrated would be the deployment itself. The migration DOM-5A rehearsed was
    /// applied to the clone through the guarded design-time tool, outside the test process entirely.
    /// </remarks>
    [Fact]
    public void The_rehearsal_acquires_nothing_and_migrates_nothing()
    {
        foreach (var file in new[] { Rehearsal, Prerequisites, Scope })
        {
            var source = Source(file);

            foreach (var forbidden in new[]
            {
                "IDataProvider",
                "FetchAsync",
                "HttpClient",
                "HttpRequestMessage",
                "AddInfrastructure",
                "Migrate(",
                "MigrateAsync",
                "EnsureCreated",
                "AIINV_DESIGNTIME_DB",
                "AIINV_ALLOW_PRODUCTION_MIGRATIONS",
            })
            {
                Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
            }
        }
    }

    // ---- the deployment -----------------------------------------------------------------------------

    /// <summary>Gate 6 stays legacy across the deployment, and the manifest says so in both directions.</summary>
    [Fact]
    public void The_deployment_changes_no_gate_six_path()
    {
        var manifest = Source(Manifest);

        Assert.Contains("\"Gate6Mode\": \"CurrentLegacy\"", manifest, StringComparison.Ordinal);

        foreach (var forbidden in new[] { "NewOnly", "HybridShadow", "Cutover" })
        {
            Assert.DoesNotContain($"\"Gate6Mode\": \"{forbidden}\"", manifest, StringComparison.Ordinal);
        }

        // A diagnostic mode is never proposed as an outcome of deploying data.
        Assert.DoesNotContain("HybridShadow", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("ProductionCutoverReady", manifest, StringComparison.Ordinal);
    }

    /// <summary>
    /// The sealed manifest can refuse: pre-state drift and input drift are both stop conditions.
    /// </summary>
    /// <remarks>
    /// These two are what make the manifest a seal. Without the first, DOM-5B would deploy into a
    /// production that had moved since DOM-5A measured it; without the second, it would deploy from
    /// declarations that had been regenerated since they were bound.
    /// </remarks>
    [Fact]
    public void The_manifest_refuses_pre_state_drift_and_input_drift()
    {
        var manifest = Source(Manifest);

        foreach (var required in new[]
        {
            "Production pre-state schema fingerprint is not",
            "Production migration count is not 13",
            "Production table count is not 32",
            "Production canonical census digest is not",
            "Any bound input declaration's file digest differs from BoundInputs",
        })
        {
            Assert.Contains(required, manifest, StringComparison.Ordinal);
        }

        // Restore is the authoritative rollback, and the runbook refuses the clever alternative by name.
        Assert.Contains("\"Authoritative\": \"restore-from-backup\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"MigrationDownSufficient\": false", manifest, StringComparison.Ordinal);

        var runbook = Source(Runbook);

        Assert.Contains("DELETE FROM corporate_actions", runbook, StringComparison.Ordinal);

        // DOM-5B moved the rename-rather-than-drop procedure into its own restore runbook, so the rule
        // follows it rather than being deleted: the backfill runbook must name where the procedure is,
        // and the procedure must still be there. The requirement is unchanged and the indirection is
        // now checked as well.
        var restore = Manifest_.GetRollbackRunbook(manifest);

        Assert.Contains(restore, runbook, StringComparison.Ordinal);
        Assert.Contains("RENAME TO", Source(restore), StringComparison.Ordinal);
        Assert.Contains("Rename, never drop", Source(restore), StringComparison.Ordinal);
    }

    /// <summary>Reads the rollback runbook's path out of the manifest, rather than assuming it.</summary>
    private static class Manifest_
    {
        internal static string GetRollbackRunbook(string manifest)
        {
            using var document = System.Text.Json.JsonDocument.Parse(manifest);

            return document.RootElement.GetProperty("Rollback").GetProperty("Runbook").GetString()!;
        }
    }

    /// <summary>A deployment that changes no coverage cannot report coverage as complete.</summary>
    /// <remarks>
    /// This is the flag that would be easiest to promote and hardest to notice. DOM-4G measured all 23
    /// remaining events as behaviourally neutral, which is a statement about this dataset under this
    /// rule version and not a statement that the events are resolved.
    /// </remarks>
    [Fact]
    public void Coverage_incompleteness_survives_the_deployment()
    {
        var manifest = Source(Manifest);

        foreach (var required in new[]
        {
            "\"GlobalIdentityComplete\": false",
            "\"Gate6RelevantIdentityComplete\": false",
            "\"CorporateActionCoverageComplete\": false",
            "\"RemainingSealedUniverseUnresolved\": 23",
        })
        {
            Assert.Contains(required, manifest, StringComparison.Ordinal);
        }

        foreach (var forbidden in new[]
        {
            "\"GlobalIdentityComplete\": true",
            "\"Gate6RelevantIdentityComplete\": true",
            "\"CorporateActionCoverageComplete\": true",
        })
        {
            Assert.DoesNotContain(forbidden, manifest, StringComparison.Ordinal);
        }
    }

    /// <summary>The authoritative artifacts are tracked, and not under a generated directory.</summary>
    /// <remarks>
    /// A deployment manifest under <c>bin/</c>, <c>obj/</c>, <c>artifacts/</c> or <c>temp/</c> is one
    /// that a clean build deletes. The seal has to outlive the machine that produced it.
    /// </remarks>
    [Fact]
    public void The_deployment_artifacts_live_somewhere_durable()
    {
        foreach (var relative in new[] { Manifest, Runbook })
        {
            Assert.DoesNotContain("bin/", relative, StringComparison.Ordinal);
            Assert.DoesNotContain("obj/", relative, StringComparison.Ordinal);
            Assert.DoesNotContain("artifacts/", relative, StringComparison.Ordinal);
            Assert.DoesNotContain("temp/", relative, StringComparison.Ordinal);

            Assert.True(
                File.Exists(Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar))),
                relative);
        }
    }
}
