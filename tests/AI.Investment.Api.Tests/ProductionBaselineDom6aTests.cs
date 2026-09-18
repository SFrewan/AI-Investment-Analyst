using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The sealed post-deployment production baseline, and the claims it is not allowed to make.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A baseline is the thing later stages compare against, so its job is to be exactly right
/// and to stay that way.</strong> These tests check what can be checked without a database: that it
/// agrees with the DOM-5C receipt and manifest it descends from, that its arithmetic is internally
/// consistent, that it carries the digest rules a future stage needs to recompute anything, and that
/// it cannot quietly start claiming completeness the evidence does not support.
/// </para>
/// <para>
/// <strong>The coverage flags are the ones that would be easiest to promote.</strong> Production now
/// holds 68 corporate actions and everything about the deployment succeeded, which is precisely the
/// moment somebody might read "complete" into it. 23 Gate 6-relevant events still have no action, and
/// that is asserted here in four different ways.
/// </para>
/// </remarks>
public sealed class ProductionBaselineDom6aTests
{
    private const string BaselinePath = "declarations/production-baseline-dom6a.json";

    private const string ReceiptPath = "declarations/production-deployment-receipt-dom5c.json";

    private const string ManifestPath = "declarations/production-deployment-dom5c.json";

    private static readonly string[] SecretMarkers =
    [
        "password", "api_token", "apikey", "api-key", "bearer ", "host=", "username=",
    ];

    private static JsonElement Baseline() => Dom4dLandingSet.Read(BaselinePath);

