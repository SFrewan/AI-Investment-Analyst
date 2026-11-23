using System.Reflection;
using AI.Investment.Application.Actions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using NetArchTest.Rules;
using Xunit;
using AiRiskAssessment = AI.Investment.Application.Ai.Agents.RiskAssessment;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// RK-1's walls: deterministic risk stays pure, separate from AI analysis, separate from Shari'ah
/// eligibility, and unable to execute.
/// </summary>
public sealed class RiskRuleTests
{
    private const string DomainRisk = "AI.Investment.Domain.Risk";

    private static readonly Assembly DomainAssembly = typeof(RiskAssessor).Assembly;

    private static readonly Assembly ApplicationAssembly = typeof(OpportunityExecutor).Assembly;

    /// <summary>Z and Y: risk reaches no database, network, file system, provider, infrastructure or ledger mutation.</summary>
    [Fact]
    public void Z_Y_risk_is_pure()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith(DomainRisk)
            .ShouldNot().HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO",
                "AI.Investment.Infrastructure", "AI.Investment.Application", "AI.Investment.Domain.Ingestion",
                "AI.Investment.Domain.Portfolio", "AI.Investment.Domain.Capital", "AI.Investment.Domain.Ai")
            .GetResult();

        Assert.True(result.IsSuccessful, "Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// A: the AI agent's RiskAssessment is analysis. No deterministic risk, limit, policy, gateway or
    /// execution type depends on it, so it can never satisfy or substitute for a risk decision.
    /// </summary>
    [Fact]
    public void A_ai_risk_output_is_never_risk_authority()
    {
        var deciders = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith(DomainRisk)
            .Or().ResideInNamespaceStartingWith("AI.Investment.Domain.Limits")
            .Or().ResideInNamespaceStartingWith("AI.Investment.Domain.Actions")
            .ShouldNot().HaveDependencyOn(typeof(AiRiskAssessment).FullName!)
            .GetResult();

        Assert.True(deciders.IsSuccessful, "Found: " + string.Join(", ", deciders.FailingTypeNames ?? []));

        var users = Types.InAssembly(ApplicationAssembly)
            .That().HaveDependencyOn(typeof(AiRiskAssessment).FullName!)
            .GetTypes()
            .Select(t => t.FullName!)
            .ToList();

        Assert.All(users, u => Assert.StartsWith("AI.Investment.Application.Ai.", u, StringComparison.Ordinal));
        Assert.DoesNotContain(typeof(OpportunityExecutor).FullName, users);
        Assert.DoesNotContain(typeof(ActionGateway).FullName, users);

        Assert.DoesNotContain(typeof(RiskAssessment).GetConstructors().SelectMany(c => c.GetParameters()), p => p.ParameterType == typeof(AiRiskAssessment));
        Assert.NotEqual(typeof(RiskAssessment), typeof(AiRiskAssessment));
    }

    /// <summary>X: risk and Shari'ah eligibility do not reference each other in either direction.</summary>
    [Fact]
    public void X_risk_and_shariah_eligibility_are_independent()
    {
        var shariah = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith("AI.Investment.Domain.Compliance.Shariah")
            .ShouldNot().HaveDependencyOn(DomainRisk)
            .GetResult();

        var risk = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespaceStartingWith(DomainRisk)
            .ShouldNot().HaveDependencyOn("AI.Investment.Domain.Compliance")
            .GetResult();

        Assert.True(shariah.IsSuccessful, "Shari'ah types depending on risk: " + string.Join(", ", shariah.FailingTypeNames ?? []));
        Assert.True(risk.IsSuccessful, "Risk types depending on compliance: " + string.Join(", ", risk.FailingTypeNames ?? []));
        Assert.DoesNotContain(typeof(ShariahExecutionGate).GetMethods().SelectMany(m => m.GetParameters()), p => p.ParameterType.Namespace == DomainRisk);
    }

    /// <summary>
    /// W and §18: a risk assessment cannot execute. Nothing on the execution path depends on it yet, the
    /// risk namespace exposes no method returning an execution or venue type, and its authorisation flags
    /// are static false. Kill-switch precedence is proven behaviourally by
    /// <c>OpportunityExecutorSafetyTests.An_engaged_kill_switch_stops_everything_before_anything_happens</c>.
    /// </summary>
    [Fact]
    public void W_risk_assessment_cannot_execute()
    {
        // PAPER-FOUNDATION-1-R is the risk assessment's first and only consumer on the execution path; the
        // opportunity executor and every other execution type still do not depend on it.
        var consumers = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespaceStartingWith("AI.Investment.Application.Execution")
            .And().HaveDependencyOn(DomainRisk)
            .GetTypes()
            .Select(t => t.FullName!)
            .ToList();

        // PAPER-ENABLEMENT-1: the governed paper runtime writer (ControlledPaper*) joins the paper path as the only other consumer.
        Assert.All(consumers, c => Assert.True(
            c.StartsWith("AI.Investment.Application.Execution.Paper", StringComparison.Ordinal) || c.StartsWith("AI.Investment.Application.Execution.ControlledPaper", StringComparison.Ordinal)
            // PAPER-REAL-READINESS-1: the read-only strategy-exposure port (it returns a measurement and has no effect).
            || c == "AI.Investment.Application.Execution.IPaperStrategyExposureSource", c));
        Assert.DoesNotContain(typeof(OpportunityExecutor).FullName, consumers);
        Assert.DoesNotContain(
            DomainAssembly.GetTypes().Where(t => t.Namespace == DomainRisk).SelectMany(t => t.GetMethods()),
            m => m.ReturnType.Namespace?.StartsWith("AI.Investment.Application", StringComparison.Ordinal) == true);
        Assert.False(RiskAssessment.AuthorizesExecution);
        Assert.False(RiskSizing.CanExecute);
    }

    /// <summary>§26: the nine pre-existing limit kinds keep their numeric values; RK-1 kinds are appended.</summary>
    [Fact]
    public void Existing_limit_kind_values_are_pinned_and_new_ones_append()
    {
        Assert.Equal(
            [(0, "Unknown"), (1, "MaxPositionSize"), (2, "MaxTotalExposure"), (3, "MaxDailyLoss"), (4, "MaxDrawdown"),
             (5, "MaxActionsPerCapabilityPerDay"), (6, "MaxCostPerCycle"), (7, "MaxConcentration"), (8, "CooldownAfterLoss"),
             (9, "InstrumentAllowList"), (10, "MaxDailyGrossNotional"), (11, "MaxSectorExposure"),
             (12, "MaxLiquidityParticipation"), (13, "MaxMarketDataAge"),
             // PAPER-REAL-READINESS-1: the per-strategy kinds, appended.
             (14, "StrategyMaxGrossNotional"), (15, "StrategyMaxNetNotional"), (16, "StrategyMaxOpenPositions"),
             (17, "StrategyMaxSingleSecurityExposure"), (18, "StrategyMaxDailyNewNotional"), (19, "StrategyMaxLiquidityParticipation")],
            Enum.GetValues<LimitKind>().Select(k => ((int)k, k.ToString())));
        Assert.Equal(typeof(ActionProposal).Assembly, typeof(LimitEngine).Assembly);
    }
}
