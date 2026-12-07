using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-REAL-READINESS-1: the outbound contact is a non-personal project contact with no fallback, the provider fails closed
/// without one, no personal identifier reaches a header, URL, log or declaration, and the strategy and identity walls hold
/// in the shipping composition.
/// </summary>
public sealed partial class PaperRealReadinessRuleTests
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

    private static readonly string[] MatrixStatuses = ["READY", "BLOCKED", "NOT_APPLICABLE", "NOT_EVALUABLE"];

    // Built by concatenation so that no personal-mailbox address literal exists in this file either.
    private static string Personal(string domain) => "someone" + "@" + domain;

    [Theory]
    [InlineData("gmail.com")]
    [InlineData("googlemail.com")]
    [InlineData("outlook.com")]
    [InlineData("hotmail.co.uk")]
    [InlineData("yahoo.fr")]
    [InlineData("icloud.com")]
    [InlineData("proton.me")]
    public void A_personal_mailbox_is_never_a_project_contact(string domain)
    {
        var evaluation = ProjectContactPolicy.Evaluate("AI-Investment-Analyst", Personal(domain));

        Assert.Equal(ProjectContactStatus.PersonalMailboxDomain, evaluation.Status);
        Assert.DoesNotContain("someone", evaluation.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(domain, evaluation.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_project_contact_fails_closed_and_carries_no_value_in_its_reason()
    {
        Assert.Equal(ProjectContactStatus.Missing, ProjectContactPolicy.Evaluate(null, "ops@project.example").Status);
        Assert.Equal(ProjectContactStatus.Missing, ProjectContactPolicy.Evaluate("Project", " ").Status);
        Assert.Equal(ProjectContactStatus.Invalid, ProjectContactPolicy.Evaluate("Project", "not-an-address").Status);
        Assert.Equal(ProjectContactStatus.Invalid, ProjectContactPolicy.Evaluate("ops@project.example", "ops@project.example").Status);
        Assert.Equal(ProjectContactStatus.Invalid, ProjectContactPolicy.Evaluate("Project", "ops@project.example", "http://project.example").Status);
        Assert.Equal(ProjectContactStatus.WebsiteDomainMismatch, ProjectContactPolicy.Evaluate("Project", "ops@project.example", "https://elsewhere.example").Status);
        Assert.Equal(ProjectContactStatus.Configured, ProjectContactPolicy.Evaluate("Project", "ops@project.example", "https://www.project.example/about").Status);
        Assert.Equal(ProjectContactStatus.Configured, ProjectContactPolicy.Evaluate("Project", "ops@project.example").Status);
    }

    [Fact]
    public void An_enabled_sec_connector_with_a_personal_contact_does_not_validate_and_is_not_registered()
    {
        var personal = new SecEdgarOptions { Enabled = true, ApplicationName = "AI-Investment-Analyst", ContactEmail = Personal("gmail.com") };
        var results = personal.Validate(new ValidationContext(personal)).ToList();

        Assert.Contains(results, r => r.ErrorMessage!.Contains("project-contact.personal-mailbox-domain", StringComparison.Ordinal));
        Assert.DoesNotContain(results, r => r.ErrorMessage!.Contains("someone", StringComparison.Ordinal));
        Assert.False(personal.Contact.Configured);

        var project = new SecEdgarOptions { Enabled = true, ApplicationName = "AI-Investment-Analyst", ContactEmail = "ops@project.example" };
        Assert.Empty(project.Validate(new ValidationContext(project)));

        // The registration itself refuses a non-configured contact before any HttpClient exists.
        var registration = Read("src/AI.Investment.Infrastructure/DependencyInjection.cs");
        var sec = registration[registration.IndexOf("private static void AddSecEdgar(", StringComparison.Ordinal)..];
        Assert.True(sec.IndexOf("ProjectContactPolicy.Evaluate(", StringComparison.Ordinal) < sec.IndexOf("AddHttpClient<SecEdgarProvider>", StringComparison.Ordinal));
    }

    /// <summary>SEC-TARGETED-ACQUISITION-1: configuration can approve one exact mailbox under the project's name, and nothing wider.</summary>
    [Fact]
    public void The_owner_approved_mailbox_exception_covers_one_exact_address_and_name()
    {
        const string Name = ProjectContactPolicy.OwnerApprovedProjectName;
        var approved = Personal("gmail.com");
        var digest = ProjectContactPolicy.MailboxDigest(approved);
        ProjectContactStatus Status(string? name, string email, string? sha, string? website = null) => ProjectContactPolicy.Evaluate(name, email, website, sha).Status;

        Assert.Equal("AI Investment Analyst", Name);
        Assert.Equal(ProjectContactStatus.Configured, Status(Name, approved, digest));

        // Another mailbox, another free-mail domain, no approval, or a malformed one.
        Assert.Equal(ProjectContactStatus.PersonalMailboxDomain, Status(Name, "x" + approved, digest));
        Assert.Equal(ProjectContactStatus.PersonalMailboxDomain, Status(Name, Personal("outlook.com"), digest));
        foreach (var sha in new[] { null, "", " ", "*", "gmail.com", approved, digest[..63], digest.ToUpperInvariant() })
        {
            Assert.Equal(ProjectContactStatus.PersonalMailboxDomain, Status(Name, approved, sha));
        }

        // Another application name, and every other rule.
        Assert.Equal(ProjectContactStatus.PersonalMailboxDomain, Status("AI-Investment-Analyst", approved, digest));
        Assert.Equal(ProjectContactStatus.Missing, Status(null, approved, digest));
        Assert.Equal(ProjectContactStatus.Missing, Status(Name, " ", digest));
        Assert.Equal(ProjectContactStatus.WebsiteDomainMismatch, Status(Name, approved, digest, "https://project.example"));

        var options = new SecEdgarOptions { Enabled = true, ApplicationName = Name, ContactEmail = approved, OwnerApprovedContactSha256 = digest };
        Assert.Empty(options.Validate(new ValidationContext(options)));

        // The approval is configuration: the tracked settings carry none.
        foreach (var settings in Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Api"), "appsettings*.json"))
        {
            Assert.DoesNotContain("OwnerApprovedContactSha256", File.ReadAllText(settings), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void No_outbound_identity_falls_back_to_a_person_a_machine_or_a_git_identity()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src", "AI.Investment.Infrastructure"), "*.cs", SearchOption.AllDirectories)
                     .Where(f => f.Contains(Path.DirectorySeparatorChar + "Configuration" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                         || f.Contains(Path.DirectorySeparatorChar + "Ingestion" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(IdentityFallback(), text);
        }
    }

    [Fact]
    public void The_eodhd_clients_do_not_log_request_uris_that_carry_the_api_token()
    {
        var registration = Read("src/AI.Investment.Infrastructure/DependencyInjection.cs");
        var start = registration.IndexOf("private static void AddEodhd(", StringComparison.Ordinal);
        var stop = registration.IndexOf("\n    private static void ", start + 1, StringComparison.Ordinal);
        var eodhd = registration[start..stop];

        Assert.Equal(2, AddHttpClient().Matches(eodhd).Count);
        Assert.Equal(2, RemoveAllLoggers().Matches(eodhd).Count);
    }

    [Fact]
    public void No_personal_mailbox_address_appears_in_source_tests_declarations_scripts_or_docs()
    {
        var offenders = new List<string>();

        foreach (var directory in new[] { "src", "tests", "declarations", "scripts", "docs", "tools" })
        {
            var path = Path.Combine(Root(), directory);

            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                         .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                             && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                             && !f.Contains(Path.DirectorySeparatorChar + "archive" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                             // The operator's git-ignored local settings file is never tracked or shipped.
                             && !f.EndsWith("verify.local.ps1", StringComparison.Ordinal)
                             && f.EndsWith(".cs", StringComparison.Ordinal) | f.EndsWith(".json", StringComparison.Ordinal) | f.EndsWith(".ps1", StringComparison.Ordinal)
                                | f.EndsWith(".md", StringComparison.Ordinal) | f.EndsWith(".razor", StringComparison.Ordinal) | f.EndsWith(".cmd", StringComparison.Ordinal)))
            {
                if (PersonalMailbox().IsMatch(File.ReadAllText(file)))
                {
                    offenders.Add(Path.GetRelativePath(Root(), file));
                }
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void The_shipping_composition_requires_a_strategy_and_no_declared_strategy_is_live_eligible()
    {
        var declaration = ControlledPaperDeclaration.Load(Path.Combine(Root(), "declarations", "deployment", "paper-enablement-1-controlled-paper.json"));
        var strategy = Assert.Single(declaration.Strategies.Strategies);

        Assert.Equal("controlled-synthetic", strategy.StrategyKey);
        Assert.True(strategy.Enabled && strategy.PaperEligible);
        Assert.False(strategy.LiveEligible);
        Assert.All(new decimal?[] { strategy.Limits.MaxGrossNotional, strategy.Limits.MaxSingleSecurityExposure, strategy.Limits.MaxDailyNewNotional },
            limit => Assert.True(limit <= declaration.InitialFunding));

        // The composition always hands the registry to the runtime; the runtime refuses a new order without a strategy then.
        Assert.Contains("Strategies = declaration.Strategies,", Read("src/AI.Investment.Infrastructure/Execution/ControlledPaperDeclaration.cs"), StringComparison.Ordinal);
        var runtime = Read("src/AI.Investment.Application/Execution/ControlledPaperRuntime.cs");
        Assert.True(runtime.IndexOf("registry.Resolve(command.StrategyId)", StringComparison.Ordinal) < runtime.IndexOf("new PaperExecutionService(", StringComparison.Ordinal));

        // A declaration that tries to make a strategy live-eligible is refused at load.
        var live = Read("declarations/deployment/paper-enablement-1-controlled-paper.json").Replace("\"LiveEligible\": false", "\"LiveEligible\": true", StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => ControlledPaperDeclaration.Parse(live, requireDigests: true));
    }

    [Fact]
    public void Real_security_eligibility_has_no_passing_shariah_branch_and_no_ai_input()
    {
        var source = Read("src/AI.Investment.Domain/Execution/RealSecurityEligibility.cs");
        var shariah = source[source.IndexOf("private static RealSecurityGateResult Shariah(", StringComparison.Ordinal)..];

        // Every arm of the Shari'ah gate fails today; passing needs a new, qualified-authority basis in a later governed stage.
        Assert.DoesNotContain("RealSecurityGateStatus.Pass", shariah[..shariah.IndexOf("};", StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?i)\b(Ai|Llm|Model|Classifier|Screener)\b", source[source.IndexOf("public sealed record RealSecurityEligibilityFacts(", StringComparison.Ordinal)..source.IndexOf("public sealed record RealSecurityEligibilityBreakdown(", StringComparison.Ordinal)]);
        Assert.False(RealSecurityEligibilityBreakdown.AuthorizesExecution);
    }

    private static System.Text.Json.JsonElement Json(string relative)
    {
        using var document = System.Text.Json.JsonDocument.Parse(Read(relative).TrimStart('﻿'));

        return document.RootElement.Clone();
    }

    private static string Sha256(string relative) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Root(), relative))).Replace("\r\n", "\n", StringComparison.Ordinal)))).ToLowerInvariant();

    [Fact]
    public void Migration_nineteen_is_deployed_to_real_paper_only_with_reviewed_digests()
    {
        var m = Json("declarations/deployment/paper-real-readiness-1-manifest.json");

        // PAPER-REAL-READINESS-DEPLOY-CLOSE: deployed to ai_investment_paper by PAPER-REAL-READINESS-DEPLOY-1; never to Production;
        // the reference import made its rollback refused.
        Assert.Equal("DEPLOYED_REAL_PAPER", m.GetProperty("Classification").GetString());
        Assert.Equal("d6879891ff89e781f86573feccdd222bb85bad70", m.GetProperty("RealPaperDeployment").GetProperty("Commit").GetString());
        Assert.Equal(20, m.GetProperty("RealPaperCurrentMigrationCount").GetInt32());
        Assert.False(m.GetProperty("Rollback").GetProperty("RollbackAllowed").GetBoolean());
        Assert.False(m.GetProperty("NoReturn").GetProperty("Migration19RollbackAllowedAfterImport").GetBoolean());
        Assert.StartsWith("STILL BLOCKED", m.GetProperty("RealSecurityExecution").GetString(), StringComparison.Ordinal);
        Assert.Equal((19, "20261123203502_PaperRealReadiness1", "20261123152034_PaperHardening1B"),
            (m.GetProperty("Migration").GetProperty("Number").GetInt32(), m.GetProperty("Migration").GetProperty("MigrationId").GetString(), m.GetProperty("Migration").GetProperty("PreviousMigrationId").GetString()));
        Assert.Equal(AI.Investment.Infrastructure.Persistence.Paper.PaperPersistenceMigration.RealReadiness1Id, m.GetProperty("Migration").GetProperty("MigrationId").GetString());
        Assert.True(m.GetProperty("Migration19AppliedToDisposable").GetBoolean());
        Assert.True(m.GetProperty("Migration19AppliedToRealPaper").GetBoolean());
        Assert.False(m.GetProperty("Migration19AppliedToProduction").GetBoolean());
        Assert.False(m.GetProperty("ProductionApplyAuthorized").GetBoolean());
        Assert.False(m.GetProperty("RealPaperApplyAuthorized").GetBoolean());
        Assert.All(m.GetProperty("EconomicSafety").EnumerateObject(), p => Assert.False(p.Value.GetBoolean(), p.Name));
        Assert.Equal("PaperRealReadiness1RollbackRefused", m.GetProperty("Rollback").GetProperty("Code").GetString());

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

        // The reviewed up script installs the registry guards; the down script carries the rollback refusal.
        var up = Read("declarations/deployment/paper-real-readiness-1-migration-18-to-19.sql");
        Assert.Contains("fk_paper_orders_paper_instruments", up, StringComparison.Ordinal);
        Assert.Contains("SECURITY DEFINER SET search_path = public", up, StringComparison.Ordinal);
        Assert.Contains("PaperRealReadiness1RollbackRefused", Read("declarations/deployment/paper-real-readiness-1-migration-19-to-18.sql"), StringComparison.Ordinal);

        // Policy 4 grants paper_runtime no write on the registry.
        var registry = Json("declarations/deployment/paper-real-readiness-1-runtime-privileges.json").GetProperty("Tables").EnumerateArray().Single(t => t.GetProperty("Table").GetString() == "paper_instruments");
        Assert.True(registry.GetProperty("Select").GetBoolean());
        Assert.False(registry.GetProperty("Insert").GetBoolean());
        Assert.Empty(registry.GetProperty("UpdateColumns").EnumerateArray());
    }

    [Fact]
    public void The_readiness_declaration_keeps_real_security_execution_blocked_and_names_every_blocker()
    {
        var root = Json("declarations/deployment/paper-real-readiness-1.json");
        var flags = root.GetProperty("ReadinessFlags");

        foreach (var (flag, value) in new Dictionary<string, string>
        {
            ["ArbitraryGuidExecutable"] = "NO", ["HistoricalStrategyFabrication"] = "NO", ["RealSecurityExecutionStillBlocked"] = "YES",
            ["QualifiedExternalShariahApproval"] = "PENDING", ["RealSecurityBlockedByShariah"] = "YES", ["PersonalIdentifierFallbackAllowed"] = "NO",
            ["ExternalProviderNetworkEnabled"] = "NO", ["RealSecurityPaperEnabled"] = "NO", ["LiveVenueEnabled"] = "NO", ["MigrationAppliedToRealPaper"] = "NO",
            ["MigrationAppliedToProduction"] = "NO", ["ProductionWrite"] = "NO", ["ProductionMigrationCount"] = "15", ["RealPaperMigrationCount"] = "18",
            ["StrategyIdRequiredForNewExecution"] = "YES", ["AccountAndStrategyRiskBothRequired"] = "YES", ["RealSecurityDatabaseIntegrityEnforced"] = "YES",
        })
        {
            Assert.Equal(value, flags.GetProperty(flag).GetString());
        }

        var matrix = root.GetProperty("ReadinessMatrix").EnumerateArray().ToList();
        Assert.All(matrix, row => Assert.Contains(row.GetProperty("Status").GetString(), MatrixStatuses));
        Assert.All(matrix, row => Assert.Matches("^[A-Z][A-Za-z0-9]+$", row.GetProperty("Reason").GetString()!));
        Assert.Equal(
            ["Broker/Execution", "Environment", "Identity", "Market Data", "Network Configuration", "Operations", "Portfolio Safety", "Reconciliation", "Risk", "Shari'ah", "Strategy Risk"],
            matrix.Select(r => r.GetProperty("Category").GetString()!).Distinct().Order(StringComparer.Ordinal));

        string Status(string reason) => matrix.Single(r => r.GetProperty("Reason").GetString() == reason).GetProperty("Status").GetString()!;
        Assert.Equal("BLOCKED", Status("QualifiedExternalShariahApprovalPending"));
        Assert.Equal("BLOCKED", Status("RealSecurityPaperSwitchFalse"));
        Assert.Equal("BLOCKED", Status("LiveVenueDisabled"));
        Assert.Equal("NOT_APPLICABLE", Status("BrokerExecutionNotConfigured"));
        Assert.Equal("BLOCKED", Status("OutboundProviderNetworkDisabled"));
        Assert.Equal("DEDICATED_ACCOUNT", root.GetProperty("RealSecurityPaperAccount").GetProperty("Decision").GetString());
        Assert.False(root.GetProperty("RealSecurityPaperAccount").GetProperty("CreatedInThisStage").GetBoolean());
        Assert.DoesNotMatch(PersonalMailbox(), Read("declarations/deployment/paper-real-readiness-1.json"));
    }

    [GeneratedRegex(@"AddHttpClient<")]
    private static partial Regex AddHttpClient();

    [GeneratedRegex(@"\.RemoveAllLoggers\(\)")]
    private static partial Regex RemoveAllLoggers();

    [GeneratedRegex(@"Environment\.UserName|Environment\.MachineName|WindowsIdentity|git\s+config|user\.email|GetEnvironmentVariable\(""(USERNAME|USER|USERPROFILE|COMPUTERNAME)""\)")]
    private static partial Regex IdentityFallback();

    [GeneratedRegex(@"(?i)[A-Za-z0-9._%+-]+@(gmail|googlemail|outlook|hotmail|yahoo|icloud|protonmail|proton)\.[a-z]{2,}")]
    private static partial Regex PersonalMailbox();
}
