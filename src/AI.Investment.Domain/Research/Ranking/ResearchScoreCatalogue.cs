using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// The research score definitions this build ships. One, on purpose.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One definition, not ten.</strong> The purpose of this stage is to prove that a
/// deterministic, point-in-time, reproducible cross-sectional ranking can be built at all - that
/// direction lives apart from fact, that missing is never zero, that denominators travel with the
/// number, that two environments agree to the byte. A shelf of competing strategies would prove
/// none of that better and would invite the weights to be argued about before the mechanism has
/// been shown to work.
/// </para>
/// <para>
/// <strong>Nothing here has been validated against a future return.</strong> The components were
/// chosen because their direction can be defended in words, and the weights because equal weighting
/// is the only split that makes no additional claim. Whether the resulting order has any
/// relationship to what happened next is the question of the stage after this one, and it has not
/// been asked.
/// </para>
/// </remarks>
public static class ResearchScoreCatalogue
{
    /// <summary>
    /// The initial deterministic research score: revenue growth and net margin, equally weighted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Why these two.</strong> Both are dimensionless ratios computed from annual figures a
    /// filer reported in the units of the period they describe, so neither is split-sensitive and
    /// neither encodes company size. Both have a direction that can be stated without importing a
    /// market assumption: more top-line growth and more profit per unit of revenue are
    /// conventionally the more attractive readings of a filing, and a reader who disagrees is
    /// disagreeing with a sentence they can see rather than with a constant inside a formula.
    /// </para>
    /// <para>
    /// <strong>Why not revenue.</strong> <c>research.financial.revenue-latest</c> is a money level.
    /// Placed on a cross-sectional scale it would rank the universe by size under the name of
    /// growth, and the largest filer would top the list every time regardless of anything about it.
    /// The component contract refuses dimensioned features outright for exactly this reason, so the
    /// exclusion is structural rather than an omission somebody could reverse by editing a list.
    /// </para>
    /// <para>
    /// <strong>Why not the current ratio, although it is available for 264 subjects.</strong> Its
    /// direction is not monotone. A current ratio below one is a liquidity problem, and a current
    /// ratio of eight is not four times better than two - it is often idle capital, and at some
    /// point it reads as a company with nothing to invest in. "Higher is better" would therefore be
    /// false at the top of the range, and there is no defensible single direction to declare. A
    /// bounded quality condition or an eligibility floor would fit it and both are judgements this
    /// stage has no evidence for, so it is left out and recorded as a candidate rather than guessed
    /// at.
    /// </para>
    /// <para>
    /// <strong>Why not the evidence features.</strong> <c>family-count</c>,
    /// <c>financial-period-count</c>, <c>financial-attribute-count</c> and
    /// <c>latest-financial-age-days</c> are statements about the record. Ranking a company higher
    /// for having been observed more would confuse the platform's coverage with the company's
    /// merits. They inform eligibility and evidence confidence instead, which is where a statement
    /// about the record belongs, and the component contract refuses them structurally.
    /// </para>
    /// </remarks>
    public static ResearchScoreDefinition V1 { get; } = ResearchScoreDefinition.Create(
        "research.opportunity-score",
        CalculationVersion.Create(1, 0),
        "A deterministic cross-sectional summary of two reported fundamental ratios - annual "
        + "revenue growth and annual net margin - each placed on a mid-rank percentile within the "
        + "subjects eligible at the same knowledge cutoff, then equally weighted. It is a research "
        + "ordering and nothing else: it is not a recommendation, not an expected return, not a "
        + "probability, not a price target and not a position size. Its weights are unvalidated "
        + "and its relationship to any future outcome is unknown and untested.",
        FeatureSubjectScope.Company,
        [
            ResearchScoreComponent.Create(
                RevenueGrowthYearOverYearFeature.Contract,
                ScoreDirection.HigherPreferred,
                weight: 0.5m,
                "Year-on-year growth in reported annual revenue. Higher is treated as the more "
                + "attractive reading of a filing. A dimensionless ratio computed from two annual "
                + "figures in the units the filer reported, so it carries no size and no split "
                + "sensitivity. This is an interpretation the score declares, not a property of the "
                + "feature: INT-1B states the feature has no semantic ordering of its own."),

            ResearchScoreComponent.Create(
                AnnualRatioFeature.NetMargin.Definition,
                ScoreDirection.HigherPreferred,
                weight: 0.5m,
                "Annual net income over annual revenue for the latest period both were knowable "
                + "for. Higher is treated as the more attractive reading. Dimensionless, so it "
                + "compares a small filer with a large one on the same footing, and free of split "
                + "sensitivity for the same reason revenue growth is."),
        ],
        CrossSectionalMethod.MidRankFractionalPercentile,
        ComparisonPopulation.GlobalEligibleAtCutoff,
        MissingComponentPolicy.RequireAllComponents,
        AmbiguousInputPolicy.RefuseSubject,
        RankTiePolicy.Competition);

    /// <summary>
    /// The initial weights are equal, and equality is a refusal to claim rather than a finding.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any unequal split would assert that one of these two ratios matters more than the other, and
    /// nothing measured in this repository supports such an assertion. Fitting the weights to
    /// historical returns is the obvious way to obtain some, and it is precisely the contamination
    /// the later validation stage exists to avoid: weights tuned against the outcomes they are
    /// later scored on measure the tuning rather than the strategy.
    /// </para>
    /// <para>
    /// So 50/50 is an architectural canary. It proves the combination arithmetic, the weight
    /// validation and the digest, and it claims nothing at all about relative importance.
    /// </para>
    /// </remarks>
    public const string WeightProvenance =
        "Unvalidated research weights. Chosen as an equal split because no measurement in this "
        + "repository supports an unequal one. Never fitted to returns, never backtested, and not "
        + "a claim of investment optimality.";

    /// <summary>Every score definition this build ships.</summary>
    public static IReadOnlyList<ResearchScoreDefinition> All { get; } = [V1];

    /// <summary>
    /// Company features the catalogue ships that Score V1 deliberately does not consume, and why.
    /// </summary>
    /// <remarks>
    /// Declared as data so the exclusions are reviewable and so a test can assert that the shipped
    /// catalogue and this list together account for every company feature. A feature that were
    /// neither scored nor listed here would be one nobody had decided about.
    /// </remarks>
    public static IReadOnlyDictionary<string, string> ExcludedFromV1 { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ResearchFeatureKeys.RevenueLatest.Value] =
                "A money level. On a cross-sectional scale it ranks the universe by company size.",

            [ResearchFeatureKeys.CurrentRatio.Value] =
                "No monotone direction. Below one is a liquidity problem and very high is idle "
                + "capital, so neither HigherPreferred nor LowerPreferred is true across the range. "
                + "A candidate for a bounded quality condition once there is evidence for the bounds.",

            [ResearchFeatureKeys.FinancialAttributeCount.Value] =
                "A statement about the record, not the subject. Informs eligibility and confidence.",

            [ResearchFeatureKeys.FinancialPeriodCount.Value] =
                "A statement about the record, not the subject. Informs eligibility and confidence.",

            [ResearchFeatureKeys.LatestFinancialAgeDays.Value] =
                "A statement about the record, not the subject. Informs freshness, not desirability.",

            [ResearchFeatureKeys.EvidenceFamilyCount.Value] =
                "A statement about the record. This build reads it as evidence confidence, which "
                + "travels beside the score and is never added to it.",
        };
}