    private static string Path_(string relative) => System.IO.Path.Combine(
        DurableSplitArchive.Anchor(),
        relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private static string FileDigest(string relative) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path_(relative))))
            .ToLowerInvariant();

    // ---- provenance --------------------------------------------------------------------------

    /// <summary>The baseline names the receipt and manifest it descends from, by digest.</summary>
    [Fact]
    public void The_baseline_binds_the_receipt_and_the_manifest_it_descends_from()
    {
        var baseline = Baseline();

        Assert.Equal("DOM-6A", baseline.GetProperty("Stage").GetString());
        Assert.Equal("DOM-5C", baseline.GetProperty("BaselineOf").GetString());

        var receipt = baseline.GetProperty("DeploymentReceipt");
        var manifest = baseline.GetProperty("DeploymentManifest");

        Assert.Equal(ReceiptPath, receipt.GetProperty("Path").GetString());
        Assert.Equal(FileDigest(ReceiptPath), receipt.GetProperty("Sha256").GetString());

        Assert.Equal(ManifestPath, manifest.GetProperty("Path").GetString());
        Assert.Equal(FileDigest(ManifestPath), manifest.GetProperty("Sha256").GetString());
    }

    /// <summary>Every state value the baseline seals is the one the DOM-5C receipt recorded.</summary>
    /// <remarks>
    /// The baseline was measured independently from a cold start, so this is a genuine cross-check
    /// between two separate observations rather than a copy comparing itself.
    /// </remarks>
    [Fact]
    public void The_baseline_agrees_with_the_deployment_receipt()
    {
        var baseline = Baseline();
        var post = Dom4dLandingSet.Read(ReceiptPath).GetProperty("PostState");

        var rows = baseline.GetProperty("RowCounts");
        var schema = baseline.GetProperty("Schema_");
        var digests = baseline.GetProperty("Digests");

        Assert.Equal(post.GetProperty("Migrations").GetInt32(), schema.GetProperty("Migrations").GetInt32());
        Assert.Equal(post.GetProperty("LastMigrationId").GetString(), schema.GetProperty("LastMigrationId").GetString());
        Assert.Equal(post.GetProperty("Tables").GetInt32(), schema.GetProperty("Tables").GetInt32());
        Assert.Equal(post.GetProperty("ForeignKeys").GetInt32(), schema.GetProperty("ForeignKeys").GetInt32());
        Assert.Equal(post.GetProperty("SchemaFingerprint").GetString(), schema.GetProperty("PortableSchemaFingerprint").GetString());

        Assert.Equal(post.GetProperty("Companies").GetInt32(), rows.GetProperty("Companies").GetInt32());
        Assert.Equal(post.GetProperty("Securities").GetInt32(), rows.GetProperty("Securities").GetInt32());
        Assert.Equal(post.GetProperty("SecurityIdentifiers").GetInt32(), rows.GetProperty("SecurityIdentifiers").GetInt32());
        Assert.Equal(post.GetProperty("CorporateActions").GetInt32(), rows.GetProperty("CorporateActions").GetInt32());
        Assert.Equal(post.GetProperty("Determinations").GetInt32(), rows.GetProperty("Determinations").GetInt32());
        Assert.Equal(post.GetProperty("Observations").GetInt64(), rows.GetProperty("Observations").GetInt64());

        Assert.Equal(post.GetProperty("CanonicalCensusDigest").GetString(), digests.GetProperty("CanonicalCensusDigest").GetString());
        Assert.Equal(post.GetProperty("TableCensusDigest").GetString(), digests.GetProperty("TableCensusDigest").GetString());
    }

    // ---- internal consistency ----------------------------------------------------------------

    /// <summary>The counts add up, and the identity halves never merge.</summary>
    [Fact]
    public void The_baseline_arithmetic_is_consistent()
    {
        var rows = Baseline().GetProperty("RowCounts");

        Assert.Equal(
            rows.GetProperty("IssuerStatedIdentifiers").GetInt32() + rows.GetProperty("VendorIdentifiers").GetInt32(),
            rows.GetProperty("SecurityIdentifiers").GetInt32());

        Assert.Equal(
            rows.GetProperty("ReverseSplits").GetInt32() + rows.GetProperty("ForwardSplits").GetInt32(),
            rows.GetProperty("CorporateActions").GetInt32());

        Assert.Equal(rows.GetProperty("Companies").GetInt32(), rows.GetProperty("Securities").GetInt32());
        Assert.Equal(rows.GetProperty("Securities").GetInt32(), rows.GetProperty("DistinctActionSecurities").GetInt32());

        // The tables the deployment deliberately left alone are still empty.
        foreach (var empty in new[] { "Determinations", "Listings", "Venues", "ListingEvents", "Universes", "UniverseMemberships" })
        {
            Assert.Equal(0, rows.GetProperty(empty).GetInt32());
        }
    }

    /// <summary>Referential integrity is recorded as enforced and clean.</summary>
    [Fact]
    public void The_baseline_records_enforced_referential_integrity()
    {
        var integrity = Baseline().GetProperty("ReferentialIntegrity");

        Assert.Equal("FK_corporate_actions_securities_security_id", integrity.GetProperty("ConstraintName").GetString());
        Assert.Equal("RESTRICT", integrity.GetProperty("DeleteRule").GetString());
        Assert.Equal(1, integrity.GetProperty("CorporateActionForeignKeys").GetInt32());

        foreach (var zero in new[]
        {
            "DanglingCorporateActionSecurityIds", "OrphanSecurityIdentifiers",
            "OrphanSecurities", "ActionSecuritiesWithoutIdentifier",
        })
        {
            Assert.Equal(0, integrity.GetProperty(zero).GetInt32());
        }
    }

    // ---- the three identity concepts ---------------------------------------------------------

    /// <summary>
    /// The baseline keeps business identity, record fingerprint and dataset digest apart.
    /// </summary>
    /// <remarks>
    /// The DOM-5C MEDIUM finding, closed by separation rather than by changing production. Each of the
    /// three carries an explicit statement of whether it contains a surrogate and whether it is
    /// environment-independent, so a later stage cannot pick the wrong one by accident.
    /// </remarks>
    [Fact]
    public void The_three_identity_concepts_are_distinct_and_labelled()
    {
        var identity = Baseline().GetProperty("CorporateActionIdentity");

        var business = identity.GetProperty("BusinessIdentity");
        var fingerprint = identity.GetProperty("RecordFingerprint");
        var content = identity.GetProperty("DatasetContentDigest");

        Assert.False(business.GetProperty("ContainsSurrogateKeys").GetBoolean());
        Assert.True(business.GetProperty("EnvironmentIndependent").GetBoolean());

        Assert.True(fingerprint.GetProperty("ContainsSurrogateKeys").GetBoolean());
        Assert.False(fingerprint.GetProperty("EnvironmentIndependent").GetBoolean());

        Assert.False(content.GetProperty("ContainsSurrogateKeys").GetBoolean());
        Assert.True(content.GetProperty("EnvironmentIndependent").GetBoolean());

        // The three digests are three different values, so nothing is quietly aliased.
        var values = new[]
        {
            business.GetProperty("Digest").GetString()!,
            fingerprint.GetProperty("SetDigestInProduction").GetString()!,
            content.GetProperty("Digest").GetString()!,
        };

        Assert.Equal(3, values.Distinct(StringComparer.Ordinal).Count());
        Assert.All(values, value => Assert.Equal(64, value.Length));

        // Production semantics were not changed to make the report tidier.
        Assert.False(identity.GetProperty("ProductionSemanticsChanged").GetBoolean());
        Assert.False(identity.GetProperty("MigrationRequired").GetBoolean());

        // And the fingerprint says plainly what it must not be used for.
        Assert.Contains("Cross-environment", fingerprint.GetProperty("MustNotBeUsedFor").GetString(), StringComparison.Ordinal);
    }

    /// <summary>Every digest the baseline states comes with the rule that reproduces it.</summary>
    [Fact]
    public void Every_digest_carries_its_rule()
    {
        var baseline = Baseline();

        Assert.Contains("SHA-256", baseline.GetProperty("Schema_").GetProperty("SchemaFingerprintRule").GetString(), StringComparison.Ordinal);
        Assert.Contains("SHA-256", baseline.GetProperty("Digests").GetProperty("TableCensusRule").GetString(), StringComparison.Ordinal);
        Assert.Contains("SHA-256", baseline.GetProperty("Digests").GetProperty("ReferenceDataAggregateRule").GetString(), StringComparison.Ordinal);

        var rule = baseline.GetProperty("CorporateActionIdentity").GetProperty("BusinessIdentity").GetProperty("Rule").GetString()!;

        Assert.Contains("SHA-256", rule, StringComparison.Ordinal);
        Assert.Contains("CIK", rule, StringComparison.Ordinal);
        Assert.DoesNotContain("security_id", rule, StringComparison.Ordinal);
    }

    // ---- what it may not claim ---------------------------------------------------------------

    /// <summary>The baseline cannot claim completeness, in any of the four ways.</summary>
    [Fact]
    public void The_baseline_cannot_claim_coverage_completeness()
    {
        var coverage = Baseline().GetProperty("Coverage");

        Assert.False(coverage.GetProperty("GlobalIdentityComplete").GetBoolean());
        Assert.False(coverage.GetProperty("Gate6RelevantIdentityComplete").GetBoolean());
        Assert.False(coverage.GetProperty("CorporateActionCoverageComplete").GetBoolean());
        Assert.False(Baseline().GetProperty("Gate6").GetProperty("NewOnlyBitIdentical").GetBoolean());

        Assert.Equal("68/95", coverage.GetProperty("GlobalKnownSplitCoverage").GetString());
        Assert.Equal("68/91", coverage.GetProperty("Gate6RelevantKnownSplitCoverage").GetString());

        // The arithmetic has to hold, so the coverage strings cannot drift from the counts.
        Assert.Equal(
            coverage.GetProperty("GlobalKnownSplitCandidates").GetInt32() - coverage.GetProperty("GlobalLanded").GetInt32(),
            coverage.GetProperty("GlobalUnresolved").GetInt32());

        Assert.Equal(
            coverage.GetProperty("Gate6RelevantKnownSplitCandidates").GetInt32() - coverage.GetProperty("Gate6RelevantLanded").GetInt32(),
            coverage.GetProperty("Gate6RelevantUnresolved").GetInt32());

        Assert.Equal(23, coverage.GetProperty("Gate6RelevantUnresolved").GetInt32());
    }

    /// <summary>The 23 cannot disappear: they are itemised by outcome and the parts sum to the whole.</summary>
    /// <remarks>
    /// A single number is easy to edit downwards. A breakdown that has to add up is not, and it also
    /// records what kind of evidence each one is waiting for - which is what a later stage needs in
    /// order to decide whether any of them is reachable at all.
    /// </remarks>
    [Fact]
    public void The_twenty_three_unresolved_events_cannot_silently_disappear()
    {
        var coverage = Baseline().GetProperty("Coverage");
        var byOutcome = coverage.GetProperty("UnresolvedByOutcome");

        var candidates = 0;
        var outcomes = 0;
        var symbols = new HashSet<string>(StringComparer.Ordinal);

        foreach (var outcome in byOutcome.EnumerateObject())
        {
            outcomes++;
            candidates += outcome.Value.GetProperty("Candidates").GetInt32();

            foreach (var symbol in outcome.Value.GetProperty("Symbols").EnumerateArray())
            {
                symbols.Add(symbol.GetString()!);
            }

            // Every outcome states which category of blocker it is, in words a reader can act on.
            Assert.False(string.IsNullOrWhiteSpace(outcome.Value.GetProperty("Category").GetString()));
        }

        Assert.Equal(6, outcomes);
        Assert.Equal(23, candidates);
        Assert.Equal(coverage.GetProperty("Gate6RelevantUnresolved").GetInt32(), candidates);
        Assert.Equal(15, symbols.Count);
        Assert.Equal(coverage.GetProperty("UnresolvedMembers").GetInt32(), symbols.Count);

        // Nothing proven is sitting unlanded: if it were, it would be a landing gap, not evidence debt.
        Assert.Equal(0, coverage.GetProperty("ProvenButUnlanded").GetInt32());

        // Neutrality is stated as bounded, not as a retirement.
        var note = coverage.GetProperty("BehaviourallyNeutralNote").GetString()!;

        Assert.Contains("not coverage", note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rule version", note, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Gate 6 is legacy in the baseline, and a mode change is not authorised by it.</summary>
    [Fact]
    public void The_baseline_cannot_authorise_a_gate_six_mode_change()
    {
        var gate6 = Baseline().GetProperty("Gate6");

        Assert.Equal("CurrentLegacy", gate6.GetProperty("Mode").GetString());
        Assert.False(gate6.GetProperty("ModeChangeAuthorised").GetBoolean());

        Assert.Equal("71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711", gate6.GetProperty("ResultDigest").GetString());
        Assert.Equal("400/350/108/109/102/5/0", gate6.GetProperty("Counts").GetString());

        // NewOnly is recorded as verdict-equivalent AND not bit-identical. Both, because either alone
        // is the misleading half.
        Assert.True(gate6.GetProperty("NewOnlyVerdictEquivalent").GetBoolean());
        Assert.False(gate6.GetProperty("NewOnlyBitIdentical").GetBoolean());
        Assert.NotEqual(gate6.GetProperty("ResultDigest").GetString(), gate6.GetProperty("NewOnlyResultDigest").GetString());
    }

    /// <summary>The lifecycle policy the baseline records is the one that is enforced.</summary>
    [Fact]
    public void The_baseline_records_the_enforced_lifecycle_policy()
    {
        var lifecycle = Baseline().GetProperty("ReferenceDataLifecycle");

        Assert.False(lifecycle.GetProperty("CompanyDeletable").GetBoolean());
        Assert.False(lifecycle.GetProperty("SecurityDeletable").GetBoolean());
        Assert.False(lifecycle.GetProperty("CompanyTemporal").GetBoolean());
        Assert.True(lifecycle.GetProperty("SecurityIdentifiersAppendOnly").GetBoolean());
        Assert.True(lifecycle.GetProperty("CorporateActionsAppendOnly").GetBoolean());

        Assert.Contains("Cik", lifecycle.GetProperty("CompanyIdentityFieldsImmutable").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("CompanyId", lifecycle.GetProperty("SecurityIdentityFieldsImmutable").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("Name", lifecycle.GetProperty("CompanyMutableDescriptiveFields").EnumerateArray().Select(e => e.GetString()));

        // A Security has no mutable field at all: everything about it that varies is an assertion.
        Assert.Empty(lifecycle.GetProperty("SecurityMutableFields").EnumerateArray());

        Assert.Contains("GuardWrites", lifecycle.GetProperty("EnforcedBy").GetString(), StringComparison.Ordinal);
    }

    /// <summary>This stage wrote nothing to production and called no provider.</summary>
    [Fact]
    public void The_baseline_records_a_read_only_stage()
    {
        var baseline = Baseline();

        Assert.Equal(0, baseline.GetProperty("ProviderCalls").GetInt32());
        Assert.Equal(0, baseline.GetProperty("ProductionWritesThisStage").GetInt32());
        Assert.Equal(0, baseline.GetProperty("ProductionMigrationsThisStage").GetInt32());
    }

    /// <summary>Nothing leaks.</summary>
    [Fact]
    public void Nothing_leaks()
    {
        var text = File.ReadAllText(Path_(BaselinePath));

        foreach (var marker in SecretMarkers)
        {
            Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@":\", text, StringComparison.Ordinal);
    }
}
