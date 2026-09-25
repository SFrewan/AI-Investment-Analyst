using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-REVIEW-1's structural rules: an interpretive answer cannot arrive by any route except an
/// authorised decision, and scenario arithmetic cannot become behaviour.
/// </summary>
/// <remarks>
/// <para>
/// These are asserted over IL and over the shipped type surface rather than over prose, because
/// the thing being prevented is not a mistake somebody makes deliberately. It is a scenario
/// helper that looked useful in a test, got promoted to production to be reused, and quietly
/// became the thing that decides which companies pass.
/// </para>
/// </remarks>
public sealed class SharReview1InterpretationRuleTests
{
    private const string ComplianceNamespace = "AI.Investment.Domain.Compliance";

    private static readonly Assembly DomainAssembly = typeof(ShariahInterpretationDecision).Assembly;

    /// <summary>
    /// K: no scenario type ships in production.
    /// </summary>
    /// <remarks>
    /// The scenario matrix computes what each reading of REVIEW-7 and REVIEW-8 would be worth. It
    /// is analysis for a reviewer, and if it existed in the compliance namespace something would
    /// eventually call it and a hypothetical would be answering a real question. It lives in the
    /// test project, and this rule is what keeps it there.
    /// </remarks>
    [Fact]
    public void K_no_scenario_or_hypothetical_type_ships_in_the_compliance_namespace()
    {
        var offenders = DomainAssembly.GetTypes()
            .Where(type => type.Namespace?.StartsWith(ComplianceNamespace, StringComparison.Ordinal) == true)
            .Where(type => type.Name.Contains("Scenario", StringComparison.OrdinalIgnoreCase)
                || type.Name.Contains("Hypothetical", StringComparison.OrdinalIgnoreCase)
                || type.Name.Contains("WhatIf", StringComparison.OrdinalIgnoreCase))
            .Select(type => type.FullName!)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "Scenario analysis must not ship in the compliance namespace. Found: "
            + string.Join(", ", offenders));
    }

    /// <summary>
    /// M: the interpretation layer cannot write to a database.
    /// </summary>
    /// <remarks>
    /// §24 forbids persisting a review decision in Production. A decision type that could reach a
    /// <c>DbContext</c> would make that a matter of nobody having called it yet.
    /// </remarks>
    [Fact]
    public void M_the_interpretation_layer_reaches_no_database()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameStartingWith("ShariahInterpretation")
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure.Persistence")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A review decision is staged, never landed. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// N: the interpretation layer cannot reach a provider or the network.
    /// </summary>
    /// <remarks>
    /// §23 forbids market and SEC corpus acquisition in this stage. The interpretation types are
    /// the ones a future stage will be tempted to wire to "fetch the scholar's ruling", and a
    /// ruling fetched without a digest is a ruling nobody can verify.
    /// </remarks>
    [Fact]
    public void N_the_interpretation_layer_reaches_no_provider_or_network()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameStartingWith("ShariahInterpretation")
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
            "An interpretation must be recorded from an authorised document, never fetched. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// The only authority kinds that can resolve anything are the three the stage configured.
    /// </summary>
    /// <remarks>
    /// Asserted over the enum itself rather than over a call, so adding a fourth authorised kind
    /// fails here and has to be argued for, rather than arriving as an extra case in a switch.
    /// </remarks>
    [Fact]
    public void Only_three_authority_kinds_can_resolve_a_review()
    {
        var authoritative = Enum.GetValues<ShariahDecisionAuthorityKind>()
            .Where(ShariahInterpretationDecision.IsAuthoritative)
            .ToList();

        Assert.Equal(
            new[]
            {
                ShariahDecisionAuthorityKind.OfficialAAOIFIInterpretation,
                ShariahDecisionAuthorityKind.AuthorizedQualifiedShariahReviewer,
                ShariahDecisionAuthorityKind.AuthorizedShariahBoardDecision,
            },
            authoritative);

        // The zero value must be one of the refusing ones, so an unset field never authorises.
        Assert.False(ShariahInterpretationDecision.IsAuthoritative(default));
    }

    /// <summary>
    /// The default decision status refuses.
    /// </summary>
    /// <remarks>
    /// §12 requires that no default may imply permissibility. The zero value of the status enum is
    /// the one a deserialiser produces for a missing field, so it is the one that matters.
    /// </remarks>
    [Fact]
    public void The_default_decision_status_is_pending()
    {
        Assert.Equal(ShariahDecisionStatus.Pending, default);
        Assert.Equal(ShariahDecisionAuthorityKind.Unstated, default);
    }
}
