using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// The rules every fundamental feature obeys about periods, units and currency.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Currency is established, not assumed.</strong> <c>SecEdgarCompanyFactsNormalizer</c>
/// reads only the <c>USD</c> unit series for every money line item and only the <c>shares</c>
/// series for share counts - a figure reported in another currency is never stored under these
/// attributes at all. So a <c>sec-edgar</c> money figure is USD by the ingestion contract rather
/// than by anybody's assumption, and this class refuses any other source rather than extending the
/// inference to it.
/// </para>
/// <para>
/// <strong>Annual and quarterly are never mixed.</strong> They are separate attributes by design,
/// and a quarter's revenue against a year's is wrong by about a factor of four while looking
/// entirely plausible. Every lookup here is an exact attribute match.
/// </para>
/// </remarks>
internal static class FundamentalRules
{
    /// <summary>
    /// The widest gap that still counts as one year apart, in days.
    /// </summary>
    /// <remarks>
    /// Fiscal years end on a weekday for many filers, so consecutive annual periods sit anywhere
    /// from 358 to 371 days apart; a 52/53-week retailer stretches that further. The band is
    /// deliberately narrow enough to exclude a two-year gap - which is the error that would make a
    /// year-on-year change silently a two-year change.
    /// </remarks>
    internal const int MinimumYearGapDays = 340;

    internal const int MaximumYearGapDays = 400;

    /// <summary>Whether a money figure from this source is known to be in US dollars.</summary>
    internal static bool IsUsdMoney(ResearchDatum datum) =>
        string.Equals(datum.SourceId, ResearchSources.SecEdgar, StringComparison.Ordinal);

    /// <summary>The latest admitted observation of one exact annual attribute, or null.</summary>
    internal static ResearchDatum? LatestAnnual(
        ResearchInputSnapshot snapshot,
        string subjectKey,
        string attribute)
    {
        var series = FinancialPeriodCountFeature.Annual(snapshot, subjectKey, attribute);

        return series.Count == 0 ? null : series[^1];
    }
}

/// <summary>
/// The subject's most recent annual revenue that was knowable at the cutoff.
/// </summary>
/// <remarks>
/// A level, not a judgement. The number says what the filer reported for its latest completed year
/// as at the cutoff; it says nothing about whether that is a lot, and this stage does not ask.
/// </remarks>
public sealed class LatestRevenueFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.RevenueLatest,
        CalculationVersion.Create(1, 0),
        "The subject's annual financials.revenue for the latest reporting period whose value was "
        + "published at or before the cutoff. USD by the sec-edgar ingestion contract, which reads "
        + "only the USD unit series.",
        [new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 1)],
        FeatureSubjectScope.Company,
        UnitOfMeasure.Money,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.NoSemanticOrdering,
        "none - a reported level, not a ratio");

    public LatestRevenueFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var latest = FundamentalRules.LatestAnnual(snapshot, subjectKey, FinancialFigures.Revenue)!;

        if (!FundamentalRules.IsUsdMoney(latest))
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.UnitOrCurrencyMismatch,
                $"'{latest.SemanticIdentity}' comes from '{latest.SourceId}', whose currency the "
                + "ingestion contract does not pin to USD. A money figure of unknown currency cannot "
                + "be stated as money.",
                [latest.SemanticIdentity]);
        }

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Money(latest.Value, Currency.Usd),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Annual revenue for the period ending {latest.PeriodUtc:yyyy-MM-dd}, published "
                + $"{latest.PublishedAtUtc:yyyy-MM-dd}."),
            [latest]);
    }
}

