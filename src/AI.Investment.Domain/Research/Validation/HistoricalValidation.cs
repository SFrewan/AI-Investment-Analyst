using System.Globalization;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;

namespace AI.Investment.Domain.Research.Validation;

/// <summary>The five populations a historical validation result must be read against.</summary>
/// <remarks>
/// <para>
/// <strong>Outcome availability is the denominator nobody remembers to publish.</strong> INT-1C
/// established four populations; this stage adds a fifth, because a rank with no measurable
/// outcome is as invisible in a correlation as a subject that was never ranked. Reporting 282
/// ranked and then correlating 190 outcomes, without saying so, overstates the evidence by a
/// third.
/// </para>
/// </remarks>
/// <param name="SealedUniverseMembers">Everyone the manifest names.</param>
/// <param name="UniverseAtCutoff">Those whose membership covered this cutoff.</param>
/// <param name="RankingEligible">Those Score V1 could rank.</param>
/// <param name="OutcomeEligible">Those whose forward window could be measured safely.</param>
/// <param name="Evaluated">Those appearing in the statistics - ranked and measured.</param>
public sealed record ValidationDenominators(
    int SealedUniverseMembers,
    int UniverseAtCutoff,
    int RankingEligible,
    int OutcomeEligible,
    int Evaluated)
{
    public CoverageRatio OutcomeOfRanked =>
        CoverageRatio.Of(Evaluated, RankingEligible, "RankingEligible");

    public IReadOnlyList<string> Canonical() =>
    [
        $"sealed-universe-members={SealedUniverseMembers.ToString(CultureInfo.InvariantCulture)}",
        $"universe-at-cutoff={UniverseAtCutoff.ToString(CultureInfo.InvariantCulture)}",
        $"ranking-eligible={RankingEligible.ToString(CultureInfo.InvariantCulture)}",
        $"outcome-eligible={OutcomeEligible.ToString(CultureInfo.InvariantCulture)}",
        $"evaluated={Evaluated.ToString(CultureInfo.InvariantCulture)}",
    ];

    public override string ToString() =>
        $"{Evaluated} evaluated, {OutcomeOfRanked}, {RankingEligible}/{UniverseAtCutoff} ranked";
}

/// <summary>What happened at one ranking date under one horizon.</summary>
public sealed record ValidationPoint
{
    internal ValidationPoint(
        DateTime cutoffUtc,
        BacktestPartition partition,
        string horizon,
        ValidationDenominators denominators,
        IReadOnlyDictionary<OutcomeEligibility, int> outcomeRefusals,
        decimal? spearman,
        IReadOnlyList<QuantileBucket> buckets,
        decimal? topMinusBottomMedian,
        decimal? topMinusBottomMean)
    {
        CutoffUtc = cutoffUtc;
        Partition = partition;
        Horizon = horizon;
        Denominators = denominators;
        OutcomeRefusals = outcomeRefusals;
        Spearman = spearman;
        Buckets = buckets;
        TopMinusBottomMedian = topMinusBottomMedian;
        TopMinusBottomMean = topMinusBottomMean;
    }

    public DateTime CutoffUtc { get; }

    public BacktestPartition Partition { get; }

    public string Horizon { get; }

    public ValidationDenominators Denominators { get; }

    /// <summary>Every outcome refusal, by reason. Never collapsed into a single "excluded".</summary>
    public IReadOnlyDictionary<OutcomeEligibility, int> OutcomeRefusals { get; }

    /// <summary>Rank correlation between score and forward return, or null when undefined.</summary>
    public decimal? Spearman { get; }

    public IReadOnlyList<QuantileBucket> Buckets { get; }

    /// <summary>Highest bucket's median return minus the lowest bucket's. Not a strategy return.</summary>
    public decimal? TopMinusBottomMedian { get; }

    public decimal? TopMinusBottomMean { get; }

