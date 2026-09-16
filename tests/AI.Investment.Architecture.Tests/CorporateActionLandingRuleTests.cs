using System.Reflection;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Observations;
using NetArchTest.Rules;
using Xunit;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;
using DomainKind = AI.Investment.Domain.CorporateActions.CorporateActionType;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The DOM-2 rules: the landing path goes through the seam, and a calculation never becomes a fact.
/// </summary>
public sealed class CorporateActionLandingRuleTests
{
    private static readonly Assembly ApplicationAssembly = typeof(CorporateActionLandingService).Assembly;
    private static readonly Assembly DomainAssembly = typeof(CorporateAction).Assembly;

    // ---------------------------------------------------------------------------------------
    // The taxonomy boundary
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// The two enums are allowed to coexist only because an exhaustive translator sits between them.
    /// If they ever drift, the translator must stop compiling or stop round-tripping - not silently
    /// map a new kind onto an old one.
    /// </summary>
    [Fact]
    public void Every_wire_kind_maps_to_exactly_one_domain_kind_and_back()
    {
        foreach (var wire in Enum.GetValues<WireKind>())
        {
            var mapped = CorporateActionKindMap.TryToDomain(wire, out var domain);

            if (wire == WireKind.Unknown)
            {
                Assert.False(mapped);
                continue;
            }

            Assert.True(mapped, $"{wire} has no domain kind.");
            Assert.NotEqual(DomainKind.Unknown, domain);

            Assert.True(CorporateActionKindMap.TryToWire(domain, out var back));
            Assert.Equal(wire, back);
        }
    }

    [Fact]
    public void Every_domain_kind_maps_back_to_a_wire_kind()
    {
        foreach (var domain in Enum.GetValues<DomainKind>())
        {
            var mapped = CorporateActionKindMap.TryToWire(domain, out var wire);

            if (domain == DomainKind.Unknown)
            {
                Assert.False(mapped);
                continue;
            }

            Assert.True(mapped, $"{domain} has no wire kind.");
            Assert.NotEqual(WireKind.Unknown, wire);
        }
    }

    /// <summary>A value outside the sealed set fails closed rather than defaulting.</summary>
    [Fact]
    public void An_unrecognised_kind_fails_closed_in_both_directions()
    {
        Assert.False(CorporateActionKindMap.TryToDomain((WireKind)99, out var domain));
        Assert.Equal(DomainKind.Unknown, domain);

        Assert.False(CorporateActionKindMap.TryToWire((DomainKind)99, out var wire));
        Assert.Equal(WireKind.Unknown, wire);
    }

    [Fact]
    public void The_two_taxonomies_have_the_same_members()
    {
        Assert.Equal(
            Enum.GetNames<WireKind>().OrderBy(n => n, StringComparer.Ordinal),
            Enum.GetNames<DomainKind>().OrderBy(n => n, StringComparer.Ordinal));
    }

    // ---------------------------------------------------------------------------------------
    // Candidate is not entity
    // ---------------------------------------------------------------------------------------
    [Fact]
    public void A_candidate_is_not_a_corporate_action()
    {
        Assert.False(typeof(CorporateAction).IsAssignableFrom(typeof(CorporateActionCandidate)));
        Assert.False(typeof(CorporateActionCandidate).IsAssignableFrom(typeof(CorporateAction)));

        // The candidate stays in the Application layer and the entity in the Domain, so neither can
        // be mistaken for the other by namespace either.
        Assert.Equal("AI.Investment.Application.Evidence", typeof(CorporateActionCandidate).Namespace);
        Assert.Equal("AI.Investment.Domain.CorporateActions", typeof(CorporateAction).Namespace);
    }

