using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// The sources and attribute families this build's features read, in one place.
/// </summary>
/// <remarks>
/// Spelled once so a feature and the admissibility ruling that governs it cannot drift apart. The
/// attribute names are <see cref="FinancialFigures"/>' - the same constants the EDGAR normaliser
/// writes and the analytics calculators read - rather than a parallel research vocabulary.
/// </remarks>
public static class ResearchSources
{
    public const string SecEdgar = "sec-edgar";

    public const string EodhdEod = "eodhd-eod";

    /// <summary>Every annual financial line item. Quarterly figures are a separate prefix.</summary>
    public const string FinancialsPrefix = FinancialFigures.Prefix;

    /// <summary>Quarterly line items. Never comparable with an annual figure of the same name.</summary>
    public const string QuarterlyPrefix = FinancialFigures.QuarterlyPrefix;

    /// <summary>
    /// The current-state company profile. Measured historically inadmissible and never read by a
    /// feature; named here so the refusal can be asserted against a constant.
    /// </summary>
    public const string CompanyProfilePrefix = "company.";

    public const string SecurityClose = "security.close";
}

/// <summary>
/// The feature keys this build ships, gathered so the catalogue reads at a glance.
/// </summary>
public static class ResearchFeatureKeys
{
    // ---- evidence quality: facts about the record, not about the company --------------------

    public static MetricId FinancialAttributeCount { get; } =
        MetricId.Create("research.evidence.financial-attribute-count");

    public static MetricId FinancialPeriodCount { get; } =
        MetricId.Create("research.evidence.financial-period-count");

    public static MetricId LatestFinancialAgeDays { get; } =
        MetricId.Create("research.evidence.latest-financial-age-days");

    public static MetricId EvidenceFamilyCount { get; } =
        MetricId.Create("research.evidence.family-count");

    // ---- fundamentals: reported figures, in the units the filer reported them ----------------

    public static MetricId RevenueLatest { get; } = MetricId.Create("research.financial.revenue-latest");

    public static MetricId RevenueGrowthYoY { get; } = MetricId.Create("research.financial.revenue-growth-yoy");

    public static MetricId NetMargin { get; } = MetricId.Create("research.financial.net-margin");

    public static MetricId CurrentRatio { get; } = MetricId.Create("research.financial.current-ratio");

    // ---- market: descriptive, and free of split sensitivity ----------------------------------

    public static MetricId SessionsObserved { get; } = MetricId.Create("research.market.sessions-observed");

    public static MetricId LatestCloseAgeDays { get; } = MetricId.Create("research.market.latest-close-age-days");

    /// <summary>The refusal probe. Declared so the refusal path is exercised, never computed.</summary>
    public static MetricId PriceChangeOneYear { get; } = MetricId.Create("research.market.price-change-1y");
}

/// <summary>
/// How many distinct annual financial line items a subject has admitted evidence for.
/// </summary>
/// <remarks>
/// <para>
/// A property of the record rather than of the company: it says how much of the statement this
/// platform can see as at the cutoff, which is what decides whether any fundamental feature can be
/// computed at all. Splits do not touch it, so the dependency is <see cref="CorporateActionsDependency.None"/>.
/// </para>
/// <para>
/// <strong>Quarterly attributes are excluded deliberately.</strong> <c>financials.quarterly.revenue</c>
/// and <c>financials.revenue</c> are different figures, and counting both would report twice the
/// statement coverage a subject actually has.
/// </para>
/// </remarks>
public sealed class FinancialAttributeCountFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.FinancialAttributeCount,
        CalculationVersion.Create(1, 0),
        "How many distinct annual financials.* attributes the subject has at least one admitted "
        + "observation of at the cutoff. Quarterly attributes are excluded: they are different figures.",
        [new FeatureInputRequirement(ResearchSources.SecEdgar, ResearchSources.FinancialsPrefix, 1)],
        FeatureSubjectScope.Company,
        UnitOfMeasure.Count,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.HigherMeansMoreEvidence,
        "none - a count of attributes, not a ratio");

    public FinancialAttributeCountFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var annual = AnnualFinancials(snapshot, subjectKey);

        if (annual.Count == 0)
        {
            // Eligible on the financials. prefix, which quarterly attributes also satisfy, but with
            // no annual figure behind it. Reported as missing rather than as a count of zero: a
            // subject that files only quarterly has no annual statement coverage, not none of it.
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.MissingRequiredInput,
                "Admitted financial evidence exists but all of it is quarterly. An annual attribute "
                + "count over quarterly figures would be a count of a different statement.");
        }

        var distinct = annual
            .Select(datum => datum.Attribute)
            .Distinct(StringComparer.Ordinal)
            .Count();

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Count(distinct),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{distinct} distinct annual financial attributes admitted at {snapshot.Cutoff}."),
            annual);
    }

    /// <summary>
    /// Annual financial data only: the prefix matches, the quarterly prefix does not.
    /// </summary>
    internal static List<ResearchDatum> AnnualFinancials(ResearchInputSnapshot snapshot, string subjectKey) =>
        snapshot.For(subjectKey)
            .Where(datum => string.Equals(datum.SourceId, ResearchSources.SecEdgar, StringComparison.Ordinal)
                && datum.Attribute.StartsWith(ResearchSources.FinancialsPrefix, StringComparison.Ordinal)
                && !datum.Attribute.StartsWith(ResearchSources.QuarterlyPrefix, StringComparison.Ordinal))
            .ToList();
}

