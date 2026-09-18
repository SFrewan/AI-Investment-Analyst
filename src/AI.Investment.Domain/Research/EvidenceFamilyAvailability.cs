using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research;

/// <summary>
/// Why a family of evidence may or may not be used to answer a historical question.
/// </summary>
/// <remarks>
/// A family is admissible only when its publication instant carries information that neither the
/// period it describes nor the moment this system fetched it already carries. When all three
/// collapse to one value, the record says when we looked, not when the world could have known - and
/// no amount of care downstream recovers the difference.
/// </remarks>
public enum PublicationSemantics
{
    /// <summary>Not yet assessed. Denies, because an unassessed family is not an admissible one.</summary>
    Unknown = 0,

    /// <summary>
    /// The publication instant is independently established and may be used as an availability proof.
    /// </summary>
    IndependentlyEstablished = 1,

    /// <summary>
    /// Period, publication and retrieval collapse to a single instant for the whole family, so the
    /// record cannot say when the fact became knowable. Refused for historical research.
    /// </summary>
    CollapsedToRetrievalInstant = 2,

    /// <summary>
    /// The family is a current-state snapshot with no publication concept at all. Refused.
    /// </summary>
    CurrentStateSnapshot = 3,
}

/// <summary>
/// One family of evidence - a source and an attribute - and whether history may be asked of it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Admissibility is declared per family, not inferred per row.</strong> A per-row heuristic
/// ("this row's three timestamps differ, so trust it") would admit a row from a family whose
/// timestamps happen to differ by accident, and the question is about what the source's semantics
/// are, not about what one row looks like. A family-level declaration is also auditable: it can be
/// measured once, written down, and checked against the data later.
/// </para>
/// <para>
/// <strong>The default is refusal.</strong> An unlisted family is <see cref="PublicationSemantics.Unknown"/>
/// and is refused, so adding a new source cannot quietly widen what history is answerable from.
/// </para>
/// </remarks>
/// <param name="SourceId">The registered source, as it appears in provenance.</param>
/// <param name="AttributePrefix">
/// The attribute or attribute prefix this ruling covers. <c>financials.</c> covers every financial
/// attribute; <c>security.close</c> covers exactly one.
/// </param>
/// <param name="Semantics">What the publication instant of this family actually means.</param>
/// <param name="Basis">
/// How the ruling was established. Recorded so a later reader can re-measure rather than re-argue.
/// </param>
public sealed record EvidenceFamilyRuling(
    string SourceId,
    string AttributePrefix,
    PublicationSemantics Semantics,
    string Basis)
{
    /// <summary>Whether this family may answer a historical question at all.</summary>
    public bool IsAdmissible => Semantics == PublicationSemantics.IndependentlyEstablished;

    /// <summary>Whether this ruling governs a given source and attribute.</summary>
    public bool Covers(string sourceId, string attribute) =>
        string.Equals(SourceId, sourceId, StringComparison.Ordinal)
        && attribute is not null
        && attribute.StartsWith(AttributePrefix, StringComparison.Ordinal);

    /// <summary>The canonical line this ruling contributes to a definition digest.</summary>
    public string Canonical() => $"{SourceId}|{AttributePrefix}|{Semantics}";
}

/// <summary>
/// The set of rulings a research run is willing to rely on, and the lookup that applies them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Longest prefix wins, and ties are refused rather than resolved.</strong> Two rulings that
/// both cover an attribute with the same prefix length are a contradiction in the declaration, and
/// picking one silently would make the answer depend on enumeration order. The set refuses to be
/// constructed that way.
/// </para>
/// </remarks>
public sealed class EvidenceAdmissibility
{
    private readonly List<EvidenceFamilyRuling> _rulings;

    private EvidenceAdmissibility(List<EvidenceFamilyRuling> rulings) => _rulings = rulings;

    /// <summary>Every ruling, in canonical order.</summary>
    public IReadOnlyList<EvidenceFamilyRuling> Rulings => _rulings;

    /// <summary>Builds the set, refusing duplicates and contradictions.</summary>
    public static EvidenceAdmissibility Of(IEnumerable<EvidenceFamilyRuling> rulings)
    {
        ArgumentNullException.ThrowIfNull(rulings);

        var ordered = rulings
            .OrderBy(r => r.SourceId, StringComparer.Ordinal)
            .ThenBy(r => r.AttributePrefix, StringComparer.Ordinal)
            .ToList();

        var duplicate = ordered
            .GroupBy(r => (r.SourceId, r.AttributePrefix))
            .FirstOrDefault(g => g.Count() > 1);

        if (duplicate is not null)
        {
            throw new DomainRuleViolationException(
                "Research.AdmissibilityIsUnambiguous",
                $"Two rulings cover '{duplicate.Key.SourceId}' / '{duplicate.Key.AttributePrefix}'. "
                + "Which one applied would depend on enumeration order, so the set is refused.");
        }

        return new EvidenceAdmissibility(ordered);
    }

    /// <summary>
    /// The ruling that governs this datum, or null when none does.
    /// </summary>
    /// <remarks>
    /// The most specific matching prefix governs, so <c>financials.revenue</c> can be ruled on
    /// separately from <c>financials.</c> without ambiguity. Null means no ruling exists, which the
    /// selector treats as a refusal rather than as permission.
    /// </remarks>
    public EvidenceFamilyRuling? For(string sourceId, string attribute) =>
        _rulings
            .Where(ruling => ruling.Covers(sourceId, attribute))
            .OrderByDescending(ruling => ruling.AttributePrefix.Length)
            .FirstOrDefault();

    /// <summary>The canonical block this set contributes to a definition digest.</summary>
    public IReadOnlyList<string> Canonical() => _rulings.Select(r => r.Canonical()).ToList();
}
