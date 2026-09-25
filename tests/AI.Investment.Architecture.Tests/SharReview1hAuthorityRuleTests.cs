using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-REVIEW-1H's structural rules: an external ruling is recorded, never fetched, never
/// persisted to production, and never issued by the platform itself.
/// </summary>
public sealed class SharReview1hAuthorityRuleTests
{
    private const string ComplianceNamespace = "AI.Investment.Domain.Compliance";

    private static readonly Assembly DomainAssembly = typeof(ShariahReviewAuthority).Assembly;

    /// <summary>
    /// M: the authority and intake layer cannot write to a database.
    /// </summary>
    /// <remarks>
    /// §33 keeps Production untouched, and a review decision is staged rather than landed. A type
    /// that could reach a <c>DbContext</c> would make that a matter of nobody having called it.
    /// </remarks>
    [Fact]
    public void M_the_authority_layer_reaches_no_database()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameStartingWith("ShariahReview")
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure.Persistence")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A reviewer decision is staged, never landed. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// N: the authority and intake layer cannot reach a provider or the network.
    /// </summary>
    /// <remarks>
    /// <strong>A ruling is delivered, not downloaded.</strong> This is the layer a future stage
    /// would be tempted to wire to "fetch the scholar's decision", and a ruling fetched without a
    /// digest of the artifact it came from is a ruling nobody can later verify. §23 also forbids
    /// any provider acquisition for the duration of the review.
    /// </remarks>
    [Fact]
    public void N_the_authority_layer_reaches_no_provider_or_network()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameStartingWith("ShariahReview")
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Net.Http",
                "System.Net.Sockets",
                "System.Net.WebClient",
                "AI.Investment.Infrastructure.Ingestion.Providers",
                "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "An external ruling is recorded from a delivered artifact, never fetched. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// Only four kinds of body may ever be recorded as an interpretive authority.
    /// </summary>
    /// <remarks>
    /// Asserted over the enum, so a fifth has to be argued for rather than arriving as an extra
    /// case. The five refused kinds are named rather than omitted precisely so that this assertion
    /// can be made about them.
    /// </remarks>
    [Fact]
    public void Only_four_kinds_of_body_may_issue_a_ruling()
    {
        var permitted = Enum.GetValues<ShariahAuthorityType>()
            .Where(ShariahReviewAuthority.MayIssueRulings)
            .ToList();

        Assert.Equal(
            new[]
            {
                ShariahAuthorityType.QualifiedShariahScholar,
                ShariahAuthorityType.ShariahAdvisoryFirm,
                ShariahAuthorityType.ShariahBoard,
                ShariahAuthorityType.OfficialAAOIFIInterpretationAuthority,
            },
            permitted);

        foreach (var refused in new[]
        {
            ShariahAuthorityType.ArtificialIntelligence,
            ShariahAuthorityType.Developer,
            ShariahAuthorityType.Anonymous,
            ShariahAuthorityType.CommercialScreener,
            ShariahAuthorityType.UserPreferenceOnly,
        })
        {
            Assert.False(ShariahReviewAuthority.MayIssueRulings(refused));
        }

        // The zero value refuses, so an unset field never authorises.
        Assert.False(ShariahReviewAuthority.MayIssueRulings(default));
    }

    /// <summary>
    /// The zero values of the reviewer vocabulary and the authority status both refuse.
    /// </summary>
    /// <remarks>
    /// A form returned blank, or a record deserialised with a missing field, must leave the
    /// question exactly as open as it was.
    /// </remarks>
    [Fact]
    public void The_default_reviewer_response_leaves_the_question_open()
    {
        Assert.Equal(ShariahReviewerSelection.Unresolved, default);
        Assert.Equal(ShariahAuthorityStatus.Unstated, default);
        Assert.Equal(ShariahAuthorityType.Unstated, default);
    }
}