    /// <summary>
    /// Whether the bucket medians rise monotonically from lowest score to highest.
    /// </summary>
    /// <remarks>
    /// Reported rather than required. A monotone pattern is what a genuinely informative score
    /// would tend to produce, and its absence at one date is noise rather than evidence of
    /// anything - which is exactly why it is counted across dates instead of judged at one.
    /// </remarks>
    public bool MediansMonotonic => Buckets.Count >= 2
        && Buckets.Zip(Buckets.Skip(1)).All(pair => pair.Second.MedianReturn >= pair.First.MedianReturn);

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"cutoff={CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            $"partition={Partition}",
            $"horizon={Horizon}",
            $"spearman={(Spearman is null ? "undefined" : FeatureNumericPolicy.Canonical(Spearman.Value))}",
            $"top-minus-bottom-median={(TopMinusBottomMedian is null ? "undefined" : FeatureNumericPolicy.Canonical(TopMinusBottomMedian.Value))}",
            $"top-minus-bottom-mean={(TopMinusBottomMean is null ? "undefined" : FeatureNumericPolicy.Canonical(TopMinusBottomMean.Value))}",
            $"monotonic={MediansMonotonic}",
        };

        lines.AddRange(Denominators.Canonical());

        foreach (var refusal in OutcomeRefusals.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal))
        {
            lines.Add($"refusal={refusal.Key}:{refusal.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        lines.AddRange(Buckets.SelectMany(bucket => bucket.Canonical()).Select(line => $"bucket|{line}"));

        return lines;
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{CutoffUtc:yyyy-MM} {Horizon} {Partition}: n={Denominators.Evaluated} "
            + $"rho={(Spearman is null ? "n/a" : Spearman.Value.ToString("0.###", CultureInfo.InvariantCulture))} "
            + $"spread={(TopMinusBottomMedian is null ? "n/a" : TopMinusBottomMedian.Value.ToString("P2", CultureInfo.InvariantCulture))}");
}

/// <summary>Aggregate behaviour of one partition under one horizon.</summary>
/// <remarks>
/// <strong>Every figure here is a summary of dates, not of subjects.</strong> Forward windows at
/// consecutive monthly cutoffs overlap heavily - a 60-session window spans roughly three monthly
/// rankings - so the dates are not independent observations and nothing here treats them as such.
/// The counts of dates with a positive sign are reported precisely because they make the
/// dependence visible instead of hiding it inside a significance test.
/// </remarks>
public sealed record PartitionSummary(
    BacktestPartition Partition,
    string Horizon,
    int Dates,
    int DatesWithDefinedCorrelation,
    int DatesWithPositiveCorrelation,
    int DatesWithPositiveSpread,
    int DatesMonotonic,
    decimal? MedianSpearman,
    decimal? MedianTopMinusBottom,
    int TotalEvaluated,
    int TotalRankingEligible)
{
    /// <summary>The share of dates whose rank correlation was positive, where one was defined.</summary>
    public decimal? PositiveCorrelationShare => DatesWithDefinedCorrelation == 0
        ? null
        : CrossSectionalEvaluation.Round((decimal)DatesWithPositiveCorrelation / DatesWithDefinedCorrelation);

    public decimal? PositiveSpreadShare => Dates == 0
        ? null
        : CrossSectionalEvaluation.Round((decimal)DatesWithPositiveSpread / Dates);

    public CoverageRatio OutcomeCoverage =>
        CoverageRatio.Of(TotalEvaluated, TotalRankingEligible, "RankingEligible");

    public IReadOnlyList<string> Canonical() =>
    [
        $"partition={Partition}",
        $"horizon={Horizon}",
        $"dates={Dates.ToString(CultureInfo.InvariantCulture)}",
        $"defined-correlations={DatesWithDefinedCorrelation.ToString(CultureInfo.InvariantCulture)}",
        $"positive-correlations={DatesWithPositiveCorrelation.ToString(CultureInfo.InvariantCulture)}",
        $"positive-spreads={DatesWithPositiveSpread.ToString(CultureInfo.InvariantCulture)}",
        $"monotonic-dates={DatesMonotonic.ToString(CultureInfo.InvariantCulture)}",
        $"median-spearman={(MedianSpearman is null ? "undefined" : FeatureNumericPolicy.Canonical(MedianSpearman.Value))}",
        $"median-spread={(MedianTopMinusBottom is null ? "undefined" : FeatureNumericPolicy.Canonical(MedianTopMinusBottom.Value))}",
        $"evaluated={TotalEvaluated.ToString(CultureInfo.InvariantCulture)}",
        $"ranking-eligible={TotalRankingEligible.ToString(CultureInfo.InvariantCulture)}",
    ];

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Partition} {Horizon}: {Dates} dates, "
            + $"median rho {(MedianSpearman is null ? "n/a" : MedianSpearman.Value.ToString("0.####", CultureInfo.InvariantCulture))}, "
            + $"{DatesWithPositiveCorrelation}/{DatesWithDefinedCorrelation} positive, "
            + $"median spread {(MedianTopMinusBottom is null ? "n/a" : MedianTopMinusBottom.Value.ToString("P2", CultureInfo.InvariantCulture))}");
}

