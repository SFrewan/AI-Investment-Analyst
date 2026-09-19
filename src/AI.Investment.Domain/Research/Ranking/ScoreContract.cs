using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// Which end of a feature's range a score treats as the more attractive one.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the layer INT-1B deliberately did not build.</strong> A feature states what a
/// number is; it does not state whether more of it is desirable, and
/// <see cref="FeatureOrdinality.NoSemanticOrdering"/> exists to say so out loud. Revenue growth is
/// arithmetic over two filings whichever way you read it - a value investor and a growth investor
/// would order the same feature in opposite directions, and neither of them is a fact about the
/// filing.
/// </para>
/// <para>
/// So the interpretation lives here, in a versioned score definition, and a second strategy can
/// declare the opposite direction over the identical feature without either one rewriting the
/// other's facts. Moving direction into <see cref="FeatureDefinition"/> would make that impossible
/// and would silently convert every stored feature value into an investment opinion.
/// </para>
/// </remarks>
public enum ScoreDirection
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>A larger value is treated as the more attractive one by this score.</summary>
    HigherPreferred = 1,

    /// <summary>A smaller value is treated as the more attractive one by this score.</summary>
    LowerPreferred = 2,
}

/// <summary>What a score does when a component it declares has no value for a subject.</summary>
/// <remarks>
/// Written down and versioned rather than assumed, for the same reason
/// <see cref="MissingDataPolicy"/> is: every wrong answer here produces a number that reads exactly
/// like a measurement. Only one policy is permitted in this build; the others are nameable so that
/// their absence is visible rather than merely unimplemented.
/// </remarks>
public enum MissingComponentPolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Every declared component must be computed or the subject is not ranked. The only policy
    /// this build permits.
    /// </summary>
    RequireAllComponents = 1,

    /// <summary>
    /// Spread the missing component's weight over the present ones. Not permitted: it reports a
    /// confident number built on less evidence than the definition claims, and two subjects scored
    /// from different component sets are not comparable however the weights are rescaled.
    /// </summary>
    RenormaliseOverPresent = 2,

    /// <summary>
    /// Give the missing component a mid-scale value. Not permitted: a subject nobody has evidence
    /// about would then outrank a subject measured and found poor.
    /// </summary>
    SubstituteNeutral = 3,
}

/// <summary>What a score does when a required input is ambiguous.</summary>
/// <remarks>
/// Ambiguity is two knowable versions of one logical fact that disagree, with nothing in the
/// evidence to choose between them. Every resolution below is a guess wearing a rule, which is why
/// only refusal is permitted.
/// </remarks>
public enum AmbiguousInputPolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Refuse to rank the subject, naming the ambiguity. The only policy this build permits.</summary>
    RefuseSubject = 1,

    /// <summary>Take the later publication. Not permitted: they were published at the same instant.</summary>
    ResolveByLatest = 2,

    /// <summary>Take the larger figure. Not permitted: magnitude is not evidence of correctness.</summary>
    ResolveByMagnitude = 3,
}

/// <summary>Who a subject is compared against when a raw value is placed on a common scale.</summary>
public enum ComparisonPopulation
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Every subject eligible for this score at the same knowledge cutoff, with no further
    /// grouping. The only population this build permits.
    /// </summary>
    GlobalEligibleAtCutoff = 1,

    /// <summary>
    /// Subjects sharing a sector at the cutoff. Not permitted: this installation's sector data is
    /// current-state descriptive data with no membership history, so projecting it backwards would
    /// group a historical subject by a classification assigned years later.
    /// </summary>
    SectorPeersAtCutoff = 2,
}

/// <summary>How raw component values are placed on a common bounded scale across the population.</summary>
public enum CrossSectionalMethod
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// The mid-rank fractional percentile defined by <see cref="CrossSectionalNormaliser"/>. The
    /// only method this build permits.
    /// </summary>
    MidRankFractionalPercentile = 1,

    /// <summary>
    /// Standardise by the population mean and standard deviation. Not permitted here: unbounded,
    /// and one filer's extraordinary margin moves every other subject's component.
    /// </summary>
    ZScore = 2,

    /// <summary>
    /// Scale linearly between the population's extremes. Not permitted here: a single outlier
    /// compresses everyone else into a narrow band at one end.
    /// </summary>
    MinMax = 3,
}

/// <summary>How subjects with identical scores are ranked.</summary>
public enum RankTiePolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Tied subjects share the lowest rank of the tie and the next distinct score skips the ranks
    /// consumed - 1, 2, 2, 4. The only policy this build permits.
    /// </summary>
    Competition = 1,

    /// <summary>Tied subjects share a rank and the next distinct score takes the next integer - 1, 2, 2, 3.</summary>
    Dense = 2,

    /// <summary>Every subject gets a distinct rank, which requires inventing an order between equals.</summary>
    Ordinal = 3,
}

