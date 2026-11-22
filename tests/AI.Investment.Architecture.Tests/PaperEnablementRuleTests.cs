using System.Text.Json;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-ENABLEMENT-1's walls: the writer exists only in a ControlledPaperEnvironment whose guard passes with Paper mode
/// and the writer flag; it can trade only declared controlled-paper instruments, whose reserved identities can never be a
/// real security; it can never imply real-security paper or Live; and it runs only when asked.
/// </summary>
public sealed class PaperEnablementRuleTests
{
    private const string Declaration = "declarations/deployment/paper-enablement-1-controlled-paper.json";

    private const string PaperConnection = "Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_runtime";

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string DeclarationPath => Path.Combine(Root(), Declaration);

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(g => new KeyValuePair<string, string?>(g.Key, g.Last().Value))).Build();

    private static (string, string?)[] EnabledPaper(params (string, string?)[] extra) =>
    [
        (PaperEnvironmentOptions.ClassKey, nameof(EnvironmentClass.ControlledPaperEnvironment)),
        ("PaperEnvironment:DatabaseConnection", PaperConnection),
        ("PaperEnvironment:ExecutionMode", "Paper"),
        ("PaperEnvironment:PaperRuntimeWriterEnabled", "true"),
        ("PaperEnvironment:ClusterSystemIdentifier", "7703897153962947100"),
        ("PaperEnvironment:ControlledPaperDeclarationPath", DeclarationPath),
        .. extra,
    ];

    // ---- the declaration ---------------------------------------------------------------------------------------

    [Fact]
    public void The_declaration_loads_with_pinned_snapshot_digests_three_reserved_instruments_and_synthetic_capital_only()
    {
        var json = File.ReadAllText(DeclarationPath);
        var computed = ControlledPaperDeclaration.ComputeSnapshotDigests(json);

        using (var document = JsonDocument.Parse(json))
        {
            var pinned = document.RootElement.GetProperty("MarketSnapshotDigests").EnumerateObject().ToDictionary(p => long.Parse(p.Name, System.Globalization.CultureInfo.InvariantCulture), p => p.Value.GetString());

            Assert.True(computed.Count == pinned.Count && computed.All(c => pinned.GetValueOrDefault(c.Key) == c.Value),
                "pin these: " + string.Join(", ", computed.Select(c => $"\"{c.Key}\": \"{c.Value}\"")));

            var account = document.RootElement.GetProperty("Account");
            Assert.True(account.GetProperty("SyntheticCapital").GetBoolean());
            Assert.False(account.GetProperty("RealMoney").GetBoolean());
            Assert.False(account.GetProperty("Margin").GetBoolean());
            Assert.Equal("none", document.RootElement.GetProperty("Secrets").GetString());
        }

        var declaration = ControlledPaperDeclaration.Load(DeclarationPath);

        Assert.Equal("controlled-paper-synthetic-1", declaration.AccountId);
        Assert.Equal(100_000m, declaration.InitialFunding);
        Assert.Equal(3, declaration.Instruments.Count);
        Assert.All(declaration.Instruments.Keys, id => Assert.True(ControlledPaperInstrument.IsReservedIdentity(id)));
        Assert.All(declaration.Instruments.Keys, id => Assert.Equal('0', id.Value.ToString("D")[14]));
    }

    [Fact]
    public void A_declaration_naming_a_real_shaped_identity_as_an_instrument_is_refused()
    {
        var json = File.ReadAllText(DeclarationPath).Replace("c0a7ed00-0000-0000-0000-000000000003", "4e1d5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b8", StringComparison.Ordinal);

        Assert.ThrowsAny<Exception>(() => ControlledPaperDeclaration.Parse(json, requireDigests: false));
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainValidationException>(() => ControlledPaperInstrument.Declare(SecurityId.New(), "X", "X"));
    }

    [Fact]
    public void The_stage_declaration_records_synthetic_only_paper_with_real_security_and_live_off()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "declarations/deployment/paper-enablement-1.json"));
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        Assert.Equal(("ControlledPaperEnvironment", "ai_investment_paper", 5433), (root.GetProperty("EnvironmentClass").GetString(), root.GetProperty("DatabaseLogicalName").GetString(), root.GetProperty("Port").GetInt32()));
        Assert.False(root.GetProperty("Production").GetBoolean());
        Assert.True(root.GetProperty("SyntheticOnly").GetBoolean());
        Assert.Equal("Paper", root.GetProperty("ExecutionMode").GetString());
        Assert.True(root.GetProperty("PaperRuntimeWriterEnabled").GetBoolean());
        Assert.False(root.GetProperty("RealSecurityPaperEnabled").GetBoolean());
        Assert.False(root.GetProperty("LiveVenueEnabled").GetBoolean());
        Assert.False(root.GetProperty("ExternalProviderAcquisitionEnabled").GetBoolean());
        Assert.False(root.GetProperty("EligibilityAuthority").GetProperty("ArbitrarySyntheticGuidAllowed").GetBoolean());
        Assert.False(root.GetProperty("SharedTableGuard").GetProperty("DatabaseLevelPaperMarkerRoleEnforcement").GetBoolean());
        Assert.True(root.GetProperty("SharedTableGuard").GetProperty("RealSecurityPaperEnablementBlockedUntilSharedTableGuardReviewed").GetBoolean());
        Assert.Equal("REQUIRED", root.GetProperty("CarriedBlockers").GetProperty("FinalShariahExecutionGate").GetString());
        Assert.Equal("none", root.GetProperty("Secrets").GetString());
        Assert.DoesNotContain("Password=", text, StringComparison.OrdinalIgnoreCase);
    }

    // ---- eligibility -----------------------------------------------------------------------------------------

    [Fact]
    public void Only_declared_reserved_instruments_are_eligible_and_every_other_identity_gets_the_blocking_gate()
    {
        var eligibility = new ControlledPaperInstrumentEligibility(ControlledPaperDeclaration.Load(DeclarationPath));

        var declared = eligibility.Evaluate(new SecurityId(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001")));
        Assert.True(declared.Eligible);
        Assert.Equal(PaperEligibilityBasis.ControlledPaperDeclaredInstrument, declared.Basis);
        Assert.False(declared.IsTestOnlyFixture);

        // An undeclared reserved identity, and a thousand arbitrary version-4 GUIDs (the shape of every real security).
        foreach (var id in new[] { new SecurityId(Guid.Parse("c0a7ed00-0000-0000-0000-000000000009")) }.Concat(Enumerable.Range(0, 1000).Select(_ => SecurityId.New())))
        {
            var answer = eligibility.Evaluate(id);

            Assert.False(answer.Eligible);
            Assert.Equal(new FinalShariahExecutionEligibilityGate().Evaluate(id), answer);
        }
    }

    [Fact]
    public void Shipping_eligibility_sources_are_the_blocking_gate_and_the_declared_instrument_source_only()
    {
        var sources = new[] { typeof(PaperAccount).Assembly, typeof(PaperExecutionService).Assembly, typeof(SimulatedVenue).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IPaperExecutionEligibility).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal([typeof(ControlledPaperInstrumentEligibility), typeof(FinalShariahExecutionEligibilityGate)], sources);

        // Neither can be swayed by research, compliance interpretation or scoring.
        var result = Types.InAssembly(typeof(SimulatedVenue).Assembly)
            .That().HaveNameStartingWith("ControlledPaper")
            .ShouldNot().HaveDependencyOnAny("AI.Investment.Domain.Compliance", "AI.Investment.Domain.Research", "AI.Investment.Domain.Opportunities.Scoring", "System.Net")
            .GetResult();

        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }

    // ---- the environment wall -----------------------------------------------------------------------------------

    [Fact]
    public void The_writer_is_enabled_only_for_a_controlled_paper_environment_with_paper_mode_and_the_writer_flag_together()
    {
        Assert.True(PaperEnvironmentGuard.WriterEnabled(Config(EnabledPaper())));
        Assert.Equal(ExecutionMode.Paper, ControlledPaperComposition.From(Config(EnabledPaper())).Options.Mode);

        // One boolean alone never enables it.
        Assert.False(PaperEnvironmentGuard.WriterEnabled(Config(EnabledPaper(("PaperEnvironment:ExecutionMode", "Disabled")))));
        Assert.False(PaperEnvironmentGuard.WriterEnabled(Config(EnabledPaper(("PaperEnvironment:PaperRuntimeWriterEnabled", "false")))));

        // Development, Test, Production and an undeclared host can never enable it.
        foreach (var environment in new[] { "Development", "Test", "Production", "Unknown", "" })
        {
            var config = Config(EnabledPaper((PaperEnvironmentOptions.ClassKey, environment)));

            Assert.False(PaperEnvironmentGuard.WriterEnabled(config));
            Assert.Equal(ExecutionMode.Disabled, ControlledPaperComposition.From(config).Options.Mode);
            Assert.IsType<FinalShariahExecutionEligibilityGate>(ControlledPaperComposition.From(config).Eligibility);
        }

        Assert.Contains(PaperEnvironmentGuard.PaperSettingsOutsidePaperEnvironment, PaperEnvironmentGuard.Evaluate(
            EnvironmentClass.Development, new PaperEnvironmentOptions { PaperRuntimeWriterEnabled = true, ExecutionMode = "Paper" }, null));
    }

    [Theory]
    [InlineData("PaperEnvironment:ClusterSystemIdentifier", "", PaperEnvironmentGuard.PaperWriterIdentityUndeclared)]
    [InlineData("PaperEnvironment:ControlledPaperDeclarationPath", "", PaperEnvironmentGuard.PaperWriterIdentityUndeclared)]
    [InlineData("PaperEnvironment:DatabaseConnection", "Host=127.0.0.1;Port=5432;Database=ai_investment_paper;Username=paper_runtime", PaperEnvironmentGuard.PaperWriterTargetNotPaperCluster)]
    [InlineData("PaperEnvironment:DatabaseConnection", "Host=127.0.0.1;Port=5433;Database=ai_investment;Username=paper_runtime", PaperEnvironmentGuard.ProductionDatabaseName)]
    [InlineData("PaperEnvironment:RealSecurityPaperEnabled", "true", PaperEnvironmentGuard.RealSecurityPaperEnabled)]
    [InlineData("PaperEnvironment:LiveVenueEnabled", "true", PaperEnvironmentGuard.LiveVenueEnabled)]
    [InlineData("PaperEnvironment:ExecutionMode", "Live", PaperEnvironmentGuard.ExecutionNotDisabled)]
    public void Any_mismatch_refuses_the_writer(string key, string value, string refusal)
    {
        var config = Config(EnabledPaper((key, value)));

        Assert.Contains(refusal, PaperEnvironmentGuard.Evaluate(EnvironmentClass.ControlledPaperEnvironment, PaperEnvironmentGuard.Bind(config), null));
        Assert.False(PaperEnvironmentGuard.WriterEnabled(config));
        Assert.Equal(ExecutionMode.Disabled, ControlledPaperComposition.From(config).Options.Mode);
    }

    [Fact]
    public void The_server_must_report_the_declared_cluster_on_the_paper_port()
    {
        Assert.Empty(PaperEnvironmentGuard.WriterCluster("7703897153962947100", "5433", "7703897153962947100"));
        Assert.Contains(PaperEnvironmentGuard.ServerReportsUnexpectedCluster, PaperEnvironmentGuard.WriterCluster("7678349747360292516", "5433", "7703897153962947100"));
        Assert.Contains(PaperEnvironmentGuard.ServerReportsUnexpectedPort, PaperEnvironmentGuard.WriterCluster("7703897153962947100", "5432", "7703897153962947100"));
    }

    [Fact]
    public void Writer_enablement_never_implies_real_security_paper_or_live()
    {
        var options = PaperEnvironmentGuard.Bind(Config(EnabledPaper()));

        Assert.True(options.PaperRuntimeWriterEnabled);
        Assert.False(options.RealSecurityPaperEnabled);
        Assert.False(options.LiveVenueEnabled);
        Assert.NotEqual(nameof(PaperEnvironmentOptions.RealSecurityPaperEnabled), nameof(PaperEnvironmentOptions.PaperRuntimeWriterEnabled));

        // Turning either on alongside the writer refuses the whole host.
        Assert.NotEmpty(PaperEnvironmentGuard.Evaluate(EnvironmentClass.ControlledPaperEnvironment, new PaperEnvironmentOptions
        {
            DatabaseConnection = PaperConnection, ExecutionMode = "Paper", PaperRuntimeWriterEnabled = true, ClusterSystemIdentifier = "1",
            ControlledPaperDeclarationPath = DeclarationPath, RealSecurityPaperEnabled = true,
        }, null));
    }

    // ---- the runtime ------------------------------------------------------------------------------------------

    [Fact]
    public void The_runtime_reaches_no_database_network_file_system_or_infrastructure_and_nothing_runs_it_unasked()
    {
        var runtime = Types.InAssembly(typeof(ControlledPaperRuntime).Assembly)
            .That().HaveNameStartingWith("ControlledPaper")
            .ShouldNot().HaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO", "AI.Investment.Infrastructure")
            .GetResult();

        Assert.True(runtime.IsSuccessful, string.Join(", ", runtime.FailingTypeNames ?? []));

        // No hosted service, timer or loop depends on it: nothing creates orders by itself.
        var hosted = new[] { typeof(ControlledPaperRuntime).Assembly, typeof(SimulatedVenue).Assembly, typeof(AI.Investment.Api.Program).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => typeof(IHostedService).IsAssignableFrom(t) && !t.IsAbstract)
            .Where(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => p.ParameterType == typeof(ControlledPaperRuntime)))
            .ToList();

        Assert.Empty(hosted);
        Assert.Equal(ExecutionMode.Disabled, new ControlledPaperRuntimeOptions().Mode);
        Assert.Empty(new SimulatedVenueOptions().AmbiguousIdempotencyKeys);
    }

    [Fact]
    public void No_controller_exposes_the_runtime_and_the_dashboard_still_cannot_mutate()
    {
        var controllers = typeof(AI.Investment.Api.Program).Assembly.GetTypes()
            .Where(t => typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t))
            .Where(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => p.ParameterType == typeof(ControlledPaperRuntime)))
            .ToList();

        Assert.Empty(controllers);
        Assert.DoesNotContain("ProjectReference", File.ReadAllText(Path.Combine(Root(), "src", "AI.Investment.Dashboard", "AI.Investment.Dashboard.csproj")), StringComparison.Ordinal);
    }
}
