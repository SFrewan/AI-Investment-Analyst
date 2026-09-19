using AI.Investment.Domain.Research.Validation;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Validation;

/// <summary>
/// The evaluation arithmetic, pinned by cases whose answers are known independently.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Score V1 produces genuine ties</strong> - forty-four of two hundred and eighty-two at
/// the canonical cutoff - so the tie convention is not an edge case here, it is the common case.
/// Breaking ties by subject key would manufacture an ordering the score never stated and then
/// measure how well it predicted, which is a finding about the tie-breaker.
/// </para>
/// <para>
/// The square root is hand-rolled because <c>decimal</c> has none and converting to
/// <c>double</c> would make a digest depend on floating-point rounding. It is checked against
/// exact answers below.
/// </para>
/// </remarks>
public sealed class CrossSectionalEvaluationTests
{
    private static ScoredOutcome Outcome(string key, decimal score, decimal forward) =>
        new(key, key + ".US", score, 0, forward);

    // ---- mid-ranks -----------------------------------------------------------------------------

    [Fact]
    public void Distinct_values_take_consecutive_ranks()
    {
        Assert.Equal<decimal>([1m, 2m, 3m, 4m], CrossSectionalEvaluation.MidRanks([10m, 20m, 30m, 40m]));
    }

    [Fact]
    public void Tied_values_share_the_average_of_the_positions_they_occupy()
    {
        // 10, 20, 20, 40: the two twenties occupy positions 2 and 3 and both take 2.5.
        Assert.Equal<decimal>([1m, 2.5m, 2.5m, 4m], CrossSectionalEvaluation.MidRanks([10m, 20m, 20m, 40m]));
    }

    [Fact]
    public void An_entirely_tied_population_gives_everyone_the_same_rank()
    {
        var ranks = CrossSectionalEvaluation.MidRanks([7m, 7m, 7m, 7m, 7m]);

        Assert.All(ranks, rank => Assert.Equal(3m, rank));
    }

    [Fact]
    public void Mid_ranks_do_not_depend_on_the_order_values_arrived_in()
    {
        decimal[] values = [30m, 10m, 20m, 20m];

        var forward = CrossSectionalEvaluation.MidRanks(values);
        var reversed = CrossSectionalEvaluation.MidRanks(values.Reverse().ToList());

        Assert.Equal(forward.Reverse(), reversed);
    }

    // ---- Spearman ------------------------------------------------------------------------------

    [Fact]
    public void A_perfectly_ordered_relationship_scores_one()
    {
        var outcomes = new[]
        {
            Outcome("a", 0.1m, -0.5m),
            Outcome("b", 0.2m, 0.0m),
            Outcome("c", 0.3m, 0.1m),
            Outcome("d", 0.4m, 0.9m),
        };

        Assert.Equal(1m, CrossSectionalEvaluation.SpearmanRankCorrelation(outcomes));
    }

    [Fact]
    public void A_perfectly_inverted_relationship_scores_minus_one()
    {
        var outcomes = new[]
        {
            Outcome("a", 0.1m, 0.9m),
            Outcome("b", 0.2m, 0.1m),
            Outcome("c", 0.3m, 0.0m),
            Outcome("d", 0.4m, -0.5m),
        };

        Assert.Equal(-1m, CrossSectionalEvaluation.SpearmanRankCorrelation(outcomes));
    }

    [Fact]
    public void A_known_textbook_case_reproduces_its_published_answer()
    {
        // Five distinct pairs with one adjacent inversion: d = (0,0,0,1,-1) gives
        // rho = 1 - 6*2 / (5 * 24) = 0.9.
        var outcomes = new[]
        {
            Outcome("a", 1m, 1m),
            Outcome("b", 2m, 2m),
            Outcome("c", 3m, 3m),
            Outcome("d", 4m, 5m),
            Outcome("e", 5m, 4m),
        };

        Assert.Equal(0.9m, CrossSectionalEvaluation.SpearmanRankCorrelation(outcomes));
    }

    [Fact]
    public void A_correlation_is_undefined_rather_than_zero_when_one_side_never_varies()
    {
        // Every score identical. There is no ordering to correlate with, and reporting zero
        // would read as "measured, and found unrelated" rather than "not measurable".
        var outcomes = new[]
        {
            Outcome("a", 0.5m, 0.1m),
            Outcome("b", 0.5m, 0.2m),
            Outcome("c", 0.5m, 0.3m),
        };

        Assert.Null(CrossSectionalEvaluation.SpearmanRankCorrelation(outcomes));
    }

    [Fact]
    public void A_correlation_is_undefined_below_three_observations()
    {
        Assert.Null(CrossSectionalEvaluation.SpearmanRankCorrelation(
            [Outcome("a", 0.1m, 0.1m), Outcome("b", 0.2m, 0.2m)]));
    }

    [Fact]
    public void The_correlation_does_not_depend_on_the_order_subjects_arrived_in()
    {
        var outcomes = new[]
        {
            Outcome("a", 0.4m, 0.2m),
            Outcome("b", 0.1m, -0.3m),
            Outcome("c", 0.4m, 0.7m),
            Outcome("d", 0.9m, 0.1m),
            Outcome("e", 0.2m, 0.0m),
        };

        Assert.Equal(
            CrossSectionalEvaluation.SpearmanRankCorrelation(outcomes),
            CrossSectionalEvaluation.SpearmanRankCorrelation(outcomes.Reverse().ToArray()));
    }

