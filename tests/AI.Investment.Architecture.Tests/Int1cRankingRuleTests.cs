using System.Reflection;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// INT-1C's rules: a rank interprets facts, and never becomes one.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Most of the guards are inherited rather than restated.</strong>
/// <see cref="Int1aResearchRuleTests"/> matches the research namespace by prefix, so
/// <c>Domain.Research.Ranking</c> is already covered by its rules - no corporate actions, no split
/// adjustment, no Gate 6, no database, no clock, no HTTP client, no provider, no model. Copying
/// them here would create a second set that could be relaxed on its own while the first still
/// passed.
/// </para>
/// <para>
/// What is here is what ranking adds. A score interprets features and must not be able to rewrite
/// them; a missing value must not be able to become a low one; an ambiguous fact must not be able
/// to be resolved; a denominator must not be able to be dropped; corroboration must not be able to
/// be redefined into existence; and today's sector classification must not be able to reach a
/// historical peer group.
/// </para>
/// </remarks>
public sealed class Int1cRankingRuleTests
{
    internal const string RankingNamespace = "AI.Investment.Domain.Research.Ranking";

    private static List<Type> RankingTypes() => Int1aResearchRuleTests.ResearchTypes()
        .Where(type => string.Equals(type.Namespace, RankingNamespace, StringComparison.Ordinal))
        .ToList();

    // ---- the ranking layer stands on the feature layer -------------------------------------------

    /// <summary>
    /// A ranking can only be produced from a completed feature run.
    /// </summary>
    /// <remarks>
    /// Asserted on the compiled signature. There is one entry point and it takes a
    /// <see cref="FeatureRun"/>, so there is no overload through which a caller could hand the
    /// engine raw observations, a database projection, or numbers it computed itself under a rule
    /// the feature layer never saw.
    /// </remarks>
    [Fact]
    public void A_ranking_can_only_be_produced_from_a_completed_feature_run()
    {
        var entryPoints = typeof(ResearchRankingEngine)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(ResearchRanking))
            .ToList();

        var entry = Assert.Single(entryPoints);