/// <summary>
/// Whether outcome availability is related to the ranking it is meant to evaluate.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the finding most likely to invalidate everything else, so it is measured
/// rather than assumed away.</strong> A subject with no price series, or one whose window
/// straddles an unrecorded split, is a particular kind of company - small, illiquid, recently
/// reverse-split, often distressed. If those subjects concentrate in one end of the score
/// distribution then the correlation is computed on a population the score itself helped select,
/// and the number means something other than what it appears to.
/// </para>
/// </remarks>
public sealed record OutcomeCoverageBiasAssessment(
    decimal CoverageRateOverall,
    IReadOnlyList<decimal> CoverageRateByScoreQuintile,
    decimal MaxQuintileCoverageGap,
    bool CoverageVariesAcrossQuintiles,
    decimal MinDateCoverageRate,
    decimal MaxDateCoverageRate,
    string Statement)
{
    /// <summary>
    /// The gap beyond which coverage is reported as varying materially across the score
    /// distribution.
    /// </summary>
    /// <remarks>
    /// Ten percentage points, fixed in advance. It is a reporting threshold rather than a
    /// hypothesis test: what it decides is whether the report says "coverage is broadly even" or
    /// "coverage is uneven and here is where", and both statements are made from the same measured
    /// figures either way.
    /// </remarks>
    public const decimal MaterialGap = 0.10m;

    public IReadOnlyList<string> Canonical() =>
    [
        $"coverage-overall={FeatureNumericPolicy.Canonical(CoverageRateOverall)}",
        .. CoverageRateByScoreQuintile.Select((rate, index) =>
            $"coverage-q{(index + 1).ToString(CultureInfo.InvariantCulture)}={FeatureNumericPolicy.Canonical(rate)}"),
        $"max-quintile-gap={FeatureNumericPolicy.Canonical(MaxQuintileCoverageGap)}",
        $"varies={CoverageVariesAcrossQuintiles}",
        $"min-date-coverage={FeatureNumericPolicy.Canonical(MinDateCoverageRate)}",
        $"max-date-coverage={FeatureNumericPolicy.Canonical(MaxDateCoverageRate)}",
    ];

    public override string ToString() => Statement;
}

/// <summary>
/// A whole historical validation: the question, the schedule, the outcomes and what they showed.
/// </summary>
/// <remarks>
/// The digest binds every semantic input and output and nothing incidental - no run id, no
/// execution instant, no machine, no database name, no enumeration order.
/// </remarks>
public sealed record HistoricalValidationResult
{
    internal HistoricalValidationResult(
        string scoreDefinitionDigest,
        string scheduleDigest,
        IReadOnlyList<string> labelDigests,
        IReadOnlyList<ValidationPoint> points,
        IReadOnlyList<PartitionSummary> summaries,
        OutcomeCoverageBiasAssessment bias)
    {
        ScoreDefinitionDigest = scoreDefinitionDigest;
        ScheduleDigest = scheduleDigest;
        LabelDigests = labelDigests;
        Points = points;
        Summaries = summaries;
        Bias = bias;
    }

    public string ScoreDefinitionDigest { get; }

    public string ScheduleDigest { get; }

    public IReadOnlyList<string> LabelDigests { get; }

    /// <summary>One entry per ranking date and horizon, in chronological then horizon order.</summary>
    public IReadOnlyList<ValidationPoint> Points { get; }

    public IReadOnlyList<PartitionSummary> Summaries { get; }

    public OutcomeCoverageBiasAssessment Bias { get; }

    public PartitionSummary? Summary(BacktestPartition partition, string horizon) => Summaries
        .FirstOrDefault(summary => summary.Partition == partition
            && string.Equals(summary.Horizon, horizon, StringComparison.Ordinal));

    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"score-definition={ScoreDefinitionDigest}",
            $"schedule={ScheduleDigest}",
        };

        lines.AddRange(LabelDigests.Select(digest => $"label={digest}"));

        // Ordered by cutoff then horizon, never by enumeration: the chronology is reconstructed
        // from the timestamps, so the order rows arrived in cannot reach the digest.
        foreach (var point in Points
            .OrderBy(point => point.CutoffUtc)
            .ThenBy(point => point.Horizon, StringComparer.Ordinal))
        {
            lines.AddRange(point.Canonical().Select(line => $"point|{line}"));
        }

        foreach (var summary in Summaries
            .OrderBy(summary => summary.Partition)
            .ThenBy(summary => summary.Horizon, StringComparer.Ordinal))
        {
            lines.AddRange(summary.Canonical().Select(line => $"summary|{line}"));
        }

        lines.AddRange(Bias.Canonical().Select(line => $"bias|{line}"));

        return lines;
    }

    /// <summary>The semantic identity of the whole historical validation.</summary>
    public string Digest() => ResearchDigest.Of("int1d-historical-validation@1", Canonical());

    public bool ReproducedBy(HistoricalValidationResult other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return string.Equals(Digest(), other.Digest(), StringComparison.Ordinal);
    }

    public override string ToString() =>
        $"{Points.Count} points over {Summaries.Count} partition-horizons";
}
