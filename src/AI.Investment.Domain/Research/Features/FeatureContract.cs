using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// Whether a feature's meaning depends on corporate actions having been applied.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Declared per feature and sealed, because the failure is silent.</strong> Twenty-three
/// Gate 6-relevant split events still have no <c>CorporateAction</c>. A feature that needs split
/// adjustment and does not get it does not throw and does not return nothing - it returns a number,
/// and the number is wrong by whatever the split ratio was. Nothing downstream can tell that apart
/// from a company whose price genuinely halved.
/// </para>
/// <para>
/// So the dependency is part of the definition rather than a property of the runtime, it is bound
/// into the definition digest, and INT-1B computes only <see cref="None"/>. A feature declared
/// <see cref="Required"/> is carried in the catalogue on purpose - it proves the refusal path
/// exists and fires - but it cannot produce a value in this build.
/// </para>
/// </remarks>
public enum CorporateActionsDependency
{
    /// <summary>
    /// Not classified. Refused everywhere: an unclassified feature is one nobody has asked the
    /// question of, and the fail-open reading of that is the one that ships wrong numbers.
    /// </summary>
    Unclassified = 0,

    /// <summary>
    /// The feature's meaning is unaffected by splits, dividends or reorganisations.
    /// </summary>
    /// <remarks>
    /// True of reported financial line items, which filers restate in the units of the period they
    /// describe, and of counts and ages over evidence, which are properties of the record rather
    /// than of the instrument.
    /// </remarks>
    None = 1,

    /// <summary>
    /// The feature cannot be computed correctly without corporate-action coverage.
    /// </summary>
    /// <remarks>
    /// Anything comparing a price or a per-share figure across a date on which an action may have
    /// occurred. Refused in INT-1B rather than approximated.
    /// </remarks>
    Required = 2,

    /// <summary>
    /// The feature computes either way, but the two answers mean different things.
    /// </summary>
    /// <remarks>
    /// A raw close and an adjusted close are both legitimate figures; a consumer that does not know
    /// which it has, has neither. Not computed in INT-1B.
    /// </remarks>
    OptionalButSemanticallyDifferent = 3,
}

/// <summary>
/// Whether a larger value of a feature means anything at all, and if so, what.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is deliberately not "higher is better".</strong> INT-1B produces no investment
/// semantics, so a feature may not declare that growth is good or that leverage is bad - those are
/// claims about desirability and they belong to a strategy layer that does not exist yet. What a
/// feature may declare is whether its ordering means anything <em>about the evidence</em>: more
/// observed financial periods really is more evidence, and that is a fact about the record rather
/// than an opinion about the company.
/// </para>
/// </remarks>
public enum FeatureOrdinality
{
    /// <summary>Not stated. The default, and refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Ordering carries no meaning this stage is entitled to state. Revenue growth is here: the
    /// number is comparable arithmetic, and whether more of it is desirable is not a question
    /// INT-1B answers.
    /// </summary>
    NoSemanticOrdering = 1,

    /// <summary>A larger value means strictly more evidence, or more of it observed.</summary>
    HigherMeansMoreEvidence = 2,

    /// <summary>A larger value means the evidence is older. A statement about the record, not the subject.</summary>
    HigherMeansStalerEvidence = 3,
}

/// <summary>What kind of thing a feature is about.</summary>
public enum FeatureSubjectScope
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>A filer, identified by CIK. The identity standard's only valid target for a CIK.</summary>
    Company = 1,

    /// <summary>A listed instrument. Never keyed by ticker.</summary>
    Security = 2,
}

