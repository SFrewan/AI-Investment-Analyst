using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-DEPLOY-REVIEW-1: nothing at runtime writes paper state or applies a migration, and the runbook and decision
/// records pin what the review concluded. Failure injections K, R, T.
/// </summary>
public sealed partial class PaperDeployReviewRuleTests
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

    private static List<(string File, string Text)> Sources() =>
    [
        .. Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(f => (Path.GetFileName(f), File.ReadAllText(f))),
    ];

    /// <summary>
    /// §16 / K: no shipping code can invoke a paper or risk write. The only files that name a paper or risk store are the
    /// interfaces, the implementations, the read source (which loads) and the one DI registration.
    /// </summary>
    [Fact]
    public void K_no_runtime_code_writes_paper_or_risk_state()
    {
        // PAPER-ENABLEMENT-1: exactly one runtime writer joins - ControlledPaperRuntime, the governed operator boundary (proposal,
        // policy, authorization window per write; no hosted service, controller or loop reaches it; PaperEnablementRuleTests).
        // PAPER-HARDENING-1B: two more files load through the store and never save through it - the bounded dashboard source
        // (an @2 account's snapshot-and-tail fold) and the operator transition (its in-transaction reload proving equivalence).
        string[] allowed = ["IPaperAccountStore.cs", "IRiskAssessmentStore.cs", "EfPaperAccountStore.cs", "EfPaperSources.cs", "DependencyInjection.cs", "ControlledPaperRuntime.cs",
            "EfPaperOperationsReadSource.cs", "PaperHistoryOperators.cs"];

        foreach (var reader in new[] { "EfPaperOperationsReadSource.cs", "PaperHistoryOperators.cs" })
        {
            var text = Sources().Single(s => s.File == reader).Text;
            Assert.DoesNotMatch(@"EfPaperAccountStore\([^)]*\)\s*\.SaveAsync", text);
            Assert.Matches(@"EfPaperAccountStore\([^)]*\)\s*\.LoadAsync", text);
        }

        var references = Sources().Where(s => StoreReference().IsMatch(Code(s.Text))).Select(s => s.File).Distinct(StringComparer.Ordinal).ToList();

        Assert.Contains("EfPaperAccountStore.cs", references);
        Assert.Empty(references.Except(allowed, StringComparer.Ordinal));

        // In the composition root the stores are registered, never resolved or called.
        var registration = Read("src/AI.Investment.Infrastructure/DependencyInjection.cs");

        var lines = Code(registration).Split('\n').Where(l => StoreReference().IsMatch(l)).ToList();

        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.StartsWith("services.AddScoped<", l.Trim(), StringComparison.Ordinal));
        Assert.DoesNotContain("GetRequiredService<IPaperAccountStore>", registration, StringComparison.Ordinal);
    }

    /// <summary>§15 / §16: no hosted service, and nothing in the API host, touches a paper store or applies a migration.</summary>
    [Fact]
    public void No_hosted_service_or_host_startup_writes_paper_or_migrates()
    {
        var hosted = Sources().Where(s => s.Text.Contains("BackgroundService", StringComparison.Ordinal) || s.Text.Contains("IHostedService", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(hosted);
        Assert.All(hosted, s => Assert.DoesNotMatch(PaperOrMigration(), s.Text));
        Assert.DoesNotMatch(PaperOrMigration(), Read("src/AI.Investment.Api/Program.cs"));
    }

    [Fact]
    public void The_runbook_and_decisions_record_the_review_and_authorise_nothing()
    {
        using var runbook = JsonDocument.Parse(Read("declarations/deployment/paper-persistence-1-runbook.json"));
        using var decisions = JsonDocument.Parse(Read("declarations/deployment/paper-persistence-1-decisions.json"));
        using var manifest = JsonDocument.Parse(Read("declarations/paper-persistence-1-deployment-manifest.json"));

        Assert.False(runbook.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.False(manifest.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.Equal("CREATED_NOT_DEPLOYED", manifest.RootElement.GetProperty("Classification").GetString());
        Assert.Equal(manifest.RootElement.GetProperty("Migration").GetProperty("MigrationId").GetString(), runbook.RootElement.GetProperty("MigrationId").GetString());

        var steps = runbook.RootElement.GetProperty("Steps").EnumerateArray().Select(s => s.GetProperty("Step").GetString()).ToList();

        Assert.Equal(
            ["ConfirmApplicationVersion", "ConfirmTarget", "QuietWriters", "ReadOnlyPreflightCensus", "Backup", "RestoreVerification", "LegacyIdentityPrecondition",
             "PreflightPolicy", "ApplyMigration16", "VerifySchema", "VerifyCounts", "StartApplicationDisabled", "HealthChecks", "DashboardReadChecks",
             "SemanticAndGate6Checks", "RollbackDecision"],
            steps);
        Assert.Equal(
            ["RollbackAllowed", "RollbackRefused", "ForwardFixRequired", "NothingToRollBack"],
            runbook.RootElement.GetProperty("RollbackDecisionMatrix").EnumerateArray().Select(r => r.GetProperty("Decision").GetString()));
        Assert.Equal(
            [("Production", "NOT AUTHORIZED")],
            runbook.RootElement.GetProperty("TargetClasses").EnumerateArray().Where(t => t.GetProperty("Class").GetString() == "Production")
                .Select(t => (t.GetProperty("Class").GetString(), t.GetProperty("Authorization").GetString())));

        var values = decisions.RootElement.GetProperty("Decisions").EnumerateArray().ToDictionary(d => d.GetProperty("Id").GetString()!, d => d.GetProperty("Value").GetString());

        Assert.Equal("DEFERRED_UNTIL_REAL_PAPER_ENABLEMENT", values["PaperSecurityIdForeignKey"]);
        Assert.Equal("DEFERRED_SEPARATE_MIGRATION_IF_REQUIRED", values["LegacyNumericPrecisionExpansion"]);
        Assert.Equal("NO", values["PaperRuntimeWriterWired"]);
        Assert.Equal("DEFERRED_IDENTITY_PREREQUISITE", values["PerStrategyCapStatus"]);

        Assert.DoesNotMatch(Secret(), Read("declarations/deployment/paper-persistence-1-runbook.json"));
        Assert.DoesNotMatch(Secret(), Read("declarations/deployment/paper-persistence-1-decisions.json"));
    }

    /// <summary>Decision 1: the paper SecurityId columns carry no foreign key to securities in the model either.</summary>
    [Fact]
    public void No_paper_security_id_has_a_foreign_key_to_securities_and_precision_is_unwidened()
    {
        var paperConfigurations = Read("src/AI.Investment.Infrastructure/Persistence/Paper/PaperRecordConfigurations.cs");

        Assert.DoesNotContain("HasOne<Security>", paperConfigurations, StringComparison.Ordinal);
        Assert.DoesNotContain("HasOne<Security>", Read("src/AI.Investment.Infrastructure/Persistence/Configurations/PositionEventConfiguration.cs"), StringComparison.Ordinal);

        var ledger = Read("src/AI.Investment.Infrastructure/Persistence/Configurations/LedgerEntryConfiguration.cs");
        var position = Read("src/AI.Investment.Infrastructure/Persistence/Configurations/PositionEventConfiguration.cs");

        Assert.Contains("HasColumnName(\"amount\")\n                .HasPrecision(18, 4)", ledger.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains(".HasPrecision(18, 8)", position, StringComparison.Ordinal);
        Assert.Contains("HasColumnName(\"price\").HasPrecision(18, 4)", position, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\b(I|Ef)(PaperAccountStore|RiskAssessmentStore)\b")]
    private static partial Regex StoreReference();

    [GeneratedRegex(@"PaperAccountStore|RiskAssessmentStore|PaperExecutionService|\.Migrate\(|MigrateAsync|EnsureCreated")]
    private static partial Regex PaperOrMigration();

    [GeneratedRegex(@"(?i)password=|pgpassword=|apikey|api_key|token=|@[a-z0-9-]+\.[a-z]{2,}")]
    private static partial Regex Secret();

    /// <summary>Source without comments: a comment that names a store is documentation, not a call.</summary>
    private static string Code(string source) => Comments().Replace(source, string.Empty);

    [GeneratedRegex(@"/\*.*?\*/|(?<=^|\s)//[^\n]*", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Comments();
}
