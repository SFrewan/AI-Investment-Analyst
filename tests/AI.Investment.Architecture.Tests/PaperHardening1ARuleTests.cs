using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-HARDENING-1A: migration 17 is created, reviewed and not deployed; it is additive and its guard is role-scoped; the
/// runtime persists account and risk as one unit; the snapshot / @2 redesign did not leak in; and the declarations pin it all.
/// </summary>
public sealed partial class PaperHardening1ARuleTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    /// <summary>As the rollout script reads a reviewed file: its bytes as UTF-8 (a BOM kept), CRLF as LF.</summary>
    private static string Normalised(string relative) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Root(), relative))).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static JsonElement Json(string relative)
    {
        using var document = JsonDocument.Parse(Normalised(relative).TrimStart('\uFEFF'));

        return document.RootElement.Clone();
    }

    [Fact]
    public void The_manifest_pins_migration_seventeen_as_deployed_to_real_paper_only_with_reviewed_digests()
    {
        var m = Json("declarations/deployment/paper-hardening-1a-manifest.json");

        // PAPER-HARDENING-ROLLOUT-CLOSE: deployed to ai_investment_paper by PAPER-HARDENING-ROLLOUT-1; never to Production.
        Assert.Equal("DEPLOYED_REAL_PAPER", m.GetProperty("Classification").GetString());
        Assert.Equal(PaperPersistenceMigration.HardeningId, m.GetProperty("Migration").GetProperty("MigrationId").GetString());
        Assert.Equal(PaperPersistenceMigration.Id, m.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString());
        Assert.Equal((15, 16, 20), (m.GetProperty("ExpectedProduction").GetInt32(), m.GetProperty("ExpectedRealPaperBefore").GetInt32(), m.GetProperty("RealPaperCurrentMigrationCount").GetInt32()));
        Assert.True(m.GetProperty("Migration17AppliedToDisposable").GetBoolean());
        Assert.True(m.GetProperty("Migration17AppliedToRealPaper").GetBoolean());
        Assert.Equal("5a5e76a30af84d4f09054209f8006b23173d76b0", m.GetProperty("RealPaperDeployment").GetProperty("Commit").GetString());
        Assert.Equal("declarations/deployment/paper-hardening-rollout-1.json", m.GetProperty("RealPaperDeployment").GetProperty("Evidence").GetString());
        Assert.False(m.GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
        Assert.False(m.GetProperty("Migration17AppliedToProduction").GetBoolean());
        Assert.False(m.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.False(m.GetProperty("RealPaperApplyAuthorized").GetBoolean());
        Assert.All(m.GetProperty("EconomicSafety").EnumerateObject(), p => Assert.False(p.Value.GetBoolean(), p.Name));
        Assert.Equal("none", m.GetProperty("Secrets").GetString());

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

        // Migration 17 is the seventeenth migration. PAPER-HARDENING-1B added exactly one after it (migration 18, its own
        // manifest); nothing else follows 17.
        var migrations = Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations"), "2*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();
        // PAPER-REAL-READINESS-DEPLOY-PLAN-1 appends migration 20.
        Assert.Equal(20, migrations.Count);
        Assert.Equal(PaperPersistenceMigration.HardeningId, migrations[16]);
        Assert.Equal(PaperPersistenceMigration.Hardening1BId, migrations[17]);
        Assert.Equal(PaperPersistenceMigration.RealReadiness1Id, migrations[18]);
        Assert.Equal(PaperPersistenceMigration.ReferenceData1Id, migrations[^1]);
    }

    [Fact]
    public void The_reviewed_scripts_are_exactly_what_the_migration_generates()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=offline").Options, new NoWrites());
        var migrator = context.GetService<IMigrator>();

        Assert.Equal(Normalised("declarations/deployment/paper-hardening-1a-migration-16-to-17.sql").TrimStart('\uFEFF').Trim(),
            migrator.GenerateScript(PaperPersistenceMigration.Id, PaperPersistenceMigration.HardeningId).Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
        Assert.Equal(Normalised("declarations/deployment/paper-hardening-1a-migration-17-to-16.sql").TrimStart('\uFEFF').Trim(),
            migrator.GenerateScript(PaperPersistenceMigration.HardeningId, PaperPersistenceMigration.Id).Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
    }

    [Fact]
    public void Migration_seventeen_is_additive_and_its_guard_is_role_scoped_and_not_disableable_by_the_runtime()
    {
        var up = Normalised("declarations/deployment/paper-hardening-1a-migration-16-to-17.sql").TrimStart('\uFEFF');
        var statements = StatementStart().Matches(up).Select(s => s.Groups["s"].Value).ToList();

        // Only creations, plus the migration history row: nothing updates, deletes, truncates, alters or drops existing data.
        Assert.Equal(["START TRANSACTION", "CREATE TABLE paper_reconciliations", "CREATE FUNCTION paper_ledger_marker_guard", "CREATE FUNCTION paper_position_marker_guard",
            "CREATE TRIGGER trg_ledger_entries_paper_marker_guard", "CREATE TRIGGER trg_position_events_paper_marker_guard", "INSERT INTO \"__EFMigrationsHistory\"", "COMMIT"], statements);
        Assert.DoesNotMatch(@"(?im)^\s*(UPDATE|DELETE|TRUNCATE|ALTER|DROP)\b", up);

        // Role identity from PostgreSQL itself, both guarded tables, every row, INSERT and UPDATE; invoker rights only.
        Assert.Equal(2, Regex.Matches(up, @"IF session_user = 'paper_runtime' OR current_user = 'paper_runtime' THEN").Count);
        Assert.Contains("BEFORE INSERT OR UPDATE ON ledger_entries\n    FOR EACH ROW", up, StringComparison.Ordinal);
        Assert.Contains("BEFORE INSERT OR UPDATE ON position_events\n    FOR EACH ROW", up, StringComparison.Ordinal);
        Assert.Contains("NEW.paper_account_id IS NULL OR NEW.paper_ordinal IS NULL", up, StringComparison.Ordinal);
        Assert.Contains("NEW.paper_account_id IS NULL OR NEW.security_id IS NULL OR NEW.sequence IS NULL", up, StringComparison.Ordinal);
        Assert.DoesNotContain("SECURITY DEFINER", up, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, Regex.Matches(up, "ERRCODE = 'check_violation', CONSTRAINT = 'paper_marker_guard'").Count);

        // The downgrade refuses first while any V2 evidence exists.
        var down = Normalised("declarations/deployment/paper-hardening-1a-migration-17-to-16.sql");
        Assert.True(down.IndexOf("PaperHardening1ARollbackRefused", StringComparison.Ordinal) < down.IndexOf("DROP TABLE paper_reconciliations", StringComparison.Ordinal));

        // Policy 2 is policy 1 plus exactly SELECT and INSERT on the new table; no TRIGGER, UPDATE or function privilege.
        var policy1 = Json("declarations/deployment/paper-rollout-1-runtime-privileges.json").GetProperty("Tables").EnumerateArray().Select(t => t.GetRawText()).ToList();
        var policy2 = Json("declarations/deployment/paper-hardening-1a-runtime-privileges.json").GetProperty("Tables").EnumerateArray().ToList();
        var added = policy2.Where(t => t.GetProperty("Table").GetString() == "paper_reconciliations").ToList();

        Assert.Equal(policy1.Count + 1, policy2.Count);
        Assert.True(Assert.Single(added).GetProperty("Select").GetBoolean() && added[0].GetProperty("Insert").GetBoolean() && added[0].GetProperty("UpdateColumns").GetArrayLength() == 0);
        Assert.Equal(policy1.Select(t => JsonDocument.Parse(t).RootElement.GetProperty("Table").GetString()).Order(StringComparer.Ordinal),
            policy2.Where(t => t.GetProperty("Table").GetString() != "paper_reconciliations").Select(t => t.GetProperty("Table").GetString()).Order(StringComparer.Ordinal));
        Assert.All(policy2.Where(t => t.GetProperty("Table").GetString() != "paper_reconciliations"), t =>
            Assert.Contains(policy1, p => JsonDocument.Parse(p).RootElement.GetProperty("Table").GetString() == t.GetProperty("Table").GetString()
                && JsonDocument.Parse(p).RootElement.GetProperty("Select").GetBoolean() == t.GetProperty("Select").GetBoolean()
                && JsonDocument.Parse(p).RootElement.GetProperty("Insert").GetBoolean() == t.GetProperty("Insert").GetBoolean()
                && JsonDocument.Parse(p).RootElement.GetProperty("UpdateColumns").GetRawText() == t.GetProperty("UpdateColumns").GetRawText()));
    }

    [Fact]
    public void The_runtime_persists_account_and_risk_as_one_unit()
    {
        var runtime = Normalised("src/AI.Investment.Application/Execution/ControlledPaperRuntime.cs");

        Assert.DoesNotContain("IRiskAssessmentStore", runtime, StringComparison.Ordinal);
        Assert.DoesNotContain("AppendAsync", runtime, StringComparison.Ordinal);
        Assert.Contains("_store.SaveAsync(account, risk is null ? null : new RecordedRiskAssessment(risk, null), cancellationToken)", runtime, StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(ControlledPaperRuntime).GetConstructors().Single().GetParameters(), p => p.ParameterType.Name == "IRiskAssessmentStore");

        var store = Normalised("src/AI.Investment.Infrastructure/Persistence/Paper/EfPaperAccountStore.cs");
        var save = store[store.IndexOf("RecordedRiskAssessment? risk, CancellationToken", StringComparison.Ordinal)..store.IndexOf("public async Task<PaperAccount?> LoadAsync", StringComparison.Ordinal)];

        // One SaveChangesAsync for everything the unit stages, the risk rows included.
        Assert.Single(Regex.Matches(save, @"SaveChangesAsync"));
        Assert.True(save.IndexOf("RiskAssessmentStaging.Stage(_db, risk)", StringComparison.Ordinal) < save.IndexOf("SaveChangesAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void The_snapshot_and_digest_v2_redesign_did_not_leak_into_this_stage()
    {
        var decisions = Json("declarations/deployment/paper-hardening-1a-decisions.json").GetProperty("Decisions").EnumerateArray()
            .ToDictionary(d => d.GetProperty("Id").GetString()!, d => d.GetProperty("Value").GetString());

        Assert.Equal("NO", decisions["DigestV2Implemented"]);
        Assert.Equal("NO", decisions["SnapshotArchitectureImplemented"]);
        Assert.Equal("YES", decisions["Migration18ReservedForHardening1B"]);
        Assert.Equal("DEFERRED_UNTIL_PAPER_REAL_READINESS", decisions["PaperSecurityIdForeignKey"]);
        Assert.Equal("DEFERRED_IDENTITY_PREREQUISITE", decisions["PerStrategyCapStatus"]);
        Assert.Equal("REQUIRES_REPLACEMENT_BEFORE_NEXT_NETWORK_STAGE", decisions["ExternalHttpPersonalContactConfiguration"]);
        Assert.Equal("reconciliation-persistence@2", decisions["ReconciliationPersistenceVersion"]);
        // PAPER-HARDENING-1B since implemented @2 and snapshots - in migration 18 and its own files, not in 1A's migration 17.
        // The @1 full path keeps its 20,000 guard until an account transitions.
        Assert.Equal(20_000L, EfPaperAccountStore.MaxV1RehydrationSequence);

        var migration17 = File.ReadAllText(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations", PaperPersistenceMigration.HardeningId + ".cs"));
        Assert.DoesNotMatch(SnapshotTable(), migration17);
        Assert.DoesNotContain("paper-account-state@2", migration17, StringComparison.Ordinal);

        var sources = Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).Select(File.ReadAllText).ToList();
        Assert.Contains(sources, s => s.Contains("\"paper-account-state@1\"", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"(?m)^(?<s>START TRANSACTION|COMMIT|CREATE TABLE \w+|CREATE FUNCTION \w+|CREATE TRIGGER \w+|INSERT INTO ""__EFMigrationsHistory""|UPDATE\b.*|DELETE\b.*|ALTER\b.*|DROP\b.*|TRUNCATE\b.*)")]
    private static partial Regex StatementStart();

    [GeneratedRegex(@"paper_account_snapshots|paper_account_checkpoints")]
    private static partial Regex SnapshotTable();

    private sealed class NoWrites : AI.Investment.Application.Abstractions.IWriteAuthorization
    {
        public bool IsAuthorized => false;

        public Guid? AuthorizingDecisionId => null;

        public IDisposable Authorize(AI.Investment.Domain.Actions.PolicyDecision decision) => throw new NotSupportedException();
    }
}