/// <summary>What a feature does when a required input is absent.</summary>
/// <remarks>
/// Written down per feature rather than assumed, because the wrong answer here - substituting zero,
/// or the previous period, or a peer median - produces a number that reads exactly like a
/// measurement. Only one policy is permitted in INT-1B; the enum exists so the others are nameable
/// and their absence is visible.
/// </remarks>
public enum MissingDataPolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>Refuse, stating which input was missing. The only policy INT-1B permits.</summary>
    RefuseAndReport = 1,

    /// <summary>Substitute a neutral value. Not permitted: a missing feature is not zero.</summary>
    SubstituteNeutral = 2,

    /// <summary>Carry the previous period forward. Not permitted: it invents an observation.</summary>
    CarryForward = 3,
}

/// <summary>What a feature does when a later revision of an input exists.</summary>
public enum RevisionPolicy
{
    /// <summary>Not stated. Refused at construction.</summary>
    Unjudged = 0,

    /// <summary>
    /// Use the latest revision that was itself knowable by the cutoff, and no other.
    /// </summary>
    /// <remarks>
    /// The INT-1A selector's rule, restated here so a feature cannot quietly adopt a different one.
    /// A restatement published after the cutoff is not a correction as far as a reader standing at
    /// the cutoff is concerned; it is information from the future.
    /// </remarks>
    LatestKnowableAtCutoff = 1,

    /// <summary>Use the first reported value and ignore revisions. Not used; nameable so its absence is visible.</summary>
    OriginalAsFirstReported = 2,
}

/// <summary>
/// One family of evidence a feature requires, and how much of it.
/// </summary>
/// <param name="SourceId">The registered source, as it appears in provenance.</param>
/// <param name="AttributePrefix">The attribute, or an attribute prefix, the feature reads.</param>
/// <param name="MinimumObservations">
/// How many admitted observations of this family the feature needs before it will compute. One for
/// a level, two for a period-over-period change.
/// </param>
public sealed record FeatureInputRequirement(string SourceId, string AttributePrefix, int MinimumObservations)
{
    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture,
        $"{SourceId}|{AttributePrefix}|{MinimumObservations}");
}

/// <summary>
/// What a feature is, in terms that can be hashed, versioned and argued with.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The definition is the contract; the implementation is an implementation.</strong> Two
/// builds of the platform that disagree about what <c>research.evidence.family-count</c> means must
/// produce different digests, and two that agree must produce the same one on different machines in
/// different decades. So everything semantic is here - the inputs, the units, the policies, the
/// algorithm version - and nothing incidental is: no path, no machine, no clock, no surrogate.
/// </para>
/// <para>
/// <strong>Reuse over reinvention.</strong> <see cref="Key"/> is a <see cref="MetricId"/>,
/// <see cref="AlgorithmVersion"/> is a <see cref="CalculationVersion"/> and <see cref="Unit"/> is a
/// <see cref="UnitOfMeasure"/> - the three identity types the analytics framework already defines
/// and that stored measurements already carry. A parallel feature-only naming scheme would
/// guarantee that a feature and the metric it is would eventually disagree about being the same
/// thing.
/// </para>
/// </remarks>
public sealed record FeatureDefinition
{
    public const int MaxDescriptionLength = 400;

    private readonly List<FeatureInputRequirement> _requiredInputs;

    private FeatureDefinition(
        MetricId key,
        CalculationVersion algorithmVersion,
        string description,
        List<FeatureInputRequirement> requiredInputs,
        FeatureSubjectScope subjectScope,
        UnitOfMeasure unit,
        MissingDataPolicy missingData,
        RevisionPolicy revisions,
        CorporateActionsDependency corporateActions,
        FeatureOrdinality ordinality,
        string denominatorSemantics,
        int? temporalWindowDays)
    {
        Key = key;
        AlgorithmVersion = algorithmVersion;
        Description = description;
        _requiredInputs = requiredInputs;
        SubjectScope = subjectScope;
        Unit = unit;
        MissingData = missingData;
        Revisions = revisions;
        CorporateActions = corporateActions;
        Ordinality = ordinality;
        DenominatorSemantics = denominatorSemantics;
        TemporalWindowDays = temporalWindowDays;
    }

