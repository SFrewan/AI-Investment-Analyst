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
public sealed class ResearchInputSnapshot
{
    private readonly Dictionary<string, List<ResearchDatum>> _bySubject;

    private ResearchInputSnapshot(
        KnowledgeCutoff cutoff,
        Dictionary<string, List<ResearchDatum>> bySubject,
        IReadOnlyList<string> subjects,
        int unparseable,
        IReadOnlyDictionary<string, int> refusedByReason)
    {
        Cutoff = cutoff;
        _bySubject = bySubject;
        Subjects = subjects;
        UnparseableValues = unparseable;
        RefusedByReason = refusedByReason;
    }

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
        var unparseable = 0;

        foreach (var selection in selections)
        {
            if (!selection.IsIncluded)
            {
                var reason = selection.Decision.ToString();

                refused[reason] = refused.TryGetValue(reason, out var count) ? count + 1 : 1;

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

        return new ResearchInputSnapshot(
            cutoff,
            bySubject,
            bySubject.Keys.OrderBy(subject => subject, StringComparer.Ordinal).ToList(),
            unparseable,
            refused);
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
    public IReadOnlyList<string> Canonical() => _bySubject.Values
        .SelectMany(data => data)
        .OrderBy(datum => datum.SemanticIdentity, StringComparer.Ordinal)
        .Select(datum => string.Create(
            CultureInfo.InvariantCulture,
            $"{datum.SemanticIdentity}|{datum.PeriodUtc:O}|{datum.PublishedAtUtc:O}|"
            + $"{FeatureNumericPolicy.Canonical(datum.Value)}"))
        .ToList();

    /// <summary>The semantic identity of exactly what this run stood on.</summary>
    public string Digest() => ResearchDigest.Of("int1b-feature-input@1", Canonical());
}
