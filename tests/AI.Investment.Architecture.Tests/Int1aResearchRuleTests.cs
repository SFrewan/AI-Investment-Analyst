using System.Reflection;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Research;
using AI.Investment.Infrastructure.Ingestion;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// INT-1A's rules: the research foundation stands on evidence, and on nothing it was told to avoid.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The non-dependency guard is the load-bearing one.</strong> 23 Gate 6-relevant split events
/// still have no CorporateAction, and that debt is accepted only because nothing consumes the table.
/// The moment research reaches for it, the debt becomes a correctness problem in every feature built
/// on top - silently, because a missing split does not throw. This keeps the two apart by type rather
/// than by intention.
/// </para>
/// <para>
/// It is written against the compiled assembly rather than the source text, so a new file, a renamed
/// helper or an indirect reference is caught as readily as a literal one.
/// </para>
/// </remarks>
public sealed class Int1aResearchRuleTests
{
    private static readonly Assembly DomainAssembly = typeof(KnowledgeCutoff).Assembly;

    /// <summary>Every type in the research namespace.</summary>
    private static List<Type> ResearchTypes() => DomainAssembly
        .GetTypes()
        .Where(type => string.Equals(type.Namespace, "AI.Investment.Domain.Research", StringComparison.Ordinal))
        .ToList();

