using System.Text.Json;
using AI.Investment.Infrastructure.Persistence.Paper;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-HARDENING-1B-DESIGN: the approved design contract is recorded, and the design stage shipped nothing - no migration 18,
/// no change to the @1 digests or the 20,000 guard, and the prototype is referenced by no shipping code.
/// </summary>
public sealed class PaperHardening1BDesignRuleTests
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
    public void The_design_declaration_records_the_approved_contract()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "declarations/deployment/paper-hardening-1b-design.json")));
        var d = document.RootElement;

        Assert.Equal("DESIGNED_NOT_IMPLEMENTED", d.GetProperty("Status").GetString());
        Assert.Equal("10454efb3596b6d4721ac016825576b2813c7d36", d.GetProperty("ParentCommit").GetString());
        Assert.Equal(["paper-account-state@1", "paper-account-audit@1"], d.GetProperty("Digests").GetProperty("V1Retained").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("paper-history-chain@2", d.GetProperty("Digests").GetProperty("HistoryChain").GetString());

        var separators = d.GetProperty("Digests").GetProperty("DomainSeparators").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(separators.Count, separators.Distinct(StringComparer.Ordinal).Count());
        Assert.All(separators, s => Assert.StartsWith("AIINV:PAPER:", s, StringComparison.Ordinal));

        Assert.False(d.GetProperty("Snapshot").GetProperty("Authoritative").GetBoolean());
        Assert.Equal(500, d.GetProperty("Snapshot").GetProperty("Threshold").GetInt32());
        Assert.Equal("B", d.GetProperty("MixedMode").GetProperty("Policy").GetString());
        Assert.Equal("PaperAccountRequiresDigestTransition", d.GetProperty("MixedMode").GetProperty("WriteRefusal").GetString());
        Assert.Contains("PaperHardening1BRollbackRefusedAfterV2Transition", d.GetProperty("Rollback").GetProperty("AfterAnyTransition").GetString(), StringComparison.Ordinal);
        Assert.False(d.GetProperty("Migration18").GetProperty("Created").GetBoolean());
        Assert.Contains("SecurityId foreign key", d.GetProperty("Migration18").GetProperty("Excludes").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("global kill switch", d.GetProperty("NeverInSnapshot").EnumerateArray().Select(e => e.GetString()));
        Assert.False(d.GetProperty("RealPaperModified").GetBoolean());
        Assert.False(d.GetProperty("ProductionModified").GetBoolean());
        Assert.False(d.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(d.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.Equal("none", d.GetProperty("Secrets").GetString());
        Assert.True(File.Exists(Path.Combine(Root(), d.GetProperty("Adr").GetString()!)));
    }

    /// <summary>
    /// The design stage shipped nothing; PAPER-HARDENING-1B-IMPLEMENTATION then added exactly migration 18. The non-shipping
    /// prototype is still referenced by no shipping code (the implementation re-implemented its rules), and the @1 digests
    /// remain.
    /// </summary>
    [Fact]
    public void The_design_stage_shipped_nothing()
    {
        var migrations = Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations"), "2*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();

        // PAPER-REAL-READINESS-DEPLOY-PLAN-1 appends migration 20.
        Assert.Equal(20, migrations.Count);
        Assert.Equal(PaperPersistenceMigration.HardeningId, migrations[16]);
        Assert.Equal(PaperPersistenceMigration.Hardening1BId, migrations[17]);
        Assert.Equal(PaperPersistenceMigration.RealReadiness1Id, migrations[18]);
        Assert.Equal(PaperPersistenceMigration.ReferenceData1Id, migrations[^1]);
        Assert.Equal(20_000L, EfPaperAccountStore.MaxV1RehydrationSequence);

        var sources = Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).Select(File.ReadAllText).ToList();

        Assert.DoesNotContain(sources, s => s.Contains("BoundedHistoryPrototype", StringComparison.Ordinal));
        Assert.Contains(sources, s => s.Contains("\"paper-account-state@1\"", StringComparison.Ordinal));
    }
}
