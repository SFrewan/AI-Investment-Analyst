using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Infrastructure.Configuration;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-ENV-1: the environment declaration records the approved, created environment with every execution switch
/// off, committed configuration carries no paper connection and no credential, and the configuration contract's defaults
/// are the safe values.
/// </summary>
public sealed partial class PaperEnvironmentRuleTests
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

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root(), relative));

    [Fact]
    public void The_declaration_records_an_approved_created_non_production_environment_with_execution_off()
    {
        var text = Read("declarations/deployment/paper-environment-1.json");
        using var declaration = JsonDocument.Parse(text);
        var root = declaration.RootElement;

        Assert.Equal("ControlledPaperEnvironment", root.GetProperty("EnvironmentClass").GetString());
        Assert.False(root.GetProperty("Production").GetBoolean());
        Assert.Equal(PaperEnvironmentGuard.PaperDatabaseName, root.GetProperty("DatabaseLogicalName").GetString());
        Assert.Equal(16, root.GetProperty("MigrationTarget").GetInt32());
        // PAPER-ROLLOUT-1 applied migrations 1-16 under its own authorisation; nothing else changed.
        Assert.True(root.GetProperty("MigrationApplied").GetBoolean());
        Assert.Contains("PAPER-ROLLOUT-1", root.GetProperty("MigrationAppliedBy").GetString(), StringComparison.Ordinal);
        Assert.Equal("Disabled", root.GetProperty("ExecutionMode").GetString());
        Assert.False(root.GetProperty("PaperRuntimeWriterEnabled").GetBoolean());
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.True(root.GetProperty("Created").GetBoolean());
        Assert.True(root.GetProperty("OwnerApprovalRequired").GetBoolean());
        Assert.Equal("APPROVED", root.GetProperty("OwnerApprovalStatus").GetString());
        Assert.Equal(5433, root.GetProperty("Proposal").GetProperty("Port").GetInt32());
        Assert.Equal("127.0.0.1,::1", root.GetProperty("Proposal").GetProperty("ListenAddresses").GetString());
        Assert.Equal("none", root.GetProperty("Secrets").GetString());
        Assert.DoesNotMatch(Secret(), text);
    }

    [Fact]
    public void The_cleanup_procedure_can_target_only_the_paper_environment()
    {
        using var declaration = JsonDocument.Parse(Read("declarations/deployment/paper-environment-1.json"));
        var commands = declaration.RootElement.GetProperty("CleanupCommands").EnumerateArray().Select(c => c.GetString()!).ToArray();

        // The first step proves the service is the paper one before anything is stopped or removed.
        Assert.StartsWith("PRECONDITION:", commands[0], StringComparison.Ordinal);
        Assert.Contains(@"C:\PostgreSQL\paper-16\data", commands[0], StringComparison.Ordinal);

        // Every acting step names the paper service or directory; the closing statement is the only mention of Production.
        foreach (var command in commands[1..^1])
        {
            Assert.True(
                command.Contains("postgresql-x64-16-paper", StringComparison.Ordinal)
                || command.Contains(@"C:\PostgreSQL\paper-16", StringComparison.Ordinal)
                || command.Contains("PaperEnvironment:DatabaseConnection", StringComparison.Ordinal),
                command);
            Assert.DoesNotMatch(@"postgresql-x64-16(?!-paper)|\b5432\b|\bai_investment\b(?!_paper)|Program Files\\PostgreSQL\\16\\data", command);
        }

        Assert.Contains("never touched", commands[^1], StringComparison.Ordinal);

        // A reset acts on port 5433 only.
        var reset = declaration.RootElement.GetProperty("ResetPlan").EnumerateArray().Select(c => c.GetString()!).ToArray();
        Assert.Contains(reset, r => r.Contains("DROP DATABASE ai_investment_paper", StringComparison.Ordinal) && r.Contains("5433", StringComparison.Ordinal));
    }

    [Fact]
    public void Committed_configuration_carries_no_paper_connection_and_no_credential()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);

            Assert.DoesNotMatch(Secret(), text);
            Assert.DoesNotContain("PaperEnvironment", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Every_switch_defaults_safe_and_the_production_name_is_never_the_paper_name()
    {
        var defaults = new PaperEnvironmentOptions();

        Assert.Equal("Disabled", defaults.ExecutionMode);
        Assert.False(defaults.PaperRuntimeWriterEnabled || defaults.LiveVenueEnabled || defaults.RealSecurityPaperEnabled);
        Assert.Null(defaults.DatabaseConnection);
        Assert.NotEqual("ai_investment", PaperEnvironmentGuard.PaperDatabaseName);
        Assert.DoesNotContain("prod", PaperEnvironmentGuard.PaperDatabaseName, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"(?i)password\s*=\s*[^;'<\s""]+|pgpassword=|api[_-]?key\s*[:=]\s*""[^""]+""|@[a-z0-9-]+\.(com|net|org|io)\b")]
    private static partial Regex Secret();
}