/// <summary>
/// One feature's part in a research score: which feature, which way round, and how much it counts.
/// </summary>
/// <remarks>
/// <para>
/// The construction rules are the load-bearing part. A component may only name a feature whose
/// ordinality is <see cref="FeatureOrdinality.NoSemanticOrdering"/> - which is precisely the set
/// INT-1B declined to order - so a score cannot place an investment direction on a feature that is
/// a statement <em>about the record</em>. <c>research.evidence.family-count</c> is a fact about how
/// many sources were seen, and "more sources is a better investment" is not a claim arithmetic may
/// make. That belongs in evidence confidence, and it is where this build puts it.
/// </para>
/// <para>
/// The unit rule closes the other half. Only a dimensionless value may be directed: a money level
/// placed on a cross-sectional scale ranks by company size wearing the name of the figure, and a
/// count or an age is again a property of the record. So <c>research.financial.revenue-latest</c>
/// cannot become a component even though it is a perfectly good feature.
/// </para>
/// </remarks>
public sealed record ResearchScoreComponent
{
    public const int MaxRationaleLength = 400;

    private ResearchScoreComponent(
        FeatureDefinition feature,
        ScoreDirection direction,
        decimal weight,
        string rationale)
    {
        Feature = feature;
        Direction = direction;
        Weight = weight;
        Rationale = rationale;
    }

    /// <summary>The feature this component reads, bound as a whole contract rather than by key.</summary>
    public FeatureDefinition Feature { get; }

    /// <summary>Which end of the range this score treats as the more attractive one.</summary>
    public ScoreDirection Direction { get; }

    /// <summary>This component's share of the score. Weights across a definition sum to exactly one.</summary>
    public decimal Weight { get; }

    /// <summary>Why this direction is defensible, in words a reviewer can disagree with.</summary>
    public string Rationale { get; }

    public static ResearchScoreComponent Create(
        FeatureDefinition feature,
        ScoreDirection direction,
        decimal weight,
        string rationale)
    {
        ArgumentNullException.ThrowIfNull(feature);

        if (!Enum.IsDefined(direction) || direction == ScoreDirection.Unjudged)
        {
            throw new DomainValidationException(
                nameof(direction),
                $"'{feature.Key}' is a component with no stated direction. A component whose "
                + "preferred end nobody wrote down is one whose meaning is decided by whoever reads "
                + "the arithmetic last.");
        }

        if (string.IsNullOrWhiteSpace(rationale))
        {
            throw new DomainValidationException(
                nameof(rationale),
                $"'{feature.Key}' must say why its direction is defensible. A direction with no "
                + "stated reason is an investment opinion entered as configuration.");
        }

        if (weight is <= 0m or > 1m)
        {
            throw new DomainValidationException(
                nameof(weight),
                $"A component's weight must be greater than 0 and at most 1; '{feature.Key}' "
                + $"declares {FeatureNumericPolicy.Canonical(weight)}. A zero weight leaves a "
                + "component listed but counting for nothing, and a negative one inverts the "
                + "direction somewhere nobody is looking for it.");
        }

        if (feature.CorporateActions != CorporateActionsDependency.None)
        {
            throw new DomainRuleViolationException(
                "ResearchScoreComponent.CorporateActionDependency",
                $"'{feature.Key}' declares CorporateActions={feature.CorporateActions}. A "
                + "split-sensitive feature does not fail loudly when its adjustment is missing - it "
                + "returns a number that is wrong by the split ratio, and a rank built on it looks "
                + "exactly like a rank built on a real one.");
        }

        if (feature.Ordinality != FeatureOrdinality.NoSemanticOrdering)
        {
            throw new DomainRuleViolationException(
                "ResearchScoreComponent.DirectionOnEvidenceFeature",
                $"'{feature.Key}' has ordinality {feature.Ordinality}, which is a statement about "
                + "the record rather than about the subject. Directing it would rank a company for "
                + "how much of it this platform happens to have seen. Evidence breadth belongs in "
                + "evidence confidence, which this stage reports separately and never adds to a score.");
        }

        if (feature.Unit is not (UnitOfMeasure.Ratio or UnitOfMeasure.Percent))
        {
            throw new DomainRuleViolationException(
                "ResearchScoreComponent.DimensionedComponent",
                $"'{feature.Key}' is measured in {feature.Unit}. Only a dimensionless value may be "
                + "directed: a money level placed on a cross-sectional scale ranks by company size "
                + "under the name of the figure, and a count or an age is a property of the record.");
        }

        var trimmed = rationale.Trim();

        return new ResearchScoreComponent(
            feature,
            direction,
            weight,
            trimmed.Length <= MaxRationaleLength ? trimmed : trimmed[..MaxRationaleLength]);
    }

