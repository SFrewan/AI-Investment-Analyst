using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// One deterministic feature: its contract, and the arithmetic that honours it.
/// </summary>
/// <remarks>
/// A feature never decides whether it may run. Universe membership, corporate-action dependency and
/// scope are the engine's questions, asked once, in one place; a feature that answered them itself
/// would be a feature that could answer them differently.
/// </remarks>
public interface IResearchFeature
{
    /// <summary>The contract. Constant for the lifetime of a build.</summary>
    FeatureDefinition Definition { get; }

    /// <summary>
    /// Whether this subject has, at minimum, the families the definition requires.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Compute"/> so that "no evidence" and "not enough evidence" are
    /// different answers in the coverage report rather than one undifferentiated refusal.
    /// </remarks>
    bool IsEligible(ResearchInputSnapshot snapshot, string subjectKey);

    /// <summary>
    /// Produces the value, or a stated refusal. Called only for eligible in-universe subjects.
    /// </summary>
    FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey);
}

/// <summary>
/// Shared behaviour every feature gets for free, so none of them can drift.
/// </summary>
/// <remarks>
/// Eligibility is derived from the definition rather than restated per feature. A feature that
/// declared it needed two revenue observations and then checked for one would produce a coverage
/// report whose eligibility column did not describe the same population as its computed column,
/// and nothing would catch it.
/// </remarks>
public abstract class ResearchFeature : IResearchFeature
{
    protected ResearchFeature(FeatureDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        Definition = definition;
    }

    public FeatureDefinition Definition { get; }

    public bool IsEligible(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var data = snapshot.For(subjectKey);

        return Definition.RequiredInputs.All(requirement => data
            .Count(datum => Matches(datum, requirement)) >= requirement.MinimumObservations);
    }

    public abstract FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey);

    /// <summary>Whether a datum belongs to the family a requirement names.</summary>
    protected static bool Matches(ResearchDatum datum, FeatureInputRequirement requirement) =>
        string.Equals(datum.SourceId, requirement.SourceId, StringComparison.Ordinal)
        && datum.Attribute.StartsWith(requirement.AttributePrefix, StringComparison.Ordinal);

    /// <summary>A refusal in this feature's own terms.</summary>
    protected FeatureResult Refuse(
        ResearchInputSnapshot snapshot,
        string subjectKey,
        FeatureStatus status,
        string detail,
        IEnumerable<string>? evidence = null) =>
        FeatureResult.Refused(Definition, subjectKey, snapshot.Cutoff, status, detail, evidence);

    /// <summary>A computed value, with its evidence and the instant it became knowable.</summary>
    protected FeatureResult Value(
        ResearchInputSnapshot snapshot,
        string subjectKey,
        MetricValue value,
        string detail,
        IReadOnlyList<ResearchDatum> evidence) =>
        FeatureResult.Computed(
            Definition,
            subjectKey,
            snapshot.Cutoff,
            value,
            detail,
            evidence.Select(datum => datum.SemanticIdentity),
            evidence.Max(datum => datum.PublishedAtUtc));
}

/// <summary>
/// What a run was asked: the cutoff, the universe, and which scope of subject.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The universe is supplied, never inferred from the evidence.</strong> A run whose
/// denominator was "everyone we happen to have data for" would report full coverage by
/// construction, which is precisely the dishonesty the coverage model exists to prevent. The
/// sealed 400-member manifest is the denominator; that 37 of them have financial evidence is the
/// finding, not a filter.
/// </para>
/// </remarks>
/// <param name="Cutoff">The knowledge horizon. Must match the snapshot's.</param>
/// <param name="UniverseScope">The universe's stable name, for the definition digest.</param>
/// <param name="Scope">Which kind of subject this universe is made of.</param>
/// <param name="Universe">Every subject in scope at the cutoff, by portable business key.</param>
public sealed record FeatureRunRequest(
    KnowledgeCutoff Cutoff,
    string UniverseScope,
    FeatureSubjectScope Scope,
    IReadOnlyCollection<string> Universe);

/// <summary>
/// One feature's results across the whole universe, with the denominators attached.
/// </summary>
public sealed record FeatureOutcome(
    FeatureDefinition Definition,
    FeatureCoverageReport Coverage,
    IReadOnlyList<FeatureResult> Results);

