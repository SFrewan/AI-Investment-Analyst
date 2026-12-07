using System.Reflection;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Persistence;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// LISTING-FOUNDATION-OFFLINE-1: the listing foundation is a pure Domain capability with no approved source behind it.
/// These rules pin that state, so approving a listing source or feeding a listing projection into eligibility has to
/// be a deliberate, owner-approved change rather than something that arrives with other code.
/// </summary>
public sealed class ListingFoundationRuleTests
{
    private static readonly Assembly DomainAssembly = typeof(Security).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ListingEventCandidateRule).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(AppDbContext).Assembly;
    private static readonly Assembly ApiAssembly = typeof(AI.Investment.Api.Program).Assembly;

    /// <summary>
    /// No shipping assembly outside the Domain approves a listing source, builds a source policy, or runs a listing
    /// projection: no listing source has owner approval, so the shipping state is <see cref="ListingSourcePolicy.None"/>
    /// and every real security's listing stays NotEvaluable.
    /// </summary>
    [Fact]
    public void No_shipping_code_approves_a_listing_source_or_determines_a_listing()
    {
        var result = Types.InAssemblies([ApplicationAssembly, InfrastructureAssembly, ApiAssembly])
            .ShouldNot()
            .HaveDependencyOnAny(
                typeof(ListingSourceApproval).FullName!,
                typeof(ListingSourcePolicy).FullName!,
                typeof(ListingStatusProjector).FullName!,
                typeof(ListingSourceEvaluator).FullName!,
                typeof(ListingSourceCatalog).FullName!,
                typeof(VenueAliasCatalog).FullName!)
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A listing source needs the owner's approval before any shipping code may use one: "
                + string.Join(", ", result.FailingTypeNames ?? []));
        Assert.Empty(ListingSourcePolicy.None.Approvals);
        Assert.DoesNotContain(ListingSourceCatalog.Candidates, s => s.CapabilityEvidenceSha256 is not null || s.Completeness != ListingFeedCompleteness.Unknown);
        Assert.Empty(VenueAliasCatalog.Sealed);
    }

    /// <summary>
    /// The listing foundation reuses the Security Master's own types and stays inside its namespace, with no database,
    /// provider or execution dependency (the namespace-wide rules in <see cref="SecurityMasterRuleTests"/> also apply).
    /// </summary>
    [Fact]
    public void The_listing_foundation_lives_in_the_security_master_and_reuses_its_listing_model()
    {
        foreach (var type in new[]
        {
            typeof(ListingEvidence), typeof(ListingStatusProjection), typeof(ListingStatusProjector), typeof(ListingSourcePolicy),
            typeof(ListingSourceApproval), typeof(ListingContinuityBreak), typeof(VenueListingState),
            typeof(ListingSourceEvaluator), typeof(ListingSourceCatalog), typeof(VenueAliasCatalog), typeof(EvidenceAvailabilityRule),
        })
        {
            Assert.Equal(DomainAssembly, type.Assembly);
            Assert.Equal("AI.Investment.Domain.Securities", type.Namespace);
        }

        // The projection reads statements through the existing Listing/ListingEvent model, not a parallel one.
        var engineDependsOnListing = Types.InAssembly(DomainAssembly)
            .That().HaveName(nameof(ListingStatusProjector))
            .Should().HaveDependencyOnAll(typeof(Listing).FullName!, typeof(ListingEvent).FullName!)
            .GetResult();
        Assert.True(engineDependsOnListing.IsSuccessful);

        var noExecution = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespace("AI.Investment.Domain.Securities")
            .ShouldNot().HaveDependencyOnAny("AI.Investment.Domain.Execution", "AI.Investment.Domain.Risk", "Npgsql", "Microsoft.EntityFrameworkCore", "System.Net.Http")
            .GetResult();
        Assert.True(noExecution.IsSuccessful, string.Join(", ", noExecution.FailingTypeNames ?? []));
    }

    /// <summary>A projection never reports on the whole market and never authorises anything.</summary>
    [Fact]
    public void A_listing_projection_is_venue_qualified_and_authorises_nothing()
    {
        Assert.False(ListingStatusProjection.VenueSetComplete);
        Assert.False(ListingStatusProjection.AuthorizesExecution);

        var marketWide = typeof(ListingStatusProjection).GetProperties().Concat<MemberInfo>(typeof(ListingStatusProjector).GetMethods())
            .Where(m => m.Name.Contains("Market", StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains("AnyVenue", StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains("AllVenues", StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains("Cessation", StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains("Delisted", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Name)
            .ToList();
        Assert.Empty(marketWide);
    }
}