        Assert.Equal(nameof(ResearchRankingEngine.Rank), entry.Name);
        Assert.Equal(typeof(FeatureRun), entry.GetParameters()[0].ParameterType);
    }

    /// <summary>
    /// A component binds a whole versioned feature contract, not a loose key.
    /// </summary>
    /// <remarks>
    /// Naming a feature by string would let a score keep pointing at a key whose algorithm had
    /// been rewritten underneath it, and the definition digest would not move. Binding the
    /// contract makes the version and the algorithm part of the score's own identity.
    /// </remarks>
    [Fact]
    public void A_score_component_binds_a_versioned_feature_contract()
    {
        Assert.Equal(
            typeof(FeatureDefinition),
            typeof(ResearchScoreComponent).GetProperty(nameof(ResearchScoreComponent.Feature))!.PropertyType);

        var component = ResearchScoreCatalogue.V1.Components[0];

        Assert.Contains(
            component.Canonical(),
            line => line == $"feature-digest={component.Feature.Digest()}");

        Assert.Contains(
            component.Canonical(),
            line => line == $"feature-version={component.Feature.AlgorithmVersion}");
    }

    /// <summary>
    /// The ranking layer does not reach for the per-subject absolute-scale scoring framework.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Domain.Analytics.Scoring</c> already exists and answers a different question: it places
    /// one subject's <see cref="MetricResult"/>s on ranges declared as absolute constants, with
    /// weights that need not sum to anything and a coverage floor that renormalises over whatever
    /// was present. Every one of those is deliberate there and wrong here - a cross-sectional
    /// research rank compares subjects against each other at a cutoff, requires all its components,
    /// and must sum its weights to one.
    /// </para>
    /// <para>
    /// So the two stay separate, and the guard exists because merging them would look like tidying
    /// up. The failure mode is quiet: a research rank that silently renormalised over present
    /// components would rank a subject higher for the evidence it lacked.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_ranking_layer_does_not_reuse_the_absolute_scale_scoring_framework()
    {
        const string analyticsScoring = "AI.Investment.Domain.Analytics.Scoring";

        var offenders = RankingTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => string.Equals(x.referenced.Namespace, analyticsScoring, StringComparison.Ordinal))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "Analytics.Scoring is a per-subject absolute-scale metric score and Research.Ranking is "
            + "a cross-sectional point-in-time research rank. Sharing types between them would "
            + "import a coverage-renormalising, free-weight contract into a layer whose correctness "
            + "depends on neither. Found: " + string.Join(", ", offenders));
    }

    // ---- direction is the score's, never the feature's ---------------------------------------------

    /// <summary>
    /// A feature says what a number is. It never says whether more of it is desirable.
    /// </summary>
    /// <remarks>
    /// The separation INT-1B built and INT-1C depends on. If direction lived on
    /// <see cref="FeatureDefinition"/>, two strategies reading the same filing in opposite
    /// directions could not coexist, and every stored feature value would silently become an
    /// investment opinion.
    /// </remarks>
    [Fact]
    public void Investment_direction_lives_on_the_score_and_not_on_the_feature()
    {
        var featureFields = typeof(FeatureDefinition)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToList();

        Assert.DoesNotContain(featureFields, name =>
            name.Contains("Direction", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Preferred", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Desirab", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(
            RankingNamespace,
            typeof(ScoreDirection).Namespace);

        // And the feature layer cannot see the enum at all: nothing in Research.Features mentions
        // it, so a feature could not begin carrying a direction without moving namespace first.
        var featureTypesNamingDirection = Int1aResearchRuleTests.ResearchTypes()
            .Where(type => string.Equals(
                type.Namespace, "AI.Investment.Domain.Research.Features", StringComparison.Ordinal))
            .Where(type => Int1aResearchRuleTests.Referenced(type).Any(referenced => referenced == typeof(ScoreDirection)))
            .ToList();

        Assert.Empty(featureTypesNamingDirection);
    }

    /// <summary>
    /// A feature whose ordering is a statement about the record cannot be given a direction.
    /// </summary>
    /// <remarks>
    /// Behavioural rather than structural, because the rule is about what the constructor refuses.
    /// Every catalogue feature ordered about the evidence is offered to a component and must be
    /// rejected - ranking a company for how much of it this platform happens to have seen would
    /// confuse the platform's coverage with the company's merits.
    /// </remarks>
    [Fact]
    public void Only_a_feature_this_build_declined_to_order_can_be_given_a_direction()
    {
        var evidenceOrdered = ResearchFeatureCatalogue.All
            .Select(feature => feature.Definition)
            .Where(definition => definition.Ordinality != FeatureOrdinality.NoSemanticOrdering)
            .ToList();

        Assert.NotEmpty(evidenceOrdered);

        foreach (var definition in evidenceOrdered)
        {
            Assert.ThrowsAny<Exception>(() => ResearchScoreComponent.Create(
                definition, ScoreDirection.HigherPreferred, 0.5m, "should be refused"));
        }
    }

    // ---- what cannot become a number ------------------------------------------------------------------

    /// <summary>
    /// A subject that was not ranked has no score, and the type cannot express one.
    /// </summary>
    /// <remarks>
    /// The single rule the whole layer is built around. A refused subject carrying a zero would
    /// sort below every measured subject and be indistinguishable from one measured and found
    /// poor - so the score is nullable, there is no factory taking a bare number, and the only way
    /// to obtain a scored outcome is through the engine.
    /// </remarks>
    [Fact]
    public void A_score_cannot_be_manufactured_and_a_refusal_cannot_carry_one()
    {
        var score = typeof(ResearchRankingOutcome)
            .GetProperty(nameof(ResearchRankingOutcome.ResearchOpportunityScore))!;

        Assert.Equal(typeof(decimal?), score.PropertyType);
        Assert.Null(score.SetMethod);

        Assert.Equal(
            typeof(int?),
            typeof(ResearchRankingOutcome).GetProperty(nameof(ResearchRankingOutcome.ResearchRank))!.PropertyType);

        // No public constructor and no public factory: an outcome can only come from the engine,
        // so nothing outside can assert a score for a subject the rules refused.
        Assert.Empty(typeof(ResearchRankingOutcome).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        Assert.DoesNotContain(
            typeof(ResearchRankingOutcome).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly),
            method => method.ReturnType == typeof(ResearchRankingOutcome));
    }

    /// <summary>
    /// Imputing a missing component is nameable so its absence is visible, and never permitted.
    /// </summary>
    [Fact]
    public void No_shipped_score_may_impute_or_renormalise_a_missing_component()
    {
        Assert.Contains(MissingComponentPolicy.SubstituteNeutral, Enum.GetValues<MissingComponentPolicy>());
        Assert.Contains(MissingComponentPolicy.RenormaliseOverPresent, Enum.GetValues<MissingComponentPolicy>());

        Assert.All(
            ResearchScoreCatalogue.All,
            definition => Assert.Equal(MissingComponentPolicy.RequireAllComponents, definition.MissingComponents));
    }

    /// <summary>
    /// An ambiguous fact is refused. Every way of resolving one is named and none is permitted.
    /// </summary>
    [Fact]
    public void No_shipped_score_may_resolve_an_ambiguous_fact()
    {
        Assert.All(
            ResearchScoreCatalogue.All,
            definition => Assert.Equal(AmbiguousInputPolicy.RefuseSubject, definition.Ambiguity));

        // And the snapshot that carries the contradiction forward is read-only: it can report
        // which facts were contradicted and holds neither disagreeing value, so there is nothing
        // downstream could choose between even if it wanted to.
        Assert.DoesNotContain(
            typeof(AmbiguousDatum).GetProperties(BindingFlags.Public | BindingFlags.Instance),
            property => property.Name.Contains("Value", StringComparison.Ordinal));

        Assert.DoesNotContain(
            typeof(ResearchInputSnapshot).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            method => method.Name.StartsWith("Resolve", StringComparison.Ordinal)
                || method.Name.StartsWith("Pick", StringComparison.Ordinal)
                || method.Name.StartsWith("Choose", StringComparison.Ordinal));
    }

    // ---- denominators, confidence and corroboration ------------------------------------------------------

    /// <summary>
    /// A ranking cannot be constructed without all four populations.
    /// </summary>
    /// <remarks>
    /// Constructor parameters rather than optional properties, so omission is a compile error
    /// rather than a reporting decision somebody makes under deadline.
    /// </remarks>
    [Fact]
    public void Every_denominator_is_required_rather_than_optional()
    {
        var required = typeof(RankingDenominators)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.Name)
            .ToList();

        Assert.Equal<string?>(
            ["SealedUniverseMembers", "UniverseAtCutoff", "RankingEligible", "Ranked"],
            required);

        Assert.All(
            typeof(RankingDenominators)
                .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .SelectMany(constructor => constructor.GetParameters()),
            parameter => Assert.False(parameter.IsOptional));

        // And the ranking itself carries them, non-nullable.
        var carried = typeof(ResearchRanking).GetProperty(nameof(ResearchRanking.Denominators))!;

        Assert.Equal(typeof(RankingDenominators), carried.PropertyType);
    }

    /// <summary>
    /// Evidence confidence is its own field and is never folded into the score.
    /// </summary>
    /// <remarks>
    /// Structural where it can be - the score is a <c>decimal?</c> and the confidence an enum, so
    /// arithmetic between them does not typecheck - and behavioural for the rest: the engine's
    /// combination step reads component contributions only.
    /// </remarks>
    [Fact]
    public void Evidence_confidence_is_carried_beside_the_score_and_not_inside_it()
    {
        Assert.Equal(
            typeof(EvidenceConfidenceResult),
            typeof(ResearchRankingOutcome).GetProperty(nameof(ResearchRankingOutcome.Confidence))!.PropertyType);

        // The classifier produces a tier and a count, and nothing that could be multiplied into a
        // score: no factor, no multiplier, no weight, no probability.
        var fields = typeof(EvidenceConfidenceResult)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToList();

        Assert.DoesNotContain(fields, name =>
            name.Contains("Factor", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Multiplier", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Weight", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Probability", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The corroboration primitive is read, never redefined.
    /// </summary>
    /// <remarks>
    /// <c>input-quality-pass</c> fails for every company in the sealed universe because only one
    /// admissible family stands behind them. Lowering its threshold would make ranking look
    /// better-evidenced than it is, so the confidence classifier reads the shipped primitive's own
    /// threshold rather than a constant of its own, and the threshold is still two.
    /// </remarks>
    [Fact]
    public void The_corroboration_threshold_is_the_primitive_s_and_is_not_weakened()
    {
        Assert.Equal(
            ResearchSignalPrimitives.InputQualityPass.Threshold,
            EvidenceConfidenceRules.CorroborationThreshold);

        Assert.Equal(2m, ResearchSignalPrimitives.InputQualityPass.Threshold);
        Assert.Equal(SignalComparison.AtLeast, ResearchSignalPrimitives.InputQualityPass.Comparison);

        Assert.Equal(
            ResearchFeatureKeys.EvidenceFamilyCount.Value,
            ResearchSignalPrimitives.InputQualityPass.Feature.Value);

        Assert.Equal(
            EvidenceConfidenceRules.Feature.Key.Value,
            ResearchSignalPrimitives.InputQualityPass.Feature.Value);
    }

    // ---- no historical sector, no persistence, no surrogate ------------------------------------------------

    /// <summary>
    /// Today's sector classification cannot reach a historical peer group.
    /// </summary>
    /// <remarks>
    /// <see cref="Company.Sector"/> and <see cref="Company.Industry"/> are current-state
    /// descriptive data with no membership history, so grouping a 2022 subject by a label assigned
    /// in 2026 would be leakage that produces a perfectly plausible ranking. Guarded twice: the
    /// ranking namespace names no company type, and sector peer grouping is a nameable comparison
    /// population this build refuses to construct.
    /// </remarks>
    [Fact]
    public void Current_sector_classification_cannot_be_projected_backwards()
    {
        var offenders = RankingTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => x.referenced == typeof(Company) || x.referenced == typeof(CompanyId))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        Assert.Contains(ComparisonPopulation.SectorPeersAtCutoff, Enum.GetValues<ComparisonPopulation>());

        Assert.All(
            ResearchScoreCatalogue.All,
            definition => Assert.Equal(ComparisonPopulation.GlobalEligibleAtCutoff, definition.Population));
    }

    /// <summary>
    /// A ranking is a value. Nothing in the layer requires it to be written anywhere.
    /// </summary>
    /// <remarks>
    /// The INT-1B persistence decision, carried forward for the same reason: the score has not
    /// been validated against any outcome, and production state for an unvalidated research model
    /// is state somebody will later have to explain.
    /// </remarks>
    [Fact]
    public void Nothing_in_the_ranking_layer_requires_persistence()
    {
        var offenders = RankingTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => x.referenced.Name.Contains("Repository", StringComparison.OrdinalIgnoreCase)
                || x.referenced.Name.Contains("Store", StringComparison.OrdinalIgnoreCase)
                || x.referenced.Name.Contains("UnitOfWork", StringComparison.OrdinalIgnoreCase))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// Nothing a ranking hashes can be a surrogate key, an instant or a machine.
    /// </summary>
    /// <remarks>
    /// The property the cross-environment comparison rests on. A digest that bound a row id would
    /// differ between two databases holding identical evidence, and the comparison would prove
    /// that the databases were different rather than that the ranking was right.
    /// </remarks>
    [Fact]
    public void No_ranking_type_binds_a_surrogate_key_or_an_execution_instant()
    {
        var banned = new[] { "Guid", "ClaimId", "ObservationId", "RunId", "CorrelationId" };

        var offenders = RankingTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => string.Equals(x.referenced.Name, name, StringComparison.Ordinal)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    // ---- a rank is not a recommendation ----------------------------------------------------------------

    /// <summary>
    /// Nothing in the ranking layer is named or shaped like a trading decision.
    /// </summary>
    /// <remarks>
    /// Names matter here more than usual, because the distance between "ranks twelfth under a
    /// definition nobody has validated" and "buy" is one careless property name in a layer that
    /// something later will read.
    /// </remarks>
    [Fact]
    public void The_ranking_layer_produces_no_recommendation_position_or_order()
    {
        var banned = new[]
        {
            "Buy", "Sell", "Hold", "Trade", "Order", "Position", "Portfolio", "Allocation",
            "Weighting", "Target", "ExpectedReturn", "Alpha", "Signal",
        };

        var names = RankingTypes()
            .SelectMany(type => type
                .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(member => $"{type.Name}.{member.Name}")
                .Append(type.Name))
            .Concat(RankingTypes()
                .Where(type => type.IsEnum)
                .SelectMany(type => Enum.GetNames(type).Select(name => $"{type.Name}.{name}")))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var offenders = names
            .Where(name => banned.Any(word =>
                name.Split('.').Last().Contains(word, StringComparison.Ordinal)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A rank is a research position in a list, not an action. Found: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// The shipped score says in its own words that it has not been validated.
    /// </summary>
    /// <remarks>
    /// Documentation as a guard, because this is the claim most likely to be lost between here and
    /// whatever reads the output. A score whose purpose text stopped disclaiming would be a score
    /// that had quietly started asserting.
    /// </remarks>
    [Fact]
    public void The_shipped_score_discloses_that_it_is_unvalidated()
    {
        foreach (var definition in ResearchScoreCatalogue.All)
        {
            Assert.Contains("not a recommendation", definition.Purpose, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unvalidated", definition.Purpose, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("Never fitted to returns", ResearchScoreCatalogue.WeightProvenance, StringComparison.Ordinal);
    }

    /// <summary>The ranking layer is in the research bounded context, not in a delivery project.</summary>
    /// <remarks>
    /// Weights and scoring rules in a Dashboard or an API would make the research question a
    /// property of whichever surface happened to ask it.
    /// </remarks>
    [Fact]
    public void The_ranking_layer_is_where_the_architecture_placed_it()
    {
        Assert.NotEmpty(RankingTypes());

        Assert.All(
            new[]
            {
                typeof(ResearchScoreDefinition), typeof(ResearchScoreComponent), typeof(ScoreDirection),
                typeof(CrossSectionalNormaliser), typeof(ResearchRankingEngine), typeof(ResearchRanking),
                typeof(RankingDenominators), typeof(EvidenceConfidence),
            },
            type => Assert.Equal(RankingNamespace, type.Namespace));

        Assert.All(
            new[] { typeof(ResearchScoreDefinition), typeof(ResearchRankingEngine) },
            type => Assert.Equal("AI.Investment.Domain", type.Assembly.GetName().Name));
    }
}
