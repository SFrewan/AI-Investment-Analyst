using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-B-R-SEAL's walls: the owner activity research interpretation stays on the research
/// side, can produce no permissible state and no explicit zero, and reaches no database or network.
/// </summary>
public sealed class SharReviewNpiBrSealRuleTests
{
    private static readonly Assembly DomainAssembly = typeof(OwnerActivityNpiResearchInterpretation).Assembly;

    private static readonly string[] ActivityTypes =
    [
        typeof(OwnerActivityNpiResearchInterpretation).FullName!,
        typeof(ActivitySourceState).FullName!,
        typeof(ActivityFamilyState).FullName!,
        typeof(ActivityTableEntry).FullName!,
        typeof(NamedProhibitedActivity).FullName!,
    ];

    /// <summary>M: no execution or qualified-decision type depends on the owner activity interpretation (over IL).</summary>
    [Fact]
    public void M_no_execution_or_qualified_decision_type_depends_on_the_activity_interpretation()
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
            .HaveDependencyOnAny(ActivityTypes)
            .GetResult();

        Assert.True(result.IsSuccessful,
            "An owner activity research selection must not be visible to execution or to any qualified-decision type. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>The interpretation reaches no database, provider or network.</summary>
    [Fact]
    public void The_activity_interpretation_reaches_no_database_or_network()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .HaveName(nameof(OwnerActivityNpiResearchInterpretation))
            .ShouldNot()
            .HaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Npgsql", "AI.Investment.Infrastructure", "System.Net.Http", "System.Net.Sockets", "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(result.IsSuccessful, "Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// §5 and L: no activity state can say permissible and no family state can say zero or complete -
    /// the vocabulary itself has no such member, so no code path can return one.
    /// </summary>
    [Fact]
    public void The_vocabulary_has_no_permissible_and_no_zero_state()
    {
        Assert.Equal(
            ["NotEvaluated", "ProhibitedNamedCategory", "Unclassified", "Mixed", "Conflict"],
            Enum.GetNames<ActivitySourceState>());
        Assert.Equal(
            ["NotEvaluated", "KnownPositiveProhibitedActivityRevenue", "NoNamedProhibitedActivityEvidenceButResidualUnknown",
             "MixedActivityRevenueUnallocatable", "ActivityClassificationIncomplete", "RevenueBreakdownIncomplete", "Conflict"],
            Enum.GetNames<ActivityFamilyState>());
        Assert.Equal(["None", "LiquorManufacture", "Swine", "Riba"], Enum.GetNames<NamedProhibitedActivity>());
        Assert.DoesNotContain(Enum.GetNames<ActivityTableCurator>(), n => n.Contains("Scholar", StringComparison.Ordinal) || n.Contains("Board", StringComparison.Ordinal));
    }

    /// <summary>Its authorisation and RA-Q4 properties are static, read-only and in their required state.</summary>
    [Fact]
    public void The_activity_interpretation_can_never_authorise_execution_or_zero()
    {
        var falseFlags = new[]
        {
            nameof(OwnerActivityNpiResearchInterpretation.ExecutionAuthorized),
            nameof(OwnerActivityNpiResearchInterpretation.PaperTradingAuthorized),
            nameof(OwnerActivityNpiResearchInterpretation.LiveTradingAuthorized),
            nameof(OwnerActivityNpiResearchInterpretation.PermissibleClassificationPossible),
            nameof(OwnerActivityNpiResearchInterpretation.RaQ4Executable),
            nameof(OwnerActivityNpiResearchInterpretation.ExplicitZeroActivityResidualPossible),
            nameof(OwnerActivityNpiResearchInterpretation.ActivityFamilyComplete),
        };

        foreach (var name in falseFlags.Append(nameof(OwnerActivityNpiResearchInterpretation.ExternalQualifiedReviewRequiredForExecution)))
        {
            var property = typeof(OwnerActivityNpiResearchInterpretation).GetProperty(name)!;

            Assert.False(property.CanWrite, name);
            Assert.True(property.GetMethod!.IsStatic, name);
            Assert.Equal(!falseFlags.Contains(name), (bool)property.GetValue(null)!);
        }

        Assert.Equal(ShariahResearchAuthorityType.OwnerAdoptedResearchInterpretation, OwnerActivityNpiResearchInterpretation.AuthorityType);
        Assert.Contains("permissible-activity-classification", OwnerActivityNpiResearchInterpretation.ForbiddenActivities);
        Assert.Contains("explicit-zero-activity-residual", OwnerActivityNpiResearchInterpretation.ForbiddenActivities);
        Assert.DoesNotContain(OwnerActivityNpiResearchInterpretation.PermittedActivities,
            a => OwnerActivityNpiResearchInterpretation.ForbiddenActivities.Contains(a));
    }
}