/// <summary>
/// A whole feature run: what was asked, what it stood on, what it found.
/// </summary>
/// <remarks>
/// The three digests are the same three INT-1A established, at the feature layer.
/// <see cref="CatalogueDigest"/> is what was asked, <see cref="InputDigest"/> is what it stood on,
/// <see cref="ResultDigest"/> is what it found - and none of them binds a run id, an execution
/// instant, a machine or a surrogate key.
/// </remarks>
public sealed record FeatureRun
{
    private readonly List<FeatureOutcome> _outcomes;

    internal FeatureRun(
        FeatureRunRequest request,
        string catalogueDigest,
        string inputDigest,
        List<FeatureOutcome> outcomes,
        int subjectsWithEvidenceOutsideUniverse)
    {
        Request = request;
        CatalogueDigest = catalogueDigest;
        InputDigest = inputDigest;
        _outcomes = outcomes;
        SubjectsWithEvidenceOutsideUniverse = subjectsWithEvidenceOutsideUniverse;
    }

    public FeatureRunRequest Request { get; }

    /// <summary>The semantic identity of the whole catalogue, as asked at this cutoff and universe.</summary>
    public string CatalogueDigest { get; }

    /// <summary>The semantic identity of exactly the evidence the run stood on.</summary>
    public string InputDigest { get; }

    public IReadOnlyList<FeatureOutcome> Outcomes => _outcomes;

    /// <summary>
    /// How many subjects held admitted evidence but were not in the universe.
    /// </summary>
    /// <remarks>
    /// Reported because it is the other half of a sparse-coverage story. Production holds financial
    /// evidence for roughly 397 companies of which 37 are sealed universe members; a coverage
    /// report that mentioned only the 37 would leave a reader believing the evidence base was that
    /// small.
    /// </remarks>
    public int SubjectsWithEvidenceOutsideUniverse { get; }

    /// <summary>Every result, feature by feature, in canonical order.</summary>
    public IEnumerable<FeatureResult> AllResults => _outcomes.SelectMany(outcome => outcome.Results);

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"cutoff={Request.Cutoff}",
            $"universe={Request.UniverseScope}",
            $"scope={Request.Scope}",
            $"universe-size={Request.Universe.Count.ToString(CultureInfo.InvariantCulture)}",
            $"evidence-outside-universe={SubjectsWithEvidenceOutsideUniverse.ToString(CultureInfo.InvariantCulture)}",
        };

        foreach (var outcome in _outcomes)
        {
            lines.AddRange(outcome.Coverage.Canonical().Select(line => $"coverage|{line}"));
            lines.AddRange(outcome.Results.SelectMany(result => result.Canonical()).Select(line => $"result|{line}"));
        }

        return lines;
    }

    /// <summary>The semantic identity of what the run found.</summary>
    public string ResultDigest() => ResearchDigest.Of("int1b-feature-result@1", Canonical());

    /// <summary>Whether another run answered the same question the same way.</summary>
    public bool ReproducedBy(FeatureRun other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return string.Equals(CatalogueDigest, other.CatalogueDigest, StringComparison.Ordinal)
            && string.Equals(InputDigest, other.InputDigest, StringComparison.Ordinal)
            && string.Equals(ResultDigest(), other.ResultDigest(), StringComparison.Ordinal);
    }
}

/// <summary>
/// Runs a declared catalogue of features over a point-in-time snapshot, deterministically.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Definition-driven, not reflective.</strong> The catalogue is a list handed to the
/// constructor. Nothing scans an assembly for features, because a registry that discovers its own
/// members makes the set of things the platform computes depend on what happened to be compiled -
/// and a feature that appeared in one build and not another would move a result digest for reasons
/// nobody could see in the code.
/// </para>
/// <para>
/// <strong>Three questions the engine asks, and no feature may answer.</strong> Is the subject in
/// the universe at the cutoff; is the feature's scope the universe's scope; does the feature depend
/// on corporate actions this build does not have. Centralising them is what makes the architecture
/// guard on the third one meaningful: a feature cannot opt out of a check it never performs.
/// </para>
/// <para>
/// No clock, no store, no provider, no model. The run is a function of the request and the
/// snapshot.
/// </para>
/// </remarks>
public sealed class FeatureEngine
{
    private readonly List<IResearchFeature> _catalogue;

    public FeatureEngine(IEnumerable<IResearchFeature> catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);

        var features = catalogue.ToList();

