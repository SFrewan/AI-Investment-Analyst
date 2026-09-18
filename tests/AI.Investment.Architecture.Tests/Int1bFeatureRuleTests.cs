using System.Reflection;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// INT-1B's rules: a feature stands on the point-in-time foundation, and on nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The corporate-action and purity guards are inherited, not restated.</strong>
/// <see cref="Int1aResearchRuleTests"/> matches the research namespace by prefix, so every rule it
/// holds - no corporate actions, no Gate 6, no database, no clock, no model, no provider - already
/// covers <c>Domain.Research.Features</c>. Restating them here would create a second copy that
/// could be relaxed on its own.
/// </para>
/// <para>
/// What is here is what INT-1B adds: that the feature layer reaches its evidence only through the
/// selector, that every feature classifies its corporate-action dependency, that only the
/// unclassified-free ones can compute, that no coverage figure can be published without its
/// denominator, and that none of this widened <c>Observation</c>.
/// </para>
/// </remarks>
public sealed class Int1bFeatureRuleTests
{
    /// <summary>
    /// Every public instance property <see cref="Observation"/> is allowed to have.
    /// </summary>
    /// <remarks>
    /// Spelled out so that adding a field - a cached feature value, a derived flag - is a failing
    /// test with this comment attached rather than a quiet migration.
    /// </remarks>
    private static readonly string[] ObservationShape =
    [
        "Attribute", "Caveats", "Confidence", "Id", "Kind", "Provenance", "PublishedAtUtc",
        "Subject", "Value",
    ];

    private static List<Type> FeatureTypes() => Int1aResearchRuleTests.ResearchTypes()
        .Where(type => string.Equals(
            type.Namespace, "AI.Investment.Domain.Research.Features", StringComparison.Ordinal))
        .ToList();

    private static List<IResearchFeature> Features() => ResearchFeatureCatalogue.All.ToList();

    // ---- the feature layer stands on the point-in-time foundation -------------------------------

    /// <summary>
    /// The only way evidence enters a feature is through a snapshot built from selections.
    /// </summary>
    /// <remarks>
    /// Asserted on the compiled signatures. <see cref="ResearchInputSnapshot"/> can be built only
    /// from <see cref="ResearchSelection"/>s, and every feature's compute method takes the
    /// snapshot - so there is no overload through which a feature could be handed a raw
    /// observation, a row, or a candidate the selector refused.
    /// </remarks>
    [Fact]
    public void A_feature_can_only_be_handed_evidence_the_selector_admitted()
    {
        var builders = typeof(ResearchInputSnapshot)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(ResearchInputSnapshot))
            .ToList();

        var builder = Assert.Single(builders);

        Assert.Equal(nameof(ResearchInputSnapshot.From), builder.Name);

        Assert.Contains(
            builder.GetParameters(),
            parameter => parameter.ParameterType == typeof(IEnumerable<ResearchSelection>));

        // No public constructor, so the only route in is the one above.
        Assert.Empty(typeof(ResearchInputSnapshot).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        foreach (var feature in Features())
        {
            var compute = feature.GetType().GetMethod(nameof(IResearchFeature.Compute))!;

            Assert.Equal(typeof(ResearchInputSnapshot), compute.GetParameters()[0].ParameterType);
        }
    }

