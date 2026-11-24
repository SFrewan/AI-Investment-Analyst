using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-ROLLOUT-1: the rollout script can target only the approved ControlledPaperEnvironment, nothing on its command
/// line can move the target, every step that connects runs the guard first, it drops only disposable databases, and the
/// rollout declaration records schema 16 with every execution switch off.
/// </summary>
public sealed partial class PaperRolloutRuleTests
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

    /// <summary>Runs the real script's Guard step with the given migration target, in a child process only.</summary>
    private static (int Exit, string Output) Guard(string target)
    {
        var start = new ProcessStartInfo(File.Exists(@"C:\Program Files\PowerShell\7\pwsh.exe") ? @"C:\Program Files\PowerShell\7\pwsh.exe" : "pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Root(),
        };

        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(Root(), Script), "-Step", "Guard" })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["AIINV_PAPER_MIGRATION_DB"] = target;

        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(60_000);

        return (process.ExitCode, output + stderr.Result);
    }

    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=postgres", "the target database is ai_investment (Production)")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment;Username=paper_migrator", "the target database is ai_investment (Production)")]
    [InlineData("Host=127.0.0.1;Port=5432;Database=ai_investment_paper;Username=paper_migrator", "the target port is 5432 (Production)")]
    [InlineData("Host=10.0.0.5;Port=5433;Database=ai_investment_paper;Username=paper_migrator", "the target host is not loopback")]
    [InlineData("Host=127.0.0.1;Port=5434;Database=ai_investment_paper;Username=paper_migrator", "the target port is not 5433")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment_tests;Username=paper_migrator", "the target database is not ai_investment_paper")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_runtime", "the migration credential is not paper_migrator")]
    [InlineData("Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=postgres", "the migration credential is not paper_migrator")]
    public void The_guard_refuses_every_target_but_the_approved_paper_environment_before_connecting(string target, string reason)
    {
        var (exit, output) = Guard(target);

        Assert.Equal(10, exit);
        Assert.Contains("REFUSED: PAPER_ROLLOUT_TARGET_MISMATCH (" + reason + ")", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GUARD PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public void No_parameter_can_name_or_override_the_target()
    {
        var script = Read(Script);
        var param = ParamBlock().Match(script);

        Assert.True(param.Success);
        Assert.Equal(["Step", "Label", "File", "ExpectedMigrations", "Phase", "Database", "WriterEnabled", "SoakAccount", "Account", "RolloutApproval", "TransitionApproval", "ReadinessApproval", "Snapshot"], ParamName().Matches(param.Value).Select(m => m.Groups["n"].Value));

        // PAPER-ENABLEMENT-1: -Database can name only the paper database or a disposable copy on the same guarded cluster.
        Assert.Contains("[ValidatePattern('^(ai_investment_paper|ai_investment_penv1_[0-9a-f]{12}_disposable)$')][string] $Database", param.Value, StringComparison.Ordinal);

        // The target constants are fixed, and the only source of the migration connection is AIINV_PAPER_MIGRATION_DB.
        Assert.Contains("$PaperPort = 5433", script, StringComparison.Ordinal);
        Assert.Contains("$PaperDatabase = 'ai_investment_paper'", script, StringComparison.Ordinal);
        Assert.Contains("$PaperService = 'postgresql-x64-16-paper'", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?i)--connection\b", script);
    }

    [Fact]
    public void Every_step_that_connects_runs_the_full_guard_first()
    {
        var script = Read(Script);

        foreach (Match step in StepBlock().Matches(script))
        {
            var name = step.Groups["s"].Value;

            if (name is "Retention")
            {
                // Retention lists and removes files in C:\PostgreSQL\paper-16\backups only; it opens no connection.
                Assert.DoesNotContain("Sql ", step.Groups["body"].Value, StringComparison.Ordinal);
                Assert.DoesNotContain("Invoke-Pg", step.Groups["body"].Value, StringComparison.Ordinal);
                continue;
            }

            Assert.StartsWith("Assert-PaperRolloutTarget", step.Groups["body"].Value.TrimStart(), StringComparison.Ordinal);
        }

        // 22 through PAPER-SOAK-1; PAPER-HARDENING-1A adds Rehearse17 and SoakHardening, PAPER-HARDENING-1B Rehearse18 and
        // SoakHardening18 (disposable copies only); PAPER-HARDENING-ROLLOUT-PLAN-1 the eleven Hardening* rollout steps.
        // PAPER-REAL-READINESS-1 adds Rehearse19 (disposable copies only).
        // PAPER-REAL-READINESS-DEPLOY-PLAN-1 adds ReferenceSnapshot, RehearseReadinessDeploy, ReadinessApply19, ReadinessApply20, ReadinessImportReference.
        // PAPER-REAL-READINESS-DEPLOY-1 adds ReadinessVerify (read-only sessions) and RehearseReadinessVerify (one disposable copy).
        // PAPER-REAL-READINESS-DEPLOY-CLOSE adds RehearseCompletedState (one disposable copy).
        Assert.Equal(46, StepBlock().Matches(script).Count);
        Assert.Contains(StepBlock().Matches(script), m => m.Groups["s"].Value == "Rehearse18");
        Assert.Contains(StepBlock().Matches(script), m => m.Groups["s"].Value == "SoakHardening18");

        // The shape check runs at load, before verify.local.ps1 is read or any step is chosen.
        Assert.True(script.IndexOf("\nAssert-PaperTargetShape", StringComparison.Ordinal) < script.IndexOf("verify.local.ps1') *> $null", StringComparison.Ordinal));
    }

    [Fact]
    public void Cleanup_inside_the_rollout_drops_only_disposable_paper_cluster_databases()
    {
        var script = Read(Script);
        var drops = Regex.Matches(script, @"(?im)^.*\bdrop\s+database\b.*$").Select(m => m.Value).ToList();

        Assert.NotEmpty(drops);

        Assert.Contains("$DisposablePattern = '^ai_investment_penv1_[0-9a-f]{12}_disposable$'", script, StringComparison.Ordinal);

        foreach (var drop in drops)
        {
            Assert.True(drop.Contains("-match '^ai_investment_penv1_[0-9a-f]{12}_disposable$'", StringComparison.Ordinal) || drop.Contains("-match $DisposablePattern", StringComparison.Ordinal), drop);
            Assert.Contains("Sql $admin", drop, StringComparison.Ordinal);
        }

        // Nothing in the script drops, truncates or deletes from the real paper database, and Remove-Item touches only
        // the paper backup directory's own dump files.
        Assert.DoesNotMatch(@"(?i)drop\s+database\s+(if\s+exists\s+)?""?ai_investment(_paper)?""?\b(?!_)", script);
        Assert.All(Regex.Matches(script, @"(?im)^.*\b(TRUNCATE\s+[a-z_""]+|DELETE\s+FROM\s+[a-z_""]+).*$").Select(m => m.Value),
            line => Assert.Contains("ROLLBACK", line, StringComparison.Ordinal));
        Assert.All(Regex.Matches(script, @"(?m)^.*Remove-Item -LiteralPath.*$").Select(m => m.Value),
            line => Assert.Contains("$d.DirectoryName -eq $backupDir", line, StringComparison.Ordinal));
        Assert.Contains("$backupDir = 'C:\\PostgreSQL\\paper-16\\backups'", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"Program Files\\PostgreSQL\\16\\data|postgresql-x64-16'\s*;?\s*Stop-Service|Stop-Service", script);
    }

    [Fact]
    public void The_rollout_declaration_records_schema_sixteen_on_the_paper_environment_with_execution_off()
    {
        var text = Read("declarations/deployment/paper-rollout-1.json");
        using var declaration = JsonDocument.Parse(text);
        var root = declaration.RootElement;

        Assert.Equal("ControlledPaperEnvironment", root.GetProperty("EnvironmentClass").GetString());
        Assert.False(root.GetProperty("Production").GetBoolean());
        Assert.Equal("ai_investment_paper", root.GetProperty("DatabaseLogicalName").GetString());
        Assert.Equal(5433, root.GetProperty("Port").GetInt32());
        Assert.Equal("postgresql-x64-16-paper", root.GetProperty("Service").GetString());
        Assert.NotEqual(root.GetProperty("ProductionClusterSystemIdentifier").GetString(), root.GetProperty("ClusterSystemIdentifier").GetString());
        Assert.Equal((0, 15, 16), (root.GetProperty("MigrationBefore").GetInt32(), root.GetProperty("MigrationCheckpoint").GetInt32(), root.GetProperty("MigrationAfter").GetInt32()));
        Assert.Equal("20261103075910_PaperPersistence1", root.GetProperty("Migration16Id").GetString());
        Assert.True(root.GetProperty("Migration16Applied").GetBoolean());
        Assert.False(root.GetProperty("MigrationAppliedToProduction").GetBoolean());
        Assert.Equal(15, root.GetProperty("ProductionMigrationCount").GetInt32());
        Assert.Equal("Disabled", root.GetProperty("ExecutionMode").GetString());
        Assert.False(root.GetProperty("PaperRuntimeWriterEnabled").GetBoolean());
        Assert.False(root.GetProperty("RuntimePaperWriterWired").GetBoolean());
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.True(root.GetProperty("Backups").GetProperty("Pre16").GetProperty("RestoreVerified").GetBoolean());
        Assert.True(root.GetProperty("Backups").GetProperty("Post16").GetProperty("RestoreVerified").GetBoolean());
        Assert.Equal("DEFERRED_UNTIL_REAL_PAPER_ENABLEMENT", root.GetProperty("CarriedBlockers").GetProperty("PaperSecurityIdForeignKey").GetString());
        Assert.Equal("REQUIRES_REPLACEMENT_BEFORE_NEXT_NETWORK_STAGE", root.GetProperty("CarriedBlockers").GetProperty("ExternalHttpPersonalContactConfiguration").GetString());
        Assert.Equal("none", root.GetProperty("Secrets").GetString());

        foreach (var file in new[] { "declarations/deployment/paper-rollout-1.json", "declarations/deployment/paper-rollout-1-runtime-privileges.json", Script })
        {
            Assert.DoesNotMatch(Secret(), Read(file));
        }

        // The migration manifest still forbids Production.
        using var manifest = JsonDocument.Parse(Read("declarations/paper-persistence-1-deployment-manifest.json"));
        Assert.False(manifest.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
    }

    [GeneratedRegex(@"(?s)\[CmdletBinding\(\)\]\s*param\((?<p>.*?)\n\)")]
    private static partial Regex ParamBlock();

    [GeneratedRegex(@"\$(?<n>[A-Za-z]+)\s*(=|,|\r?\n|$)")]
    private static partial Regex ParamName();

    [GeneratedRegex(@"(?ms)^    '(?<s>[A-Za-z0-9]+)' \{(?<body>.*?)^    \}")]
    private static partial Regex StepBlock();

    [GeneratedRegex(@"(?i)password\s*=\s*[^;'<\s""$\[(]+|pgpassword\s*=\s*[^;\s'""$]|api[_-]?key\s*[:=]\s*""[^""]+""|@[a-z0-9-]+\.(com|net|org|io)\b")]
    private static partial Regex Secret();
}