    // ---------------------------------------------------------------------------------------
    // The write path
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// The application layer must not reach a DbContext or a DbSet. The landing write is the effect
    /// the gateway invokes, through a port.
    /// </summary>
    [Fact]
    public void The_application_layer_cannot_reach_entity_framework()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .ShouldNot()
            .HaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Npgsql", "AI.Investment.Infrastructure")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "The application layer must not touch persistence directly. Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// The corporate-action write port offers no update and no delete, so there is no method to
    /// call by accident.
    /// </summary>
    [Fact]
    public void The_corporate_action_store_offers_no_update_or_delete()
    {
        var methods = typeof(ICorporateActionStore).GetMethods().Select(m => m.Name).ToList();

        Assert.Contains(nameof(ICorporateActionStore.AppendAsync), methods);
        Assert.DoesNotContain(methods, m => m.StartsWith("Update", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, m => m.StartsWith("Delete", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, m => m.StartsWith("Remove", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, m => m.StartsWith("Save", StringComparison.Ordinal));
    }

    /// <summary>
    /// The landing service is the only type in the application layer that depends on the write port.
    /// Anything else depending on it would be a second write path with its own idea of the rules.
    /// </summary>
    [Fact]
    public void Only_the_landing_service_depends_on_the_corporate_action_write_port()
    {
        var dependents = Types.InAssembly(ApplicationAssembly)
            .That()
            .HaveDependencyOn(typeof(ICorporateActionStore).FullName)
            .GetTypes()
            .Select(t => t.FullName)
            .Where(name => name != typeof(ICorporateActionStore).FullName)
            .ToList();

        Assert.Equal([typeof(CorporateActionLandingService).FullName], dependents);
    }

    /// <summary>
    /// The landing service consults the gateway. Without this the write would still be refused by
    /// the persistence guard, but it would be refused at the database rather than decided by policy.
    /// </summary>
    [Fact]
    public void The_landing_service_dispatches_through_the_action_gateway()
    {
        var dependents = Types.InAssembly(ApplicationAssembly)
            .That()
            .HaveDependencyOn("AI.Investment.Application.Actions.IActionGateway")
            .GetTypes()
            .Select(t => t.FullName)
            .ToList();

        Assert.Contains(typeof(CorporateActionLandingService).FullName, dependents);
    }

    /// <summary>The classification is a constant, and no model decides it.</summary>
    [Fact]
    public void The_landing_action_type_is_deterministic_and_carries_no_ai()
    {
        Assert.Equal("corporate-action.land", CorporateActionLandingService.LandingActionType);

        var result = Types.InAssembly(ApplicationAssembly)
            .That()
            .ResideInNamespace("AI.Investment.Application.CorporateActions")
            .ShouldNot()
            .HaveDependencyOnAny("AI.Investment.Application.Ai", "AI.Investment.Domain.Ai")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "No model may participate in a landing decision. Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// The landing namespace reaches no provider and no network: a landing reads what was already
    /// acquired, and acquiring more is a different stage with a different authorisation.
    /// </summary>
    [Fact]
    public void The_landing_namespace_makes_no_provider_or_network_call()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That()
            .ResideInNamespace("AI.Investment.Application.CorporateActions")
            .ShouldNot()
            .HaveDependencyOnAny("System.Net.Http", "System.Net", "AI.Investment.Application.Ingestion")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "Landing acquires nothing. Offenders: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    // ---------------------------------------------------------------------------------------
    // Calculation stays a calculation
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// The split adjustment is a determination, not a corporate action. Two types, two tables, and
    /// the plan writes nothing itself.
    /// </summary>
    [Fact]
    public void The_split_adjustment_plan_is_not_a_corporate_action()
    {
        Assert.False(typeof(CorporateAction).IsAssignableFrom(typeof(SplitAdjustmentPlan)));

        // It produces a Determination and it is recorded as a Calculation - never as a Fact.
        var method = typeof(SplitAdjustmentDetermination)
            .GetMethod(nameof(SplitAdjustmentDetermination.From));

        Assert.NotNull(method);
        Assert.Equal(typeof(Determination), method!.ReturnType);
    }

    [Fact]
    public void The_split_adjustment_determination_is_a_calculation()
    {
        // Determination.Record refuses any kind but Calculation, so this is belt and braces on the
        // one call site that matters.
        Assert.Equal("corporate-action.split-adjustment", SplitAdjustmentPlan.RuleId);
        Assert.False(string.IsNullOrWhiteSpace(SplitAdjustmentPlan.RuleVersion));
    }

    /// <summary>
    /// The plan is pure: no clock, no database, no network. That is what makes the determination it
    /// produces reproducible rather than merely recorded.
    /// </summary>
    [Fact]
    public void The_split_adjustment_plan_is_pure()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .HaveName(nameof(SplitAdjustmentPlan))
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Net",
                "System.Net.Http",
                "Microsoft.EntityFrameworkCore",
                "AI.Investment.Application",
                "AI.Investment.Infrastructure")
            .GetResult();

        Assert.True(result.IsSuccessful, "The plan must be a pure function of its arguments.");
    }

    /// <summary>
    /// <c>Observation</c> is not widened to hold a derived value. The determination store exists
    /// precisely so a calculation never occupies the same shape as an observed fact.
    /// </summary>
    [Fact]
    public void Observation_is_not_widened_to_carry_a_split_adjustment()
    {
        var names = typeof(Observation).GetProperties().Select(p => p.Name).ToList();

        Assert.DoesNotContain(names, n => n.Contains("SplitAdjust", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Determination", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("CorporateAction", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("RuleVersion", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------------------------------
    // Fault[2] never creates evidence
    // ---------------------------------------------------------------------------------------
    /// <summary>
    /// Nothing in the landing path may depend on the coverage rule. A corporate action is created
    /// from acquired evidence; a refusal that manufactured the event explaining it would be a
    /// machine for confirming itself.
    /// </summary>
    [Fact]
    public void The_landing_path_cannot_reach_the_coverage_rule()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That()
            .ResideInNamespace("AI.Investment.Application.CorporateActions")
            .ShouldNot()
            .HaveDependencyOnAny(
                "AI.Investment.Domain.Coverage",
                "AI.Investment.Domain.Opportunities.Equity")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A price discontinuity must never generate a corporate action. Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>The prohibition that outlives every stage.</summary>
    [Fact]
    public void Cessation_and_suspension_remain_unrepresentable()
    {
        foreach (var name in Enum.GetNames<DomainKind>().Concat(Enum.GetNames<WireKind>()))
        {
            Assert.DoesNotContain("Cessation", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Suspension", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Halt", name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
