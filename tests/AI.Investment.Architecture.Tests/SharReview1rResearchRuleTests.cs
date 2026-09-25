using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-REVIEW-1R's structural rules: an owner-adopted research reading stays on the research
/// side of the wall.
/// </summary>
/// <remarks>
/// <para>
/// The failure this closes is not somebody deciding to trade on an owner opinion. It is a research
/// helper that returns "no objection", a later stage reading that as the Shariah layer's verdict,
/// and an execution path that never learns the difference. The names are deliberately unalike and
/// the types deliberately incompatible so that the mistake does not compile.
/// </para>
/// </remarks>
public sealed class SharReview1rResearchRuleTests
{
    private const string ComplianceNamespace = "AI.Investment.Domain.Compliance";

    private static readonly Assembly DomainAssembly = typeof(OwnerResearchInterpretation).Assembly;

    /// <summary>
    /// The research layer reaches no database and no provider.
    /// </summary>
    /// <remarks>§20 keeps Production untouched and §23 forbids acquisition in this stage.</remarks>
    [Fact]
    public void The_research_layer_reaches_no_database_or_provider()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameMatching("^(OwnerResearch|ShariahResearch)")
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure.Persistence",
                "System.Net.Http",
                "System.Net.Sockets",
                "AI.Investment.Infrastructure.Ingestion.Providers",
                "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A research interpretation is a reading of sealed evidence. It writes nothing and "
            + "fetches nothing. Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// The execution gate cannot see the research layer.
    /// </summary>
    /// <remarks>
    /// <strong>The load-bearing rule of this stage.</strong> If
    /// <see cref="ShariahExecutionGate"/> could reference the research types, a later change could
    /// let a research reading satisfy the veto. It cannot reference them, and this asserts it over
    /// IL rather than over a signature, so a dependency inside a method body cannot slip past.
    /// </remarks>
    [Fact]
    public void The_execution_gate_does_not_depend_on_the_research_layer()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .HaveName(nameof(ShariahExecutionGate))
            .Or()
            .HaveNameStartingWith("ShariahGate")
            .ShouldNot()
            .HaveDependencyOnAny(
                typeof(OwnerResearchInterpretation).FullName!,
                typeof(ShariahResearchPolicyProfile).FullName!,
                typeof(ShariahResearchAuthorityType).FullName!)
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "The execution gate must not be able to see an owner-adopted reading. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// The research authority vocabulary and the review authority vocabulary are disjoint.
    /// </summary>
    /// <remarks>
    /// Two separate enums, so an owner-adopted reading cannot be passed where a qualified
    /// authority is expected - not because a check rejects it, but because it does not typecheck.
    /// </remarks>
    [Fact]
    public void The_two_authority_vocabularies_share_no_value()
    {
        var research = Enum.GetNames<ShariahResearchAuthorityType>()
            .Where(name => !string.Equals(name, "Unstated", StringComparison.Ordinal))
            .ToList();

        var review = Enum.GetNames<ShariahAuthorityType>();

        Assert.DoesNotContain(research, name => review.Contains(name, StringComparer.Ordinal));

        Assert.Single(research);
        Assert.Equal("OwnerAdoptedResearchInterpretation", research[0]);
    }

    /// <summary>
    /// A research profile never authorises execution, on any instance.
    /// </summary>
    /// <remarks>
    /// The three authorisation properties are static and return false, so there is no instance to
    /// configure differently and no constructor parameter that changes them.
    /// </remarks>
    [Fact]
    public void No_research_profile_can_ever_authorise_execution()
    {
        Assert.False(OwnerResearchInterpretation.ExecutionAuthorized);
        Assert.False(OwnerResearchInterpretation.PaperTradingAuthorized);
        Assert.False(OwnerResearchInterpretation.LiveTradingAuthorized);
        Assert.False(OwnerResearchInterpretation.ExternalScholarReviewCompleted);
        Assert.False(ShariahResearchPolicyProfile.ExecutionPolicyReady);
        Assert.True(ShariahResearchPolicyProfile.ExternalScholarReviewRequiredForExecution);

        // None of them is settable, so none of them can be configured to true.
        foreach (var name in new[]
        {
            nameof(OwnerResearchInterpretation.ExecutionAuthorized),
            nameof(OwnerResearchInterpretation.PaperTradingAuthorized),
            nameof(OwnerResearchInterpretation.LiveTradingAuthorized),
        })
        {
            var property = typeof(OwnerResearchInterpretation).GetProperty(name);

            Assert.NotNull(property);
            Assert.False(property!.CanWrite, $"{name} must not be settable");
            Assert.True(property.GetMethod!.IsStatic, $"{name} must be static so no instance differs");
        }
    }
}
