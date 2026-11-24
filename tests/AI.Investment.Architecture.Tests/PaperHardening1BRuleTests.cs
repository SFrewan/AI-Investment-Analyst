using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-HARDENING-1B-IMPLEMENTATION: migration 18 is created, reviewed and not deployed; it is additive and refuses its own
/// rollback after @2 data; policy 3 is policy 2 plus exactly the measured @2 grants; the @2 constants are the approved ones;
/// and the operator transition is never wired into the runtime.
/// </summary>
public sealed partial class PaperHardening1BRuleTests
{
    private const string Manifest = "declarations/deployment/paper-hardening-1b-manifest.json";
    private const string Up = "declarations/deployment/paper-hardening-1b-migration-17-to-18.sql";
    private const string Down = "declarations/deployment/paper-hardening-1b-migration-18-to-17.sql";
    private const string Policy3 = "declarations/deployment/paper-hardening-1b-runtime-privileges.json";
    private const string Policy2 = "declarations/deployment/paper-hardening-1a-runtime-privileges.json";
    private const string Design = "declarations/deployment/paper-hardening-1b-design.json";

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Normalised(string relative) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Root(), relative))).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static JsonElement Json(string relative)
    {
        using var document = JsonDocument.Parse(Normalised(relative).TrimStart('﻿'));

        return document.RootElement.Clone();
    }

    [Fact]
    public void The_manifest_pins_migration_eighteen_as_deployed_to_real_paper_only_with_reviewed_digests()
    {
        var m = Json(Manifest);

        // PAPER-HARDENING-ROLLOUT-CLOSE: deployed to ai_investment_paper by PAPER-HARDENING-ROLLOUT-1, @2 data exists, rollback refused.
        Assert.Equal("DEPLOYED_REAL_PAPER", m.GetProperty("Classification").GetString());
        Assert.Equal(18, m.GetProperty("Migration").GetProperty("Number").GetInt32());
        Assert.Equal(PaperPersistenceMigration.Hardening1BId, m.GetProperty("Migration").GetProperty("MigrationId").GetString());
        Assert.Equal(PaperPersistenceMigration.HardeningId, m.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString());
        Assert.True(m.GetProperty("Migration18AppliedToDisposable").GetBoolean());
        Assert.True(m.GetProperty("Migration18AppliedToRealPaper").GetBoolean());
        Assert.False(m.GetProperty("Migration18AppliedToProduction").GetBoolean());
        Assert.True(m.GetProperty("Migration17AppliedToRealPaper").GetBoolean());
        Assert.Equal(20, m.GetProperty("RealPaperCurrentMigrationCount").GetInt32()); // PAPER-REAL-READINESS-DEPLOY-1 moved real Paper on to 20
        Assert.Equal(2, m.GetProperty("RealPaperCurrentState").GetProperty("AllExistingAccountsDigestVersion").GetInt32());
        Assert.True(m.GetProperty("RealPaperCurrentState").GetProperty("V2AccountDataExists").GetBoolean());
        Assert.False(m.GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
        Assert.True(m.GetProperty("NoReturn").GetProperty("NoReturnPointCrossed").GetBoolean());
        Assert.False(m.GetProperty("NoReturn").GetProperty("RollbackTo17Allowed").GetBoolean());
        Assert.False(m.GetProperty("NoReturn").GetProperty("RollbackTo16Allowed").GetBoolean());
        Assert.Equal("FORWARD_FIX", m.GetProperty("NoReturn").GetProperty("PreferredRecovery").GetString());
        Assert.Equal("RESTORE_PRE_NO_RETURN_BACKUP_REQUIRES_EXPLICIT_OWNER_APPROVAL", m.GetProperty("NoReturn").GetProperty("EmergencyHistoricalRecovery").GetString());
        Assert.False(m.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.False(m.GetProperty("RealPaperApplyAuthorized").GetBoolean());
        Assert.Equal("PaperHardening1BRollbackRefusedAfterV2Transition", m.GetProperty("Rollback").GetProperty("Code").GetString());
        Assert.Equal("none", m.GetProperty("Secrets").GetString());
        Assert.False(m.GetProperty("EconomicSafety").GetProperty("UpdatesExistingRows").GetBoolean());
        Assert.False(m.GetProperty("EconomicSafety").GetProperty("TransitionsAccounts").GetBoolean());

        foreach (var (file, digest) in new[]
        {
            (m.GetProperty("Migration").GetProperty("File"), m.GetProperty("Migration").GetProperty("FileSha256")),
            (m.GetProperty("Migration").GetProperty("DesignerFile"), m.GetProperty("Migration").GetProperty("DesignerFileSha256")),
            (m.GetProperty("ReviewedScripts").GetProperty("Up").GetProperty("Path"), m.GetProperty("ReviewedScripts").GetProperty("Up").GetProperty("Sha256")),
            (m.GetProperty("ReviewedScripts").GetProperty("Down").GetProperty("Path"), m.GetProperty("ReviewedScripts").GetProperty("Down").GetProperty("Sha256")),
            (m.GetProperty("RuntimePrivilegePolicy").GetProperty("Path"), m.GetProperty("RuntimePrivilegePolicy").GetProperty("Sha256")),
        })
        {
            Assert.Equal(digest.GetString(), Sha256(Normalised(file.GetString()!)));
        }

        var migrations = Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations"), "2*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();
        // PAPER-REAL-READINESS-DEPLOY-PLAN-1 appends migration 20.
        Assert.Equal(20, migrations.Count);
        Assert.Equal(PaperPersistenceMigration.Hardening1BId, migrations[17]);
        Assert.Equal(PaperPersistenceMigration.RealReadiness1Id, migrations[18]);
        Assert.Equal(PaperPersistenceMigration.ReferenceData1Id, migrations[^1]);
    }

    [Fact]
    public void The_reviewed_scripts_are_exactly_what_the_migration_generates()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=offline").Options, new NoWrites());
        var migrator = context.GetService<IMigrator>();

        Assert.Equal(Normalised(Up).TrimStart('﻿').Trim(),
            migrator.GenerateScript(PaperPersistenceMigration.HardeningId, PaperPersistenceMigration.Hardening1BId).Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
        Assert.Equal(Normalised(Down).TrimStart('﻿').Trim(),
            migrator.GenerateScript(PaperPersistenceMigration.Hardening1BId, PaperPersistenceMigration.HardeningId).Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
    }

    [Fact]
    public void Migration_eighteen_is_additive_and_refuses_its_own_rollback_after_v2_data()
    {
        var up = Normalised(Up).TrimStart('﻿');

        // Only additions to paper_accounts (columns, checks, NOT NULL relaxed on the @1 digests), two new tables, indexes and the
        // migration history row: nothing updates, deletes, truncates or drops, and no other existing table is altered.
        Assert.DoesNotMatch(@"(?im)^\s*(UPDATE|DELETE|TRUNCATE|DROP)\b", up);
        Assert.All(Regex.Matches(up, @"(?im)^\s*ALTER TABLE (?<t>\w+) (?<rest>.+)$").Select(x => x.Groups), g =>
        {
            Assert.Equal("paper_accounts", g["t"].Value);
            Assert.Matches(@"^(ADD \w+ |ADD CONSTRAINT ck_paper_accounts_\w+ CHECK|ALTER COLUMN (state_digest|audit_digest) DROP NOT NULL;)", g["rest"].Value);
        });
        Assert.Equal(["paper_account_snapshots", "paper_account_digest_transitions"], Regex.Matches(up, @"(?m)^CREATE TABLE (\w+)").Select(x => x.Groups[1].Value));
        Assert.Contains("ADD digest_version integer NOT NULL DEFAULT 1;", up, StringComparison.Ordinal);
        Assert.Contains("ADD last_snapshot_sequence bigint NOT NULL DEFAULT 0;", up, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(up, @"(?m)^INSERT INTO ""__EFMigrationsHistory"""));

        // The four bounded-read indexes, the anchor's snapshot key and the unique transition id - nothing else.
        Assert.Equal(
            ["ix_paper_orders_account_active", "ix_paper_orders_account_created", "ix_paper_orders_account_last_transition", "ix_paper_fills_account_filled",
                "ix_paper_account_digest_transitions_snapshot", "ux_paper_account_digest_transitions_transition_id"],
            Regex.Matches(up, @"(?m)^CREATE (?:UNIQUE )?INDEX (\w+)").Select(x => x.Groups[1].Value));
        Assert.DoesNotContain("security_id", up[up.IndexOf("CREATE INDEX", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.DoesNotMatch("(?i)strategy", up);
        Assert.DoesNotMatch("(?i)REFERENCES securities", up);

        // The downgrade refuses first while any @2 account, anchor or snapshot exists; afterwards it restores 17 exactly.
        var down = Normalised(Down);
        Assert.True(down.IndexOf("PaperHardening1BRollbackRefusedAfterV2Transition", StringComparison.Ordinal) < down.IndexOf("DROP TABLE", StringComparison.Ordinal));
        Assert.Contains("ALTER TABLE paper_accounts ALTER COLUMN state_digest SET NOT NULL;", down, StringComparison.Ordinal);
        Assert.DoesNotContain("SET DEFAULT", down, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?im)^\s*UPDATE\b", down);
    }

    [Fact]
    public void Policy_three_is_policy_two_plus_exactly_the_measured_v2_grants_and_never_the_v1_evidence_or_the_transition()
    {
        var p2 = Json(Policy2).GetProperty("Tables").EnumerateArray().ToDictionary(t => t.GetProperty("Table").GetString()!, t => t.Clone());
        var p3 = Json(Policy3).GetProperty("Tables").EnumerateArray().ToDictionary(t => t.GetProperty("Table").GetString()!, t => t.Clone());

        Assert.Equal(3, Json(Policy3).GetProperty("PolicyVersion").GetInt32());
        Assert.Equal(p2.Count + 2, p3.Count);

        foreach (var (table, grant) in p2.Where(t => t.Key != "paper_accounts"))
        {
            Assert.Equal(grant.GetProperty("Select").GetBoolean(), p3[table].GetProperty("Select").GetBoolean());
            Assert.Equal(grant.GetProperty("Insert").GetBoolean(), p3[table].GetProperty("Insert").GetBoolean());
            Assert.Equal(grant.GetProperty("UpdateColumns").EnumerateArray().Select(c => c.GetString()), p3[table].GetProperty("UpdateColumns").EnumerateArray().Select(c => c.GetString()));
        }

        Assert.True(p3["paper_account_snapshots"].GetProperty("Select").GetBoolean() && p3["paper_account_snapshots"].GetProperty("Insert").GetBoolean());
        Assert.Empty(p3["paper_account_snapshots"].GetProperty("UpdateColumns").EnumerateArray());
        Assert.True(p3["paper_account_digest_transitions"].GetProperty("Select").GetBoolean());
        Assert.False(p3["paper_account_digest_transitions"].GetProperty("Insert").GetBoolean());
        Assert.Empty(p3["paper_account_digest_transitions"].GetProperty("UpdateColumns").EnumerateArray());

        var header = p3["paper_accounts"].GetProperty("UpdateColumns").EnumerateArray().Select(c => c.GetString()!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["digest_v2_commitment", "history_head", "last_snapshot_sequence", "ledger_entry_count", "ledger_head", "reconciliation_required", "sequence", "state", "state_digest_v2"], header);
        Assert.DoesNotContain("digest_version", header);
        Assert.DoesNotContain("state_digest", header);
        Assert.DoesNotContain("audit_digest", header);
        Assert.Contains("paper_account_snapshots", Json(Policy3).GetProperty("AppendOnlyTables").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public void The_implementation_uses_the_approved_constants_and_separators()
    {
        var design = Json(Design);

        Assert.Equal(PaperSnapshotRows.Threshold, design.GetProperty("Snapshot").GetProperty("Threshold").GetInt64());
        Assert.Equal(500L, PaperSnapshotRows.Threshold);
        Assert.Equal(3, PaperSnapshotRows.RetainedNormalSnapshots);
        Assert.Equal(20_000L, EfPaperAccountStore.MaxV1RehydrationSequence);
        Assert.InRange(EfPaperAccountStore.MaxActiveTailRecords, 10 * PaperSnapshotRows.Threshold, 10 * PaperSnapshotRows.Threshold);
        Assert.Equal("paper-history-chain@2", PaperDigestV2.HistoryChainVersion);
        Assert.Equal("paper-account-state@2", PaperDigestV2.StateVersion);
        Assert.Equal(1, PaperDigestV2.SnapshotSchemaVersion);

        // Every approved separator, plus the record-hash domain the implementation adds so no record hash is a bare SHA-256.
        var approved = design.GetProperty("Digests").GetProperty("DomainSeparators").EnumerateArray().Select(s => s.GetString()!).ToList();
        Assert.Equal([.. approved, PaperDigestV2.RecordDomain], PaperDigestV2.Domains);
    }

    [Fact]
    public void The_implementation_declaration_records_the_safe_readiness_flags()
    {
        var d = Json("declarations/deployment/paper-hardening-1b-implementation.json");
        var flags = d.GetProperty("ReadinessFlags");

        Assert.Equal("IMPLEMENTED_REHEARSED_NOT_DEPLOYED", d.GetProperty("Status").GetString());
        Assert.Equal("bfdfe0ad763cc050cb7181fca86f79c5d28fee35", d.GetProperty("ParentCommit").GetString());
        Assert.Equal("NO", flags.GetProperty("Migration18AppliedToRealPaper").GetString());
        Assert.Equal("NO", flags.GetProperty("Migration18AppliedToProduction").GetString());
        Assert.Equal("NO", flags.GetProperty("ProductionWrite").GetString());
        Assert.Equal("15", flags.GetProperty("ProductionMigrationCount").GetString());
        Assert.Equal("16", flags.GetProperty("RealPaperMigrationCount").GetString());
        Assert.Equal("YES", flags.GetProperty("SyntheticOnly").GetString());
        Assert.Equal("NO", flags.GetProperty("RealSecurityPaperEnabled").GetString());
        Assert.Equal("NO", flags.GetProperty("LiveVenueEnabled").GetString());
        Assert.Equal("NO", flags.GetProperty("Gate6Changed").GetString());
        Assert.Equal("READ_ONLY_UNTIL_TRANSITION", flags.GetProperty("V1WritePolicyUnderV2Runtime").GetString());
        Assert.Equal("NO", flags.GetProperty("DashboardRequiresFullAggregateForOrdinaryRead").GetString());
        Assert.Equal(PaperSnapshotRows.Threshold.ToString(System.Globalization.CultureInfo.InvariantCulture), flags.GetProperty("SnapshotThreshold").GetString());
        Assert.Equal(EfPaperAccountStore.MaxActiveTailRecords.ToString(System.Globalization.CultureInfo.InvariantCulture), flags.GetProperty("ActiveReplayTailMaximum").GetString());
        Assert.Equal("DEFERRED_UNTIL_PAPER_REAL_READINESS", flags.GetProperty("PaperSecurityIdForeignKey").GetString());
        Assert.Equal("DEFERRED_IDENTITY_PREREQUISITE", flags.GetProperty("PerStrategyCapStatus").GetString());
        Assert.Equal("REQUIRES_REPLACEMENT_BEFORE_NEXT_NETWORK_STAGE", flags.GetProperty("ExternalHttpPersonalContactConfiguration").GetString());
        Assert.Equal("none", d.GetProperty("Secrets").GetString());
        Assert.DoesNotContain("Password=", Normalised("declarations/deployment/paper-hardening-1b-implementation.json"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_operator_transition_is_never_wired_into_the_runtime_or_the_dashboard()
    {
        var runtime = Normalised("src/AI.Investment.Application/Execution/ControlledPaperRuntime.cs");
        var di = Normalised("src/AI.Investment.Infrastructure/DependencyInjection.cs");

        foreach (var text in new[] { runtime, di })
        {
            Assert.DoesNotContain("PaperDigestTransitionOperator", text, StringComparison.Ordinal);
            Assert.DoesNotContain("PaperSnapshotMaintenance", text, StringComparison.Ordinal);
            Assert.DoesNotContain("PruneAsync", text, StringComparison.Ordinal);
        }

        var dashboard = Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Dashboard"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).Select(File.ReadAllText).ToList();
        Assert.DoesNotContain(dashboard, s => s.Contains("DbContext", StringComparison.Ordinal) || s.Contains("PaperDigestTransition", StringComparison.Ordinal));

        // The runtime refuses an @1 account and an unloadable @2 account before any decision.
        Assert.Contains("PaperRefusalCode.AccountRequiresDigestTransition", runtime, StringComparison.Ordinal);
        Assert.Contains("PaperRefusalCode.AccountHistoryUnavailable", runtime, StringComparison.Ordinal);
    }

    private sealed class NoWrites : AI.Investment.Application.Abstractions.IWriteAuthorization
    {
        public bool IsAuthorized => false;

        public Guid? AuthorizingDecisionId => null;

        public IDisposable Authorize(AI.Investment.Domain.Actions.PolicyDecision decision) => throw new NotSupportedException();
    }
}
