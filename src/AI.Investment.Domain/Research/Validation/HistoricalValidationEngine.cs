using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Ranking;

namespace AI.Investment.Domain.Research.Validation;

/// <summary>
/// A sealed ranking at one cutoff, paired with the outcomes measured after it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The two halves arrive already separated, and that is the leakage barrier.</strong> The
/// ranking is a completed <see cref="ResearchRanking"/> - a value, already digested - and the
/// outcomes are a separate list keyed by security. Neither type can reach the other while it is
/// being built: the ranking engine takes a feature run and nothing else, and the labeller takes
/// prices and nothing else. There is no object either could read that carries a future return.
/// </para>
/// <para>
/// This type is where they meet, after both are sealed, and it can only be constructed from two
/// finished things.
/// </para>
/// </remarks>
/// <param name="Ranking">The sealed ranking. Formed from evidence knowable at the cutoff.</param>
/// <param name="Outcomes">Forward labels by security symbol. Formed from prices published after it.</param>
/// <param name="SecurityBySubject">
/// Which security symbol carries each ranked company's price series. A company with no resolvable
/// symbol has no outcome, which is a refusal rather than an omission.
/// </param>
public sealed record SealedRankingWithOutcomes(
    ResearchRanking Ranking,
    IReadOnlyDictionary<string, OutcomeLabelResult> Outcomes,
    IReadOnlyDictionary<string, string> SecurityBySubject);

/// <summary>
/// Relates sealed historical rankings to the outcomes that followed them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It answers one question and refuses the neighbouring ones.</strong> Did higher-ranked
/// subjects subsequently show different forward price outcomes than lower-ranked ones? Not
/// whether that is profitable, not what it would have returned, not how much to allocate - no
/// capital is simulated anywhere in this type and no cost, slippage or position size exists in it.
/// </para>
/// <para>
/// <strong>Nothing here can change the score.</strong> The engine consumes finished rankings. It
/// has no access to a feature, a weight or a definition, so there is no path by which a poor
/// result could be improved except by changing Score V1 somewhere else and re-running the whole
/// thing under a new version.
/// </para>
/// <para>
/// No clock, no store, no provider, no model. Pure over its arguments.
/// </para>
/// </remarks>
public sealed class HistoricalValidationEngine
{
    /// <summary>How many score buckets the cross-section is cut into.</summary>
    public const int Buckets = 5;

    /// <summary>
    /// The smallest evaluated population a date is summarised from.
    /// </summary>
    /// <remarks>
    /// Twenty-five, fixed in advance. Quintiles of fewer than twenty-five subjects average five
    /// observations each, and a median of five forward returns is a number with more noise in it
    /// than signal. Dates below the floor are still counted and reported - they are part of the
    /// coverage story - but they contribute no correlation or spread.
    /// </remarks>
    public const int MinimumEvaluatedForStatistics = 25;

    public HistoricalValidationEngine(BacktestSchedule schedule, IReadOnlyList<OutcomeLabelDefinition> labels)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(labels);

        if (labels.Count == 0)
        {
            throw new DomainValidationException(
                nameof(labels), "A validation with no outcome label measures nothing.");
        }

