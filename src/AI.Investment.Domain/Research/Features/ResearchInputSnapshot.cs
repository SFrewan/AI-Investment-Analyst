using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// One datum a feature may read: what INT-1A admitted, with the number already parsed.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is a projection of an admitted <see cref="ResearchSelection"/>, never of a raw
/// row.</strong> It cannot be constructed from an observation directly, which is the point: a
/// feature must not be able to reach evidence that the point-in-time selector refused, and making
/// the refused case unrepresentable is stronger than remembering to filter.
/// </para>
/// <para>
/// <see cref="PeriodUtc"/> is carried and is never compared against a cutoff. It exists because a
/// feature needs to know which fiscal period a figure describes in order to put two of them beside
/// each other; the admissibility question was settled upstream, on publication.
/// </para>
/// </remarks>
/// <param name="SemanticIdentity">The portable business identity INT-1A assigned.</param>
/// <param name="SubjectKey">Whose datum it is.</param>
/// <param name="SourceId">The registered source.</param>
/// <param name="Attribute">The attribute, exactly as ingestion spelled it.</param>
/// <param name="PeriodUtc">The period the value describes. Never a filter.</param>
/// <param name="PublishedAtUtc">When it became knowable.</param>
/// <param name="Value">The parsed number.</param>
public sealed record ResearchDatum(
    string SemanticIdentity,
    string SubjectKey,
    string SourceId,
    string Attribute,
    DateTime PeriodUtc,
    DateTime PublishedAtUtc,
    decimal Value);

/// <summary>
/// Everything a feature run is allowed to see, already selected and already parsed.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The snapshot is the boundary.</strong> Above it, features are pure arithmetic over
/// values; below it, INT-1A decides what was knowable. Separating the two means a feature cannot
/// acquire look-ahead by forgetting a filter, and it means the selector's rules are tested once
/// rather than once per feature.
/// </para>
/// <para>
/// <strong>Non-numeric evidence is dropped here, and the fact is recorded.</strong> A feature's
/// arithmetic needs numbers; <c>company.sic</c> is text. Rather than let each feature discover that
/// on its own, the snapshot separates them and keeps the count, so a feature that expected numbers
/// and found none can say which of the two happened.
/// </para>
/// </remarks>
/// <summary>
/// One logical fact the selector refused because two knowable versions disagree.
/// </summary>
/// <remarks>
/// <para>
/// <strong>An absence and a contradiction are different facts, and by this point they look the
/// same.</strong> When two knowable versions of one logical fact disagree the selector includes
/// neither - correctly, since nothing in the evidence chooses - so what would otherwise reach a
/// feature is simply nothing at all. A subject whose revenue was contradicted would then be
/// indistinguishable from one that never filed a revenue, and the two call for opposite responses:
/// more acquisition closes the first and cannot touch the second.
/// </para>
/// <para>
/// So the refusal travels with the snapshot. It carries no value - neither of the disagreeing
/// figures is here, and nothing downstream can reach them - only the fact that the contradiction
/// exists and which family it lies in.
/// </para>
/// </remarks>
/// <param name="SubjectKey">The subject the contradicted fact is about.</param>
/// <param name="SourceId">The source whose versions disagree.</param>
/// <param name="Attribute">The attribute, such as <c>financials.revenue</c>.</param>
/// <param name="LogicalFactKey">Subject, attribute and period - the fact, not a version of it.</param>
/// <param name="CompetingVersions">How many versions disagreed.</param>
public sealed record AmbiguousDatum(
    string SubjectKey,
    string SourceId,
    string Attribute,
    string LogicalFactKey,
    int CompetingVersions)
{
    /// <summary>Whether this contradiction lies inside a feature input family.</summary>
    /// <remarks>
    /// Matched against the requirement rather than by attribute name, so a contradicted cash-flow
    /// line is never offered as the reason a revenue feature refused.
    /// </remarks>
    public bool Matches(FeatureInputRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(requirement);

        return string.Equals(requirement.SourceId, SourceId, StringComparison.Ordinal)
            && Attribute.StartsWith(requirement.AttributePrefix, StringComparison.Ordinal);
    }

    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture,
        $"{SourceId}|{LogicalFactKey}|{CompetingVersions}");

    public override string ToString() =>
        $"{LogicalFactKey} ({CompetingVersions} disagreeing versions from {SourceId})";
}

public sealed class ResearchInputSnapshot
{
    private readonly Dictionary<string, List<ResearchDatum>> _bySubject;

