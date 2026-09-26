using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-R's execution wall: the owner-adopted NPI research interpretation stays on the
/// research side, exactly as SHAR-REVIEW-1R's interpretation does.
/// </summary>
public sealed class SharReviewNpiRResearchRuleTests
{
    private static readonly Assembly DomainAssembly = typeof(OwnerNpiResearchInterpretation).Assembly;

    /// <summary>
    /// O: the execution gate, and every type that represents a qualified or authoritative Shariah
    /// decision, cannot reference the owner NPI research interpretation - checked over IL.
    /// </summary>
    [Fact]
    public void O_no_execution_or_qualified_decision_type_depends_on_the_npi_research_interpretation()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .HaveName(nameof(ShariahExecutionGate))
            .Or().HaveNameStartingWith("ShariahGate")
            .Or().HaveName(nameof(CompanyShariahAssessment))
            .Or().HaveName(nameof(ShariahEligibility))
            .Or().HaveName(nameof(ShariahAutoInvestable))
            .Or().HaveName(nameof(ShariahInterpretationDecision))
            .Or().HaveName(nameof(ShariahReviewAuthority))
            .Or().HaveName(nameof(ShariahReviewerSelection))
            .Or().HaveName(nameof(ShariahReviewIntake))
            .Or().HaveName(nameof(ShariahDecisionAuthorityKind))
            .Or().HaveName(nameof(ShariahAuthorityType))
            .ShouldNot()
            .HaveDependencyOnAny(typeof(OwnerNpiResearchInterpretation).FullName!)
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "An owner-adopted NPI research reading must not be visible to execution or to any "
            + "qualified-decision type. Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>The research interpretation reaches no database and no provider.</summary>
    [Fact]
    public void The_npi_research_interpretation_reaches_no_database_or_provider()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .HaveName(nameof(OwnerNpiResearchInterpretation))
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure",
                "System.Net.Http",
                "System.Net.Sockets",
                "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(result.IsSuccessful, "Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>Its authorisation properties are static, read-only and false; execution needs external review.</summary>
    [Fact]
    public void The_npi_research_interpretation_can_never_authorise_execution()
    {
        Assert.False(OwnerNpiResearchInterpretation.ExecutionAuthorized);
        Assert.False(OwnerNpiResearchInterpretation.PaperTradingAuthorized);
        Assert.False(OwnerNpiResearchInterpretation.LiveTradingAuthorized);
        Assert.False(OwnerNpiResearchInterpretation.Rule344ExecutionPolicyReady);
        Assert.True(OwnerNpiResearchInterpretation.ExternalQualifiedReviewRequiredForExecution);
        Assert.Equal(ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation, OwnerNpiResearchInterpretation.AuthorityType);

        foreach (var name in new[]
        {
            nameof(OwnerNpiResearchInterpretation.ExecutionAuthorized),
            nameof(OwnerNpiResearchInterpretation.PaperTradingAuthorized),
            nameof(OwnerNpiResearchInterpretation.LiveTradingAuthorized),
            nameof(OwnerNpiResearchInterpretation.Rule344ExecutionPolicyReady),
            nameof(OwnerNpiResearchInterpretation.ExternalQualifiedReviewRequiredForExecution),
            nameof(OwnerNpiResearchInterpretation.AuthorityType),
        })
        {
            var property = typeof(OwnerNpiResearchInterpretation).GetProperty(name);

            Assert.NotNull(property);
            Assert.False(property!.CanWrite, $"{name} must not be settable");
            Assert.True(property.GetMethod!.IsStatic, $"{name} must be static so no instance differs");
        }

        Assert.Contains("paper-trading", OwnerNpiResearchInterpretation.ForbiddenActivities);
        Assert.Contains("live-trading", OwnerNpiResearchInterpretation.ForbiddenActivities);
        Assert.Contains("shariah-execution-approval", OwnerNpiResearchInterpretation.ForbiddenActivities);
        Assert.DoesNotContain(OwnerNpiResearchInterpretation.PermittedActivities,
            a => OwnerNpiResearchInterpretation.ForbiddenActivities.Contains(a));
    }
}
