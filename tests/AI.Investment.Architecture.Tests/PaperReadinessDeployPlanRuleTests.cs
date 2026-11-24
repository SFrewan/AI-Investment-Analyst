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

    [Fact]
    public void Migration_twenty_is_created_not_deployed_with_reviewed_digests()
    {
        var m = Json("declarations/deployment/paper-reference-data-1-manifest.json");

        Assert.Equal("CREATED_NOT_DEPLOYED", m.GetProperty("Classification").GetString());
        Assert.Equal((20, "20261124045601_PaperReferenceData1", "20261123203502_PaperRealReadiness1"),
            (m.GetProperty("Migration").GetProperty("Number").GetInt32(), m.GetProperty("Migration").GetProperty("MigrationId").GetString(), m.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString()));
        Assert.Equal(AI.Investment.Infrastructure.Persistence.Paper.PaperPersistenceMigration.ReferenceData1Id, m.GetProperty("Migration").GetProperty("MigrationId").GetString());
        Assert.True(m.GetProperty("Migration20AppliedToDisposable").GetBoolean());
        Assert.False(m.GetProperty("Migration20AppliedToRealPaper").GetBoolean());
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
