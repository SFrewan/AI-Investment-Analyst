using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Persistence.Paper;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-PERSISTENCE-1's walls: the migration is governed and never applied by the platform, the deployment manifest pins
/// it, paper storage reaches no network, venue, eligibility or command, a stored table enables nothing, and the migration
/// touches no table outside its declared scope (Gate 6's inputs included).
/// </summary>
public sealed partial class PaperPersistenceRuleTests
{
    private const string Manifest = "declarations/paper-persistence-1-deployment-manifest.json";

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

    /// <summary>The manifest's digest rule: SHA-256 of the UTF-8 bytes (byte-order mark included) with CRLF normalised to LF.</summary>
    private static string Digest(string relative)
    {
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Root(), relative))).Replace("\r\n", "\n", StringComparison.Ordinal);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static IEnumerable<string> ShippingSources() =>
        Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "Migrations" + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    // ---- §1 / §25 / A / S: governance, and no production apply --------------------------------------------------

    [Fact]
    public void A_S_no_shipping_code_applies_a_migration()
    {
        // The EF design-time files are the tooling guard itself: they name migration commands in order to refuse them
        // against the evidence database. Everything else - the API host, the stores, the sources - must not mention one.
        var offenders = ShippingSources()
            .Where(f => !Path.GetFileName(f).StartsWith("DesignTime", StringComparison.Ordinal))
            .Where(f => MigrationCall().IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(offenders);

        // And the tooling guard still refuses ai_investment without its explicit opt-in token.
        var policy = Read("src/AI.Investment.Infrastructure/Persistence/DesignTimeTargetPolicy.cs");

        Assert.Contains("I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE", policy, StringComparison.Ordinal);
        Assert.Contains("\"ai_investment\"", policy, StringComparison.Ordinal);
    }

    [Fact]
    public void The_deployment_manifest_pins_migration_sixteen_as_created_not_deployed()
    {
        using var manifest = JsonDocument.Parse(Read(Manifest));
        var root = manifest.RootElement;
        var migration = root.GetProperty("Migration");

        Assert.Equal("CREATED_NOT_DEPLOYED", root.GetProperty("Classification").GetString());
        Assert.False(root.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.Equal(15, root.GetProperty("CurrentExpectedProductionMigrationCount").GetInt32());
        Assert.Equal(16, root.GetProperty("ExpectedPostDeploymentMigrationCount").GetInt32());
        Assert.Equal(PaperPersistenceMigration.Id, migration.GetProperty("MigrationId").GetString());
        Assert.Equal(Digest(migration.GetProperty("File").GetString()!), migration.GetProperty("FileSha256").GetString());
        Assert.Equal(Digest(migration.GetProperty("DesignerFile").GetString()!), migration.GetProperty("DesignerFileSha256").GetString());
        Assert.Equal("none", root.GetProperty("Secrets").GetString());

        var onDisk = Directory.GetFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure", "Persistence", "Migrations"), "*.cs")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n is not null && !n.EndsWith(".Designer", StringComparison.Ordinal) && n != "AppDbContextModelSnapshot")
            .Order(StringComparer.Ordinal)
            .ToList();

        // PAPER-HARDENING-1A/1B: migration 16 is still the paper schema at position 16; migrations 17 and 18 (each declared by
        // its own manifest) follow it, and nothing else does.
        // PAPER-REAL-READINESS-1 appends migration 19.
        // PAPER-REAL-READINESS-DEPLOY-PLAN-1 appends migration 20.
        Assert.Equal(20, onDisk.Count);
        Assert.Equal(PaperPersistenceMigration.Id, onDisk[15]);
        Assert.Equal(PaperPersistenceMigration.HardeningId, onDisk[16]);
        Assert.Equal(PaperPersistenceMigration.Hardening1BId, onDisk[17]);
        Assert.Equal(PaperPersistenceMigration.RealReadiness1Id, onDisk[18]);
        Assert.Equal(PaperPersistenceMigration.ReferenceData1Id, onDisk[^1]);
        Assert.Equal(root.GetProperty("ExpectedProductionPreState").GetProperty("LastMigrationId").GetString(), onDisk[14]);

        var preconditions = root.GetProperty("Preconditions").EnumerateArray().Select(p => p.GetProperty("OnFailure").GetString()!).ToList();

        Assert.Contains(preconditions, p => p.Contains("LegacyPositionIdentityMigrationRequired", StringComparison.Ordinal));
        Assert.Contains(preconditions, p => p.Contains("no backup", StringComparison.Ordinal));
    }

    [Fact]
    public void The_baseline_correction_is_recorded_and_adds_up()
    {
        using var manifest = JsonDocument.Parse(Read(Manifest));
        var correction = manifest.RootElement.GetProperty("BaselineCorrection");
        var pre = manifest.RootElement.GetProperty("ExpectedProductionPreState");

        Assert.Equal(4608, correction.GetProperty("AuthoritativeMeasurement").GetProperty("ActionExecutions").GetInt32());
        Assert.Equal(4609, correction.GetProperty("AuthoritativeMeasurement").GetProperty("ProcessedActions").GetInt32());
        Assert.Equal(4608, pre.GetProperty("ActionExecutions").GetInt32());
        Assert.Equal(4609, pre.GetProperty("ProcessedActions").GetInt32());
        Assert.False(correction.GetProperty("HistoricalReportEdited").GetBoolean());
        Assert.Equal(4608, correction.GetProperty("CompositionCounts").EnumerateObject().Sum(p => p.Value.GetInt32()));
    }

    /// <summary>R: the migration touches only its declared tables - nothing Gate 6 or the reference model reads.</summary>
    [Fact]
    public void R_the_migration_touches_only_its_declared_tables()
    {
        var up = Read("src/AI.Investment.Infrastructure/Persistence/Migrations/20261103075910_PaperPersistence1.cs");
        var touched = TableArgument().Matches(up).Select(m => m.Groups["t"].Value).ToHashSet(StringComparer.Ordinal);

        string[] allowed =
        [
            "position_events", "ledger_entries", "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries",
            "paper_reconciliation_items", "risk_assessments", "risk_limit_results",
        ];

        Assert.NotEmpty(touched);
        Assert.Subset(allowed.ToHashSet(StringComparer.Ordinal), touched);
        Assert.DoesNotContain("AlterColumn", up, StringComparison.Ordinal);
        Assert.Contains("LegacyPositionIdentityMigrationRequired", up, StringComparison.Ordinal);
    }

    // ---- T / P / O / §19 / §22 ------------------------------------------------------------------------------------

    [Fact]
    public void T_P_paper_storage_reaches_no_network_venue_provider_eligibility_or_command()
    {
        var result = Types.InAssembly(typeof(EfPaperAccountStore).Assembly)
            .That().ResideInNamespace("AI.Investment.Infrastructure.Persistence.Paper")
            .ShouldNot().HaveDependencyOnAny(
                "System.Net.Http", "System.Net.Sockets", "AI.Investment.Infrastructure.Ingestion", "AI.Investment.Application.Ai",
                "AI.Investment.Infrastructure.Ai", "AI.Investment.Domain.Compliance", "AI.Investment.Application.Actions",
                typeof(IPaperExecutionEligibility).FullName!, typeof(PaperExecutionService).FullName!, typeof(IPaperVenue).FullName!,
                typeof(IExecutionVenue).FullName!, typeof(AI.Investment.Application.Abstractions.IKillSwitchAdministration).FullName!)
            .GetResult();

        Assert.Contains(typeof(EfPaperAccountStore), Types.InAssembly(typeof(EfPaperAccountStore).Assembly).That().ResideInNamespace("AI.Investment.Infrastructure.Persistence.Paper").GetTypes());
        Assert.True(result.IsSuccessful, "Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>O / §19 / §21 / §22: no stored column is an eligibility, a strategy, a broker or a live-execution flag.</summary>
    [Fact]
    public void O_no_paper_record_stores_eligibility_strategy_broker_or_live_state()
    {
        var properties = typeof(PaperAccountRecord).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(PaperAccountRecord).Namespace && t.Name.EndsWith("Record", StringComparison.Ordinal))
            .SelectMany(t => t.GetProperties().Select(p => t.Name + "." + p.Name))
            .ToList();

        Assert.True(properties.Count > 60);

        // PAPER-REAL-READINESS-1: a paper order and an RK-1 assessment carry the strategy's IDENTITY (a GUID), which the brief
        // requires to be persisted. Nothing else about a strategy - its enabled or eligible state, its limits, its name - is
        // stored on a paper record; those stay in the registry.
        Assert.Equal(["PaperOrderRecord.StrategyId", "RiskAssessmentRecord.StrategyId"], properties.Where(p => p.Contains("Strategy", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(properties.Where(p => !p.EndsWith(".StrategyId", StringComparison.Ordinal)), p => ForbiddenColumn().IsMatch(p));
    }

    /// <summary>O / §20: storing paper changes no runtime policy. Nothing registers the paper executor, and the persisted source reports Disabled.</summary>
    [Fact]
    public void O_stored_paper_enables_nothing_and_the_runtime_mode_stays_disabled()
    {
        foreach (var file in new[] { "src/AI.Investment.Application/DependencyInjection.cs", "src/AI.Investment.Infrastructure/DependencyInjection.cs", "src/AI.Investment.Api/Program.cs" })
        {
            var source = Read(file);

            Assert.DoesNotContain("PaperExecutionService", source, StringComparison.Ordinal);
            Assert.DoesNotContain("PaperExecutionOptions", source, StringComparison.Ordinal);
            Assert.DoesNotContain("IPaperExecutionEligibility", source, StringComparison.Ordinal);
        }

        var reader = Read("src/AI.Investment.Infrastructure/Persistence/Paper/EfPaperSources.cs");

        // PAPER-ENABLEMENT-1 amends this rule narrowly: the read source reports the RUNTIME's mode - Paper only where the
        // writer guard composed ControlledPaperRuntimeOptions with Mode Paper, Disabled everywhere else (the parameterless
        // composition). A stored account still enables nothing: the mode never comes from stored data, and Live never appears.
        Assert.Contains("new PaperExecutionState(account, _mode)", reader, StringComparison.Ordinal);
        Assert.Contains("_mode = runtime.Mode == ExecutionMode.Paper ? ExecutionMode.Paper : ExecutionMode.Disabled;", reader, StringComparison.Ordinal);
        Assert.Contains(": this(db, store, options, new AI.Investment.Application.Execution.ControlledPaperRuntimeOptions())", reader, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecutionMode.Live", reader, StringComparison.Ordinal);
        Assert.Equal(ExecutionMode.Disabled, new AI.Investment.Application.Execution.ControlledPaperRuntimeOptions().Mode);
        Assert.Equal(ExecutionMode.Disabled, new PaperExecutionOptions().Mode);
    }

    /// <summary>The paper store's options can name an account to observe, and nothing else.</summary>
    [Fact]
    public void The_only_paper_setting_is_which_account_to_observe()
    {
        Assert.Equal([nameof(PaperPersistenceOptions.ObservedAccountId)], typeof(PaperPersistenceOptions).GetProperties().Select(p => p.Name));
    }

    [GeneratedRegex(@"\.Migrate\(|MigrateAsync\(|EnsureCreated|database update|IMigrator")]
    private static partial Regex MigrationCall();

    [GeneratedRegex(@"(?:table: |CreateTable\(\s*name: |DropTable\(\s*name: )""(?<t>[a-z_]+)""")]
    private static partial Regex TableArgument();

    [GeneratedRegex(@"(?i)eligib|strategy|broker|credential|apikey|password|live|halal|compliant")]
    private static partial Regex ForbiddenColumn();
}