/// <summary>
/// The change in annual revenue between the two latest comparable periods knowable at the cutoff.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Five things must hold, and each has its own refusal.</strong> Both figures must be
/// annual and from the same subject and attribute, which the exact-attribute lookup guarantees;
/// both must have been publicly knowable at the cutoff, which the selector guarantees; the two
/// periods must be about a year apart, or the "year-on-year" in the name is a lie; the denominator
/// must not be zero; and the denominator must not be negative, because the sign of a proportional
/// change is meaningless when the base is below zero.
/// </para>
/// <para>
/// <strong>A restatement cannot leak backwards.</strong> The selector has already chosen, for each
/// period, the revision that a reader standing at the cutoff would have seen. A figure restated
/// afterwards is not a correction to that reader; it is information from the future, and it is
/// excluded before this feature ever sees the series.
/// </para>
/// <para>
/// <strong>This is not a statement that growth is good.</strong> The ordinality is
/// <see cref="FeatureOrdinality.NoSemanticOrdering"/>: the number is arithmetic, and desirability
/// belongs to a layer that does not exist yet.
/// </para>
/// </remarks>
public sealed class RevenueGrowthYearOverYearFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.RevenueGrowthYoY,
        CalculationVersion.Create(1, 0),
        "(latest annual revenue - prior annual revenue) / prior annual revenue, where both were "
        + $"knowable at the cutoff and their period ends are {FundamentalRules.MinimumYearGapDays} to "
        + $"{FundamentalRules.MaximumYearGapDays} days apart. A dimensionless ratio, where 0.184 means 18.4%.",
        [new FeatureInputRequirement(ResearchSources.SecEdgar, FinancialFigures.Revenue, 2)],
        FeatureSubjectScope.Company,
        UnitOfMeasure.Ratio,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.NoSemanticOrdering,
        "prior annual revenue; refused when it is zero or negative",
        temporalWindowDays: FundamentalRules.MaximumYearGapDays);

    public RevenueGrowthYearOverYearFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var series = FinancialPeriodCountFeature.Annual(snapshot, subjectKey, FinancialFigures.Revenue);

        var distinctPeriods = series
            .GroupBy(datum => datum.PeriodUtc)
            .OrderBy(group => group.Key)
            .Select(group => group.Last())
            .ToList();

        if (distinctPeriods.Count < 2)
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.InsufficientHistory,
                $"Only {distinctPeriods.Count} distinct annual revenue period was knowable at "
                + $"{snapshot.Cutoff}; a year-on-year change needs two.",
                series.Select(datum => datum.SemanticIdentity));
        }

        var latest = distinctPeriods[^1];

        // The most recent earlier period that is about a year back. Searching rather than taking
        // the immediately preceding one: a gap in the filings must refuse, not silently become a
        // two-year change.
        var prior = distinctPeriods
            .Take(distinctPeriods.Count - 1)
            .LastOrDefault(datum => IsOneYearApart(datum.PeriodUtc, latest.PeriodUtc));

        if (prior is null)
        {
            var nearest = distinctPeriods[^2];
            var gap = (latest.PeriodUtc - nearest.PeriodUtc).TotalDays;

            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.PeriodIncompatible,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The nearest earlier knowable annual period ends {nearest.PeriodUtc:yyyy-MM-dd}, "
                    + $"{gap:N0} days before {latest.PeriodUtc:yyyy-MM-dd}. That is outside "
                    + $"{FundamentalRules.MinimumYearGapDays}-{FundamentalRules.MaximumYearGapDays} days, "
                    + $"so the two are not one year apart and their ratio is not a year-on-year change."),
                [latest.SemanticIdentity, nearest.SemanticIdentity]);
        }

        if (prior.Value <= 0m)
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.UndefinedResult,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Prior annual revenue for {prior.PeriodUtc:yyyy-MM-dd} is "
                    + $"{FeatureNumericPolicy.Canonical(prior.Value)}. A proportional change against a "
                    + $"base of zero does not exist, and against a negative base its sign means nothing."),
                [latest.SemanticIdentity, prior.SemanticIdentity]);
        }

        if (!FundamentalRules.IsUsdMoney(latest) || !FundamentalRules.IsUsdMoney(prior))
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.UnitOrCurrencyMismatch,
                $"'{latest.SourceId}' and '{prior.SourceId}' are not both sources whose currency the "
                + "ingestion contract pins. A change computed across two currencies is a change in "
                + "the exchange rate as much as in the business.",
                [latest.SemanticIdentity, prior.SemanticIdentity]);
        }

        if (!FeatureNumericPolicy.TrySubtract(latest.Value, prior.Value, out var change)
            || !FeatureNumericPolicy.TryDivide(change, prior.Value, out var growth))
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.UndefinedResult,
                "The change does not fit in the platform's decimal arithmetic. Reported rather than "
                + "silently truncated: a figure that overflowed is not a measurement.",
                [latest.SemanticIdentity, prior.SemanticIdentity]);
        }

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Ratio(growth),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Revenue for the year ending {latest.PeriodUtc:yyyy-MM-dd} against the year ending "
                + $"{prior.PeriodUtc:yyyy-MM-dd}; both knowable by {snapshot.Cutoff}."),
            [prior, latest]);
    }

    private static bool IsOneYearApart(DateTime earlier, DateTime later)
    {
        var gap = (later - earlier).TotalDays;

        return gap is >= FundamentalRules.MinimumYearGapDays and <= FundamentalRules.MaximumYearGapDays;
    }
}

