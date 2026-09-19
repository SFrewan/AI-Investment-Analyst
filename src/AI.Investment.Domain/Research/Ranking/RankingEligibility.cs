using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// Whether a subject may be ranked at all, and if not, exactly why.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Membership of the universe is not eligibility.</strong> A subject can be squarely inside
/// the sealed universe at the cutoff and still have no annual revenue pair to compute a growth
/// figure from. Ranking it anyway - on a substituted value, a neutral score, or the components that
/// happen to exist - produces a position in a list that looks exactly like the positions around it
/// and means something different.
/// </para>
/// <para>
/// <strong>Every subject gets one of these and none is silent.</strong> The enum is exhaustive over
/// the refusals this build can actually produce, and a subject dropped for a reason not in the list
/// would be a subject dropped for no stated reason at all.
/// </para>
/// </remarks>
public enum RankingEligibility
{
    /// <summary>Not judged. Never produced; present so <c>default</c> names a case.</summary>
    Unjudged = 0,

    /// <summary>Every required component computed, and the subject may be ranked.</summary>
    Eligible = 1,

    /// <summary>The subject's membership span did not cover the cutoff.</summary>
    OutsideUniverseAtCutoff = 2,

    /// <summary>A required feature had no admitted evidence of the family it needs.</summary>
    MissingRequiredFeature = 3,

    /// <summary>
    /// A required feature was refused for a reason about the evidence rather than its absence -
    /// too little history, an unusable value, incompatible periods, an undefined result.
    /// </summary>
    RefusedRequiredFeature = 4,

    /// <summary>
    /// A required feature rested on two knowable versions of one fact that disagree. Refused
    /// rather than resolved, and reported separately from every other refusal.
    /// </summary>
    AmbiguousRequiredFeature = 5,

    /// <summary>
    /// A required feature's evidence family cannot prove when it became public, so it may not
    /// answer a historical question.
    /// </summary>
    HistoricalAvailabilityRefused = 6,

    /// <summary>A required feature needs corporate-action coverage this build does not have.</summary>
    CorporateActionCoverageRequired = 7,

    /// <summary>A required feature asked of a source something its semantics do not support.</summary>
    UnsupportedSourceSemantics = 8,

    /// <summary>
    /// Some components computed but fewer than the definition requires. Unreachable while the
    /// only permitted policy is <see cref="MissingComponentPolicy.RequireAllComponents"/>, and
    /// named so that a future partial-coverage policy has a status rather than inventing one.
    /// </summary>
    InsufficientComponentCoverage = 9,

    /// <summary>A stated refusal that none of the above describes.</summary>
    OtherExplicitReason = 10,
}

/// <summary>One subject's eligibility verdict, with the feature that decided it.</summary>
/// <param name="SubjectKey">The portable business key. Never a surrogate.</param>
/// <param name="Eligibility">The verdict.</param>
/// <param name="DecidedByFeature">
/// The required feature whose status produced a refusal, or an empty string when eligible.
/// </param>
/// <param name="Detail">Why, in words.</param>
public sealed record RankingEligibilityResult(
    string SubjectKey,
    RankingEligibility Eligibility,
    string DecidedByFeature,
    string Detail)
{
    public bool IsEligible => Eligibility == RankingEligibility.Eligible;

    public IReadOnlyList<string> Canonical() =>
    [
        $"subject={SubjectKey}",
        $"eligibility={Eligibility}",
        $"decided-by={DecidedByFeature}",
    ];
}

/// <summary>
/// Turns the feature layer's refusals into ranking eligibility, deterministically.
/// </summary>
/// <remarks>
/// Reads <see cref="FeatureResult"/>s and nothing else, so it cannot disagree with the feature
/// layer about what was knowable and cannot recompute a feature under a different rule.
/// </remarks>
public static class RankingEligibilityRules
{
    /// <summary>
    /// How one feature status becomes one eligibility verdict.
    /// </summary>
    /// <remarks>
    /// Total over <see cref="FeatureStatus"/>: every status maps, so a status added later without
    /// a decision here becomes <see cref="RankingEligibility.OtherExplicitReason"/> rather than
    /// being read as success.
    /// </remarks>
    public static RankingEligibility From(FeatureStatus status) => status switch
    {
        FeatureStatus.Computed => RankingEligibility.Eligible,
        FeatureStatus.MissingRequiredInput => RankingEligibility.MissingRequiredFeature,
        FeatureStatus.OutsideUniverseAtCutoff => RankingEligibility.OutsideUniverseAtCutoff,
        FeatureStatus.AmbiguousInput => RankingEligibility.AmbiguousRequiredFeature,
        FeatureStatus.HistoricalAvailabilityRefused => RankingEligibility.HistoricalAvailabilityRefused,
        FeatureStatus.CorporateActionCoverageRequired => RankingEligibility.CorporateActionCoverageRequired,
        FeatureStatus.UnsupportedSourceSemantics => RankingEligibility.UnsupportedSourceSemantics,
        FeatureStatus.InsufficientHistory => RankingEligibility.RefusedRequiredFeature,
        FeatureStatus.InvalidInput => RankingEligibility.RefusedRequiredFeature,
        FeatureStatus.UnitOrCurrencyMismatch => RankingEligibility.RefusedRequiredFeature,
        FeatureStatus.UndefinedResult => RankingEligibility.RefusedRequiredFeature,
        FeatureStatus.PeriodIncompatible => RankingEligibility.RefusedRequiredFeature,
        FeatureStatus.ExcludedByFeatureDefinition => RankingEligibility.RefusedRequiredFeature,
        _ => RankingEligibility.OtherExplicitReason,
    };

    /// <summary>
    /// The order refusals are reported in when more than one required feature refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Declared rather than left to whichever component happened to be enumerated first. Without
    /// it, a subject missing revenue history <em>and</em> resting on an ambiguous margin would be
    /// reported as one or the other depending on the order the definition listed its components -
    /// and the result digest would move when somebody reordered a list.
    /// </para>
    /// <para>
    /// The order runs from the most categorical reason to the least. Being outside the universe is
    /// a statement about the calendar and outranks everything; ambiguity comes next because it is
    /// the one refusal this stage is required to report separately and must never be hidden behind
    /// a plainer one.
    /// </para>
    /// </remarks>
    public static int Severity(RankingEligibility eligibility) => eligibility switch
    {
        RankingEligibility.OutsideUniverseAtCutoff => 1,
        RankingEligibility.AmbiguousRequiredFeature => 2,
        RankingEligibility.HistoricalAvailabilityRefused => 3,
        RankingEligibility.CorporateActionCoverageRequired => 4,
        RankingEligibility.UnsupportedSourceSemantics => 5,
        RankingEligibility.MissingRequiredFeature => 6,
        RankingEligibility.RefusedRequiredFeature => 7,
        RankingEligibility.InsufficientComponentCoverage => 8,
        RankingEligibility.OtherExplicitReason => 9,
        _ => 10,
    };
}
