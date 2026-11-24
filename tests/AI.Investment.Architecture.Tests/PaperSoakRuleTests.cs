using System.Text.Json;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-SOAK-1: the soak declaration records the seed, the walls and no schema change, and its pinned workload digests are
/// reproduced by the integration project's own regeneration test. Here: the declaration's safe state.
/// </summary>
public sealed class PaperSoakRuleTests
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

    [Fact]
    public void The_soak_declaration_records_the_seed_the_walls_and_no_schema_change()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "declarations/deployment/paper-soak-1.json"));
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        Assert.Equal(("paper-soak@1", 20261122L), (root.GetProperty("SoakPolicyVersion").GetString(), root.GetProperty("SoakSeed").GetInt64()));
        Assert.True(root.GetProperty("SyntheticOnly").GetBoolean());
        Assert.False(root.GetProperty("SchemaChangeRequired").GetBoolean());
        Assert.False(root.GetProperty("Migration17Created").GetBoolean());
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.False(root.GetProperty("SharedTableGuard").GetProperty("DatabaseLevelPaperMarkerRoleEnforcement").GetBoolean());
        Assert.True(root.GetProperty("SharedTableGuard").GetProperty("RealSecurityPaperEnablementBlockedUntilSharedTableGuardReviewed").GetBoolean());
        Assert.True(root.GetProperty("LayerA").GetProperty("Attempts").GetInt32() >= 10_000);
        Assert.True(root.GetProperty("LayerB").GetProperty("Attempts").GetInt32() >= 2_000);
        Assert.InRange(root.GetProperty("LayerC").GetProperty("Attempts").GetInt32(), 250, 500);
        Assert.Equal("none", root.GetProperty("Secrets").GetString());
        Assert.DoesNotContain("Password=", text, StringComparison.OrdinalIgnoreCase);
        // PAPER-SOAK-1 changed no schema: the migrations are 1-16 plus only what a later stage declared (PAPER-HARDENING-1A's 17).
        var migrations = Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations"), "2*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();
        Assert.Equal("20261103075910_PaperPersistence1", migrations[15]);
        Assert.Equal(["20261122131100_PaperHardening1A", "20261123152034_PaperHardening1B", "20261123203502_PaperRealReadiness1", "20261124045601_PaperReferenceData1"], migrations.Skip(16));
    }
}
