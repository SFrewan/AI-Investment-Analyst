using System.Reflection;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Securities;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The rules that keep the Corporate Actions context honest, as assertions rather than review
/// comments.
/// </summary>
/// <remarks>
/// The anti-pattern this context exists to avoid is specific and is recorded in the architecture:
/// mixing <c>Company</c> and <c>Security</c> makes history unrepresentable and <em>"corporate
/// actions become guesswork"</em>. These tests fail the build instead of relying on anyone
/// remembering that.
/// </remarks>
public sealed class CorporateActionRuleTests
{
    private static readonly Assembly DomainAssembly = typeof(CorporateAction).Assembly;
    private const string CorporateActionsNamespace = "AI.Investment.Domain.CorporateActions";

    /// <summary>
    /// The whole point of the reference model. A ticker is rewritten by the very events recorded
    /// here, so it cannot be what identifies them.
    /// </summary>
    [Fact]
    public void No_corporate_action_type_is_keyed_by_a_ticker_or_a_company()
    {
        var offenders = DomainAssembly.GetTypes()
            .Where(t => t.Namespace == CorporateActionsNamespace)
            .SelectMany(t => t.GetProperties().Select(p => new { Type = t, Property = p }))
            .Where(x =>
                x.Property.Name.Contains("Ticker", StringComparison.OrdinalIgnoreCase)
                || x.Property.Name.Contains("Symbol", StringComparison.OrdinalIgnoreCase)
                || x.Property.Name.Contains("CompanyId", StringComparison.OrdinalIgnoreCase)
                || x.Property.Name.Contains("Exchange", StringComparison.OrdinalIgnoreCase))
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A corporate action is attached to a SecurityId and to nothing else. Found: "
            + string.Join(", ", offenders));
    }

    /// <summary>The authoritative attachment is present, and it is the security.</summary>
    [Fact]
    public void A_corporate_action_is_attached_to_a_security()
    {
        var property = typeof(CorporateAction).GetProperty(nameof(CorporateAction.SecurityId));

        Assert.NotNull(property);
        Assert.Equal(typeof(SecurityId), property!.PropertyType);
    }

    /// <summary>
    /// The domain depends on nothing. Asserted for this namespace specifically, because a corporate
    /// action is the type most likely to tempt someone into referencing a vendor's client.
    /// </summary>
    [Fact]
    public void The_corporate_actions_namespace_depends_on_no_infrastructure_or_provider()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespace(CorporateActionsNamespace)
            .ShouldNot()
            .HaveDependencyOnAny(
                "AI.Investment.Infrastructure",
                "AI.Investment.Application",
                "AI.Investment.Api",
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "System.Data.Common",
                "System.Net.Http")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "The Corporate Actions domain must depend on nothing outside the Domain. Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// No vendor's name may appear in the domain. A provider-shaped type here would make the
    /// model a description of one vendor's feed rather than of corporate actions.
    /// </summary>
    [Fact]
    public void No_provider_specific_type_lives_in_the_corporate_actions_namespace()
    {
        var offenders = DomainAssembly.GetTypes()
            .Where(t => t.Namespace == CorporateActionsNamespace)
            .Where(t =>
                t.Name.Contains("Eodhd", StringComparison.OrdinalIgnoreCase)
                || t.Name.Contains("SecEdgar", StringComparison.OrdinalIgnoreCase)
                || t.Name.Contains("Provider", StringComparison.OrdinalIgnoreCase)
                || t.Name.Contains("Vendor", StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Name)
            .ToList();

        Assert.True(offenders.Count == 0, "Provider-specific types in the domain: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// A corporate action is evidence; a determination is a conclusion. Two tables and two types, so
    /// that one can never be read back as the other.
    /// </summary>
    [Fact]
    public void A_corporate_action_is_not_a_determination()
    {
        Assert.False(typeof(Determination).IsAssignableFrom(typeof(CorporateAction)));
        Assert.False(typeof(CorporateAction).IsAssignableFrom(typeof(Determination)));

        // And it carries none of the determination's reproducibility surface: a claim is not
        // recomputable from a rule and a set of input hashes, it is what somebody said.
        var names = typeof(CorporateAction).GetProperties().Select(p => p.Name).ToList();

        Assert.DoesNotContain("RuleId", names);
        Assert.DoesNotContain("RuleVersion", names);
        Assert.DoesNotContain("Inputs", names);
        Assert.DoesNotContain("Confidence", names);
    }

    /// <summary>
    /// The architecture's standing prohibition, pinned where it would be broken: neither the enum
    /// nor any type in the namespace may express a market-wide trading status. Until a venue-complete
    /// source exists, an interior gap that is really a suspension must keep presenting as a fault.
    /// </summary>
    [Fact]
    public void Nothing_in_the_corporate_actions_namespace_can_express_cessation_or_suspension()
    {
        var forbidden = new[] { "Cessation", "Suspension", "Suspend", "Halt", "Delisted", "IsDelisted" };

        var offenders = DomainAssembly.GetTypes()
            .Where(t => t.Namespace == CorporateActionsNamespace)
            .SelectMany(t =>
                t.GetProperties().Select(p => $"{t.Name}.{p.Name}")
                    .Concat(t.IsEnum ? Enum.GetNames(t).Select(n => $"{t.Name}.{n}") : []))
            .Where(name => forbidden.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "Trading cessation and suspension stay unrepresented until a venue-complete source "
            + "exists. Found: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// A corporate action is immutable. No public setter anywhere in the namespace, so a caller
    /// holding one cannot change what a source said.
    /// </summary>
    [Fact]
    public void No_type_in_the_corporate_actions_namespace_has_a_public_setter()
    {
        var offenders = DomainAssembly.GetTypes()
            .Where(t => t.Namespace == CorporateActionsNamespace)
            .SelectMany(t => t.GetProperties().Select(p => new { Type = t, Property = p }))
            .Where(x => x.Property.SetMethod is { IsPublic: true })
            .Where(x => !x.Property.SetMethod!.IsSpecialName || !IsRecordInitOnly(x.Property))
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.True(offenders.Count == 0, "Mutable corporate-action state: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// No corporate-action write port may rewrite or remove what was appended.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This rule was tighter in DOM-1, and the change is deliberate.</strong> It asserted
    /// that the application exposed no corporate-action write method at all, which was right while
    /// the write path did not exist: any writer then would have been a way around the Action/Policy
    /// seam. DOM-2 builds the path properly, so an append port now exists - and it is not a side
    /// door, because the only type that depends on it dispatches through the gateway. That is
    /// asserted directly in <c>CorporateActionLandingRuleTests</c>, which is where the intent of the
    /// old rule now lives.
    /// </para>
    /// <para>
    /// What survives unchanged is the part no stage may relax: appending is the only verb. A port
    /// offering an update or a delete would make the append-only guarantee depend on nobody calling
    /// the method, and the guard would be refusing a write the code had asked for.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_corporate_action_port_offers_an_update_or_a_delete()
    {
        var applicationAssembly = typeof(AI.Investment.Application.Actions.ActionGateway).Assembly;

        var mutators = applicationAssembly.GetTypes()
            .Where(t => t.IsInterface && t.Name.Contains("CorporateAction", StringComparison.Ordinal))
            .SelectMany(t => t.GetMethods())
            .Where(m =>
                m.Name.StartsWith("Update", StringComparison.Ordinal)
                || m.Name.StartsWith("Delete", StringComparison.Ordinal)
                || m.Name.StartsWith("Remove", StringComparison.Ordinal)
                || m.Name.StartsWith("Replace", StringComparison.Ordinal)
                || m.Name.StartsWith("Overwrite", StringComparison.Ordinal))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .ToList();

        Assert.True(
            mutators.Count == 0,
            "A corporate action is append-only. Found: " + string.Join(", ", mutators));
    }

    private static bool IsRecordInitOnly(PropertyInfo property) =>
        property.SetMethod!.ReturnParameter
            .GetRequiredCustomModifiers()
            .Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit");
}
