using System.Reflection;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Coverage;
using AI.Investment.Infrastructure.Persistence;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// DOM-3C §21: the Gate 6 shadow comparator can never become Gate 6 behaviour.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A hybrid split path is the failure mode this guards.</strong> Applying new
/// CorporateAction evidence where it exists and falling back to the stored quotient everywhere else
/// produces a Gate 6 that looks correct while seventy-six historical splits still have no
/// evidence-backed Security identity - and it would keep looking correct for as long as that stayed
/// true. DOM-3C measured that path deliberately and forbade shipping it.
/// </para>
/// <para>
/// <strong>The guard is absence, not a flag.</strong> A boolean can be flipped by a later change
/// that means no harm; a type that no production assembly contains cannot be switched on at all. So
/// the comparator lives in the test assembly, and this test is what keeps it there - if someone
/// moves or copies it into the Domain, Application, Infrastructure or Api, this fails and says why.
/// </para>
/// </remarks>
public sealed class Gate6ShadowRuleTests
{
    /// <summary>Every assembly that ships. The comparator must be in none of them.</summary>
    private static readonly Assembly[] ProductionAssemblies =
    [
        typeof(CorporateAction).Assembly,
        typeof(CoverageEvaluation).Assembly,
        typeof(CorporateActionV2Rule).Assembly,
        typeof(AppDbContext).Assembly,
    ];

    /// <summary>Names the comparator owns. Any of them in a shipping assembly is the failure.</summary>
    private static readonly string[] ComparatorTypeNames =
    [
        "Gate6SplitMode",
        "Gate6ShadowModes",
        "Gate6AcceptedSplit",
        "Gate6ModeComposition",
        "Gate6ShadowTarget",
    ];

    [Fact]
    public void No_production_assembly_contains_the_shadow_comparator()
    {
        var offenders = ProductionAssemblies
            .SelectMany(assembly => assembly.GetTypes().Select(type => new { Assembly = assembly, Type = type }))
            .Where(x => ComparatorTypeNames.Contains(x.Type.Name, StringComparer.Ordinal))
            .Select(x => $"{x.Assembly.GetName().Name}.{x.Type.FullName}")
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "The Gate 6 shadow comparator is a DOM-3C diagnostic and must exist only in the test assemblies. A hybrid "
            + "split path in production would hide incomplete CorporateAction coverage for as long as the coverage "
            + "stayed incomplete. Found: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// No production type offers a way to choose which split evidence Gate 6 uses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The comparator could also arrive without its own name, as a mode or strategy on something
    /// that already ships. Gate 6's split handling takes stored splits and nothing else, and this
    /// says so: no shipping type may expose a member that switches between split evidence paths.
    /// </para>
    /// <para>
    /// <strong>Naming a vendor is not selecting a path.</strong> The first form of this rule banned
    /// anything containing <c>SplitSource</c> and immediately caught
    /// <c>DiscoverySettings.SplitSourceId</c> - which is the direct sibling of <c>PriceSourceId</c>
    /// and says <em>which vendor</em> supplies corporate actions, a fact its own documentation
    /// calls "the installation's fact". That is provenance configuration and has nothing to do with
    /// the legacy-versus-CorporateAction question. The rule was narrowed to what it was written to
    /// forbid rather than deleted, and the distinction is recorded here so it is not re-broadened
    /// by someone reading only the list.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_production_type_exposes_a_split_source_selector()
    {
        string[] banned =
        [
            "SplitMode",
            "SplitStrategy",
            "SplitSourceSelector",
            "SplitEvidenceMode",
            "UseCorporateActionSplits",
            "HybridSplit",
        ];

        var offenders = ProductionAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type
                .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(member => new { Type = type, Member = member }))
            .Where(x => banned.Any(name => x.Member.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .Select(x => $"{x.Type.FullName}.{x.Member.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "Gate 6 reads the splits the store holds. A selector between split sources is the hybrid path under "
            + "another name and needs an architecture stage, not a member. Found: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// A Fault[2] event cannot become a CorporateAction.
    /// </summary>
    /// <remarks>
    /// DOM-3C §24 is explicit that a remaining Fault[2] stays unexplained: it must not be read as a
    /// split, a merger, a delisting, a suspension, a cessation or a provider error. The structural
    /// form of that rule is that nothing which records a corporate action can see a coverage fault,
    /// so no code path exists along which a discontinuity could be turned into evidence.
    /// </remarks>
    [Fact]
    public void Nothing_that_records_a_corporate_action_can_see_a_coverage_fault()
    {
        var offenders = typeof(CorporateAction).Assembly.GetTypes()
            .Where(type => type.Namespace == "AI.Investment.Domain.CorporateActions")
            .SelectMany(type => type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetParameters().Select(parameter => new { Type = type, Method = method, parameter.ParameterType })))
            .Where(x => x.ParameterType.Namespace is "AI.Investment.Domain.Coverage" or "AI.Investment.Domain.Opportunities.Equity")
            .Select(x => $"{x.Type.Name}.{x.Method.Name}({x.ParameterType.Name})")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A corporate action is recorded from authoritative evidence, never derived from a price discontinuity. "
            + "Found: " + string.Join(", ", offenders));
    }
}