        if (features.Count == 0)
        {
            throw new DomainValidationException(
                nameof(catalogue),
                "A feature engine with no features computes nothing and reports full coverage of it.");
        }

        if (features.Any(feature => feature is null))
        {
            throw new DomainValidationException(nameof(catalogue), "A catalogued feature may not be null.");
        }

        var duplicate = features
            .GroupBy(feature => feature.Definition.Key.Value, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);

        if (duplicate is not null)
        {
            throw new DomainRuleViolationException(
                "FeatureEngine.DuplicateFeature",
                $"'{duplicate.Key}' is catalogued twice. Which definition applied would depend on "
                + "enumeration order, and a result digest that depends on that is not a digest.");
        }

        // Canonical order, so a caller's list order cannot reach the result digest.
        _catalogue = features
            .OrderBy(feature => feature.Definition.Key.Value, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<IResearchFeature> Catalogue => _catalogue;

    /// <summary>
    /// The semantic identity of the catalogue itself, independent of any run.
    /// </summary>
    public string CatalogueDigest() => ResearchDigest.Of(
        "int1b-feature-catalogue@1",
        _catalogue.SelectMany(feature => feature.Definition.Canonical()).ToList());

    public FeatureRun Run(FeatureRunRequest request, ResearchInputSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (request.Cutoff.AsOfUtc != snapshot.Cutoff.AsOfUtc)
        {
            throw new DomainRuleViolationException(
                "FeatureEngine.CutoffMismatch",
                $"The run stands at {request.Cutoff} and the snapshot at {snapshot.Cutoff}. Two "
                + "different instants in one run is look-ahead or hindsight depending on which way "
                + "round they are, and neither is an answer.");
        }

        if (request.Scope == FeatureSubjectScope.Unjudged)
        {
            throw new DomainValidationException(
                nameof(request),
                "A run must say what kind of subject its universe is made of. Company keys and "
                + "security symbols are not interchangeable and a run that mixed them would report "
                + "a coverage of zero as though it were a data gap.");
        }

        var universe = request.Universe
            .Distinct(StringComparer.Ordinal)
            .OrderBy(subject => subject, StringComparer.Ordinal)
            .ToList();

        var inUniverse = universe.ToHashSet(StringComparer.Ordinal);

        var outside = snapshot.Subjects.Count(subject => !inUniverse.Contains(subject));

        var outcomes = new List<FeatureOutcome>();

        foreach (var feature in _catalogue)
        {
            var definition = feature.Definition;
            var results = new List<FeatureResult>(universe.Count);
            var eligible = 0;

            foreach (var subject in universe)
            {
                var (result, wasEligible) = Evaluate(feature, snapshot, subject, inUniverse);

                if (wasEligible)
                {
                    eligible++;
                }

                results.Add(result);
            }

            outcomes.Add(new FeatureOutcome(
                definition,
                FeatureCoverageReport.From(definition, universe.Count, eligible, results),
                results));
        }

        return new FeatureRun(
            request with { Universe = universe },
            CatalogueDigest(),
            snapshot.Digest(),
            outcomes,
            outside);
    }

    /// <summary>
    /// One subject, one feature: the three gate questions, then the arithmetic.
    /// </summary>
    /// <remarks>
    /// Public so that the failure-injection tests can exercise a single verdict without building a
    /// universe around it - and so that the order of the questions is one thing, tested once,
    /// rather than an emergent property of a loop.
    /// </remarks>
    public static (FeatureResult Result, bool WasEligible) Evaluate(
        IResearchFeature feature,
        ResearchInputSnapshot snapshot,
        string subjectKey,
        IReadOnlySet<string> universe)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(universe);

        var definition = feature.Definition;

        // 1. Was the subject in scope at all? Asked first: a fact about a non-member is not this
        //    run's business whatever its evidence looks like.
        if (!universe.Contains(subjectKey))
        {
            return (FeatureResult.Refused(
                definition,
                subjectKey,
                snapshot.Cutoff,
                FeatureStatus.OutsideUniverseAtCutoff,
                $"'{subjectKey}' was not a universe member at {snapshot.Cutoff}."), false);
        }

        // 2. Does the feature's meaning survive this build's corporate-action coverage? Asked
        //    before the evidence, because a split-sensitive feature with perfect evidence is still
        //    wrong, and finding that out after computing is finding out too late.
        if (!definition.IsComputableInThisBuild)
        {
            var status = definition.CorporateActions == CorporateActionsDependency.Required
                ? FeatureStatus.CorporateActionCoverageRequired
                : FeatureStatus.ExcludedByFeatureDefinition;

            return (FeatureResult.Refused(
                definition,
                subjectKey,
                snapshot.Cutoff,
                status,
                $"'{definition.Key}' declares CorporateActionsDependency = {definition.CorporateActions}. "
                + "Twenty-three Gate 6-relevant split events still have no CorporateAction, and a "
                + "split-sensitive figure computed without them is wrong by the split ratio without "
                + "looking wrong."), false);
        }

        // 3. Does the feature have the families it declared it needed?
        if (!feature.IsEligible(snapshot, subjectKey))
        {
            var missing = definition.RequiredInputs
                .Where(requirement => snapshot.For(subjectKey)
                    .Count(datum => Matches(datum, requirement)) < requirement.MinimumObservations)
                .Select(requirement => $"{requirement.SourceId}/{requirement.AttributePrefix}"
                    + $" (needs {requirement.MinimumObservations})")
                .ToList();

            return (Reclassify(
                FeatureResult.Refused(
                    definition,
                    subjectKey,
                    snapshot.Cutoff,
                    FeatureStatus.MissingRequiredInput,
                    $"'{subjectKey}' has no admitted evidence for: {string.Join(", ", missing)}. "
                    + "Missing is not zero, and it is not a refusal either."),
                snapshot,
                subjectKey,
                definition), false);
        }

        var computed = Reclassify(feature.Compute(snapshot, subjectKey), snapshot, subjectKey, definition);

        if (!string.Equals(computed.SubjectKey, subjectKey, StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException(
                "FeatureEngine.SubjectMismatch",
                $"'{definition.Key}' was asked about '{subjectKey}' and answered about "
                + $"'{computed.SubjectKey}'.");
        }

        if (!string.Equals(computed.FeatureKey, definition.Key.Value, StringComparison.Ordinal))
        {
            throw new DomainRuleViolationException(
                "FeatureEngine.FeatureMismatch",
                $"'{definition.Key}' produced a result labelled '{computed.FeatureKey}'.");
        }

        return (computed, true);
    }

    /// <summary>
    /// Restates a refusal as <see cref="FeatureStatus.AmbiguousInput"/> when a contradiction the
    /// snapshot holds explains it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The point is that the two are not the same answer.</strong> The selector refuses
    /// both versions of a contradicted fact, so by the time a feature looks the fact is simply
    /// absent - and "nobody filed it" and "we were told two incompatible things" would be reported
    /// identically. The first is a coverage gap that more acquisition closes; the second is a
    /// contradiction that acquiring more of the same evidence cannot touch.
    /// </para>
    /// <para>
    /// <strong>Only a refusal is restated, never a value.</strong> A feature that computed from
    /// unambiguous periods produced a real number, and a contradiction elsewhere in the same family
    /// does not make it wrong - refusing it would discard a correct answer in the name of caution.
    /// So a computed result passes through untouched, and what changes is only the name of a
    /// refusal that had already happened.
    /// </para>
    /// <para>
    /// Nothing here reads either disagreeing value, because the snapshot does not carry them. There
    /// is no version to pick, no ordering to break the tie with, and nothing to average.
    /// </para>
    /// </remarks>
    private static FeatureResult Reclassify(
        FeatureResult result,
        ResearchInputSnapshot snapshot,
        string subjectKey,
        FeatureDefinition definition)
    {
        if (result.IsComputed)
        {
            return result;
        }

        var contradictions = snapshot.AmbiguousFor(subjectKey, definition);

        if (contradictions.Count == 0)
        {
            return result;
        }

        return FeatureResult.Refused(
            definition,
            subjectKey,
            snapshot.Cutoff,
            FeatureStatus.AmbiguousInput,
            $"'{definition.Key}' could not be computed ({result.Status}), and the point-in-time "
            + "selector refused a fact it requires because two knowable versions disagree and "
            + $"nothing in the evidence chooses between them: {string.Join(", ", contradictions)}. "
            + "Refused rather than resolved.",
            result.Evidence);
    }

    private static bool Matches(ResearchDatum datum, FeatureInputRequirement requirement) =>
        string.Equals(datum.SourceId, requirement.SourceId, StringComparison.Ordinal)
        && datum.Attribute.StartsWith(requirement.AttributePrefix, StringComparison.Ordinal);
}
