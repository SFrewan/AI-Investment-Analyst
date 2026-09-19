using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Ranking;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Ranking;

/// <summary>
/// The exact percentile formula, at every edge a real population can reach.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the part of a ranking that is easiest to get subtly wrong and hardest to
/// notice.</strong> "Percentile" names at least six different calculations across the statistical
/// packages and SQL dialects, they disagree about interpolation and about ties, and every one of
/// them produces a plausible-looking ordering. So the formula is written down in the type and
/// pinned here by arithmetic rather than by agreement with a library.
/// </para>
/// <para>
/// The cases below are the ones the stage names: a single member, two members, ties, an all-equal
/// population, negatives and an extreme outlier - plus the two properties everything else rests
/// on, that the result is strictly inside <c>(0, 1)</c> and that it does not depend on the order
/// the population arrived in.
/// </para>
/// </remarks>
public sealed class CrossSectionalNormaliserTests
{
    [Fact]
    public void A_single_member_population_scores_the_midpoint()
    {
        // Not 1.0. A subject at the top of a population of one is not at the top of anything, and
        // reporting it as a perfect component would let a universe of one subject produce a
        // maximal score from no comparison at all.
        Assert.Equal(
            0.5m,
            CrossSectionalNormaliser.Percentile([4m], 4m, ScoreDirection.HigherPreferred));
    }

    [Fact]
    public void Two_distinct_members_sit_symmetrically_about_the_midpoint()
    {
        decimal[] population = [1m, 2m];

        Assert.Equal(0.25m, CrossSectionalNormaliser.Percentile(population, 1m, ScoreDirection.HigherPreferred));
        Assert.Equal(0.75m, CrossSectionalNormaliser.Percentile(population, 2m, ScoreDirection.HigherPreferred));
    }

    [Fact]
    public void Direction_inverts_the_scale_and_nothing_else()
    {
        decimal[] population = [1m, 2m, 3m, 4m];

        var higher = CrossSectionalNormaliser.Normalise(population, ScoreDirection.HigherPreferred);
        var lower = CrossSectionalNormaliser.Normalise(population, ScoreDirection.LowerPreferred);

        Assert.Equal<decimal>([0.125m, 0.375m, 0.625m, 0.875m], higher);
        Assert.Equal<decimal>([0.875m, 0.625m, 0.375m, 0.125m], lower);

        // Each pair sums to one, which is what "the same scale, read from the other end" means.
        Assert.All(higher.Zip(lower), pair => Assert.Equal(1m, pair.First + pair.Second));
    }

    [Fact]
    public void Ties_share_the_average_of_the_positions_they_occupy()
    {
        // 1, 2, 2, 4: the two twos jointly occupy the second and third positions, so both take the
        // mid-rank. Nothing breaks the tie, because there is nothing honest to break it with.
        var positions = CrossSectionalNormaliser.Normalise([1m, 2m, 2m, 4m], ScoreDirection.HigherPreferred);

        Assert.Equal(0.125m, positions[0]);
        Assert.Equal(positions[1], positions[2]);
        Assert.Equal(0.5m, positions[1]);
        Assert.Equal(0.875m, positions[3]);
    }

    [Fact]
    public void An_all_equal_population_gives_everyone_the_midpoint()
    {
        var positions = CrossSectionalNormaliser.Normalise([7m, 7m, 7m, 7m, 7m], ScoreDirection.HigherPreferred);

        Assert.All(positions, position => Assert.Equal(0.5m, position));

        // And therefore every subject ties, rather than an arbitrary order appearing from nowhere.
        Assert.Single(positions.Distinct());
    }

    [Fact]
    public void Negative_values_are_ordered_as_numbers_rather_than_as_magnitudes()
    {
        // A loss-making year is a real revenue growth figure and must sort below a flat one.
        var positions = CrossSectionalNormaliser.Normalise(
            [-0.4m, -0.1m, 0m, 0.3m], ScoreDirection.HigherPreferred);

        Assert.Equal<decimal>([0.125m, 0.375m, 0.625m, 0.875m], positions);
    }

    [Fact]
    public void An_extreme_outlier_cannot_dominate_because_the_scale_is_bounded()
    {
        var positions = CrossSectionalNormaliser.Normalise(
            [0.01m, 0.02m, 0.03m, 100_000_000m], ScoreDirection.HigherPreferred);

        // The outlier takes the top position and nothing more. Under a z-score or a min-max scale
        // it would compress the other three into a band too narrow to order meaningfully.
        Assert.Equal(0.875m, positions[3]);
        Assert.Equal<decimal>([0.125m, 0.375m, 0.625m], positions.Take(3).ToList());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(300)]
    public void Every_position_is_strictly_inside_the_unit_interval(int size)
    {
        var population = Enumerable.Range(0, size).Select(i => (decimal)i).ToList();

        var positions = CrossSectionalNormaliser.Normalise(population, ScoreDirection.HigherPreferred);

        // Strictly, at both ends. The lower bound is what makes a missing component impossible to
        // confuse with a bottom-ranked one: nothing this formula produces is ever zero.
        Assert.All(positions, position => Assert.True(position > 0m && position < 1m));
    }

    [Fact]
    public void The_result_does_not_depend_on_the_order_the_population_arrived_in()
    {
        decimal[] forward = [0.3m, -0.1m, 0.3m, 5m, 0.02m];
        var reversed = forward.Reverse().ToList();

        foreach (var value in forward.Distinct())
        {
            Assert.Equal(
                CrossSectionalNormaliser.Percentile(forward, value, ScoreDirection.HigherPreferred),
                CrossSectionalNormaliser.Percentile(reversed, value, ScoreDirection.HigherPreferred));
        }
    }

    [Fact]
    public void An_empty_population_is_refused_rather_than_given_a_default()
    {
        var empty = Array.Empty<decimal>();

        Assert.Throws<DomainRuleViolationException>(
            () => CrossSectionalNormaliser.Normalise(empty, ScoreDirection.HigherPreferred));

        Assert.Throws<DomainRuleViolationException>(
            () => CrossSectionalNormaliser.Percentile(empty, 1m, ScoreDirection.HigherPreferred));
    }

    [Fact]
    public void A_subject_not_in_its_own_comparison_population_is_refused()
    {
        // Silently returning a position would mean a subject had been compared against a set it is
        // not a member of, which is a different question wearing the same answer.
        Assert.Throws<DomainRuleViolationException>(
            () => CrossSectionalNormaliser.Percentile([1m, 2m], 3m, ScoreDirection.HigherPreferred));
    }

    [Fact]
    public void Normalising_without_a_direction_is_refused()
    {
        Assert.Throws<DomainValidationException>(
            () => CrossSectionalNormaliser.Normalise([1m, 2m], ScoreDirection.Unjudged));
    }

    [Fact]
    public void Trailing_scale_cannot_split_a_tie()
    {
        // 2.0m and 2m are equal numbers with different decimal representations. If the formula
        // compared representations rather than values the two would take different positions and
        // the digest would move for no semantic reason.
        var positions = CrossSectionalNormaliser.Normalise(
            [2.000m, 2m, 2.0m], ScoreDirection.HigherPreferred);

        Assert.All(positions, position => Assert.Equal(0.5m, position));
    }
}