        Schedule = schedule;
        Labels = labels;
    }

    public BacktestSchedule Schedule { get; }

    public IReadOnlyList<OutcomeLabelDefinition> Labels { get; }

    /// <summary>
    /// Evaluates every scheduled ranking date against every pre-registered horizon.
    /// </summary>
    /// <param name="byCutoff">
    /// One sealed ranking and its outcomes per scheduled cutoff and label. Keyed by cutoff then by
    /// the label's horizon, so a caller cannot accidentally pair a 20-session outcome with a
    /// 60-session question.
    /// </param>
    public HistoricalValidationResult Evaluate(
        IReadOnlyDictionary<(DateTime Cutoff, string Horizon), SealedRankingWithOutcomes> byCutoff)
    {
        ArgumentNullException.ThrowIfNull(byCutoff);

        var points = new List<ValidationPoint>();
        var evaluatedByQuintile = new int[Buckets];
        var rankedByQuintile = new int[Buckets];
        var dateCoverage = new List<decimal>();
        var definitions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var scheduled in Schedule.Rankings.OrderBy(entry => entry.CutoffUtc))
        {
            foreach (var label in Labels.OrderBy(label => label.Horizon.Canonical(), StringComparer.Ordinal))
            {
                var horizon = label.Horizon.Canonical();

                if (!byCutoff.TryGetValue((scheduled.CutoffUtc, horizon), out var sealedRanking))
                {
                    throw new DomainRuleViolationException(
                        "HistoricalValidationEngine.MissingScheduledDate",
                        $"The schedule names {scheduled.CutoffUtc:yyyy-MM-dd} at {horizon} and no "
                        + "ranking was supplied for it. Silently skipping a pre-registered date is "
                        + "how a schedule stops being pre-registered.");
                }

                definitions.Add(sealedRanking.Ranking.DefinitionDigest);

                points.Add(Evaluate(
                    scheduled, horizon, sealedRanking, evaluatedByQuintile, rankedByQuintile, dateCoverage));
            }
        }

        // The freeze check, enforced rather than promised. One score definition across every date
        // and horizon, or the run is not a validation of one thing: a definition that moved
        // part-way through would let a later date be scored under a rule the earlier ones were
        // not, and the aggregate would compare two different questions.
        if (definitions.Count != 1)
        {
            throw new DomainRuleViolationException(
                "HistoricalValidationEngine.ScoreDefinitionNotFrozen",
                $"{definitions.Count} distinct score definitions appear across the schedule: "
                + $"{string.Join(", ", definitions.OrderBy(digest => digest, StringComparer.Ordinal))}. "
                + "A historical validation evaluates one frozen definition; changing it creates a "
                + "new score version and a new validation lifecycle.");
        }

        var summaries = points
            .GroupBy(point => (point.Partition, point.Horizon))
            .Select(group => Summarise(group.Key.Partition, group.Key.Horizon, group.ToList()))
            .OrderBy(summary => summary.Partition)
            .ThenBy(summary => summary.Horizon, StringComparer.Ordinal)
            .ToList();

        return new HistoricalValidationResult(
            definitions.Single(),
            Schedule.Digest(),
            Labels.Select(label => label.Digest()).ToList(),
            points,
            summaries,
            Bias(evaluatedByQuintile, rankedByQuintile, dateCoverage));
    }

    // ---- one date, one horizon ---------------------------------------------------------------

    private static ValidationPoint Evaluate(
        ScheduledRanking scheduled,
        string horizon,
        SealedRankingWithOutcomes sealedRanking,
        int[] evaluatedByQuintile,
        int[] rankedByQuintile,
        List<decimal> dateCoverage)
    {
        var ranking = sealedRanking.Ranking;
        var refusals = new Dictionary<OutcomeEligibility, int>();
        var joined = new List<ScoredOutcome>();

        // The ranked population is walked in subject-key order so the join is deterministic and
        // the statistics cannot depend on the order outcomes were supplied in.
        var ranked = ranking.Outcomes
            .Where(outcome => outcome.IsRanked)
            .OrderBy(outcome => outcome.SubjectKey, StringComparer.Ordinal)
            .ToList();

        foreach (var outcome in ranked)
        {
            if (!sealedRanking.SecurityBySubject.TryGetValue(outcome.SubjectKey, out var symbol))
            {
                Count(refusals, OutcomeEligibility.NoPriceSeries);
                continue;
            }

            if (!sealedRanking.Outcomes.TryGetValue(symbol, out var label))
            {
                Count(refusals, OutcomeEligibility.NoPriceSeries);
                continue;
            }

            if (!label.IsComputed || label.ForwardReturn is null)
            {
                Count(refusals, label.Eligibility);
                continue;
            }

            joined.Add(new ScoredOutcome(
                outcome.SubjectKey,
                symbol,
                outcome.ResearchOpportunityScore!.Value,
                outcome.ResearchRank!.Value,
                label.ForwardReturn.Value));
        }

        // Coverage by score quintile, accumulated across dates, for the bias assessment. Quintiles
        // are taken over the RANKED population rather than the evaluated one: the question is
        // whether outcome availability depends on where a subject scored, and computing the
        // quintiles from survivors only would hide exactly that.
        if (ranked.Count > 0)
        {
            var rankedOutcomes = ranked
                .Select(outcome => new ScoredOutcome(
                    outcome.SubjectKey, string.Empty, outcome.ResearchOpportunityScore!.Value,
                    outcome.ResearchRank!.Value, 0m))
                .ToList();

            var evaluatedKeys = joined.Select(entry => entry.SubjectKey).ToHashSet(StringComparer.Ordinal);
            var midRanks = CrossSectionalEvaluation.MidRanks(
                rankedOutcomes.Select(entry => entry.Score).ToList());

            for (var i = 0; i < rankedOutcomes.Count; i++)
            {
                var bucket = Math.Clamp(
                    (int)decimal.Floor(((midRanks[i] - 0.5m) * Buckets) / rankedOutcomes.Count), 0, Buckets - 1);

                rankedByQuintile[bucket]++;

                if (evaluatedKeys.Contains(rankedOutcomes[i].SubjectKey))
                {
                    evaluatedByQuintile[bucket]++;
                }
            }

            dateCoverage.Add(CrossSectionalEvaluation.Round((decimal)joined.Count / ranked.Count));
        }

        var denominators = new ValidationDenominators(
            ranking.Denominators.SealedUniverseMembers,
            ranking.Denominators.UniverseAtCutoff,
            ranking.Denominators.RankingEligible,
            joined.Count,
            joined.Count);

        // Below the floor the cross-section is too thin for a quintile median to mean anything.
        // The date still reports its denominators and refusals; it simply contributes no statistic.
        if (joined.Count < MinimumEvaluatedForStatistics)
        {
            return new ValidationPoint(
                scheduled.CutoffUtc, scheduled.Partition, horizon, denominators, refusals,
                null, [], null, null);
        }

        var buckets = CrossSectionalEvaluation.Bucket(joined, Buckets);

        decimal? spreadMedian = null;
        decimal? spreadMean = null;

        if (buckets.Count >= 2)
        {
            spreadMedian = CrossSectionalEvaluation.Round(
                buckets[^1].MedianReturn - buckets[0].MedianReturn);

            spreadMean = CrossSectionalEvaluation.Round(
                buckets[^1].MeanReturn - buckets[0].MeanReturn);
        }

        return new ValidationPoint(
            scheduled.CutoffUtc,
            scheduled.Partition,
            horizon,
            denominators,
            refusals,
            CrossSectionalEvaluation.SpearmanRankCorrelation(joined),
            buckets,
            spreadMedian,
            spreadMean);
    }

    // ---- aggregation -----------------------------------------------------------------------------

    private static PartitionSummary Summarise(
        BacktestPartition partition,
        string horizon,
        List<ValidationPoint> points)
    {
        var correlations = points
            .Where(point => point.Spearman is not null)
            .Select(point => point.Spearman!.Value)
            .OrderBy(value => value)
            .ToList();

        var spreads = points
            .Where(point => point.TopMinusBottomMedian is not null)
            .Select(point => point.TopMinusBottomMedian!.Value)
            .OrderBy(value => value)
            .ToList();

        return new PartitionSummary(
            partition,
            horizon,
            points.Count,
            correlations.Count,
            correlations.Count(value => value > 0m),
            spreads.Count(value => value > 0m),
            points.Count(point => point.Buckets.Count >= 2 && point.MediansMonotonic),
            correlations.Count > 0 ? CrossSectionalEvaluation.Median(correlations) : null,
            spreads.Count > 0 ? CrossSectionalEvaluation.Median(spreads) : null,
            points.Sum(point => point.Denominators.Evaluated),
            points.Sum(point => point.Denominators.RankingEligible));
    }

    private static OutcomeCoverageBiasAssessment Bias(
        int[] evaluatedByQuintile,
        int[] rankedByQuintile,
        List<decimal> dateCoverage)
    {
        var totalRanked = rankedByQuintile.Sum();
        var totalEvaluated = evaluatedByQuintile.Sum();

        var rates = Enumerable.Range(0, Buckets)
            .Select(i => rankedByQuintile[i] == 0
                ? 0m
                : CrossSectionalEvaluation.Round((decimal)evaluatedByQuintile[i] / rankedByQuintile[i]))
            .ToList();

        var populated = Enumerable.Range(0, Buckets)
            .Where(i => rankedByQuintile[i] > 0)
            .Select(i => rates[i])
            .ToList();

        var gap = populated.Count == 0 ? 0m : populated.Max() - populated.Min();
        var varies = gap > OutcomeCoverageBiasAssessment.MaterialGap;

        var overall = totalRanked == 0
            ? 0m
            : CrossSectionalEvaluation.Round((decimal)totalEvaluated / totalRanked);

        var statement = varies
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Outcome coverage varies by {gap:P1} across score quintiles ({string.Join(", ", populated.Select(r => r.ToString("P1", CultureInfo.InvariantCulture)))}), "
                + $"which exceeds the pre-registered material gap. The evaluated population is not a "
                + $"random sample of the ranked one, so any association measured here is an "
                + $"association within the measurable subset and must be read as such.")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Outcome coverage is {overall:P1} overall and varies by {gap:P1} across score "
                + $"quintiles, inside the pre-registered material gap. Coverage is broadly even "
                + $"across the score distribution, which is a necessary condition for reading the "
                + $"association as being about the ranked population rather than the surviving one.");

        return new OutcomeCoverageBiasAssessment(
            overall,
            rates,
            CrossSectionalEvaluation.Round(gap),
            varies,
            dateCoverage.Count == 0 ? 0m : dateCoverage.Min(),
            dateCoverage.Count == 0 ? 0m : dateCoverage.Max(),
            statement);
    }

    private static void Count(Dictionary<OutcomeEligibility, int> refusals, OutcomeEligibility reason) =>
        refusals[reason] = refusals.TryGetValue(reason, out var count) ? count + 1 : 1;
}
