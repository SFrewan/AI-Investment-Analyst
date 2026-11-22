using System.Reflection;
using System.Runtime.CompilerServices;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Autonomy;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Operations;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Execution;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// PAPER-FOUNDATION-1-R's walls: Shadow stays order-free, the paper path is pure and offline, no live venue
/// exists, synthetic fixtures stay in test projects, real securities stay blocked, and the dashboard cannot act.
/// </summary>
public sealed class PaperExecutionRuleTests
{
    private const string DomainExecution = "AI.Investment.Domain.Execution";

    private static readonly Assembly DomainAssembly = typeof(PaperAccount).Assembly;

    private static readonly Assembly ApplicationAssembly = typeof(PaperExecutionService).Assembly;

    private static readonly Assembly InfrastructureAssembly = typeof(SimulatedVenue).Assembly;

    private static readonly Assembly[] Shipping = [DomainAssembly, ApplicationAssembly, InfrastructureAssembly];

    private static string Describe(TestResult result) => "Found: " + string.Join(", ", result.FailingTypeNames ?? []);

    /// <summary>A and B: nothing on the shadow path can reach an order intent, an order, a fill, a paper venue or the paper service.</summary>
    [Fact]
    public void A_B_shadow_has_no_paper_execution_surface()
    {
        var shadowDomain = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith("AI.Investment.Domain.Shadow")
            .ShouldNot().HaveDependencyOn(DomainExecution)
            .GetResult();

        Assert.True(shadowDomain.IsSuccessful, Describe(shadowDomain));

        var recorder = Types.InAssembly(ApplicationAssembly)
            .That().HaveName(nameof(ShadowRecorder))
            .ShouldNot().HaveDependencyOnAny(DomainExecution, typeof(PaperExecutionService).FullName!, typeof(IPaperVenue).FullName!)
            .GetResult();

        Assert.True(recorder.IsSuccessful, Describe(recorder));
        Assert.DoesNotContain(
            typeof(ShadowRecorder).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType),
            t => t == typeof(IPaperVenue) || t == typeof(PaperExecutionService) || t.Namespace == DomainExecution);
    }

    /// <summary>AG and V: every paper venue is the simulated venue; no live venue exists; the live-venue service holds no venue.</summary>
    [Fact]
    public void AG_every_paper_venue_is_simulated_and_no_live_venue_exists()
    {
        var venues = Shipping.SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IPaperVenue).IsAssignableFrom(t))
            .ToList();

        Assert.Equal([typeof(SimulatedVenue)], venues);
        Assert.DoesNotContain(
            typeof(LiveVenueService).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType),
            t => t == typeof(IPaperVenue) || t == typeof(IExecutionVenue));
    }

    /// <summary>AH and AI: the paper domain and service reach no database, network, file system, persistence or infrastructure.</summary>
    [Fact]
    public void AH_AI_paper_path_is_offline_and_writes_nothing()
    {
        var domain = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith(DomainExecution)
            .ShouldNot().HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO",
                "AI.Investment.Application", "AI.Investment.Infrastructure", "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(domain.IsSuccessful, Describe(domain));

        var service = Types.InAssembly(ApplicationAssembly)
            .That().HaveNameStartingWith("Paper").Or().HaveName(nameof(IPaperVenue))
            .ShouldNot().HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO", "AI.Investment.Infrastructure",
                typeof(IUnitOfWork).FullName!, typeof(IWriteAuthorization).FullName!, typeof(IActionGateway).FullName!)
            .GetResult();

        Assert.True(service.IsSuccessful, Describe(service));
    }

    /// <summary>The AI layer cannot reach the paper path.</summary>
    [Fact]
    public void The_ai_layer_cannot_reach_paper_execution()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespaceStartingWith("AI.Investment.Application.Ai")
            .ShouldNot().HaveDependencyOnAny(DomainExecution, typeof(PaperExecutionService).FullName!, typeof(IPaperVenue).FullName!)
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    /// <summary>
    /// I and the Shari'ah wall: the paper path depends on no compliance or research type - no owner research
    /// interpretation, score or ranking can stand in for eligibility - and the only shipping eligibility source
    /// is the gate that blocks every security.
    /// </summary>
    [Fact]
    public void I_real_securities_are_blocked_and_eligibility_is_never_inferred()
    {
        var paper = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith(DomainExecution)
            .ShouldNot().HaveDependencyOnAny("AI.Investment.Domain.Compliance", "AI.Investment.Domain.Research", "AI.Investment.Domain.Opportunities.Scoring")
            .GetResult();

        Assert.True(paper.IsSuccessful, Describe(paper));

        var sources = Shipping.SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IPaperExecutionEligibility).IsAssignableFrom(t))
            .ToList();

        // PAPER-ENABLEMENT-1 amends this wall, explicitly and narrowly: the second source answers eligible only for a declared
        // controlled-paper instrument (a reserved identity no real security can carry) and delegates every other identity to
        // the gate. PaperEnablementRuleTests pins that behaviour.
        Assert.Equal(
            [typeof(AI.Investment.Infrastructure.Execution.ControlledPaperInstrumentEligibility), typeof(FinalShariahExecutionEligibilityGate)],
            sources.OrderBy(t => t.Name, StringComparer.Ordinal));
        Assert.False(new FinalShariahExecutionEligibilityGate().Evaluate(new AI.Investment.Domain.Securities.SecurityId(Guid.NewGuid())).Eligible);
    }

    /// <summary>
    /// J and §24: the test-only fixture factory is internal, only test assemblies may see internals, and no
    /// shipping assembly declares a synthetic type.
    /// </summary>
    [Fact]
    public void J_synthetic_fixtures_live_only_in_test_projects()
    {
        var factory = typeof(PaperExecutionEligibility).GetMethod("TestOnlyFixture", BindingFlags.Static | BindingFlags.NonPublic);

        Assert.NotNull(factory);
        Assert.True(factory!.IsAssembly);
        Assert.Null(typeof(PaperExecutionEligibility).GetMethod("TestOnlyFixture", BindingFlags.Static | BindingFlags.Public));

        Assert.All(
            DomainAssembly.GetCustomAttributes<InternalsVisibleToAttribute>(),
            a => Assert.EndsWith("Tests", a.AssemblyName, StringComparison.Ordinal));

        Assert.DoesNotContain(Shipping.SelectMany(a => a.GetTypes()), t => t.Name.Contains("Synthetic", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The dashboard project references no platform assembly, so it cannot submit, cancel, modify or approve anything.</summary>
    [Fact]
    public void The_dashboard_cannot_mutate_execution()
    {
        var project = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AI.Investment.Dashboard", "AI.Investment.Dashboard.csproj"));

        Assert.DoesNotContain("ProjectReference", project, StringComparison.Ordinal);

        var readModel = typeof(PaperExecutionReadModel).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.Equal([nameof(PaperExecutionReadModel.Project)], readModel.Select(m => m.Name));
        Assert.All(
            new[] { typeof(PaperExecutionView), typeof(PaperAccountSummary), typeof(OpenPaperOrder), typeof(PaperPosition), typeof(RecentPaperFill), typeof(PaperReconciliationStatus) },
            t => Assert.All(t.GetProperties(), p => Assert.False(p.SetMethod?.IsPublic == true && !p.SetMethod.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.Name == "IsExternalInit"), t.Name + "." + p.Name)));
    }

    /// <summary>Only Paper mode can construct an order intent; the runtime default is Disabled.</summary>
    [Fact]
    public void Runtime_default_is_disabled()
    {
        Assert.Equal(ExecutionMode.Disabled, default(ExecutionMode));
        Assert.Equal(ExecutionMode.Disabled, new PaperExecutionOptions().Mode);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
