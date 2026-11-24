using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-CLOSE: the tracked current state agrees with the executed readiness deploy (real Paper at 20,
/// migrations 19 and 20 deployed to real Paper only, the Security Master reference imported 55 / 55, rollback of 19 and 20
/// refused, Production at 15, instrument class unresolved, Shari'ah pending, real-security Paper and Live off); the rollout
/// script cannot re-apply, re-import or roll back against the completed state; and the protected backups cannot be pruned.
/// </summary>
public sealed partial class PaperReadinessDeployCloseRuleTests
{
    private const string Script = "scripts/rollout-paper-environment.ps1";
    private const string DeployCommit = "d6879891ff89e781f86573feccdd222bb85bad70";

    // The disposable rehearsals, and the hardening rollbacks that refuse against the completed state (173) before their script.
    private static readonly string[] StepsThatMayReferenceDownScripts =
        ["RehearseReadinessDeploy", "RehearseCompletedState", "Rehearse19", "Rehearse17", "Rehearse18", "SoakHardening", "SoakHardening18", "HardeningRollback17", "HardeningRollback18"];

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root(), relative));

    private static JsonElement Json(string relative)
    {
        using var document = JsonDocument.Parse(Read(relative).TrimStart('﻿'));

        return document.RootElement.Clone();
    }

    private static string Body(string script, string step) =>
        StepBlock().Matches(script).Single(m => m.Groups["s"].Value == step).Groups["body"].Value;

    [Fact]
    public void Migrations_nineteen_and_twenty_are_deployed_to_real_paper_only_and_authorise_nothing_further()
    {
        foreach (var (path, applied, production) in new[]
        {
            ("declarations/deployment/paper-real-readiness-1-manifest.json", "Migration19AppliedToRealPaper", "Migration19AppliedToProduction"),
            ("declarations/deployment/paper-reference-data-1-manifest.json", "Migration20AppliedToRealPaper", "Migration20AppliedToProduction"),
        })
        {
            var m = Json(path);
            Assert.Equal("DEPLOYED_REAL_PAPER", m.GetProperty("Classification").GetString());
            Assert.True(m.GetProperty(applied).GetBoolean());
            Assert.False(m.GetProperty(production).GetBoolean());
            Assert.False(m.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(m.GetProperty("RealPaperApplyAuthorized").GetBoolean());
            Assert.Equal(20, m.GetProperty("RealPaperCurrentMigrationCount").GetInt32());
            Assert.Equal(15, m.GetProperty("ExpectedProduction").GetInt32());
            Assert.Equal("PAPER-REAL-READINESS-DEPLOY-1", m.GetProperty("RealPaperDeployment").GetProperty("Stage").GetString());
            Assert.Equal(DeployCommit, m.GetProperty("RealPaperDeployment").GetProperty("Commit").GetString());
            Assert.Equal("declarations/deployment/paper-real-readiness-deploy-1.json", m.GetProperty("RealPaperDeployment").GetProperty("Evidence").GetString());
            Assert.True(m.GetProperty("RealPaperDeployment").GetProperty("RegeneratedEqualsReviewed").GetBoolean());
            Assert.False(m.GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
            Assert.True(m.GetProperty("NoReturn").GetProperty("NoReturnPointCrossed").GetBoolean());
            Assert.Equal("FORWARD_FIX", m.GetProperty("NoReturn").GetProperty("PreferredRecovery").GetString());
            Assert.Equal("REQUIRES_EXPLICIT_OWNER_APPROVAL", m.GetProperty("NoReturn").GetProperty("HistoricalRestore").GetString());
            Assert.StartsWith("STILL BLOCKED", m.GetProperty("RealSecurityExecution").GetString(), StringComparison.Ordinal);
            Assert.Equal("none", m.GetProperty("Secrets").GetString());
        }

        // The ids and the reviewed digests the deploy used are the ones still declared (the per-manifest tests re-hash the files).
        Assert.Equal("62f76f645a6db3cc1e13a28f9115759c4246b1a662aea1474773c9b1149f526d",
            Json("declarations/deployment/paper-real-readiness-1-manifest.json").GetProperty("ReviewedScripts").GetProperty("Up").GetProperty("Sha256").GetString());
        Assert.Equal("510e6cd533cf849742976a603c7b6c232ae60b0060483a644e50870805036ce8",
            Json("declarations/deployment/paper-reference-data-1-manifest.json").GetProperty("ReviewedScripts").GetProperty("Up").GetProperty("Sha256").GetString());
    }

    [Fact]
    public void The_current_state_is_twenty_with_the_reference_imported_and_execution_still_blocked()
    {
        var root = Json("declarations/deployment/paper-rollout-1.json");
        var current = root.GetProperty("CurrentState");

        Assert.Equal("ControlledPaperEnvironment", current.GetProperty("EnvironmentClass").GetString());
        Assert.Equal((20, 20, 15), (current.GetProperty("MigrationCount").GetInt32(), current.GetProperty("RealPaperMigrationCount").GetInt32(), current.GetProperty("ProductionMigrationCount").GetInt32()));
        Assert.Equal(2, current.GetProperty("PaperDigestVersion").GetInt32());
        Assert.Equal("Healthy", current.GetProperty("RiskProjection").GetString());
        Assert.Equal("ACTIVE", current.GetProperty("DatabasePaperMarkerGuard").GetString());
        Assert.Equal("reconciliation-persistence@2", current.GetProperty("ReconciliationPersistenceVersion").GetString());
        Assert.Equal("ACTIVE", current.GetProperty("SnapshotArchitecture").GetString());
        Assert.Equal("ACTIVE", current.GetProperty("SecurityIdentityRegistry").GetString());
        Assert.Equal("ACTIVE", current.GetProperty("StrategyInfrastructure").GetString());
        Assert.Equal((55, 3), (current.GetProperty("SecurityMasterReferenceCount").GetInt32(), current.GetProperty("SyntheticInstrumentCount").GetInt32()));
        Assert.False(current.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(current.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.Equal("PENDING", current.GetProperty("QualifiedExternalShariahApproval").GetString());
        Assert.True(current.GetProperty("SyntheticOnly").GetBoolean());

        var reference = current.GetProperty("ReferenceData");
        Assert.True(reference.GetProperty("ProductionIsReadOnlySecurityMasterSource").GetBoolean());
        Assert.True(reference.GetProperty("PaperHasLocalSecurityMasterReference").GetBoolean());
        Assert.False(reference.GetProperty("CrossDatabaseRuntimeDependency").GetBoolean());
        Assert.Equal((55, 94), (reference.GetProperty("SecurityMasterLastImportedCount").GetInt32(), reference.GetProperty("ProductionIdentifierCountAtExport").GetInt32()));
        Assert.Equal("UNKNOWN / NOT_EVALUABLE", reference.GetProperty("InstrumentClassStatus").GetString());
        Assert.Equal("0/55 authoritative classes", reference.GetProperty("InstrumentClassCoverage").GetString());
        Assert.False(reference.GetProperty("InstrumentClassSourceResolved").GetBoolean());

        // No rollback anywhere in the current state, of the hardening migrations or of the readiness ones.
        foreach (var flag in new[] { "Migration19RollbackAllowed", "Migration20RollbackAllowed", "Migration19RollbackAllowedAfterImport", "Migration20RollbackAllowedAfterImport", "Migration18RollbackAllowed", "RollbackTo17Allowed", "RollbackTo16Allowed" })
        {
            Assert.False(current.GetProperty(flag).GetBoolean(), flag);
        }

        Assert.True(current.GetProperty("ReadinessNoReturnPointCrossed").GetBoolean());
        Assert.Equal("FORWARD_FIX", current.GetProperty("PreferredRecovery").GetString());
        Assert.Equal("REQUIRES_EXPLICIT_OWNER_APPROVAL", current.GetProperty("HistoricalRestore").GetString());
        Assert.Equal("declarations/deployment/paper-real-readiness-deploy-1.json", current.GetProperty("Evidence").GetString());

        // The top-level switches still say nothing is enabled beyond synthetic paper.
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.False(root.GetProperty("Production").GetBoolean());
    }

    [Fact]
    public void The_current_state_agrees_with_the_execution_evidence()
    {
        var execution = Json("declarations/deployment/paper-real-readiness-deploy-1.json");
        var current = Json("declarations/deployment/paper-rollout-1.json").GetProperty("CurrentState");
        var m20 = Json("declarations/deployment/paper-reference-data-1-manifest.json");

        Assert.Equal("EXECUTED_GREEN", execution.GetProperty("Status").GetString());
        Assert.Equal(DeployCommit, execution.GetProperty("DeployCommit").GetString());
        Assert.Equal((18, 20), (execution.GetProperty("Before").GetProperty("Migrations").GetInt32(), execution.GetProperty("After").GetProperty("Migrations").GetInt32()));
        Assert.Equal(current.GetProperty("SchemaFingerprint").GetString(), execution.GetProperty("After").GetProperty("Schema").GetString());
        Assert.Equal(current.GetProperty("LastMigrationId").GetString(), execution.GetProperty("After").GetProperty("LastMigration").GetString());
        Assert.True(execution.GetProperty("After").GetProperty("AccountDigestsUnchanged").GetBoolean());
        Assert.Equal(("Imported", 55, 55), (execution.GetProperty("Import").GetProperty("Outcome").GetString(), execution.GetProperty("Import").GetProperty("Securities").GetInt32(), execution.GetProperty("Import").GetProperty("SecurityMasterRegistrations").GetInt32()));
        Assert.Equal((55, 0), (execution.GetProperty("Verification").GetProperty("Wall").GetProperty("Checked").GetInt32(), execution.GetProperty("Verification").GetProperty("Wall").GetProperty("Executable").GetInt32()));
        Assert.Equal((3, 55), (execution.GetProperty("Verification").GetProperty("Registry").GetProperty("Synthetic").GetInt32(), execution.GetProperty("Verification").GetProperty("Registry").GetProperty("SecurityMaster").GetInt32()));
        Assert.Equal(execution.GetProperty("ReferenceSnapshot").GetProperty("ContentDigest").GetString(), current.GetProperty("ReferenceData").GetProperty("LastImportedSnapshotContentDigest").GetString());
        Assert.Equal(execution.GetProperty("ReferenceSnapshot").GetProperty("ContentDigest").GetString(), m20.GetProperty("SecurityMasterReference").GetProperty("SnapshotContentDigest").GetString());
        Assert.Equal(execution.GetProperty("Backups")[0].GetProperty("Sha256").GetString(), current.GetProperty("PreReadinessBackup").GetProperty("Sha256").GetString());
        Assert.Equal(execution.GetProperty("Backups")[1].GetProperty("Sha256").GetString(), current.GetProperty("PostReadinessBackup").GetProperty("Sha256").GetString());
        Assert.Equal("NO", execution.GetProperty("ReadinessFlags").GetProperty("ProductionWrite").GetString());
        Assert.Equal("NO", execution.GetProperty("ReadinessFlags").GetProperty("RealSecurityPaperEnabled").GetString());
        Assert.Equal("PENDING", execution.GetProperty("ReadinessFlags").GetProperty("QualifiedExternalShariahApproval").GetString());
    }

    [Fact]
    public void The_rollout_script_cannot_reapply_reimport_or_roll_back_the_completed_readiness_state()
    {
        var script = Read(Script);

        Assert.Contains("function Get-ReadinessCompletion([string] $Name)", script, StringComparison.Ordinal);

        // A database at 19 or 20 is still a completed hardening rollout, so the older guards keep holding.
        Assert.Contains("($c.Migrations -eq 19 -and $c.LastMigration -eq $Migration19) -or ($c.Migrations -eq 20 -and $c.LastMigration -eq $Migration20)", script, StringComparison.Ordinal);
        Assert.Contains("if ($done.Migrations -ge 18 -and (Sql $migrator", Body(script, "HardeningTransition"), StringComparison.Ordinal);

        // The readiness applies report ALREADY APPLIED before any quiesce, regeneration or SQL.
        foreach (var step in new[] { "ReadinessApply19", "ReadinessApply20" })
        {
            var body = Body(script, step);
            var already = body.IndexOf("ALREADY APPLIED  (completed readiness deploy)", StringComparison.Ordinal);
            Assert.True(already > 0, step);
            Assert.True(already < body.IndexOf("Assert-WriterQuiesced", StringComparison.Ordinal), step);
            Assert.True(already < body.IndexOf("Invoke-ReviewedApply", StringComparison.Ordinal), step);
            Assert.Contains("applies nothing; PAPER-REAL-READINESS-DEPLOY-1 is closed\"; exit 0 }", body, StringComparison.Ordinal);
        }

        // The same snapshot again is NoChange, decided read only before any quiesce or operator connection.
        var import = Body(script, "ReadinessImportReference");
        var held = import.IndexOf("ALREADY IMPORTED", StringComparison.Ordinal);
        Assert.True(held > 0);
        Assert.True(held < import.IndexOf("Assert-WriterQuiesced", StringComparison.Ordinal));
        Assert.True(held < import.IndexOf("Invoke-ReadinessDeploy", StringComparison.Ordinal));
        Assert.Contains("\"select count(*) from paper_reference_snapshots where snapshot_digest = '$offered'\" -ReadOnly", import, StringComparison.Ordinal);
        Assert.Contains("if ($offered -notmatch '^[0-9a-f]{64}$')", import, StringComparison.Ordinal);

        // No step applies a 19 or 20 down script to the target: only the disposable rehearsals reference them.
        foreach (Match step in StepBlock().Matches(script))
        {
            if (step.Groups["body"].Value.Contains("ReviewedScripts.Down", StringComparison.Ordinal))
            {
                Assert.Contains(step.Groups["s"].Value, StepsThatMayReferenceDownScripts);
            }
        }

        // The importer still refuses only real Paper without the token, and the readiness token still gates the mutating steps.
        Assert.Contains("$ReadinessMutatingSteps = @('ReadinessApply19', 'ReadinessApply20', 'ReadinessImportReference')", script, StringComparison.Ordinal);

        // The disposable proof of all of the above exists and refuses a target that is not a completed migration-20 backup.
        var rehearse = Body(script, "RehearseCompletedState");
        Assert.StartsWith("Assert-PaperRolloutTarget", rehearse.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("$a = New-DisposableFrom $File", rehearse, StringComparison.Ordinal);
        Assert.Contains("if (-not $ready.Completed) {", rehearse, StringComparison.Ordinal);
        Assert.Contains("finally { if ($a) { Drop-Disposable $a } }", rehearse, StringComparison.Ordinal);
    }

    [Fact]
    public void Protected_recovery_backups_are_declared_and_retention_cannot_remove_them()
    {
        var protection = Json("declarations/deployment/paper-backup-protection-1.json");
        var protectedFiles = protection.GetProperty("Protected").EnumerateArray().ToList();
        var anchors = protectedFiles.Select(p => p.GetProperty("Anchor").GetString()).ToList();

        Assert.Equal(["PRE_HARDENING", "PRE_NO_RETURN_V1_TO_V2", "POST_V2_TRANSITION", "PRE_MIGRATION_19_READINESS", "POST_MIGRATION_20_READINESS"], anchors);
        Assert.Contains(protectedFiles, p => p.GetProperty("File").GetString() == "ai_investment_paper-20261123T184213Z-fd69502-prenoreturn.dump"
            && p.GetProperty("Sha256").GetString() == "bab28615f4954e90e2f1973d9ba72ea365dc387e9d7009b4a4ac67ec6bb36cf1");
        Assert.Contains(protectedFiles, p => p.GetProperty("File").GetString() == "ai_investment_paper-20261124T115222Z-bcfde05-prereadiness.dump"
            && p.GetProperty("Sha256").GetString() == "d09e5a2941503e4cd85c8f2845a1e7eb509adf791f3b9e81e59f8699df410704");

        // Protected and ordinary are disjoint and together the 12 inventoried backups.
        var ordinary = protection.GetProperty("Ordinary").EnumerateArray().Select(o => o.GetProperty("File").GetString()).ToList();
        var all = protectedFiles.Select(p => p.GetProperty("File").GetString()).Concat(ordinary).ToList();
        Assert.Equal(12, all.Count);
        Assert.Equal(12, all.Distinct(StringComparer.Ordinal).Count());
        Assert.True(protection.GetProperty("Policy").GetProperty("ProtectedNeverPrunedAutomatically").GetBoolean());
        Assert.True(protection.GetProperty("Policy").GetProperty("NeverDeleteSoleBackupOfANoReturnBoundary").GetBoolean());
        Assert.False(protection.GetProperty("Decision").GetProperty("RetentionExecuted").GetBoolean());

        // -Step Retention reads the declaration, refuses without it, and filters protected names before (and at) Remove-Item.
        var script = Read(Script);
        Assert.Contains("$backupProtectionPath = Join-Path $repo 'declarations/deployment/paper-backup-protection-1.json'", script, StringComparison.Ordinal);
        var retention = Body(script, "Retention");
        Assert.Contains("if ($protected.Count -eq 0) {", retention, StringComparison.Ordinal);
        Assert.Contains("exit 179 }", retention, StringComparison.Ordinal);
        var filter = retention.IndexOf("-and $_.Name -notin $protected })", StringComparison.Ordinal);
        Assert.True(filter > 0);
        Assert.True(filter < retention.IndexOf("Remove-Item", StringComparison.Ordinal));
        Assert.Contains("-and $d.Name -notin $protected) { Remove-Item", retention, StringComparison.Ordinal);
        Assert.DoesNotContain("Sql ", retention, StringComparison.Ordinal);
        Assert.DoesNotContain("Invoke-Pg", retention, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"(?ms)^    '(?<s>[A-Za-z0-9]+)' \{(?<body>.*?)^    \}")]
    private static partial Regex StepBlock();
}