    // ---- buckets ---------------------------------------------------------------------------------

    [Fact]
    public void Ten_distinct_scores_split_evenly_into_five_buckets()
    {
        var outcomes = Enumerable.Range(1, 10)
            .Select(i => Outcome($"s{i}", i / 10m, i / 100m))
            .ToList();

        var buckets = CrossSectionalEvaluation.Bucket(outcomes, 5);

        Assert.Equal(5, buckets.Count);
        Assert.All(buckets, bucket => Assert.Equal(2, bucket.Count));

        // Bucket 1 holds the lowest scores, bucket 5 the highest.
        Assert.Equal(0.1m, buckets[0].MinScore);
        Assert.Equal(1.0m, buckets[^1].MaxScore);
        Assert.Equal<int>([1, 2, 3, 4, 5], buckets.Select(b => b.Bucket).ToList());
    }

    [Fact]
    public void Subjects_with_equal_scores_always_share_a_bucket()
    {
        // Ten subjects, but the middle four all score the same. A rule that forced equal bucket
        // sizes would split them and then report the difference between two subjects the score
        // calls identical.
        var outcomes = new[]
        {
            Outcome("a", 0.1m, 0m), Outcome("b", 0.2m, 0m),
            Outcome("c", 0.5m, 0m), Outcome("d", 0.5m, 0m),
            Outcome("e", 0.5m, 0m), Outcome("f", 0.5m, 0m),
            Outcome("g", 0.8m, 0m), Outcome("h", 0.9m, 0m),
            Outcome("i", 1.0m, 0m), Outcome("j", 1.1m, 0m),
        };

        var buckets = CrossSectionalEvaluation.Bucket(outcomes, 5);

        var tied = buckets.Where(bucket => bucket.MinScore <= 0.5m && bucket.MaxScore >= 0.5m).ToList();

        Assert.Single(tied);
        Assert.Equal(4, tied[0].Count);

        // Bucket sizes therefore differ, and every size is reported rather than assumed.
        Assert.Contains(buckets, bucket => bucket.Count != 2);
        Assert.Equal(outcomes.Length, buckets.Sum(bucket => bucket.Count));
    }

    [Fact]
    public void An_entirely_tied_population_falls_into_one_bucket()
    {
        var outcomes = Enumerable.Range(1, 8).Select(i => Outcome($"s{i}", 0.5m, i / 100m)).ToList();

        var bucket = Assert.Single(CrossSectionalEvaluation.Bucket(outcomes, 5));

        Assert.Equal(8, bucket.Count);
    }

    [Fact]
    public void No_subject_is_dropped_by_bucketing()
    {
        foreach (var size in new[] { 1, 2, 7, 23, 100, 282 })
        {
            var outcomes = Enumerable.Range(1, size)
                .Select(i => Outcome($"s{i}", i / 1000m, i / 100m))
                .ToList();

            Assert.Equal(size, CrossSectionalEvaluation.Bucket(outcomes, 5).Sum(bucket => bucket.Count));
        }
    }

    [Fact]
    public void Bucket_medians_and_means_are_the_ordinary_ones()
    {
        var outcomes = new[]
        {
            Outcome("a", 0.1m, 0.10m), Outcome("b", 0.2m, 0.20m),
            Outcome("c", 0.3m, 0.30m), Outcome("d", 0.4m, 0.50m),
        };

        var buckets = CrossSectionalEvaluation.Bucket(outcomes, 2);

        Assert.Equal(2, buckets.Count);
        Assert.Equal(0.15m, buckets[0].MedianReturn);
        Assert.Equal(0.15m, buckets[0].MeanReturn);
        Assert.Equal(0.40m, buckets[1].MedianReturn);
        Assert.Equal(0.40m, buckets[1].MeanReturn);
    }

    [Fact]
    public void An_odd_count_takes_the_middle_value_and_an_even_count_the_mean_of_two()
    {
        Assert.Equal(2m, CrossSectionalEvaluation.Median([1m, 2m, 3m]));
        Assert.Equal(2.5m, CrossSectionalEvaluation.Median([1m, 2m, 3m, 4m]));
    }

    [Fact]
    public void Bucketing_does_not_depend_on_the_order_subjects_arrived_in()
    {
        var outcomes = Enumerable.Range(1, 37)
            .Select(i => Outcome($"s{i}", (i % 11) / 11m, i / 100m))
            .ToList();

        var forward = CrossSectionalEvaluation.Bucket(outcomes, 5);
        var reversed = CrossSectionalEvaluation.Bucket(Enumerable.Reverse(outcomes).ToList(), 5);

        Assert.Equal(
            forward.Select(bucket => bucket.Canonical()),
            reversed.Select(bucket => bucket.Canonical()));
    }

    [Fact]
    public void Fewer_than_two_buckets_is_refused()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainValidationException>(
            () => CrossSectionalEvaluation.Bucket([Outcome("a", 0.1m, 0m)], 1));
    }

    [Fact]
    public void The_median_of_nothing_is_refused_rather_than_reported_as_zero()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(
            () => CrossSectionalEvaluation.Median([]));
    }
}