    /// <summary>
    /// Every semantic field, including the feature's own contract digest.
    /// </summary>
    /// <remarks>
    /// Binding the feature's digest rather than only its key and version means a change to how the
    /// feature is computed moves the score definition's identity too. A score whose components were
    /// silently recalculated under the same definition digest would make two incomparable rankings
    /// claim to be the same question.
    /// </remarks>
    public IReadOnlyList<string> Canonical() =>
    [
        $"component={Feature.Key.Value}",
        $"feature-version={Feature.AlgorithmVersion}",
        $"feature-digest={Feature.Digest()}",
        $"direction={Direction}",
        $"weight={FeatureNumericPolicy.Canonical(Weight)}",
        $"rationale={Rationale}",
    ];

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Feature.Key} {Direction} x{Weight:0.####}");
}

/// <summary>
/// A research score, declared as versioned data: what it combines, which way round, how it is
/// placed on a common scale, who it is compared against, and what it refuses.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A score is not a recommendation.</strong> It produces a number and a position in a list,
/// under a stated definition, from features that were point-in-time correct at a stated cutoff.
/// Whether that number has any relationship to a future return is a question this stage does not
/// ask and cannot answer, and the weights below have never been tested against one.
/// </para>
/// <para>
/// <strong>Everything arguable is data.</strong> The direction of each component, its weight, the
/// normalisation method, the comparison population, the tie rule and the refusal policies are all
/// fields, all bound into <see cref="Digest"/>, and all versioned. Changing any of them produces a
/// different definition rather than silently changing what every previously reported rank meant.
/// </para>
/// </remarks>
public sealed record ResearchScoreDefinition
{
    public const int MaxPurposeLength = 600;

    /// <summary>
    /// The scale intermediate and final values are rounded to, half-to-even.
    /// </summary>
    /// <remarks>
    /// Eighteen places is far beyond any difference that could matter to a rank and far inside
    /// <c>decimal</c>'s range, so the rounding exists to fix a scale rather than to discard
    /// information. Fixing it matters because the arithmetic is exact base-ten: without a declared
    /// scale two runs reaching the same number by different orders of addition could differ in
    /// trailing representation, and a digest would see two numbers.
    /// </remarks>
    public const int Precision = 18;

    private readonly List<ResearchScoreComponent> _components;

    private ResearchScoreDefinition(
        string key,
        CalculationVersion version,
        string purpose,
        FeatureSubjectScope subjectScope,
        List<ResearchScoreComponent> components,
        CrossSectionalMethod normalisation,
        ComparisonPopulation population,
        MissingComponentPolicy missingComponents,
        AmbiguousInputPolicy ambiguity,
        RankTiePolicy ties)
    {
        Key = key;
        Version = version;
        Purpose = purpose;
        SubjectScope = subjectScope;
        _components = components;
        Normalisation = normalisation;
        Population = population;
        MissingComponents = missingComponents;
        Ambiguity = ambiguity;
        Ties = ties;
    }

    /// <summary>A stable slug. Named for research, never for a trading action.</summary>
    public string Key { get; }

    public CalculationVersion Version { get; }

    /// <summary>What the score claims to summarise, and what it explicitly does not claim.</summary>
    public string Purpose { get; }

    /// <summary>What kind of subject this score ranks. Every component must agree with it.</summary>
    public FeatureSubjectScope SubjectScope { get; }

    public IReadOnlyList<ResearchScoreComponent> Components => _components;

    public CrossSectionalMethod Normalisation { get; }

    public ComparisonPopulation Population { get; }

    public MissingComponentPolicy MissingComponents { get; }

    public AmbiguousInputPolicy Ambiguity { get; }

    public RankTiePolicy Ties { get; }

    /// <summary>The features a subject must have computed before it can be ranked at all.</summary>
    public IReadOnlyList<FeatureDefinition> RequiredFeatures =>
        _components.Select(component => component.Feature).ToList();