    /// <summary>
    /// Every type a research type mentions in a signature, a field, or a generic argument.
    /// </summary>
    /// <remarks>
    /// Reflection over the real members rather than a scan of the source, so an alias, a helper in
    /// another file, or a type reached through a generic cannot slip past.
    /// </remarks>
    private static IEnumerable<Type> ReferencedTypes(Type type)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var method in type.GetMethods(All))
        {
            foreach (var parameter in method.GetParameters())
            {
                foreach (var referenced in Expand(parameter.ParameterType))
                {
                    yield return referenced;
                }
            }

            foreach (var referenced in Expand(method.ReturnType))
            {
                yield return referenced;
            }
        }

        foreach (var field in type.GetFields(All))
        {
            foreach (var referenced in Expand(field.FieldType))
            {
                yield return referenced;
            }
        }

        foreach (var property in type.GetProperties(All))
        {
            foreach (var referenced in Expand(property.PropertyType))
            {
                yield return referenced;
            }
        }

        foreach (var constructor in type.GetConstructors(All))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                foreach (var referenced in Expand(parameter.ParameterType))
                {
                    yield return referenced;
                }
            }
        }
    }

    private static IEnumerable<Type> Expand(Type type)
    {
        yield return type;

        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var nested in Expand(argument))
                {
                    yield return nested;
                }
            }
        }

        if (type.HasElementType && type.GetElementType() is { } element)
        {
            foreach (var nested in Expand(element))
            {
                yield return nested;
            }
        }
    }

    // ---- the non-dependency -------------------------------------------------------------------

    /// <summary>
    /// No research type touches a corporate action, a split plan, or anything in that namespace.
    /// </summary>
    /// <remarks>
    /// Stated as a namespace ban rather than a list of type names, so a type added to
    /// <c>Domain.CorporateActions</c> later is covered without anybody remembering to extend this.
    /// </remarks>
    [Fact]
    public void No_research_type_depends_on_corporate_actions()
    {
        var corporateActionNamespace = typeof(CorporateAction).Namespace!;

        var offenders = ResearchTypes()
            .SelectMany(type => ReferencedTypes(type).Select(referenced => new { type, referenced }))
            .Where(x => string.Equals(x.referenced.Namespace, corporateActionNamespace, StringComparison.Ordinal))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "The INT-1A research foundation must not consume CorporateActions: 23 Gate 6-relevant events "
            + "still have no action, and that debt is tolerable only while nothing reads the table. Found: "
            + string.Join(", ", offenders));
    }

    /// <summary>
    /// The research namespace names no split-adjustment or Gate 6 type either.
    /// </summary>
    /// <remarks>
    /// The two other doors into the same debt. A split-adjusted price would import it through the
    /// adjustment path, and a Gate 6 coverage verdict would import it through the comparison path.
    /// </remarks>
    [Fact]
    public void No_research_type_depends_on_split_adjustment_or_gate_six()
    {
        var banned = new[] { "SplitAdjustment", "SplitRatio", "GateSix", "Gate6", "CorporateAction" };

        var offenders = ResearchTypes()
            .SelectMany(type => ReferencedTypes(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => x.referenced.Name.Contains(name, StringComparison.Ordinal)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    // ---- what the research namespace may touch --------------------------------------------------

    /// <summary>
    /// The research foundation reaches no database, no network, no clock and no model.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a pure rule over values handed to it. A clock would make a run's answer depend on when it
    /// was asked, which is the confusion the whole namespace is named to avoid; a database would make
    /// it depend on what happened to be stored; a provider would make it depend on the network.
    /// </para>
    /// <para>
    /// The AI fence is included here rather than assumed. INT-1A is deterministic infrastructure, and
    /// the layer that may reason arrives above it.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_research_foundation_is_pure()
    {
        var banned = new[]
        {
            "DbContext", "DbSet", "HttpClient", "IDataProvider", "IClock", "Npgsql",
            "Agent", "Llm", "OpenAi", "Anthropic", "Completion", "Prompt",
        };

        var offenders = ResearchTypes()
            .SelectMany(type => ReferencedTypes(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => x.referenced.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        // And the Domain assembly still references no other project, which is what makes the above
        // meaningful: a pure namespace inside an assembly that reached for Infrastructure would be
        // pure only in the places nobody had looked.
        Assert.DoesNotContain(
            DomainAssembly.GetReferencedAssemblies(),
            name => name.Name?.StartsWith("AI.Investment", StringComparison.Ordinal) == true);
    }

    /// <summary>
    /// The selector reads publication and never the period, and the type system says so.
    /// </summary>
    /// <remarks>
    /// The one comparison that matters. <c>KnowledgeCutoff.Admits</c> takes a single parameter, and it
    /// is the publication instant: there is no overload that could be handed a period by mistake, and
    /// no member of the cutoff type mentions the period at all.
    /// </remarks>
    [Fact]
    public void The_cutoff_can_only_be_compared_against_a_publication_instant()
    {
        var admits = typeof(KnowledgeCutoff).GetMethods()
            .Where(method => string.Equals(method.Name, nameof(KnowledgeCutoff.Admits), StringComparison.Ordinal))
            .ToList();

        var single = Assert.Single(admits);
        var parameter = Assert.Single(single.GetParameters());

        Assert.Equal("publishedAtUtc", parameter.Name);
        Assert.Equal(typeof(DateTime), parameter.ParameterType);
        Assert.Equal(typeof(bool), single.ReturnType);

        // The cutoff type exposes nothing named for a period, so the two cannot be transposed.
        Assert.DoesNotContain(
            typeof(KnowledgeCutoff).GetMembers().Select(member => member.Name),
            name => name.Contains("Period", StringComparison.OrdinalIgnoreCase)
                || name.Contains("AsOf", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every refusal reason is reported; none of them is a silent drop.</summary>
    /// <remarks>
    /// A coverage number is only meaningful beside what it excluded. The result type is required to
    /// carry a count for every decision the selector can make, so adding a refusal reason without
    /// reporting it is a failing test rather than a quietly smaller denominator.
    /// </remarks>
    [Fact]
    public void Every_refusal_reason_is_reported_in_the_result()
    {
        var selections = PointInTimeSelector.Select(
            KnowledgeCutoff.At(new DateTime(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc)),
            EvidenceAdmissibility.Of([]),
            [],
            []);

        var result = ResearchCoverageResult.From(selections);

        Assert.Equal(Enum.GetValues<PointInTimeDecision>().Length, result.ByDecision.Count);

        foreach (var decision in Enum.GetValues<PointInTimeDecision>())
        {
            Assert.True(result.ByDecision.ContainsKey(decision), $"{decision} is not reported.");
        }

        // And every decision reaches the digest, so a silently dropped category moves it.
        var canonical = string.Join('\n', result.Canonical());

        foreach (var decision in Enum.GetValues<PointInTimeDecision>())
        {
            Assert.Contains($"decision={decision}=", canonical, StringComparison.Ordinal);
        }
    }

    /// <summary>The research namespace exists where the architecture said it would.</summary>
    /// <remarks>
    /// The master architecture lists <c>Domain/Research</c> as a planned first-class namespace and
    /// places the point-in-time selection step at the DATA layer, selected on <c>PublishedAtUtc</c>.
    /// This is that namespace, in that place.
    /// </remarks>
    [Fact]
    public void The_research_context_is_where_the_architecture_placed_it()
    {
        Assert.NotEmpty(ResearchTypes());

        var architecture = File.ReadAllText(Path.Combine(
            RawArchiveRoot.Anchor(),
            Path.Combine("artifacts", "architecture", "master-system-architecture-v1.md")));

        Assert.Contains("observations, selected on PublishedAtUtc", architecture, StringComparison.Ordinal);
    }
}