    /// <summary>What this feature measures. A <see cref="MetricId"/>, so a feature is a metric.</summary>
    public MetricId Key { get; }

    /// <summary>Which revision of the algorithm this definition describes.</summary>
    public CalculationVersion AlgorithmVersion { get; }

    /// <summary>What the number means, in a sentence a reader can check the code against.</summary>
    public string Description { get; }

    public IReadOnlyList<FeatureInputRequirement> RequiredInputs => _requiredInputs;

    public FeatureSubjectScope SubjectScope { get; }

    public UnitOfMeasure Unit { get; }

    public MissingDataPolicy MissingData { get; }

    public RevisionPolicy Revisions { get; }

    public CorporateActionsDependency CorporateActions { get; }

    public FeatureOrdinality Ordinality { get; }

    /// <summary>
    /// What the feature's own denominator is, when it has one, in words.
    /// </summary>
    /// <remarks>
    /// Distinct from the coverage denominators, which are about how many subjects a run computed
    /// for. This one is about the arithmetic: a margin's denominator is revenue, and a feature that
    /// cannot say what it divided by cannot be checked.
    /// </remarks>
    public string DenominatorSemantics { get; }

    /// <summary>The trailing window the feature looks back over, when it has one.</summary>
    public int? TemporalWindowDays { get; }

    /// <summary>
    /// Whether this feature may produce a value in this build.
    /// </summary>
    /// <remarks>
    /// Only <see cref="CorporateActionsDependency.None"/> may. The engine enforces it rather than
    /// trusting each feature to remember, so adding a split-sensitive feature cannot quietly start
    /// computing.
    /// </remarks>
    public bool IsComputableInThisBuild => CorporateActions == CorporateActionsDependency.None;

    public static FeatureDefinition Create(
        MetricId key,
        CalculationVersion algorithmVersion,
        string description,
        IEnumerable<FeatureInputRequirement> requiredInputs,
        FeatureSubjectScope subjectScope,
        UnitOfMeasure unit,
        MissingDataPolicy missingData,
        RevisionPolicy revisions,
        CorporateActionsDependency corporateActions,
        FeatureOrdinality ordinality,
        string denominatorSemantics,
        int? temporalWindowDays = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(algorithmVersion);
        ArgumentNullException.ThrowIfNull(requiredInputs);

        var description1 = Require(description, nameof(description),
            "A feature must say what it measures. A number nobody can describe cannot be checked.");

        var denominator = Require(denominatorSemantics, nameof(denominatorSemantics),
            "A feature must state its denominator semantics, even when the answer is 'none - this is "
            + "a level, not a ratio'. An unstated denominator is how a ratio silently becomes a count.");

        var inputs = requiredInputs.ToList();

        if (inputs.Count == 0)
        {
            throw new DomainRuleViolationException(
                "FeatureDefinition.InputsRequired",
                $"'{key}' declares no required input family. A feature that requires no evidence is "
                + "not measuring anything about the world.");
        }

        if (inputs.Any(input => input is null))
        {
            throw new DomainValidationException(nameof(requiredInputs), "A required input may not be null.");
        }

        var duplicate = inputs
            .GroupBy(input => (input.SourceId, input.AttributePrefix))
            .FirstOrDefault(group => group.Count() > 1);

        if (duplicate is not null)
        {
            throw new DomainRuleViolationException(
                "FeatureDefinition.DuplicateInput",
                $"'{key}' declares '{duplicate.Key.SourceId}' / '{duplicate.Key.AttributePrefix}' twice. "
                + "Two minimums for one family make it undecidable which applies.");
        }

        if (inputs.Any(input => input.MinimumObservations < 1))
        {
            throw new DomainRuleViolationException(
                "FeatureDefinition.MinimumBelowOne",
                $"'{key}' requires fewer than one observation of a family it declares. A family it can "
                + "compute without is not a required input.");
        }

        RefuseDefault(key, subjectScope, FeatureSubjectScope.Unjudged, nameof(subjectScope));
        RefuseDefault(key, missingData, MissingDataPolicy.Unjudged, nameof(missingData));
        RefuseDefault(key, revisions, RevisionPolicy.Unjudged, nameof(revisions));
        RefuseDefault(key, corporateActions, CorporateActionsDependency.Unclassified, nameof(corporateActions));
        RefuseDefault(key, ordinality, FeatureOrdinality.Unjudged, nameof(ordinality));

        if (!Enum.IsDefined(unit) || unit == UnitOfMeasure.Unknown)
        {
            throw new DomainValidationException(
                nameof(unit),
                $"'{key}' declares no unit. A feature whose unit is unknown cannot be compared with "
                + "anything, including a later run of itself.");
        }

        if (missingData != MissingDataPolicy.RefuseAndReport)
        {
            throw new DomainRuleViolationException(
                "FeatureDefinition.MissingDataPolicyNotPermitted",
                $"'{key}' declares {missingData}. INT-1B permits only "
                + $"{MissingDataPolicy.RefuseAndReport}: substituting a neutral value or carrying a "
                + "period forward produces a number that reads exactly like a measurement.");
        }

        if (temporalWindowDays is <= 0)
        {
            throw new DomainValidationException(
                nameof(temporalWindowDays),
                $"'{key}' declares a window of {temporalWindowDays} days. A window is a positive "
                + "number of days or it is absent.");
        }

        return new FeatureDefinition(
            key,
            algorithmVersion,
            description1,
            inputs.OrderBy(input => input.SourceId, StringComparer.Ordinal)
                .ThenBy(input => input.AttributePrefix, StringComparer.Ordinal)
                .ToList(),
            subjectScope,
            unit,
            missingData,
            revisions,
            corporateActions,
            ordinality,
            denominator,
            temporalWindowDays);
    }

