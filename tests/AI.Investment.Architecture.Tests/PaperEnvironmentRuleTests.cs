using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Infrastructure.Configuration;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-ENV-1: the environment declaration records an uncreated, unapproved environment with every execution switch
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
    public void The_declaration_records_an_unapproved_uncreated_non_production_environment_with_execution_off()
    {
        var text = Read("declarations/deployment/paper-environment-1.json");
        using var declaration = JsonDocument.Parse(text);
        var root = declaration.RootElement;

        Assert.Equal("ControlledPaperEnvironment", root.GetProperty("EnvironmentClass").GetString());
        Assert.False(root.GetProperty("Production").GetBoolean());
        Assert.Equal(PaperEnvironmentGuard.PaperDatabaseName, root.GetProperty("DatabaseLogicalName").GetString());
        Assert.Equal(16, root.GetProperty("MigrationTarget").GetInt32());
        Assert.False(root.GetProperty("MigrationApplied").GetBoolean());
        Assert.Equal("Disabled", root.GetProperty("ExecutionMode").GetString());
        Assert.False(root.GetProperty("PaperRuntimeWriterEnabled").GetBoolean());
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.False(root.GetProperty("Created").GetBoolean());
        Assert.True(root.GetProperty("OwnerApprovalRequired").GetBoolean());
        Assert.Equal("PENDING", root.GetProperty("OwnerApprovalStatus").GetString());
        Assert.Equal(5433, root.GetProperty("Proposal").GetProperty("Port").GetInt32());
        Assert.Equal("localhost", root.GetProperty("Proposal").GetProperty("ListenAddresses").GetString());
        Assert.DoesNotMatch(Secret(), text);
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
