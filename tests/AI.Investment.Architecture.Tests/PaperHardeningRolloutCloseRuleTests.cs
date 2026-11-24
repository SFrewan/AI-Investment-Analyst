using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-HARDENING-ROLLOUT-CLOSE: the tracked current state agrees with the executed rollout (real Paper at 18, every
/// account @2, policy 3, the no-return point crossed, rollback refused, Production at 15, real-security Paper and Live off),
/// and the rollout script cannot apply, transition or roll back again against the completed state.
/// </summary>
public sealed partial class PaperHardeningRolloutCloseRuleTests
{
    private const string Script = "scripts/rollout-paper-environment.ps1";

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
    public void The_environment_declaration_records_the_current_post_rollout_state()
    {
        var root = Json("declarations/deployment/paper-rollout-1.json");
        var current = root.GetProperty("CurrentState");

        Assert.Equal("ControlledPaperEnvironment", current.GetProperty("EnvironmentClass").GetString());
        Assert.Equal("ai_investment_paper", current.GetProperty("Database").GetString());
        // PAPER-REAL-READINESS-DEPLOY-CLOSE: the current state moved on to 20 (PAPER-REAL-READINESS-DEPLOY-1); the @2 fields are unchanged.
        Assert.Equal(20, current.GetProperty("MigrationCount").GetInt32());
        Assert.Equal("20261124045601_PaperReferenceData1", current.GetProperty("LastMigrationId").GetString());
        Assert.Equal(2, current.GetProperty("DigestVersion").GetInt32());
        Assert.True(current.GetProperty("AllExistingAccountsTransitioned").GetBoolean());
        Assert.Equal(5, current.GetProperty("RuntimeGrantPolicy").GetInt32());
        Assert.Equal("cc02909cde766d5bd2dc0adb54c955b2c2ddaa59", current.GetProperty("RuntimeBuildFamily").GetString());
        Assert.True(current.GetProperty("SyntheticOnly").GetBoolean());
        Assert.False(current.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(current.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.Equal("ACTIVE", current.GetProperty("DatabasePaperMarkerGuard").GetString());
        Assert.True(current.GetProperty("RiskPersistenceAtomic").GetBoolean());
        Assert.Equal("Healthy", current.GetProperty("RiskProjectionConsistency").GetString());
        Assert.Equal("reconciliation-persistence@2", current.GetProperty("ReconciliationPersistenceVersion").GetString());
        Assert.Equal("ACTIVE", current.GetProperty("SnapshotArchitecture").GetString());
        Assert.Equal(15, current.GetProperty("ProductionMigrationCount").GetInt32());

        // The identity the target guard reads is unchanged, and the top-level switches still say nothing is enabled beyond synthetic paper.
        Assert.Equal((5433, "postgresql-x64-16-paper", "7703897153962947100"), (root.GetProperty("Port").GetInt32(), root.GetProperty("Service").GetString(), root.GetProperty("ClusterSystemIdentifier").GetString()));
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.False(root.GetProperty("Production").GetBoolean());
    }

    [Fact]
    public void The_no_return_state_is_recorded_without_weakening()
    {
        foreach (var state in new[] { Json("declarations/deployment/paper-rollout-1.json").GetProperty("CurrentState"), Json("declarations/deployment/paper-hardening-1b-manifest.json").GetProperty("NoReturn") })
        {
            Assert.True(state.GetProperty("NoReturnPointCrossed").GetBoolean());
            Assert.False(state.GetProperty("RollbackTo17Allowed").GetBoolean());
            Assert.False(state.GetProperty("RollbackTo16Allowed").GetBoolean());
            Assert.Equal("FORWARD_FIX", state.GetProperty("PreferredRecovery").GetString());
            Assert.Equal("RESTORE_PRE_NO_RETURN_BACKUP_REQUIRES_EXPLICIT_OWNER_APPROVAL", state.GetProperty("EmergencyHistoricalRecovery").GetString());
        }

        Assert.False(Json("declarations/deployment/paper-rollout-1.json").GetProperty("CurrentState").GetProperty("Migration18RollbackAllowed").GetBoolean());
        Assert.False(Json("declarations/deployment/paper-hardening-1b-manifest.json").GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
        Assert.False(Json("declarations/deployment/paper-hardening-1a-manifest.json").GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
    }

    [Fact]
    public void Current_state_agrees_with_the_execution_evidence_and_authorises_nothing_further()
    {
        var execution = Json("declarations/deployment/paper-hardening-rollout-1.json");
        var current = Json("declarations/deployment/paper-rollout-1.json").GetProperty("CurrentState");

        Assert.Equal("EXECUTED_GREEN", execution.GetProperty("Status").GetString());
        Assert.True(execution.GetProperty("NoReturnPointCrossed").GetBoolean());
        Assert.Equal(18, execution.GetProperty("After").GetProperty("Migrations").GetInt32());
        // The current schema is the one PAPER-REAL-READINESS-DEPLOY-1 left; the hardening execution stays the record of 18.
        Assert.Equal(current.GetProperty("SchemaFingerprint").GetString(), Json("declarations/deployment/paper-real-readiness-deploy-1.json").GetProperty("After").GetProperty("Schema").GetString());
        Assert.Equal(
            current.GetProperty("Accounts").EnumerateArray().Select(a => a.GetString()),
            execution.GetProperty("Transitions").EnumerateArray().Select(t => t.GetProperty("AccountId").GetString()));
        Assert.All(execution.GetProperty("Transitions").EnumerateArray(), t => Assert.Equal("Transitioned", t.GetProperty("Outcome").GetString()));
        Assert.Equal(execution.GetProperty("Backups")[2].GetProperty("Sha256").GetString(), current.GetProperty("PreNoReturnBackup").GetProperty("Sha256").GetString());
        Assert.Equal("NO", execution.GetProperty("ReadinessFlags").GetProperty("ProductionWrite").GetString());

        foreach (var manifest in new[] { "declarations/deployment/paper-hardening-1a-manifest.json", "declarations/deployment/paper-hardening-1b-manifest.json" })
        {
            var m = Json(manifest);
            Assert.False(m.GetProperty("ProductionApplyAuthorized").GetBoolean());
            Assert.False(m.GetProperty("RealPaperApplyAuthorized").GetBoolean());
            Assert.Equal("5a5e76a30af84d4f09054209f8006b23173d76b0", m.GetProperty("RealPaperDeployment").GetProperty("Commit").GetString());
        }
    }

    [Fact]
    public void The_rollout_script_cannot_reapply_retransition_or_roll_back_the_completed_state()
    {
        var script = Read(Script);

        Assert.Contains("function Get-RolloutCompletion([string] $Name)", script, StringComparison.Ordinal);

        // The apply steps verify the completed state and exit before anything else - no quiesce, no regeneration, no SQL.
        foreach (var step in new[] { "HardeningApply17", "HardeningApply18" })
        {
            var body = Body(script, step);
            var completed = body.IndexOf("if ($done.Completed) {", StringComparison.Ordinal);
            Assert.True(completed > 0, step);
            Assert.True(completed < body.IndexOf("Invoke-Pg", StringComparison.Ordinal), step);
            Assert.True(completed < body.IndexOf("Grant-Target", StringComparison.Ordinal), step);
            Assert.Contains("applies nothing; PAPER-HARDENING-ROLLOUT-1 is closed\"; exit 0 }", body, StringComparison.Ordinal);
        }

        // Rollbacks and the @1 validation refuse as soon as any @2 data exists, before any script runs.
        foreach (var (step, code) in new[] { ("HardeningRollback17", "173"), ("HardeningRollback18", "173"), ("HardeningValidate18", "171") })
        {
            var body = Body(script, step);
            var refused = body.IndexOf("if ($done.AnyV2) {", StringComparison.Ordinal);
            Assert.True(refused > 0, step);
            Assert.Contains("REFUSED_COMPLETED_STATE", body, StringComparison.Ordinal);
            Assert.Contains("exit " + code + " }", body, StringComparison.Ordinal);
            var action = step == "HardeningValidate18" ? "Invoke-RolloutOperator" : "Invoke-Pg";
            Assert.True(refused < body.IndexOf(action, StringComparison.Ordinal), step);
        }

        // A transition of an account that is already @2 refuses before the operator runs.
        var transition = Body(script, "HardeningTransition");
        Assert.Contains("digest_version = 2\" -ReadOnly -Database $Database) -eq '1') {", transition, StringComparison.Ordinal);
        Assert.True(transition.IndexOf("exit 172", StringComparison.Ordinal) < transition.IndexOf("Invoke-RolloutOperator", StringComparison.Ordinal));

        // The manifests are accepted only as created-not-deployed or deployed to real Paper - never Production - and the
        // deployed 18 manifest must keep its rollback refused.
        Assert.Contains("$m.Classification -eq 'DEPLOYED_REAL_PAPER' -and $m.Migration18AppliedToRealPaper -eq $true -and $m.Rollback.RollbackAllowed -eq $false", script, StringComparison.Ordinal);
        Assert.Contains("$m.Migration17AppliedToProduction -ne $false -or $m.ProductionApplyAuthorized -ne $false", script, StringComparison.Ordinal);
        Assert.Contains("$m.Migration18AppliedToProduction -ne $false -or $m.ProductionApplyAuthorized -ne $false", script, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"(?ms)^    '(?<s>[A-Za-z0-9]+)' \{(?<body>.*?)^    \}")]
    private static partial Regex StepBlock();
}