    private readonly Dictionary<string, List<AmbiguousDatum>> _ambiguousBySubject;

    private ResearchInputSnapshot(
        KnowledgeCutoff cutoff,
        Dictionary<string, List<ResearchDatum>> bySubject,
        IReadOnlyList<string> subjects,
        int unparseable,
        IReadOnlyDictionary<string, int> refusedByReason,
        Dictionary<string, List<AmbiguousDatum>> ambiguousBySubject)
    {
        Cutoff = cutoff;
        _bySubject = bySubject;
        Subjects = subjects;
        UnparseableValues = unparseable;
        RefusedByReason = refusedByReason;
        _ambiguousBySubject = ambiguousBySubject;

        Ambiguities = ambiguousBySubject.Values
            .SelectMany(facts => facts)
            .OrderBy(fact => fact.LogicalFactKey, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Every logical fact the selector refused as contradicted, in canonical order.
    /// </summary>
    /// <remarks>
    /// Present so a feature refusal can say "we were told two incompatible things" rather than
    /// "nobody told us", which is the distinction INT-1C found this layer could not make.
    /// </remarks>
    public IReadOnlyList<AmbiguousDatum> Ambiguities { get; }

    public KnowledgeCutoff Cutoff { get; }

    /// <summary>Every subject with at least one admitted numeric datum, in canonical order.</summary>
    public IReadOnlyList<string> Subjects { get; }

    /// <summary>
    /// How many admitted data were not numbers. Reported rather than hidden: a feature asking for a
    /// number of a text attribute is a wiring mistake, and a silent zero here would conceal it.
    /// </summary>
    public int UnparseableValues { get; }

    /// <summary>
    /// What the selector refused, by decision, so a feature refusal can cite the upstream reason
    /// rather than guessing at it.
    /// </summary>
    public IReadOnlyDictionary<string, int> RefusedByReason { get; }

    /// <summary>The total number of admitted numeric data.</summary>
    public int Count => _bySubject.Values.Sum(data => data.Count);

    /// <summary>
    /// Builds the snapshot from the selector's verdicts.
    /// </summary>
    /// <remarks>
    /// Only <see cref="PointInTimeDecision.Included"/> survives. Everything else is counted by
    /// reason and then discarded, because a feature that could see a superseded revision could
    /// prefer it.
    /// </remarks>
    public static ResearchInputSnapshot From(
        KnowledgeCutoff cutoff,
        IEnumerable<ResearchSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(cutoff);
        ArgumentNullException.ThrowIfNull(selections);

        var bySubject = new Dictionary<string, List<ResearchDatum>>(StringComparer.Ordinal);
        var refused = new Dictionary<string, int>(StringComparer.Ordinal);
        var ambiguous = new Dictionary<string, List<ResearchSelection>>(StringComparer.Ordinal);
        var unparseable = 0;

        foreach (var selection in selections)
        {
            if (!selection.IsIncluded)
            {
                var reason = selection.Decision.ToString();

                refused[reason] = refused.TryGetValue(reason, out var count) ? count + 1 : 1;

                // A contradiction is kept, by logical fact, while every other refusal is only
                // counted. The others describe evidence that was never this run's to see; this one
                // describes evidence the run holds and cannot read, which is a different answer
                // and the only refusal a feature needs to be able to state for itself.
                if (selection.Decision == PointInTimeDecision.ExcludedAmbiguous)
                {
                    var key = selection.Candidate.LogicalFactKey;

                    if (!ambiguous.TryGetValue(key, out var versions))
                    {
                        versions = [];
                        ambiguous[key] = versions;
                    }

                    versions.Add(selection);
                }

                continue;
            }

            var candidate = selection.Candidate;

            if (!FeatureNumericPolicy.TryRead(candidate.ValueCanonical, out var value))
            {
                unparseable++;
                continue;
            }

            if (candidate.PublishedAtUtc > cutoff.AsOfUtc)
            {
                throw new DomainRuleViolationException(
                    "ResearchInputSnapshot.LookAhead",
                    $"'{candidate.SemanticIdentity}' was admitted by the selector but published "
                    + $"{candidate.PublishedAtUtc:O}, after the cutoff {cutoff}. The snapshot and the "
                    + "selector are standing at different instants, which no feature can be correct under.");
                }

            if (!bySubject.TryGetValue(candidate.SubjectKey, out var data))
            {
                data = [];
                bySubject[candidate.SubjectKey] = data;
            }

            data.Add(new ResearchDatum(
                candidate.SemanticIdentity,
                candidate.SubjectKey,
                candidate.SourceId,
                candidate.Attribute,
                candidate.PeriodUtc,
                candidate.PublishedAtUtc,
                value));
        }

        // Canonical ordering inside every subject, so a feature reading "the latest period" reads
        // the same datum whatever order the database returned rows in.
        foreach (var data in bySubject.Values)
        {
            data.Sort(static (left, right) =>
            {
                var byAttribute = string.CompareOrdinal(left.Attribute, right.Attribute);

                if (byAttribute != 0)
                {
                    return byAttribute;
                }

                var byPeriod = left.PeriodUtc.CompareTo(right.PeriodUtc);

                return byPeriod != 0
                    ? byPeriod
                    : string.CompareOrdinal(left.SemanticIdentity, right.SemanticIdentity);
            });
        }

        var ambiguousBySubject = ambiguous
            .Select(entry => new AmbiguousDatum(
                entry.Value[0].Candidate.SubjectKey,
                entry.Value[0].Candidate.SourceId,
                entry.Value[0].Candidate.Attribute,
                entry.Key,
                entry.Value.Count))
            .GroupBy(fact => fact.SubjectKey, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(fact => fact.LogicalFactKey, StringComparer.Ordinal).ToList(),
                StringComparer.Ordinal);

        return new ResearchInputSnapshot(
            cutoff,
            bySubject,
            bySubject.Keys.OrderBy(subject => subject, StringComparer.Ordinal).ToList(),
            unparseable,
            refused,
            ambiguousBySubject);
    }

    /// <summary>Every contradicted logical fact recorded for one subject.</summary>
    public IReadOnlyList<AmbiguousDatum> AmbiguousFor(string subjectKey) =>
        _ambiguousBySubject.TryGetValue(subjectKey, out var facts) ? facts : [];

    /// <summary>
    /// The contradicted facts that lie inside a feature's declared input families.
    /// </summary>
    /// <remarks>
    /// The question a refusal needs answered: "is this feature's silence explained by a
    /// contradiction I hold?" Anything outside the declared families is a contradiction about
    /// something this feature never reads and is no explanation at all.
    /// </remarks>
    public IReadOnlyList<AmbiguousDatum> AmbiguousFor(string subjectKey, FeatureDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return AmbiguousFor(subjectKey)
            .Where(fact => definition.RequiredInputs.Any(fact.Matches))
            .ToList();
    }

    /// <summary>Every admitted datum for one subject, in canonical order. Empty when there is none.</summary>
    public IReadOnlyList<ResearchDatum> For(string subjectKey) =>
        _bySubject.TryGetValue(subjectKey, out var data) ? data : [];

    /// <summary>
    /// Every admitted datum for one subject and one exact attribute, oldest period first.
    /// </summary>
    public IReadOnlyList<ResearchDatum> For(string subjectKey, string attribute) =>
        For(subjectKey)
            .Where(datum => string.Equals(datum.Attribute, attribute, StringComparison.Ordinal))
            .ToList();

    /// <summary>
    /// The canonical lines the snapshot contributes to a run's input digest.
    /// </summary>
    /// <remarks>
    /// Identity and value, never the row that carried them. Two databases holding the same evidence
    /// produce the same lines even though their surrogate keys differ, which is what makes a
    /// cross-environment comparison mean anything.
    /// </remarks>
    public IReadOnlyList<string> Canonical()
    {
        var lines = _bySubject.Values
            .SelectMany(data => data)
            .OrderBy(datum => datum.SemanticIdentity, StringComparer.Ordinal)
            .Select(datum => string.Create(
                CultureInfo.InvariantCulture,
                $"{datum.SemanticIdentity}|{datum.PeriodUtc:O}|{datum.PublishedAtUtc:O}|"
                + $"{FeatureNumericPolicy.Canonical(datum.Value)}"))
            .ToList();

        // The contradictions are part of what the run stood on, not merely of what it discarded.
        // Two environments that disagreed about which facts were contradicted would produce
        // different refusals from identical-looking evidence, and the digest would not say so.
        lines.AddRange(Ambiguities.Select(fact => $"ambiguous|{fact.Canonical()}"));

        return lines;
    }

    /// <summary>The semantic identity of exactly what this run stood on.</summary>
    public string Digest() => ResearchDigest.Of("int1b-feature-input@1", Canonical());
}
