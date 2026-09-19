using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Validation;

/// <summary>One subject's score and the forward outcome that followed it.</summary>
/// <remarks>
/// Assembled only after the ranking was sealed. The score was formed from evidence knowable at the
/// cutoff and the outcome from prices published after it, and the two meet here for the first
/// time - which is the whole structural point of keeping them in separate types.
/// </remarks>
/// <param name="SubjectKey">The company key the rank is about.</param>
/// <param name="SecurityKey">The security symbol the outcome is about.</param>
/// <param name="Score">The sealed research score.</param>
/// <param name="Rank">The sealed competition rank.</param>
/// <param name="ForwardReturn">The measured split-adjusted price return.</param>
public sealed record ScoredOutcome(
    string SubjectKey,
    string SecurityKey,
    decimal Score,
    int Rank,
    decimal ForwardReturn);

/// <summary>One score bucket and what happened after it.</summary>
/// <param name="Bucket">One-based, 1 being the lowest scores.</param>
/// <param name="Count">How many subjects landed here. Reported because buckets are rarely equal.</param>
/// <param name="MedianReturn">The middle forward return in the bucket.</param>
/// <param name="MeanReturn">The arithmetic mean forward return.</param>
/// <param name="MinScore">The lowest score in the bucket.</param>
/// <param name="MaxScore">The highest score in the bucket.</param>
public sealed record QuantileBucket(
    int Bucket,
    int Count,
    decimal MedianReturn,
    decimal MeanReturn,
    decimal MinScore,
    decimal MaxScore)
{
    public IReadOnlyList<string> Canonical() =>
    [
        $"bucket={Bucket.ToString(CultureInfo.InvariantCulture)}",
        $"count={Count.ToString(CultureInfo.InvariantCulture)}",
        $"median={FeatureNumericPolicy.Canonical(MedianReturn)}",
        $"mean={FeatureNumericPolicy.Canonical(MeanReturn)}",
        $"min-score={FeatureNumericPolicy.Canonical(MinScore)}",
        $"max-score={FeatureNumericPolicy.Canonical(MaxScore)}",
    ];

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Q{Bucket} n={Count} median={MedianReturn:P2} mean={MeanReturn:P2}");
}

/// <summary>
/// Deterministic cross-sectional statistics relating a sealed ranking to what followed it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>These are association measures, not profitability measures.</strong> No capital is
/// simulated, no position is sized, no cost is modelled and nothing is rebalanced. A positive
/// spread here says that the higher-scored half of a cross-section happened to move more than the
/// lower-scored half over a fixed window - which is a fact about history and not a return anyone
/// could have earned.
/// </para>
/// <para>
/// <strong>The tie rule is the one that decides whether the arithmetic means anything.</strong>
/// Score V1 produces genuine ties, so Spearman's coefficient is computed on mid-ranks - the same
/// mid-rank convention the score's own normalisation uses - rather than on an arbitrary ordering
/// of equals. Breaking ties by subject key would manufacture an ordering the score never stated
/// and then measure how well it predicted.
/// </para>
/// </remarks>
public static class CrossSectionalEvaluation
{
    /// <summary>The scale correlations and returns are rounded to, half-to-even.</summary>
    public const int Precision = 12;

    /// <summary>
    /// How subjects whose scores tie across a nominal bucket boundary are placed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Equal scores share a bucket, and the buckets come out unequal.</strong> Cutting a
    /// tie to make five equal groups would put two subjects the score calls identical into
    /// different buckets and then report the difference between them as a finding. So the
    /// boundaries are placed on the mid-rank scale and every subject with the same score lands
    /// together, which is why <see cref="QuantileBucket.Count"/> is reported for every bucket
    /// rather than assumed.
    /// </para>
    /// </remarks>
    public const string TiePolicy =
        "Buckets are cut on the mid-rank of the score, so subjects with equal scores always share "
        + "a bucket and bucket sizes are reported rather than forced equal.";

    /// <summary>
    /// Spearman's rank correlation between score and forward return, on mid-ranks.
    /// </summary>
    /// <remarks>
    /// Returns null for fewer than three observations or when either side is entirely tied: a
    /// correlation with no variation in one variable is undefined, and reporting zero for it
    /// would be a finding invented out of an absence.
    /// </remarks>
    public static decimal? SpearmanRankCorrelation(IReadOnlyList<ScoredOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);

        if (outcomes.Count < 3)
        {
            return null;
        }

        var scoreRanks = MidRanks(outcomes.Select(outcome => outcome.Score).ToList());
        var returnRanks = MidRanks(outcomes.Select(outcome => outcome.ForwardReturn).ToList());

