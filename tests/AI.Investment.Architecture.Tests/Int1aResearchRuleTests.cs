using System.Reflection;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Evidence;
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

    /// <summary>
    /// Every type in the research namespace, including the ones beneath it.
    /// </summary>
    /// <remarks>
    /// A prefix rather than an exact match. INT-1B added <c>Domain.Research.Features</c>, and a
    /// guard that checked only the exact namespace would have let the whole feature layer out from
    /// under these rules by being one segment deeper - which is the least visible way for a
    /// non-dependency guard to stop covering anything.
    /// </remarks>
    internal static List<Type> ResearchTypes() => DomainAssembly
        .GetTypes()
        .Where(type => type.Namespace is { } ns
            && (string.Equals(ns, ResearchNamespace, StringComparison.Ordinal)
                || ns.StartsWith(ResearchNamespace + ".", StringComparison.Ordinal)))
        .ToList();

    /// <summary>
    /// The research types that build a predictor: everything except the outcome-validation layer.
    /// </summary>
    /// <remarks>
    /// INT-1D added <c>Domain.Research.Validation</c>, which measures what happened after a
    /// ranking and must read corporate actions to refuse a window it cannot adjust. The
    /// corporate-action bans below are about the half that forms the prediction, where reading a
    /// split-sensitive figure without its split is the silent defect they exist to stop. Every
    /// other rule in this class still runs over the whole research namespace.
    /// </remarks>
    internal static List<Type> PredictorTypes() => ResearchTypes()
        .Where(type => !string.Equals(
            type.Namespace, Int1dValidationRuleTests.ValidationNamespace, StringComparison.Ordinal))
        .ToList();

    internal const string ResearchNamespace = "AI.Investment.Domain.Research";

    /// <summary>
    /// The same reference walk below, for the guards a later research stage adds.
    /// </summary>
    /// <remarks>
    /// Exposed rather than copied. INT-1C guards the ranking namespace against a different set of
    /// dependencies, and a second implementation of the walk could disagree with this one about
    /// what counts as a reference - which would make one of the two guards quietly weaker while
    /// both still passed.
    /// </remarks>
    internal static IEnumerable<Type> Referenced(Type type) => ReferencedTypes(type);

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
    /// The predictor half of the research context touches no corporate action.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stated as a namespace ban rather than a list of type names, so a type added to
    /// <c>Domain.CorporateActions</c> later is covered without anybody remembering to extend this.
    /// </para>
    /// <para>
    /// <strong>INT-1D carved out exactly one exception, and narrowed rather than weakened the
    /// rule.</strong> The forward-outcome labeller reads splits <em>in order to refuse</em> a
    /// window it cannot adjust - the opposite of the failure this test exists to prevent, which is
    /// a figure computed as though a split had not happened. Every other research type is still
    /// banned, and <c>Int1dValidationRuleTests</c> pins the exception to one named type, so the
    /// two tests together permit strictly less than this one alone used to describe.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_research_type_depends_on_corporate_actions()
    {
        var corporateActionNamespace = typeof(CorporateAction).Namespace!;

        var offenders = PredictorTypes()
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
    /// <para>
    /// The two other doors into the same debt. A split-adjusted price would import it through the
    /// adjustment path, and a Gate 6 coverage verdict would import it through the comparison path.
    /// </para>
    /// <para>
    /// <strong>Reaching out is what is banned, and INT-1B sharpened the difference.</strong> The
    /// feature layer declares <c>CorporateActionsDependency</c> - an enum, inside the research
    /// namespace, whose whole job is to state that a feature does <em>not</em> depend on corporate
    /// actions. A name-only ban read that declaration as the thing it forbids. So a reference to
    /// another research type is not an offence, and the allowed set of such names is pinned below
    /// rather than left open: a research type actually called <c>SplitAdjustmentPlan</c> would
    /// still fail.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_research_type_depends_on_split_adjustment_or_gate_six()
    {
        var banned = new[] { "SplitAdjustment", "SplitRatio", "GateSix", "Gate6", "CorporateAction" };

        var named = PredictorTypes()
            .SelectMany(type => ReferencedTypes(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => x.referenced.Name.Contains(name, StringComparison.Ordinal)))
            .ToList();

        var offenders = named
            .Where(x => !IsResearchType(x.referenced))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        // The only research-internal type allowed to carry one of these names is the declaration
        // that a feature has no such dependency. Anything else named like the machinery is the
        // machinery, reimplemented one namespace over.
        Assert.Equal(
            ["CorporateActionsDependency"],
            named.Select(x => x.referenced.Name).Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal).ToList());
    }

    private static bool IsResearchType(Type type) => type.Namespace is { } ns
        && (string.Equals(ns, ResearchNamespace, StringComparison.Ordinal)
            || ns.StartsWith(ResearchNamespace + ".", StringComparison.Ordinal));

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
    /// The cutoff is compared against publication, never against the period a value describes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one comparison that matters, asserted on the cutoff the platform already had.
    /// <see cref="KnowledgeCutoff"/> lives in <c>Domain.Analytics</c> and predates INT-1A; INT-1B
    /// removed the near-identical copy that INT-1A had added under <c>Domain.Research</c>, because
    /// two types spelling the same rule is how the two halves of the rule drift apart.
    /// </para>
    /// <para>
    /// <strong>Stated behaviourally rather than by member name.</strong> The cutoff's own instant is
    /// legitimately called <c>AsOfUtc</c> - it is the moment the reader stands at - so a scan for that
    /// word proves nothing either way. What must hold is that a value's period cannot change the
    /// verdict and its publication instant alone decides it, which is checked here by handing the
    /// cutoff provenance whose three timestamps deliberately disagree.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_cutoff_can_only_be_compared_against_a_publication_instant()
    {
        var cutoffInstant = new DateTime(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var cutoff = KnowledgeCutoff.At(cutoffInstant);

        // No overload of Admits can be handed a period: each takes exactly one argument, and that
        // argument is either the publication instant itself or the provenance that carries it.
        var admits = typeof(KnowledgeCutoff).GetMethods()
            .Where(method => string.Equals(method.Name, nameof(KnowledgeCutoff.Admits), StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(admits);

        foreach (var overload in admits)
        {
            var parameter = Assert.Single(overload.GetParameters());

            Assert.Equal(typeof(bool), overload.ReturnType);

            Assert.True(
                parameter.ParameterType == typeof(DateTime) || parameter.ParameterType == typeof(Provenance),
                $"Admits({parameter.ParameterType.Name}) takes something other than a publication instant.");

            if (parameter.ParameterType == typeof(DateTime))
            {
                Assert.Equal("publishedAtUtc", parameter.Name);
            }
        }

        // A figure describing a period long past, but not published until after the cutoff, is
        // refused - and the retrieval instant, later still, does not enter into it.
        var notYetPublished = Provenance.Create(
            "sec-edgar",
            asOfUtc: new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            publishedAtUtc: new DateTime(2024, 8, 1, 0, 0, 0, DateTimeKind.Utc),
            retrievedAtUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(cutoff.Admits(notYetPublished));
        Assert.False(cutoff.Admits(notYetPublished.PublishedAtUtc));

        // And the mirror: the period is irrelevant in the admitting direction too, so a value whose
        // period sits after the cutoff is still admitted when its publication sits before it.
        var publishedEarly = Provenance.Create(
            "sec-edgar",
            asOfUtc: new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            publishedAtUtc: new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            retrievedAtUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(cutoff.Admits(publishedEarly));

        // The selector inherits the same rule: the period appears in the refusal text, never in the
        // decision.
        var admissibility = EvidenceAdmissibility.Of(
        [
            new EvidenceFamilyRuling(
                "sec-edgar", "financials.", PublicationSemantics.IndependentlyEstablished, "test"),
        ]);

        var selections = PointInTimeSelector.Select(
            cutoff,
            admissibility,
            [],
            [
                new ResearchCandidate(
                    "sec-edgar|1|financials.revenue|2024Q1|a", "1|financials.revenue|2024Q1", "CIK1",
                    "sec-edgar", "financials.revenue",
                    PeriodUtc: new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc),
                    PublishedAtUtc: new DateTime(2024, 8, 1, 0, 0, 0, DateTimeKind.Utc),
                    "100"),
            ]);

        Assert.Equal(PointInTimeDecision.ExcludedAfterCutoff, Assert.Single(selections).Decision);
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
