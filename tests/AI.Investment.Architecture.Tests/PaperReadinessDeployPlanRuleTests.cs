using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: migration 20 is created-not-deployed with reviewed digests, policy 5 gives the
/// runtime read-only access to the reference evidence, the export reads Production only in a read-only session, the
/// import never resolves identity by ticker, and the plan declaration keeps real-security execution blocked.
/// </summary>
public sealed class PaperReadinessDeployPlanRuleTests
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

    private static JsonElement Json(string relative)
    {
        using var document = JsonDocument.Parse(Read(relative));

        return document.RootElement.Clone();
    }

    private static string Sha256(string relative) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Root(), relative))).Replace("\r\n", "\n", StringComparison.Ordinal)))).ToLowerInvariant();

    private const string Snapshot = "src/AI.Investment.Infrastructure/ReferenceData/SecurityMasterSnapshot.cs";

    /// <summary>PAPER-REAL-READINESS-DEPLOY-1: the verification needs no approval because the server keeps both sessions read-only.</summary>
    [Fact]
    public void The_readiness_verification_reads_the_target_only_through_read_only_sessions()
    {
        var script = Read("scripts/rollout-paper-environment.ps1");
        var f = script.IndexOf("function Invoke-ReadinessVerify(", StringComparison.Ordinal);
        Assert.True(f > 0);
        var function = script[f..script.IndexOf("function Get-PaperCs(", f, StringComparison.Ordinal)];
        Assert.Contains("$ro = ';Options=-c default_transaction_read_only=on'", function, StringComparison.Ordinal);
        Assert.Contains("(Get-PaperCs $Name 'paper_runtime') + $ro", function, StringComparison.Ordinal);
        Assert.Contains("(Get-PaperCs $Name 'paper_migrator') + $ro", function, StringComparison.Ordinal);
        Assert.DoesNotContain("Invoke-Pg", function, StringComparison.Ordinal);

        var start = script.IndexOf("    'ReadinessVerify' {", StringComparison.Ordinal);
        Assert.True(start > 0);
        var step = script[start..script.IndexOf("    'RehearseReadinessVerify' {", start, StringComparison.Ordinal)];
        Assert.Contains("Invoke-ReadinessVerify $Database 18", step, StringComparison.Ordinal);
        Assert.Contains("Invoke-ReadinessVerify $Database 20", step, StringComparison.Ordinal);
        Assert.DoesNotContain("Invoke-Pg", step, StringComparison.Ordinal);
        Assert.DoesNotContain("Grant-Target", step, StringComparison.Ordinal);
        Assert.DoesNotContain("Invoke-ReviewedApply", step, StringComparison.Ordinal);
        Assert.Contains("$ReadinessMutatingSteps = @('ReadinessApply19', 'ReadinessApply20', 'ReadinessImportReference')", script, StringComparison.Ordinal);

        var rehearsal = Read("tests/AI.Investment.Integration.Tests/Paper/PaperReadinessDeployRehearsalTests.cs");
        Assert.Contains("? \"the verification reads only through READ-ONLY sessions\"", rehearsal, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal(\"on\", await TextAsync(Operator!, \"SHOW transaction_read_only\"));", rehearsal, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal(\"on\", await TextAsync(Runtime!, \"SHOW transaction_read_only\"));", rehearsal, StringComparison.Ordinal);
        Assert.Contains("Assert.False(File.Exists(Record), \"a state record is never overwritten\");", rehearsal, StringComparison.Ordinal);
    }

    [Fact]
    public void Migration_twenty_is_deployed_to_real_paper_only_with_reviewed_digests()
    {
        var m = Json("declarations/deployment/paper-reference-data-1-manifest.json");

        // PAPER-REAL-READINESS-DEPLOY-CLOSE: deployed to ai_investment_paper by PAPER-REAL-READINESS-DEPLOY-1 with the reference
        // import (55 / 55); never to Production; rollback refused; execution still blocked.
        Assert.Equal("DEPLOYED_REAL_PAPER", m.GetProperty("Classification").GetString());
        Assert.Equal("d6879891ff89e781f86573feccdd222bb85bad70", m.GetProperty("RealPaperDeployment").GetProperty("Commit").GetString());
        Assert.Equal(20, m.GetProperty("RealPaperCurrentMigrationCount").GetInt32());
        Assert.False(m.GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
        Assert.True(m.GetProperty("SecurityMasterReference").GetProperty("SecurityMasterReferenceImported").GetBoolean());
        Assert.Equal((55, 55), (m.GetProperty("SecurityMasterReference").GetProperty("ImportedSecurityCount").GetInt32(), m.GetProperty("SecurityMasterReference").GetProperty("SecurityMasterRegistrations").GetInt32()));
        Assert.False(m.GetProperty("NoReturn").GetProperty("Migration20RollbackAllowedAfterImport").GetBoolean());
        Assert.False(m.GetProperty("NoReturn").GetProperty("Migration19RollbackAllowedAfterImport").GetBoolean());
        Assert.StartsWith("STILL BLOCKED", m.GetProperty("RealSecurityExecution").GetString(), StringComparison.Ordinal);
        Assert.Equal((20, "20261124045601_PaperReferenceData1", "20261123203502_PaperRealReadiness1"),
            (m.GetProperty("Migration").GetProperty("Number").GetInt32(), m.GetProperty("Migration").GetProperty("MigrationId").GetString(), m.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString()));
        Assert.Equal(AI.Investment.Infrastructure.Persistence.Paper.PaperPersistenceMigration.ReferenceData1Id, m.GetProperty("Migration").GetProperty("MigrationId").GetString());
        Assert.True(m.GetProperty("Migration20AppliedToDisposable").GetBoolean());
        Assert.True(m.GetProperty("Migration20AppliedToRealPaper").GetBoolean());
        Assert.False(m.GetProperty("Migration20AppliedToProduction").GetBoolean());
        Assert.False(m.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.False(m.GetProperty("RealPaperApplyAuthorized").GetBoolean());
        Assert.Equal("PaperReferenceData1RollbackRefused", m.GetProperty("Rollback").GetProperty("Code").GetString());

        foreach (var (file, digest) in new[]
        {
            (m.GetProperty("Migration").GetProperty("File"), m.GetProperty("Migration").GetProperty("FileSha256")),
            (m.GetProperty("Migration").GetProperty("DesignerFile"), m.GetProperty("Migration").GetProperty("DesignerFileSha256")),
            (m.GetProperty("ReviewedScripts").GetProperty("Up").GetProperty("Path"), m.GetProperty("ReviewedScripts").GetProperty("Up").GetProperty("Sha256")),
            (m.GetProperty("ReviewedScripts").GetProperty("Down").GetProperty("Path"), m.GetProperty("ReviewedScripts").GetProperty("Down").GetProperty("Sha256")),
            (m.GetProperty("RuntimePrivilegePolicy").GetProperty("Path"), m.GetProperty("RuntimePrivilegePolicy").GetProperty("Sha256")),
        })
        {
            Assert.Equal(digest.GetString(), Sha256(file.GetString()!));
        }

        var up = Read("declarations/deployment/paper-reference-data-1-migration-19-to-20.sql");
        Assert.Contains("PaperReferenceAppendOnly", up, StringComparison.Ordinal);
        Assert.Contains("fk_paper_security_reference_versions_securities", up, StringComparison.Ordinal);
        Assert.Contains("PaperReferenceData1RollbackRefused", Read("declarations/deployment/paper-reference-data-1-migration-20-to-19.sql"), StringComparison.Ordinal);
    }

    [Fact]
    public void Policy_five_gives_the_runtime_only_select_on_the_reference_evidence_and_the_security_master()
    {
        var policy = Json("declarations/deployment/paper-reference-data-1-runtime-privileges.json");
        Assert.Equal(5, policy.GetProperty("PolicyVersion").GetInt32());

        foreach (var name in new[] { "paper_reference_snapshots", "paper_security_reference_versions", "paper_instruments", "securities", "companies", "security_identifiers" })
        {
            var table = policy.GetProperty("Tables").EnumerateArray().SingleOrDefault(t => t.GetProperty("Table").GetString() == name);

            if (table.ValueKind == JsonValueKind.Undefined)
            {
                Assert.True(name is "companies" or "security_identifiers", name + " missing from policy 5");
                continue;
            }

            Assert.False(table.GetProperty("Insert").GetBoolean(), name);
            Assert.Empty(table.GetProperty("UpdateColumns").EnumerateArray());
        }
    }

    [Fact]
    public void The_export_reads_production_only_in_a_read_only_session_and_never_writes()
    {
        var source = Read(Snapshot);
        var exporter = source[source.IndexOf("public static class SecurityMasterExporter", StringComparison.Ordinal)..source.IndexOf("public static class SecurityMasterImporter", StringComparison.Ordinal)];

        Assert.Contains("SHOW transaction_read_only", exporter, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"""[^""]*\b(INSERT INTO|UPDATE \w+ SET|DELETE FROM|TRUNCATE|ALTER TABLE|CREATE TABLE|DROP |GRANT )"), exporter);
    }

    [Fact]
    public void The_import_resolves_identity_by_id_never_by_ticker_or_symbol()
    {
        var source = Read(Snapshot);
        var importer = source[source.IndexOf("public static class SecurityMasterImporter", StringComparison.Ordinal)..];

        // Every SQL lookup keys on an id; no identifier value, display symbol or name is ever a WHERE / JOIN key.
        Assert.DoesNotMatch(new Regex(@"WHERE [^""]*\b(value|display_symbol|name|cik)\s*="), importer);
        Assert.DoesNotMatch(new Regex(@"JOIN [^""]*\bvalue\b"), importer);

        // The one ticker read is the display label, used only for the registry's display_symbol.
        Assert.Single(Regex.Matches(importer, @"SecurityIdentifierKind\.Ticker"));
        Assert.Contains("private static string Display(SnapshotSecurity s)", importer, StringComparison.Ordinal);
    }

    [Fact]
    public void The_plan_declaration_keeps_real_security_execution_blocked()
    {
        var d = Json("declarations/deployment/paper-real-readiness-deploy-plan-1.json");
        var flags = d.GetProperty("ReadinessFlags");

        foreach (var yes in new[] { "PlanOnly", "Migration19ExactIdVerified", "Migration19ReviewedSqlVerified", "SecurityMasterExportDesigned", "SecurityMasterImportDesigned",
            "SecurityMasterPointInTimePreserved", "ProductionReadOnlySource", "DedicatedRealSecurityPaperAccountDesigned", "DisposableMigration19RehearsalGreen",
            "SecurityMasterImportRehearsalGreen", "RealSecurityWall55Of55", "InstrumentClassModelResolved", "RealStrategyPolicyDesigned" })
        {
            Assert.True(flags.GetProperty(yes).GetString() == "YES", yes);
        }

        foreach (var no in new[] { "RealPaperWrite", "ProductionWrite", "DedicatedRealSecurityPaperAccountCreated", "RealStrategyRiskValuesApproved",
            "ProjectContactDeploymentValueAvailable", "RealSecurityPaperEnabled", "LiveVenueEnabled", "InstrumentClassSourceResolved" })
        {
            Assert.True(flags.GetProperty(no).GetString() == "NO", no);
        }

        Assert.Equal("PENDING", flags.GetProperty("QualifiedExternalShariahApproval").GetString());
        Assert.Equal("OWNER_DECISION_REQUIRED", d.GetProperty("DedicatedAccount").GetProperty("InitialPaperCapital").GetString());
        Assert.Equal("OWNER_INPUT_REQUIRED", d.GetProperty("ProjectContactDeploymentValue").GetString());
        Assert.Equal("AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19", d.GetProperty("FutureApproval").GetProperty("Token").GetString());
        Assert.DoesNotMatch(new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+\.[A-Za-z]{2,}"), d.GetRawText());
    }
}