    /// <summary>
    /// The canonical lines this definition hashes to.
    /// </summary>
    /// <remarks>
    /// Every semantic field appears, including the description: a definition whose words changed
    /// while its digest did not would let two different contracts share one identity. Inputs arrive
    /// already ordered from <see cref="Create"/>.
    /// </remarks>
    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"feature={Key.Value}",
            $"algorithm-version={AlgorithmVersion}",
            $"description={Description}",
            $"subject-scope={SubjectScope}",
            $"unit={Unit}",
            $"missing-data={MissingData}",
            $"revisions={Revisions}",
            $"corporate-actions={CorporateActions}",
            $"ordinality={Ordinality}",
            $"denominator={DenominatorSemantics}",
            $"window-days={TemporalWindowDays?.ToString(CultureInfo.InvariantCulture) ?? "none"}",
        };

        lines.AddRange(_requiredInputs.Select(input => $"requires={input.Canonical()}"));

        return lines;
    }

    /// <summary>The semantic identity of the contract.</summary>
    public string Digest() => ResearchDigest.Of("int1b-feature-definition@1", Canonical());

    public override string ToString() => $"{Key} {AlgorithmVersion}";

    private static string Require(string value, string name, string because)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException(name, because);
        }

        var trimmed = value.Trim();

        return trimmed.Length <= MaxDescriptionLength ? trimmed : trimmed[..MaxDescriptionLength];
    }

    private static void RefuseDefault<T>(MetricId key, T actual, T unjudged, string name)
        where T : struct, Enum
    {
        if (!Enum.IsDefined(actual))
        {
            throw new DomainValidationException(name, $"'{actual}' is not a defined {typeof(T).Name}.");
        }

        if (actual.Equals(unjudged))
        {
            throw new DomainRuleViolationException(
                $"FeatureDefinition.{name}Unjudged",
                $"'{key}' leaves {name} unstated. Every one of these questions has a wrong answer "
                + "that produces plausible numbers, so none of them may be left to a default.");
        }
    }
}
