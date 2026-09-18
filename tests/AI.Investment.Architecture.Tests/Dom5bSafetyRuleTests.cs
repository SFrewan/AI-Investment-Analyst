using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Persistence;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-5B's rules: a backup path that can only read, and a constraint that cannot be softened.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The backup path is the one piece of tooling here that reaches production on purpose.</strong>
/// Everything else in this repository is guarded to keep it away from the evidence database; this
/// exists to copy it. That inversion is safe only while the path remains incapable of writing, so the
/// rules below are about capability rather than intention - what the code could do if somebody
/// misused it, not what it means to do.
/// </para>
/// <para>
/// <strong>And a constraint is only as good as the next person's willingness to leave it alone.</strong>
/// A foreign key can be softened to <c>CASCADE</c> in one word, and the result would look tidier and
/// delete evidence. The rules keep that word out.
/// </para>
/// </remarks>
public sealed class Dom5bSafetyRuleTests
{
    private const string BackupScript = "scripts/backup-production.ps1";

    private const string BackupLauncher = "scripts/backup-production.cmd";

    private const string BackupPolicy = "src/AI.Investment.Infrastructure/Persistence/ProductionBackupPolicy.cs";

    private const string Configuration =
        "src/AI.Investment.Infrastructure/Persistence/Configurations/CorporateActionConfiguration.cs";

    private const string FkMigration =
        "src/AI.Investment.Infrastructure/Persistence/Migrations/20260918135130_DOM5BCorporateActionSecurityFk.cs";

    private const string RestoreRunbook = "docs/Runbooks/DOM-5B-PRODUCTION-RESTORE.md";

    /// <summary>
    /// Statement heads that change a database. None may appear on the backup path.
    /// </summary>
    /// <remarks>
    /// Two-word forms rather than bare verbs, because a bare verb is also an English word: the policy's
    /// own refusal message says "a backup a build can delete is not a backup", and a scan that failed on
    /// that would be punishing the explanation rather than finding a statement. A SQL statement is
    /// recognisable by its head, so the head is what is looked for.
    /// </remarks>
    private static readonly string[] MutatingStatements =
    [
        "INSERT INTO", "DELETE FROM", "TRUNCATE TABLE", "TRUNCATE ",
        "CREATE TABLE", "CREATE INDEX", "CREATE DATABASE",
        "DROP TABLE", "DROP INDEX", "DROP DATABASE", "DROP CONSTRAINT",
        "ALTER TABLE", "ALTER DATABASE", "GRANT ", "REVOKE ",
    ];

    private static string Source(string relative)
    {
        var path = Path.Combine(RawArchiveRoot.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), relative);