/// <summary>
/// A ratio of two annual line items reported for the same period.
/// </summary>
/// <remarks>
/// <para>
/// One class for both ratios in the catalogue, because what distinguishes a net margin from a
/// current ratio is which two attributes it reads and what it is called - exactly the shape the
/// analytics framework's own <c>RatioMetricCalculator</c> takes, and for the same reason.
/// </para>
/// <para>
/// <strong>The same period, or nothing.</strong> Net income for 2023 over revenue for 2022 is a
/// number, and it is not a margin. The periods must match exactly; a subject reporting the two on
/// different fiscal calendars is refused rather than approximated.
/// </para>
/// </remarks>
public sealed class AnnualRatioFeature : ResearchFeature
{
    private readonly string _numerator;
    private readonly string _denominator;

    private AnnualRatioFeature(FeatureDefinition definition, string numerator, string denominator)
        : base(definition)
    {
        _numerator = numerator;
        _denominator = denominator;
    }

    /// <summary>Net income over revenue, for the latest year both were knowable for.</summary>
    public static AnnualRatioFeature NetMargin { get; } = Create(
        ResearchFeatureKeys.NetMargin,
        FinancialFigures.NetIncome,
        FinancialFigures.Revenue,
        "Annual financials.net-income divided by annual financials.revenue for the latest reporting "
        + "period both were knowable for at the cutoff. A dimensionless ratio.");

    /// <summary>Current assets over current liabilities, for the latest year both were knowable for.</summary>
    public static AnnualRatioFeature CurrentRatio { get; } = Create(
        ResearchFeatureKeys.CurrentRatio,
        FinancialFigures.CurrentAssets,
        FinancialFigures.CurrentLiabilities,
        "Annual financials.current-assets divided by annual financials.current-liabilities for the "
        + "latest reporting period both were knowable for at the cutoff. A dimensionless ratio.");

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var numerators = FinancialPeriodCountFeature.Annual(snapshot, subjectKey, _numerator);
        var denominators = FinancialPeriodCountFeature.Annual(snapshot, subjectKey, _denominator);

        var shared = numerators
            .Select(datum => datum.PeriodUtc)
            .Intersect(denominators.Select(datum => datum.PeriodUtc))
            .ToList();

        if (shared.Count == 0)
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.PeriodIncompatible,
                $"'{_numerator}' and '{_denominator}' share no reporting period that was knowable at "
                + $"{snapshot.Cutoff}. A ratio of two different years is not this ratio.",
                numerators.Concat(denominators).Select(datum => datum.SemanticIdentity));
        }

        var period = shared.Max();

        var top = numerators.Last(datum => datum.PeriodUtc == period);
        var bottom = denominators.Last(datum => datum.PeriodUtc == period);

        if (!FundamentalRules.IsUsdMoney(top) || !FundamentalRules.IsUsdMoney(bottom))
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.UnitOrCurrencyMismatch,
                $"'{top.SourceId}' and '{bottom.SourceId}' are not both sources whose currency the "
                + "ingestion contract pins to USD, so the quotient's units are unknown.",
                [top.SemanticIdentity, bottom.SemanticIdentity]);
        }

        if (!FeatureNumericPolicy.TryDivide(top.Value, bottom.Value, out var ratio))
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.UndefinedResult,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"'{_denominator}' for {period:yyyy-MM-dd} is "
                    + $"{FeatureNumericPolicy.Canonical(bottom.Value)}. There is no quotient, and an "
                    + $"infinity here would sort and average like a number."),
                [top.SemanticIdentity, bottom.SemanticIdentity]);
        }

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Ratio(ratio),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{_numerator} over {_denominator} for the year ending {period:yyyy-MM-dd}; both "
                + $"knowable by {snapshot.Cutoff}."),
            [top, bottom]);
    }

    private static AnnualRatioFeature Create(
        MetricId key,
        string numerator,
        string denominator,
        string description)
    {
        var definition = FeatureDefinition.Create(
            key,
            CalculationVersion.Create(1, 0),
            description,
            [
                new FeatureInputRequirement(ResearchSources.SecEdgar, numerator, 1),
                new FeatureInputRequirement(ResearchSources.SecEdgar, denominator, 1),
            ],
            FeatureSubjectScope.Company,
            UnitOfMeasure.Ratio,
            MissingDataPolicy.RefuseAndReport,
            RevisionPolicy.LatestKnowableAtCutoff,
            CorporateActionsDependency.None,
            FeatureOrdinality.NoSemanticOrdering,
            $"{denominator} for the same reporting period; refused when it is zero");

        return new AnnualRatioFeature(definition, numerator, denominator);
    }
}