    public static ResearchScoreDefinition Create(
        string key,
        CalculationVersion version,
        string purpose,
        FeatureSubjectScope subjectScope,
        IEnumerable<ResearchScoreComponent> components,
        CrossSectionalMethod normalisation,
        ComparisonPopulation population,
        MissingComponentPolicy missingComponents,
        AmbiguousInputPolicy ambiguity,
        RankTiePolicy ties)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(components);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new DomainValidationException(nameof(key), "A score must have a stable key.");
        }

        if (string.IsNullOrWhiteSpace(purpose))
        {
            throw new DomainValidationException(
                nameof(purpose),
                "A score must say what it claims and what it does not. A weighted average with no "
                + "stated meaning is a number nobody can argue with, which is the problem.");
        }

        if (subjectScope is FeatureSubjectScope.Unjudged)
        {
            throw new DomainValidationException(
                nameof(subjectScope), "A score must say what kind of subject it ranks.");
        }

        RequirePermitted(normalisation, CrossSectionalMethod.MidRankFractionalPercentile, nameof(normalisation));
        RequirePermitted(population, ComparisonPopulation.GlobalEligibleAtCutoff, nameof(population));
        RequirePermitted(missingComponents, MissingComponentPolicy.RequireAllComponents, nameof(missingComponents));
        RequirePermitted(ambiguity, AmbiguousInputPolicy.RefuseSubject, nameof(ambiguity));
        RequirePermitted(ties, RankTiePolicy.Competition, nameof(ties));

        var list = components.ToList();

        if (list.Count == 0)
        {
            throw new DomainValidationException(
                nameof(components), "A score with no components measures nothing.");
        }

        if (list.Any(component => component is null))
        {
            throw new DomainValidationException(nameof(components), "A component may not be null.");
        }

        var mismatched = list
            .Where(component => component.Feature.SubjectScope != subjectScope)
            .Select(component => component.Feature.Key.Value)
            .ToList();

        if (mismatched.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ResearchScoreDefinition.SubjectScopeMismatch",
                $"'{key}' ranks {subjectScope} subjects but reads {string.Join(", ", mismatched)}, "
                + "which describe a different kind of subject. Keying one by the other's identifier "
                + "is the mistake the identity standard exists to prevent.");
        }

        var duplicates = list
            .GroupBy(component => component.Feature.Key.Value, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicates.Count > 0)
        {
            throw new DomainRuleViolationException(
                "ResearchScoreDefinition.DuplicateComponent",
                $"A feature may count once in a score. Repeated: {string.Join(", ", duplicates)}. "
                + "Listing one twice weights it by stealth.");
        }

        var total = list.Sum(component => component.Weight);

        if (total != 1m)
        {
            throw new DomainRuleViolationException(
                "ResearchScoreDefinition.WeightsMustSumToOne",
                $"'{key}' declares weights summing to {FeatureNumericPolicy.Canonical(total)}. They "
                + "must sum to exactly 1. Rescaling them here would silently change the definition "
                + "somebody wrote, and reporting the score anyway would put it on a scale no other "
                + "score shares.");
        }

        // Ordered by key so two definitions written in different orders are one definition.
        var ordered = list
            .OrderBy(component => component.Feature.Key.Value, StringComparer.Ordinal)
            .ToList();

        var trimmed = purpose.Trim();

        return new ResearchScoreDefinition(
            key.Trim(),
            version,
            trimmed.Length <= MaxPurposeLength ? trimmed : trimmed[..MaxPurposeLength],
            subjectScope,
            ordered,
            normalisation,
            population,
            missingComponents,
            ambiguity,
            ties);
    }

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"score={Key}",
            $"version={Version}",
            $"purpose={Purpose}",
            $"subject-scope={SubjectScope}",
            $"normalisation={Normalisation}",
            $"population={Population}",
            $"missing-components={MissingComponents}",
            $"ambiguity={Ambiguity}",
            $"ties={Ties}",
            $"precision={Precision.ToString(CultureInfo.InvariantCulture)}",
            $"component-count={_components.Count.ToString(CultureInfo.InvariantCulture)}",
        };

        lines.AddRange(_components.SelectMany(component => component.Canonical()));

        return lines;
    }

    /// <summary>The semantic identity of the whole scoring rule.</summary>
    public string Digest() => ResearchDigest.Of("int1c-score-definition@1", Canonical());

    public override string ToString() => $"{Key} {Version}, {_components.Count} components";

    private static void RequirePermitted<T>(T declared, T permitted, string parameter)
        where T : struct, Enum
    {
        if (!Enum.IsDefined(declared))
        {
            throw new DomainValidationException(parameter, $"'{declared}' is not a {typeof(T).Name}.");
        }

        if (!declared.Equals(permitted))
        {
            throw new DomainRuleViolationException(
                $"ResearchScoreDefinition.{typeof(T).Name}NotPermitted",
                $"'{declared}' is nameable so that its absence is visible, but this build permits "
                + $"only {permitted}. Implementing it is a stage of its own, with its own evidence.");
        }
    }
}
