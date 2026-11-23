using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-HARDENING-ROLLOUT-PLAN-1: the rollout plan's gates are in the script, not only in prose. Owner approvals are checked
/// before anything connects; the no-return transition needs its own approval, a restore-verified pre-no-return backup, and
/// ascending account order; every mutating step re-asserts the quiesce; backups never overwrite; and the declaration says
/// plan-only with the expected readiness flags.
/// </summary>
public sealed partial class PaperHardeningRolloutPlanRuleTests
{
    private const string Script = "scripts/rollout-paper-environment.ps1";
    private const string Declaration = "declarations/deployment/paper-hardening-rollout-plan-1.json";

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

    private static string Body(string script, string step)
    {
        var match = StepBlock().Matches(script).SingleOrDefault(m => m.Groups["s"].Value == step);
        Assert.NotNull(match);

        return match.Groups["body"].Value;
    }

    [Fact]
    public void Owner_approvals_are_checked_at_load_before_any_connection()
    {
        var script = Read(Script);
        var gate = script.IndexOf("if ($Database -eq 'ai_investment_paper' -and $Step -in $HardeningMutatingSteps)", StringComparison.Ordinal);

        Assert.True(gate > 0);
        Assert.True(gate < script.IndexOf("\nAssert-PaperTargetShape", StringComparison.Ordinal), "the approval gate must run before the target is even parsed");
        Assert.True(gate < script.IndexOf("verify.local.ps1') *> $null", StringComparison.Ordinal));
        Assert.Contains("$RolloutToken = 'AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT'", script, StringComparison.Ordinal);
        Assert.Contains("$TransitionToken = 'AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION'", script, StringComparison.Ordinal);
        Assert.Contains("$RolloutApproval -cne $RolloutToken", script, StringComparison.Ordinal);
        Assert.Contains("$Step -eq 'HardeningTransition' -and $TransitionApproval -cne $TransitionToken", script, StringComparison.Ordinal);
        Assert.Contains(
            "$HardeningMutatingSteps = @('HardeningApply17', 'HardeningRollback17', 'HardeningApply18', 'HardeningRollback18', 'HardeningValidate18', 'HardeningTransition', 'HardeningSmoke')",
            script,
            StringComparison.Ordinal);

        // The tokens are typed acknowledgements: no default supplies them.
        Assert.Contains("[string] $RolloutApproval = ''", script, StringComparison.Ordinal);
        Assert.Contains("[string] $TransitionApproval = ''", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_hardening_step_guards_first_and_every_mutating_one_reasserts_the_quiesce()
    {
        var script = Read(Script);
        var steps = StepBlock().Matches(script).Where(m => m.Groups["s"].Value.StartsWith("Hardening", StringComparison.Ordinal)).ToList();

        Assert.Equal(11, steps.Count);

        foreach (var step in steps)
        {
            Assert.StartsWith("Assert-PaperRolloutTarget", step.Groups["body"].Value.TrimStart(), StringComparison.Ordinal);
        }

        foreach (var name in new[] { "HardeningApply17", "HardeningRollback17", "HardeningApply18", "HardeningRollback18", "HardeningValidate18", "HardeningTransition", "HardeningSmoke" })
        {
            Assert.Contains("Assert-WriterQuiesced $Database", Body(script, name), StringComparison.Ordinal);
        }

        Assert.Contains("usename = 'paper_runtime'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Migrations_apply_only_the_regenerated_reviewed_script_in_order()
    {
        var script = Read(Script);
        var apply17 = Body(script, "HardeningApply17");
        var apply18 = Body(script, "HardeningApply18");

        Assert.Contains("Assert-ReviewedScript $Migration16 $Migration17 $m.ReviewedScripts.Up", apply17, StringComparison.Ordinal);
        Assert.Contains("Assert-ReviewedScript $Migration17 $Migration18 $m.ReviewedScripts.Up", apply18, StringComparison.Ordinal);
        Assert.Contains("$c.Migrations -ne 16 -or $c.LastMigration -ne $Migration16", apply17, StringComparison.Ordinal);
        Assert.Contains("$c.Migrations -ne 17 -or $c.LastMigration -ne $Migration17", apply18, StringComparison.Ordinal);
        Assert.Contains("$state[\"M17Validation_$Database\"]['Green']", apply18, StringComparison.Ordinal);
        Assert.Contains("Grant-Target $Database $privilegePath17", apply17, StringComparison.Ordinal);
        Assert.Contains("Grant-Target $Database $privilegePath18", apply18, StringComparison.Ordinal);
        Assert.Contains("snapshots+anchors=$fabricated", apply18, StringComparison.Ordinal);
        Assert.Contains("($fabricated -eq '0')", apply18, StringComparison.Ordinal);
    }

    [Fact]
    public void The_no_return_transition_needs_a_restore_verified_prenoreturn_backup_and_ascending_order()
    {
        var script = Read(Script);
        var transition = Body(script, "HardeningTransition");

        Assert.Contains("$pnr = $state[(Get-BackupKey 'prenoreturn' $Database)]", transition, StringComparison.Ordinal);
        Assert.Contains("-not $pnr['RestoreVerified'] -or (Sha256File $pnr['File']) -ne $pnr['Sha256']", transition, StringComparison.Ordinal);
        Assert.Contains("$state[\"V1Validation_$Database\"]", transition, StringComparison.Ordinal);
        Assert.Contains("[string]::CompareOrdinal($_, $Account) -lt 0", transition, StringComparison.Ordinal);
        Assert.True(
            transition.IndexOf("exit 159", StringComparison.Ordinal) < transition.IndexOf("Invoke-RolloutOperator", StringComparison.Ordinal),
            "the backup check precedes the operator");

        // The prenoreturn backup itself is taken only at a validated 18 with every account still @1.
        var backup = Body(script, "Backup");
        Assert.Contains("if ($Label -eq 'prenoreturn')", backup, StringComparison.Ordinal);
        Assert.Contains("digest_version <> 1", backup, StringComparison.Ordinal);
        Assert.Contains("if (Test-Path -LiteralPath $path) { Write-Host \"STOP: $path exists; a backup is never overwritten.\"; exit 25 }", backup, StringComparison.Ordinal);
        Assert.Contains("_superseded_", backup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_operator_actions_carry_their_own_guard_and_the_continuation_is_disposable_only()
    {
        var operatorTests = Read("tests/AI.Investment.Integration.Tests/Paper/PaperHardeningRolloutOperatorTests.cs");

        Assert.Contains("\"continuation\" => real ? \"the continuation runs on a disposable copy only\" : null", operatorTests, StringComparison.Ordinal);
        Assert.Contains("\"transition\" => real && token != TransitionToken", operatorTests, StringComparison.Ordinal);
        Assert.Contains("\"smoke\" => real && token != RolloutToken", operatorTests, StringComparison.Ordinal);
        Assert.Contains("r.Port != 5433 || o.Port != 5433", operatorTests, StringComparison.Ordinal);
        Assert.Contains("[SkippableFact]", operatorTests, StringComparison.Ordinal);
    }

    [Fact]
    public void The_declaration_is_plan_only_with_the_expected_readiness_flags()
    {
        var text = Read(Declaration);
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        Assert.Equal("PAPER-HARDENING-ROLLOUT-PLAN-1", root.GetProperty("Stage").GetString());
        Assert.Equal("0a17ad2b5152e7c4e9230f46cba1d754a40adfec", root.GetProperty("ParentCommit").GetString());
        Assert.Equal("PLANNED_DRESS_REHEARSED_NOT_EXECUTED", root.GetProperty("Status").GetString());
        Assert.Equal("20261122131100_PaperHardening1A", root.GetProperty("Migrations").GetProperty("Migration17").GetProperty("Id").GetString());
        Assert.Equal("20261123152034_PaperHardening1B", root.GetProperty("Migrations").GetProperty("Migration18").GetProperty("Id").GetString());
        Assert.Equal(
            ["controlled-paper-soak-1", "controlled-paper-soak-2", "controlled-paper-synthetic-1"],
            root.GetProperty("AccountTransitionOrder").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal("AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT", root.GetProperty("Approvals").GetProperty("InitialRollout").GetString());
        Assert.Equal("AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION", root.GetProperty("Approvals").GetProperty("NoReturnTransition").GetString());
        Assert.True(root.GetProperty("Backups").GetProperty("PreNoReturn").GetProperty("Required").GetBoolean());
        Assert.True(root.GetProperty("Backups").GetProperty("PreNoReturn").GetProperty("RestoreVerification").GetBoolean());

        var builds = root.GetProperty("BuildMatrix").EnumerateArray().Where(b => b.TryGetProperty("Schema", out _)).ToDictionary(b => b.GetProperty("Schema").GetInt32(), b => b.GetProperty("Build").GetString());
        Assert.Equal("a075b89c5a73fd6d9d4c965dbddf2dbfaf98031e", builds[16]);
        Assert.Equal("10454efb3596b6d4721ac016825576b2813c7d36", builds[17]);
        Assert.Equal("0a17ad2b5152e7c4e9230f46cba1d754a40adfec", builds[18]);

        var script = Read(Script);
        Assert.Contains("$Schema16Build = '" + builds[16] + "'", script, StringComparison.Ordinal);
        Assert.Contains("$Schema17Build = '" + builds[17] + "'", script, StringComparison.Ordinal);
        Assert.Contains("$Schema18Build = '" + builds[18] + "'", script, StringComparison.Ordinal);

        var flags = root.GetProperty("ReadinessFlags");
        var expected = new Dictionary<string, string>
        {
            ["PlanOnly"] = "YES", ["RealPaperWrite"] = "NO", ["ProductionWrite"] = "NO",
            ["Migration17ExactIdVerified"] = "YES", ["Migration18ExactIdVerified"] = "YES", ["Schema17BuildPinned"] = "YES", ["Schema18BuildPinned"] = "YES",
            ["Pre17BackupPlanned"] = "YES", ["Pre17RestoreVerificationPlanned"] = "YES", ["PreNoReturnBackupMandatory"] = "YES", ["PreNoReturnRestoreVerificationMandatory"] = "YES",
            ["InitialRolloutApprovalRequired"] = "YES", ["SeparateV1ToV2NoReturnApprovalRequired"] = "YES", ["AccountTransitionOrderDefined"] = "YES",
            ["TransitionPerAccountValidationDefined"] = "YES", ["DeepVerifierPlanned"] = "YES", ["PostTransitionBackupPlanned"] = "YES", ["RestoreContinuationPlanned"] = "YES",
            ["RuntimeSmokePlanned"] = "YES", ["RecoveryMatrixComplete"] = "YES", ["ExactCommandsPrepared"] = "YES", ["OperatorChecklistPrepared"] = "YES",
            ["ProductionExpectedMigrationCount"] = "15", ["RealPaperCurrentMigrationCount"] = "16", ["RealPaperFutureMigrationCount"] = "18",
            ["SyntheticOnly"] = "YES", ["RealSecurityPaperEnabled"] = "NO", ["LiveVenueEnabled"] = "NO",
        };

        foreach (var (flag, value) in expected)
        {
            Assert.Equal(value, flags.GetProperty(flag).GetString());
        }

        Assert.Equal("none", root.GetProperty("Secrets").GetString());
        Assert.DoesNotMatch(@"(?i)password\s*=|@[a-z0-9-]+\.(com|net|org|io)\b", text);
    }

    [Fact]
    public void The_manifests_declare_17_and_18_applied_to_real_paper_and_never_to_production()
    {
        foreach (var (path, real, production) in new[]
        {
            ("declarations/deployment/paper-hardening-1a-manifest.json", "Migration17AppliedToRealPaper", "Migration17AppliedToProduction"),
            ("declarations/deployment/paper-hardening-1b-manifest.json", "Migration18AppliedToRealPaper", "Migration18AppliedToProduction"),
        })
        {
            using var manifest = JsonDocument.Parse(Read(path));
            // PAPER-HARDENING-ROLLOUT-CLOSE: the plan was executed by PAPER-HARDENING-ROLLOUT-1.
            Assert.True(manifest.RootElement.GetProperty(real).GetBoolean());
            Assert.Equal("DEPLOYED_REAL_PAPER", manifest.RootElement.GetProperty("Classification").GetString());
            Assert.False(manifest.RootElement.GetProperty(production).GetBoolean());
        }
    }

    [GeneratedRegex(@"(?ms)^    '(?<s>[A-Za-z0-9]+)' \{(?<body>.*?)^    \}")]
    private static partial Regex StepBlock();
}