/// <summary>
/// How many distinct annual reporting periods of revenue the subject has admitted evidence for.
/// </summary>
/// <remarks>
/// The length of the usable history, which is what decides whether a period-over-period feature can
/// run. Revenue is the anchor because it is the line item the platform holds for the most subjects.
/// </remarks>
public sealed class FinancialPeriodCountFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.FinancialPeriodCount,
        CalculationVersion.Create(1, 0),
        "How many distinct annual reporting periods of financials.revenue the subject has admitted "
        + "evidence for at the cutoff.",
        [new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1)],
        FeatureSubjectScope.Company,
        UnitOfMeasure.Count,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.HigherMeansMoreEvidence,
        "none - a count of periods, not a ratio");

    public FinancialPeriodCountFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var revenue = Annual(snapshot, subjectKey, FinancialFigures.Revenue);
        var periods = revenue.Select(datum => datum.PeriodUtc).Distinct().Count();

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Count(periods),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{periods} distinct annual revenue periods admitted at {snapshot.Cutoff}."),
            revenue);
    }

    /// <summary>
    /// Every admitted observation of one exact annual attribute, oldest period first.
    /// </summary>
    /// <remarks>
    /// Exact match rather than prefix, so <c>financials.revenue</c> never picks up
    /// <c>financials.quarterly.revenue</c>: a quarter's revenue beside a year's is wrong by a
    /// factor of about four and looks entirely plausible.
    /// </remarks>
    internal static List<ResearchDatum> Annual(
        ResearchInputSnapshot snapshot,
        string subjectKey,
        string attribute) =>
        snapshot.For(subjectKey, attribute)
            .Where(datum => string.Equals(datum.SourceId, ResearchSources.SecEdgar, StringComparison.Ordinal))
            .OrderBy(datum => datum.PeriodUtc)
            .ThenBy(datum => datum.SemanticIdentity, StringComparer.Ordinal)
            .ToList();
}

/// <summary>
/// How many whole days before the cutoff the subject's most recent financial evidence was published.
/// </summary>
/// <remarks>
/// <para>
/// Measured from <em>publication</em>, not from the period described and not from retrieval. The
/// question is how stale the platform's picture of a company was to a reader standing at the
/// cutoff, and a filing that describes an old quarter but was published yesterday is fresh
/// information about an old period.
/// </para>
/// <para>
/// A larger value means staler evidence. That is a statement about the record - it is not a claim
/// that a company with stale filings is a worse investment, which is not a claim this stage makes.
/// </para>
/// </remarks>
public sealed class LatestFinancialAgeFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.LatestFinancialAgeDays,
        CalculationVersion.Create(1, 0),
        "Whole days between the publication of the subject's most recently published admitted "
        + "financials.* observation and the knowledge cutoff. Measured on publication, never on the "
        + "period described and never on retrieval.",
        [new FeatureInputRequirement(ResearchSources.SecEdgar, ResearchSources.FinancialsPrefix, 1)],
        FeatureSubjectScope.Company,
        UnitOfMeasure.Days,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.HigherMeansStalerEvidence,
        "none - an elapsed duration, not a ratio");

    public LatestFinancialAgeFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var financials = snapshot.For(subjectKey)
            .Where(datum => string.Equals(datum.SourceId, ResearchSources.SecEdgar, StringComparison.Ordinal)
                && datum.Attribute.StartsWith(ResearchSources.FinancialsPrefix, StringComparison.Ordinal))
            .ToList();

        var latest = financials.Max(datum => datum.PublishedAtUtc);
        var age = FeatureNumericPolicy.WholeDaysBetween(latest, snapshot.Cutoff.AsOfUtc);

        // The newest evidence is the whole answer, so it is the whole evidence chain. Naming every
        // financial observation would make the chain a list of things the number did not depend on.
        var newest = financials.Where(datum => datum.PublishedAtUtc == latest).ToList();

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Days(age),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Most recent admitted financial evidence published {latest:O}, {age} whole days "
                + $"before the cutoff."),
            newest);
    }
}

/// <summary>
/// How many distinct evidence families stand behind a subject at the cutoff.
/// </summary>
/// <remarks>
/// A family is a source and an attribute's leading segment - <c>sec-edgar|financials</c>,
/// <c>eodhd-eod|security</c>. Counting families rather than rows answers a different question from
/// the attribute count: whether the platform's picture of a subject rests on one source or several,
/// which is what a later confidence or corroboration rule would need.
/// </remarks>
public sealed class EvidenceFamilyCountFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.EvidenceFamilyCount,
        CalculationVersion.Create(1, 0),
        "How many distinct source and attribute-family pairs the subject has admitted evidence "
        + "from at the cutoff. A family is the source plus the attribute's leading dotted segment.",
        [new FeatureInputRequirement(ResearchSources.SecEdgar, ResearchSources.FinancialsPrefix, 1)],
        FeatureSubjectScope.Company,
        UnitOfMeasure.Count,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.HigherMeansMoreEvidence,
        "none - a count of families, not a ratio");

    public EvidenceFamilyCountFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var data = snapshot.For(subjectKey);

        var families = data
            .Select(datum => $"{datum.SourceId}|{Family(datum.Attribute)}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(family => family, StringComparer.Ordinal)
            .ToList();

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Count(families.Count),
            $"Admitted evidence from {families.Count} families: {string.Join(", ", families)}.",
            data);
    }

    private static string Family(string attribute)
    {
        var separator = attribute.IndexOf('.', StringComparison.Ordinal);

        return separator < 0 ? attribute : attribute[..separator];
    }
}
