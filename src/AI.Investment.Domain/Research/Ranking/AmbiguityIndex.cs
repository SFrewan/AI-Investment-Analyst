using System.Globalization;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>One logical fact the selector refused because two knowable versions disagree.</summary>
/// <param name="SubjectKey">The subject the fact is about.</param>
/// <param name="SourceId">The source the disagreeing versions came from.</param>
/// <param name="Attribute">The attribute, such as <c>financials.revenue</c>.</param>
/// <param name="LogicalFactKey">Subject, attribute and period - the fact itself, not a version of it.</param>
/// <param name="CompetingVersions">How many versions disagreed.</param>
public sealed record AmbiguousFact(
    string SubjectKey,
    string SourceId,
    string Attribute,
    string LogicalFactKey,
    int CompetingVersions)
{
    public IReadOnlyList<string> Canonical() =>
    [
        $"ambiguous={LogicalFactKey}",
        $"ambiguous-source={SourceId}",
        $"ambiguous-versions={CompetingVersions.ToString(CultureInfo.InvariantCulture)}",
    ];

    public override string ToString() =>
        $"{LogicalFactKey} ({CompetingVersions} disagreeing versions from {SourceId})";
}

/// <summary>
/// Which subjects rest on a fact the point-in-time selector refused as ambiguous.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists because ambiguity is otherwise invisible to a ranking.</strong> When two
/// knowable versions of one logical fact disagree, the selector includes neither - correctly, since
/// nothing in the evidence chooses. But what reaches the feature layer afterwards is simply an
/// absence, so a subject whose revenue was contradicted looks exactly like a subject that never
/// filed one, and a ranking would report both as <see cref="RankingEligibility.MissingRequiredFeature"/>.
/// </para>
/// <para>
/// Those are different problems. "Nobody has told us" is a coverage gap that more acquisition would
/// close; "we were told two incompatible things" is a contradiction that acquiring more of the same
/// evidence would not resolve, and it is the one this stage is required to report separately and
/// never resolve automatically. So the selector's own refusals are carried forward here and
/// consulted when a component is refused, which upgrades the reported reason without changing a
/// single feature result or weakening any rule.
/// </para>
/// <para>
/// Built from <see cref="ResearchSelection"/>s - the selector's output, which the caller already
/// holds - so the ranking layer cannot come to its own view of what was ambiguous.
/// </para>
/// </remarks>
public sealed class AmbiguityIndex
{
    private readonly Dictionary<string, List<AmbiguousFact>> _bySubject;

    private AmbiguityIndex(Dictionary<string, List<AmbiguousFact>> bySubject)
    {
        _bySubject = bySubject;

        Facts = bySubject.Values
            .SelectMany(facts => facts)
            .OrderBy(fact => fact.LogicalFactKey, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>No ambiguity was observed, or none was supplied.</summary>
    /// <remarks>
    /// The default when a caller has no selections to hand. It is deliberately not the same thing
    /// as "there is no ambiguity": a ranking built with it reports what the feature layer reports,
    /// which is the conservative reading rather than a claim.
    /// </remarks>
    public static AmbiguityIndex Empty { get; } = new([]);

    /// <summary>Every ambiguous fact, in logical-fact-key order.</summary>
    public IReadOnlyList<AmbiguousFact> Facts { get; }

    public int SubjectCount => _bySubject.Count;

    public static AmbiguityIndex From(IEnumerable<ResearchSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);

        var bySubject = selections
            .Where(selection => selection.Decision == PointInTimeDecision.ExcludedAmbiguous)
            .GroupBy(selection => selection.Candidate.LogicalFactKey, StringComparer.Ordinal)
            .Select(group => new AmbiguousFact(
                group.First().Candidate.SubjectKey,
                group.First().Candidate.SourceId,
                group.First().Candidate.Attribute,
                group.Key,
                group.Count()))
            .GroupBy(fact => fact.SubjectKey, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(fact => fact.LogicalFactKey, StringComparer.Ordinal).ToList(),
                StringComparer.Ordinal);

        return new AmbiguityIndex(bySubject);
    }

    /// <summary>Every ambiguous fact recorded for one subject.</summary>
    public IReadOnlyList<AmbiguousFact> For(string subjectKey) =>
        _bySubject.TryGetValue(subjectKey, out var facts) ? facts : [];

    /// <summary>
    /// Whether one subject's ambiguity falls inside a feature's declared input families.
    /// </summary>
    /// <remarks>
    /// Matched against the feature's own <see cref="FeatureInputRequirement"/>s rather than by
    /// attribute name, so a contradicted figure only explains a refusal of a feature that actually
    /// reads it. An ambiguous cash-flow line would not be offered as the reason a revenue growth
    /// feature refused.
    /// </remarks>
    public bool Affects(string subjectKey, FeatureDefinition feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        return For(subjectKey).Any(fact => feature.RequiredInputs.Any(requirement =>
            string.Equals(requirement.SourceId, fact.SourceId, StringComparison.Ordinal)
            && fact.Attribute.StartsWith(requirement.AttributePrefix, StringComparison.Ordinal)));
    }

    /// <summary>Every ambiguous fact, canonically, for binding into a score input digest.</summary>
    public IReadOnlyList<string> Canonical() => Facts
        .SelectMany(fact => fact.Canonical())
        .ToList();

    public override string ToString() =>
        $"{Facts.Count} ambiguous facts across {SubjectCount} subjects";
}