        return PearsonOf(scoreRanks, returnRanks);
    }

    /// <summary>
    /// The mid-rank of each value within its own population, one-based.
    /// </summary>
    /// <remarks>
    /// Tied values all take the average of the positions they jointly occupy - the same convention
    /// the score's cross-sectional normalisation uses, so the two layers agree about what a tie is.
    /// </remarks>
    public static IReadOnlyList<decimal> MidRanks(IReadOnlyList<decimal> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var ranks = new decimal[values.Count];

        for (var i = 0; i < values.Count; i++)
        {
            var less = 0;
            var equal = 0;

            foreach (var other in values)
            {
                var comparison = other.CompareTo(values[i]);

                if (comparison == 0)
                {
                    equal++;
                }
                else if (comparison < 0)
                {
                    less++;
                }
            }

            // less + (equal + 1) / 2, kept in exact base ten by doubling.
            ranks[i] = ((2L * less) + equal + 1) / 2m;
        }

        return ranks;
    }

    /// <summary>
    /// Buckets the population by score, lowest bucket first, on the mid-rank scale.
    /// </summary>
    /// <param name="outcomes">Every evaluated subject at one cutoff and horizon.</param>
    /// <param name="buckets">How many buckets. Five for quintiles.</param>
    public static IReadOnlyList<QuantileBucket> Bucket(
        IReadOnlyList<ScoredOutcome> outcomes,
        int buckets)
    {
        ArgumentNullException.ThrowIfNull(outcomes);

        if (buckets < 2)
        {
            throw new DomainValidationException(
                nameof(buckets), "Fewer than two buckets cannot separate anything.");
        }

        if (outcomes.Count == 0)
        {
            return [];
        }

        var scores = outcomes.Select(outcome => outcome.Score).ToList();
        var ranks = MidRanks(scores);
        var n = outcomes.Count;

        var assigned = new List<(int Bucket, ScoredOutcome Outcome)>(n);

        for (var i = 0; i < n; i++)
        {
            // Mid-rank in [1, n] mapped onto [1, buckets]. Equal scores share a mid-rank, so they
            // are placed in the same bucket by construction rather than by a tie-breaking rule.
            var index = (int)decimal.Floor(((ranks[i] - 0.5m) * buckets) / n) + 1;

            assigned.Add((Math.Clamp(index, 1, buckets), outcomes[i]));
        }

        return assigned
            .GroupBy(entry => entry.Bucket)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var returns = group.Select(entry => entry.Outcome.ForwardReturn).OrderBy(r => r).ToList();
                var bucketScores = group.Select(entry => entry.Outcome.Score).ToList();

                return new QuantileBucket(
                    group.Key,
                    returns.Count,
                    Median(returns),
                    Round(returns.Sum() / returns.Count),
                    bucketScores.Min(),
                    bucketScores.Max());
            })
            .ToList();
    }

    /// <summary>The middle value, or the mean of the two middle values.</summary>
    public static decimal Median(IReadOnlyList<decimal> sorted)
    {
        ArgumentNullException.ThrowIfNull(sorted);

        if (sorted.Count == 0)
        {
            throw new DomainRuleViolationException(
                "CrossSectionalEvaluation.EmptyMedian",
                "The median of no observations is not a number, and reporting zero for it would be "
                + "a finding invented out of an absence.");
        }

        var middle = sorted.Count / 2;

        return sorted.Count % 2 == 1
            ? Round(sorted[middle])
            : Round((sorted[middle - 1] + sorted[middle]) / 2m);
    }

    internal static decimal Round(decimal value) =>
        Math.Round(value, Precision, MidpointRounding.ToEven);

    /// <summary>Pearson's coefficient over two equal-length series, in exact decimal arithmetic.</summary>
    private static decimal? PearsonOf(IReadOnlyList<decimal> left, IReadOnlyList<decimal> right)
    {
        var n = left.Count;
        var meanLeft = left.Sum() / n;
        var meanRight = right.Sum() / n;

        decimal covariance = 0m;
        decimal varianceLeft = 0m;
        decimal varianceRight = 0m;

        for (var i = 0; i < n; i++)
        {
            var dx = left[i] - meanLeft;
            var dy = right[i] - meanRight;

            covariance += dx * dy;
            varianceLeft += dx * dx;
            varianceRight += dy * dy;
        }

        if (varianceLeft == 0m || varianceRight == 0m)
        {
            // Every score tied, or every return identical. The coefficient is undefined and zero
            // would read as "no relationship measured" rather than "no relationship measurable".
            return null;
        }

        // decimal has no square root, and converting to double here would make the result depend
        // on floating-point rounding. Newton's method on decimal converges exactly enough and
        // deterministically, which is what a digest needs.
        var denominator = Sqrt(varianceLeft * varianceRight);

        return denominator == 0m ? null : Round(covariance / denominator);
    }

    /// <summary>
    /// A deterministic decimal square root.
    /// </summary>
    /// <remarks>
    /// Newton-Raphson, seeded from the <c>double</c> approximation and iterated in decimal to a
    /// fixed count. The seed only affects how fast it converges, not where it converges to, and
    /// the fixed iteration count makes the answer identical on every machine - which
    /// <c>Math.Sqrt</c> on a converted double would not guarantee across runtimes.
    /// </remarks>
    private static decimal Sqrt(decimal value)
    {
        if (value <= 0m)
        {
            return 0m;
        }

        var estimate = (decimal)Math.Sqrt((double)value);

        if (estimate <= 0m)
        {
            estimate = value;
        }

        for (var i = 0; i < 32; i++)
        {
            var next = (estimate + (value / estimate)) / 2m;

            if (next == estimate)
            {
                break;
            }

            estimate = next;
        }

        return estimate;
    }
}