    /// <summary>
    /// No feature type reads a clock, so nothing it produces depends on when it was asked.
    /// </summary>
    /// <remarks>
    /// Read out of the compiled IL rather than the source. A feature that called
    /// <c>DateTime.UtcNow</c> would compute against the present instead of the cutoff, which is the
    /// "implicit latest current state" the stage forbids - and it would do so without any signature
    /// changing, so reflection over members could not see it.
    /// </remarks>
    [Fact]
    public void No_research_type_reads_a_clock()
    {
        var clock = new[]
        {
            typeof(DateTime).GetProperty(nameof(DateTime.UtcNow))!.GetMethod!,
            typeof(DateTime).GetProperty(nameof(DateTime.Now))!.GetMethod!,
            typeof(DateTimeOffset).GetProperty(nameof(DateTimeOffset.UtcNow))!.GetMethod!,
            typeof(DateTimeOffset).GetProperty(nameof(DateTimeOffset.Now))!.GetMethod!,
        }.Select(method => method.MetadataToken).ToHashSet();

        var offenders = new List<string>();
        var scanned = 0;

        foreach (var type in Int1aResearchRuleTests.ResearchTypes())
        {
            foreach (var method in Methods(type))
            {
                var body = method.GetMethodBody();

                if (body is null)
                {
                    continue;
                }

                var il = body.GetILAsByteArray();

                if (il is null)
                {
                    continue;
                }

                scanned++;

                foreach (var token in CallTokens(il))
                {
                    if (clock.Contains(token) && Resolve(type, token) is { } resolved
                        && resolved.DeclaringType?.Namespace == "System")
                    {
                        offenders.Add($"{type.Name}.{method.Name} -> {resolved.DeclaringType.Name}.{resolved.Name}");
                    }
                }
            }
        }

        // A scan that found nothing because it read nothing would pass vacuously.
        Assert.True(scanned > 50, $"Only {scanned} method bodies were scanned; the guard is not looking.");
        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    // ---- every feature classifies its corporate-action dependency ---------------------------------

    /// <summary>Every feature in the assembly is catalogued, and every one is classified.</summary>
    /// <remarks>
    /// Both halves matter. A classified feature nobody catalogued would never be run and never be
    /// checked; a catalogued feature nobody classified would be run under a default, and the
    /// default of that question is the one that ships wrong numbers.
    /// </remarks>
    [Fact]
    public void Every_feature_in_the_assembly_is_catalogued_and_classified()
    {
        var implementations = FeatureTypes()
            .Where(type => typeof(IResearchFeature).IsAssignableFrom(type)
                && !type.IsAbstract && !type.IsInterface)
            .ToList();

        Assert.NotEmpty(implementations);

        var catalogued = Features().Select(feature => feature.GetType()).ToHashSet();

        Assert.All(implementations, type => Assert.Contains(type, catalogued));

        Assert.All(
            Features(),
            feature => Assert.NotEqual(
                CorporateActionsDependency.Unclassified, feature.Definition.CorporateActions));
    }

    /// <summary>Only a feature declaring no dependency may produce a value in this build.</summary>
    [Fact]
    public void Only_a_dependency_free_feature_is_computable_in_this_build()
    {
        Assert.All(
            Features(),
            feature => Assert.Equal(
                feature.Definition.CorporateActions == CorporateActionsDependency.None,
                feature.Definition.IsComputableInThisBuild));

        Assert.All(
            ResearchFeatureCatalogue.Computable,
            feature => Assert.Equal(CorporateActionsDependency.None, feature.Definition.CorporateActions));
    }

    /// <summary>
    /// The dependency is bound into the definition digest, so reclassifying is a visible change.
    /// </summary>
    [Fact]
    public void The_corporate_action_dependency_reaches_the_definition_digest()
    {
        var definition = LatestRevenueFeature.Contract;

        Assert.Contains(
            $"corporate-actions={CorporateActionsDependency.None}",
            definition.Canonical());
    }

    // ---- nothing about ranking, portfolios or trading -----------------------------------------------

    /// <summary>
    /// The feature layer names nothing from the decision, opportunity or portfolio vocabulary.
    /// </summary>
    /// <remarks>
    /// INT-1B stops at features and non-investment primitives. A reference to a score, a rank, an
    /// opportunity or a position would be the layer above reaching down into this one, and the
    /// point of building this one first is that the layer above does not exist yet.
    /// </remarks>
    [Fact]
    public void No_feature_type_depends_on_ranking_portfolios_or_trading()
    {
        var banned = new[]
        {
            "Opportunity", "Portfolio", "Position", "Trade", "Order", "Rank", "Scoring",
            "ScoringEngine", "ScoreComponent", "Decision", "Strategy", "Recommendation", "Autonomy",
        };

        var offenders = FeatureTypes()
            .SelectMany(type => Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => x.referenced.Name.Contains(name, StringComparison.Ordinal)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    // ---- versioning and denominators are mandatory ----------------------------------------------------

    /// <summary>A definition cannot exist without an algorithm version, and it reaches the digest.</summary>
    [Fact]
    public void A_feature_version_is_mandatory_and_bound_into_the_definition_digest()
    {
        var version = typeof(FeatureDefinition).GetProperty(nameof(FeatureDefinition.AlgorithmVersion))!;

        Assert.False(Nullable.GetUnderlyingType(version.PropertyType) is not null);
        Assert.Null(version.SetMethod);

        foreach (var feature in Features())
        {
            var canonical = feature.Definition.Canonical();

            Assert.Contains($"algorithm-version={feature.Definition.AlgorithmVersion}", canonical);
        }
    }

    /// <summary>
    /// A coverage proportion cannot be built without naming its base.
    /// </summary>
    /// <remarks>
    /// Checked on the type rather than on any particular report. <see cref="CoverageRatio"/> has
    /// one factory and it requires the denominator's name, so there is no route by which an
    /// aggregate report could publish a percentage whose base was unstated - which is exactly how
    /// a feature computed for 37 members gets presented as covering 400.
    /// </remarks>
    [Fact]
    public void A_coverage_figure_cannot_be_published_without_its_denominator()
    {
        var factories = typeof(CoverageRatio)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(CoverageRatio))
            .ToList();

        var factory = Assert.Single(factories);

        Assert.Contains(factory.GetParameters(), parameter => parameter.Name == "denominatorName");

        Assert.All(
            factory.GetParameters(),
            parameter => Assert.False(parameter.IsOptional, $"'{parameter.Name}' may not be optional."));

        // And the rendered form always carries it, so a report that only prints ToString still says
        // what the base was.
        Assert.Contains("UniverseAtCutoff", CoverageRatio.Of(37, 400, "UniverseAtCutoff").ToString());

        // Both denominators reach the coverage canonical form, so dropping one moves the digest.
        var canonical = FeatureCoverageReport
            .From(LatestRevenueFeature.Contract, 0, 0, [])
            .Canonical();

        Assert.Contains("coverage=UniverseAtCutoff|0|0", canonical);
        Assert.Contains("coverage=EligibleForFeature|0|0", canonical);
    }

    // ---- Observation was not widened -------------------------------------------------------------------

    /// <summary>
    /// No research or feature type touches <see cref="Observation"/>, and its shape is unchanged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The established invariant is that <c>Observation</c> records facts obtained from a source
    /// and is never widened to absorb derived state. The feature layer therefore reaches it not at
    /// all: the projection into <see cref="ResearchCandidate"/> happens in the infrastructure that
    /// queries the database, and the Domain never sees the entity.
    /// </para>
    /// <para>
    /// The property list is spelled out so that adding a field to <c>Observation</c> - a cached
    /// feature value, a derived flag - is a failing test with this comment attached rather than a
    /// quiet migration.
    /// </para>
    /// </remarks>
    [Fact]
    public void Observation_is_untouched_by_research_and_unwidened()
    {
        var offenders = Int1aResearchRuleTests.ResearchTypes()
            .SelectMany(type => Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => x.referenced == typeof(Observation) || x.referenced == typeof(ObservationValue))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        var properties = typeof(Observation)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(ObservationShape, properties);
    }

    // ---- reflection helpers ------------------------------------------------------------------------------

    private static IEnumerable<MethodBase> Methods(Type type)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var method in type.GetMethods(All))
        {
            yield return method;
        }

        foreach (var constructor in type.GetConstructors(All))
        {
            yield return constructor;
        }
    }