        return File.ReadAllText(path);
    }

    /// <summary>
    /// The lines of a file with its comments removed.
    /// </summary>
    /// <remarks>
    /// A file that explains why it never issues a DELETE contains the word DELETE. Scanning the prose
    /// would make the honest explanation the thing that fails, so the scan sees code only - and the
    /// documentation stays free to say what it is avoiding.
    /// </remarks>
    private static string Code(string relative, string commentMarker)
    {
        var inBlockComment = false;
        var lines = new List<string>();

        foreach (var raw in Source(relative).Split('\n'))
        {
            var line = raw;

            if (inBlockComment)
            {
                var close = line.IndexOf("#>", StringComparison.Ordinal);

                if (close < 0)
                {
                    continue;
                }

                inBlockComment = false;
                line = line[(close + 2)..];
            }

            var open = line.IndexOf("<#", StringComparison.Ordinal);

            if (open >= 0)
            {
                inBlockComment = true;
                line = line[..open];
            }

            var comment = line.IndexOf(commentMarker, StringComparison.Ordinal);

            if (comment >= 0)
            {
                line = line[..comment];
            }

            lines.Add(line);
        }

        return string.Join('\n', lines);
    }

    // ---- the backup path ---------------------------------------------------------------------------

    /// <summary>
    /// Nothing on the backup path can mutate a database.
    /// </summary>
    /// <remarks>
    /// The script runs <c>pg_dump</c>, which has no write path into what it reads, and a
    /// <c>select version()</c>. Neither the script nor the policy issues a statement that changes
    /// anything, and this is what stops a later convenience - "while we are connected, also tidy up" -
    /// from arriving unnoticed.
    /// </remarks>
    [Fact]
    public void The_backup_path_issues_no_statement_that_changes_anything()
    {
        foreach (var (file, marker) in new[] { (BackupScript, "#"), (BackupPolicy, "//"), (BackupLauncher, "REM ") })
        {
            var code = Code(file, marker).ToUpperInvariant();

            foreach (var statement in MutatingStatements)
            {
                Assert.DoesNotContain(statement, code, StringComparison.Ordinal);
            }

            // Nor does it reach for a tool whose job is to write.
            foreach (var tool in new[] { "PG_RESTORE", "DOTNET EF DATABASE UPDATE", "INVOKE-SQLCMD" })
            {
                Assert.DoesNotContain(tool, code, StringComparison.Ordinal);
            }
        }

        // The script issues exactly one statement, and it is a read. Counted rather than merely
        // checked for shape: a second --command is how a convenience arrives.
        var script = Code(BackupScript, "#");

        Assert.Single(
            script.Split("--command", StringSplitOptions.None).Skip(1),
            fragment => fragment.TrimStart().StartsWith("'select version()'", StringComparison.Ordinal));

        Assert.Equal(2, script.Split("--command", StringSplitOptions.None).Length);

        // The policy issues none at all: it has no way to reach a database.
        var policy = Code(BackupPolicy, "//");

        foreach (var mechanism in new[] { "--command", "ExecuteSql", "NpgsqlCommand", "NpgsqlConnection", "SqlQueryRaw" })
        {
            Assert.DoesNotContain(mechanism, policy, StringComparison.Ordinal);
        }
    }

    /// <summary>The backup runs read-only, and the script never prints what it connected with.</summary>
    [Fact]
    public void The_backup_session_is_read_only_and_nothing_is_echoed()
    {
        var code = Code(BackupScript, "#");

        // The session itself cannot write, whatever the tool tries.
        Assert.Contains("default_transaction_read_only=on", code, StringComparison.Ordinal);

        // The credential goes through PGPASSWORD, never an argument, so it is not in a process listing.
        Assert.Contains("$env:PGPASSWORD", code, StringComparison.Ordinal);
        Assert.Contains("--no-password", code, StringComparison.Ordinal);

        // Nothing writes the connection string to the console.
        Assert.DoesNotContain("Write-Host $target", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Write-Host \"$target", code, StringComparison.Ordinal);

        // The password is read exactly once, to set PGPASSWORD, and never interpolated anywhere else.
        Assert.Equal(2, code.Split("$map['password']", StringSplitOptions.None).Length);
        Assert.Contains("$env:PGPASSWORD = $map['password']", code, StringComparison.Ordinal);

        // And the sidecar - the one thing this leaves on disk - records identity and provenance only.
        var open = code.IndexOf("[ordered]@{", StringComparison.Ordinal);
        var close = code.IndexOf("} | ConvertTo-Json", StringComparison.Ordinal);

        Assert.True(open > 0 && close > open, "the sidecar literal must be findable");

        var sidecar = code[open..close];

        foreach (var forbidden in new[] { "password", "Username", "Host", "$target", "ConnectionString" })
        {
            Assert.DoesNotContain(forbidden, sidecar, StringComparison.OrdinalIgnoreCase);
        }

        // It does record what the restore runbook checks against.
        foreach (var required in new[] { "Sha256", "SizeBytes", "PgDumpVersion", "ServerVersion", "FileName" })
        {
            Assert.Contains(required, sidecar, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The script decides nothing. Every rule comes from the policy the tests drive.
    /// </summary>
    /// <remarks>
    /// The alternative - a PowerShell guard that mirrors the C# one - is how the two drift apart, and
    /// the drift would be invisible until the day the script allowed something the tests forbade.
    /// Loading the built assembly makes the script and its tests the same code.
    /// </remarks>
    [Fact]
    public void The_backup_script_uses_the_policy_rather_than_mirroring_it()
    {
        var code = Code(BackupScript, "#");

        Assert.Contains("ProductionBackupPolicy", code, StringComparison.Ordinal);
        Assert.Contains("::Evaluate(", code, StringComparison.Ordinal);
        Assert.Contains("$decision.Allowed", code, StringComparison.Ordinal);
        Assert.Contains("exit $decision.ExitCode", code, StringComparison.Ordinal);

        // The variables and the file name come from the policy's constants, never from a literal here.
        Assert.Contains("$policy::TargetEnvironmentVariable", code, StringComparison.Ordinal);
        Assert.Contains("$policy::AcknowledgementEnvironmentVariable", code, StringComparison.Ordinal);
        Assert.Contains("$policy::DestinationEnvironmentVariable", code, StringComparison.Ordinal);
        Assert.Contains("$decision.FileName", code, StringComparison.Ordinal);

        Assert.DoesNotContain(ProductionBackupPolicy.AcknowledgementToken, code, StringComparison.Ordinal);
        Assert.DoesNotContain("ai_investment", code, StringComparison.Ordinal);

        // And the launcher supplies none of the three decisions on the operator's behalf.
        var launcher = Code(BackupLauncher, "REM ");

        Assert.DoesNotContain("set AIINV_", launcher, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ProductionBackupPolicy.AcknowledgementToken, launcher, StringComparison.Ordinal);
    }

    /// <summary>The policy is pure: it opens nothing, reads no environment, and touches no file.</summary>
    /// <remarks>
    /// What makes every branch testable without a database or a disk. The existence check is a
    /// parameter for exactly this reason, and a policy that reached for the environment itself would be
    /// a policy whose refusals could not be proven.
    /// </remarks>
    [Fact]
    public void The_backup_policy_is_pure()
    {
        var code = Code(BackupPolicy, "//");

        foreach (var forbidden in new[]
        {
            "Environment.GetEnvironmentVariable",
            "File.Exists",
            "File.ReadAll",
            "Directory.",
            "DateTime.UtcNow",
            "NpgsqlConnection",
            "Process.Start",
        })
        {
            Assert.DoesNotContain(forbidden, code, StringComparison.Ordinal);
        }

        // The instant and the existence check both arrive as parameters.
        Assert.Contains("DateTime instantUtc", code, StringComparison.Ordinal);
        Assert.Contains("Func<string, bool> exists", code, StringComparison.Ordinal);
    }

    // ---- the constraint ----------------------------------------------------------------------------

    /// <summary>The foreign key is restrictive, and nothing on this path softens it.</summary>
    /// <remarks>
    /// <c>Cascade</c> would delete corporate actions as a side effect of removing a reference row -
    /// around the append-only guard, with no record. <c>SetNull</c> is impossible on a NOT NULL column
    /// and would mean an action about nothing. Both are kept out by name.
    /// </remarks>
    [Fact]
    public void The_corporate_action_foreign_key_is_restrictive()
    {
        var configuration = Code(Configuration, "//");

        Assert.Contains("HasOne<Security>()", configuration, StringComparison.Ordinal);
        Assert.Contains("HasForeignKey(a => a.SecurityId)", configuration, StringComparison.Ordinal);
        Assert.Contains("OnDelete(DeleteBehavior.Restrict)", configuration, StringComparison.Ordinal);
        Assert.Contains("FK_corporate_actions_securities_security_id", configuration, StringComparison.Ordinal);

        Assert.DoesNotContain("DeleteBehavior.Cascade", configuration, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteBehavior.SetNull", configuration, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteBehavior.ClientCascade", configuration, StringComparison.Ordinal);

        var migration = Code(FkMigration, "//");

        Assert.Contains("ReferentialAction.Restrict", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("ReferentialAction.Cascade", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("ReferentialAction.SetNull", migration, StringComparison.Ordinal);
    }

    /// <summary>
    /// The constraint arrived as a new migration, and the committed one was not rewritten.
    /// </summary>
    /// <remarks>
    /// Editing <c>DOM1CorporateActions</c> would have made one migration id mean two different things
    /// depending on when a database was built - and several disposable databases had already been built
    /// from it. The additive migration adds a constraint and nothing else.
    /// </remarks>
    [Fact]
    public void The_constraint_is_additive_and_leaves_the_earlier_migration_alone()
    {
        var earlier = Code(
            "src/AI.Investment.Infrastructure/Persistence/Migrations/20260916194446_DOM1CorporateActions.cs",
            "//");

        Assert.DoesNotContain("AddForeignKey", earlier, StringComparison.Ordinal);
        Assert.DoesNotContain("ReferentialAction", earlier, StringComparison.Ordinal);

        var migration = Code(FkMigration, "//");

        Assert.Contains("AddForeignKey", migration, StringComparison.Ordinal);
        Assert.Contains("DropForeignKey", migration, StringComparison.Ordinal);

        // Only the constraint. A migration that also created or dropped something would be two changes
        // wearing one name, and only one of them would have been rehearsed.
        foreach (var forbidden in new[] { "CreateTable", "DropTable", "CreateIndex", "DropIndex", "AddColumn", "DropColumn" })
        {
            Assert.DoesNotContain(forbidden, migration, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The configuration records what was measured, not merely what was decided.
    /// </summary>
    /// <remarks>
    /// DOM-1's comment stated three reasons for declining a foreign key, and a later reader had no way
    /// to know two of them had become false. Replacing it with a bare assertion would repeat that
    /// mistake in the other direction, so the reversal carries its evidence.
    /// </remarks>
    [Fact]
    public void The_reversal_of_the_dom1_decision_carries_its_evidence()
    {
        var configuration = Source(Configuration);

        Assert.Contains("IdentityUnresolved", configuration, StringComparison.Ordinal);
        Assert.Contains("FK_listing_events_listings_security_id_venue_id", configuration, StringComparison.Ordinal);
        Assert.Contains("content hash", configuration, StringComparison.Ordinal);

        // The old claim is not left standing anywhere in the file.
        Assert.DoesNotContain(
            "No foreign key to <c>securities</c>.</strong> Deliberate",
            configuration,
            StringComparison.Ordinal);
    }

    // ---- the runbook -------------------------------------------------------------------------------

    /// <summary>The restore runbook refuses a digest mismatch and names the wrong-target hazard.</summary>
    /// <remarks>
    /// The two ways a restore goes wrong that no code in this repository can catch: trusting a file
    /// that is not the backup, and restoring the backup over production by accident. Both are the
    /// runbook's job, so both must actually be in it.
    /// </remarks>
    [Fact]
    public void The_restore_runbook_refuses_a_bad_digest_and_a_wrong_target()
    {
        var runbook = Source(RestoreRunbook);

        Assert.Contains("If the digest differs", runbook, StringComparison.Ordinal);
        Assert.Contains("Do not restore it", runbook, StringComparison.Ordinal);
        Assert.Contains("the one that wrote the sidecar", runbook, StringComparison.Ordinal);

        Assert.Contains("Preventing a restore into the wrong database", runbook, StringComparison.Ordinal);
        Assert.Contains("--clean", runbook, StringComparison.Ordinal);
        Assert.Contains("current_database()", runbook, StringComparison.Ordinal);

        // Rename rather than drop, so a failure survives as evidence.
        Assert.Contains("RENAME TO", runbook, StringComparison.Ordinal);
        Assert.Contains("Rename, never drop", runbook, StringComparison.Ordinal);
    }
}
