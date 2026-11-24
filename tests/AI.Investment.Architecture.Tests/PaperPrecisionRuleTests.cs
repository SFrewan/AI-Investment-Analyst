using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Portfolio;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-PRECISION-1: cost relief has exactly one source - AccountingPrecisionPolicyV1 - so the replayed position and the
/// ledger it posts can never disagree; no float or culture-dependent rounding enters it; the declaration records the
/// sealed policy and that no schema change was made.
/// </summary>
public sealed partial class PaperPrecisionRuleTests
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
    public void Cost_relief_is_computed_only_by_the_policy()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);

            // The old factor-first form: a cost basis multiplied by a quantity ratio.
            Assert.DoesNotMatch(FactorFirst(), text);
        }

        Assert.Contains("AccountingPrecisionPolicyV1.RelievedCost(CostBasis, Quantity, quantity)", Read("src/AI.Investment.Domain/Portfolio/Position.cs"), StringComparison.Ordinal);
        Assert.Contains("AccountingPrecisionPolicyV1.RelievedCost(position.CostBasis, position.Quantity, fill.Quantity)", Read("src/AI.Investment.Domain/Execution/PaperAccount.cs"), StringComparison.Ordinal);
        // PAPER-HARDENING-1B moved the store's precision guard, unchanged, into the shared record mapping the store stages through.
        Assert.Contains("AccountingPrecisionPolicyV1.IsRepresentableAmount", Read("src/AI.Investment.Infrastructure/Persistence/Paper/PaperRecordMapping.cs"), StringComparison.Ordinal);
        Assert.Contains("PaperRecordMapping.PrecisionProblem(s)", Read("src/AI.Investment.Infrastructure/Persistence/Paper/EfPaperAccountStore.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_policy_uses_decimal_and_ToEven_only()
    {
        var policy = Read("src/AI.Investment.Domain/Portfolio/AccountingPrecisionPolicyV1.cs");

        Assert.DoesNotMatch(@"\b(double|float|Convert\.ToDouble|CultureInfo\.CurrentCulture)\b", policy);
        Assert.Equal(MidpointRounding.ToEven, AccountingPrecisionPolicyV1.Rounding);
        Assert.Equal(("accounting-precision@1", 4, 8), (AccountingPrecisionPolicyV1.Version, AccountingPrecisionPolicyV1.AmountScale, AccountingPrecisionPolicyV1.QuantityScale));
    }

    [Fact]
    public void The_declaration_records_the_sealed_policy_and_no_schema_change()
    {
        var text = Read("declarations/deployment/paper-precision-1.json");
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var policy = root.GetProperty("Policy");

        Assert.Equal(AccountingPrecisionPolicyV1.Version, policy.GetProperty("Version").GetString());
        Assert.Equal(AccountingPrecisionPolicyV1.AmountScale, policy.GetProperty("AccountingAmountScale").GetInt32());
        Assert.Equal(AccountingPrecisionPolicyV1.QuantityScale, policy.GetProperty("QuantityScale").GetInt32());
        Assert.Equal("ToEven", policy.GetProperty("MidpointRounding").GetString());
        Assert.False(root.GetProperty("SchemaChangeRequired").GetBoolean());
        Assert.False(root.GetProperty("Migration17Created").GetBoolean());
        Assert.True(root.GetProperty("PrecisionGapResolved").GetBoolean());
        Assert.False(root.GetProperty("SilentDatabaseRoundingAllowed").GetBoolean());
        Assert.True(root.GetProperty("PersistencePrecisionGuardStillActive").GetBoolean());
        Assert.True(root.GetProperty("SyntheticOnly").GetBoolean());
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.Equal("none", root.GetProperty("Secrets").GetString());

        // PAPER-PRECISION-1 added no migration: migration 16 is the paper schema, and the only migration after it is the one a
        // later stage declared (PAPER-HARDENING-1A, migration 17 - declarations/deployment/paper-hardening-1a-manifest.json).
        var migrations = Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations"), "2*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();
        Assert.Equal("20261103075910_PaperPersistence1", migrations[15]);
        Assert.Equal(["20261122131100_PaperHardening1A", "20261123152034_PaperHardening1B", "20261123203502_PaperRealReadiness1", "20261124045601_PaperReferenceData1"], migrations.Skip(16));
    }

    [GeneratedRegex(@"CostBasis\.MultiplyBy\([^)]*/")]
    private static partial Regex FactorFirst();
}