    /// <summary>Every metadata token a call instruction in this IL refers to.</summary>
    /// <remarks>
    /// A deliberately small reader: it walks the byte array looking for <c>call</c> (0x28),
    /// <c>callvirt</c> (0x6F) and <c>newobj</c> (0x73), each followed by a four-byte token. It can
    /// mis-read a token out of an operand that happens to follow one of those bytes, which is why
    /// the caller resolves the token and checks the declaring type before reporting anything.
    /// </remarks>
    private static IEnumerable<int> CallTokens(byte[] il)
    {
        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] is 0x28 or 0x6F or 0x73)
            {
                yield return BitConverter.ToInt32(il, i + 1);
            }
        }
    }

    private static MethodBase? Resolve(Type type, int token)
    {
        try
        {
            return type.Module.ResolveMethod(token);
        }
        catch (ArgumentException)
        {
            // A token read out of an operand rather than an instruction. Not a call at all.
            return null;
        }
    }

    private static IEnumerable<Type> Referenced(Type type)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var method in type.GetMethods(All))
        {
            foreach (var parameter in method.GetParameters())
            {
                yield return parameter.ParameterType;
            }

            yield return method.ReturnType;
        }

        foreach (var field in type.GetFields(All))
        {
            yield return field.FieldType;
        }

        foreach (var property in type.GetProperties(All))
        {
            yield return property.PropertyType;
        }

        foreach (var constructor in type.GetConstructors(All))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }
    }
}
