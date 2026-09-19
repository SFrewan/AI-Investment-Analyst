using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// Places a raw feature value on a bounded common scale by its position within the population
/// being ranked, under one exactly specified formula.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Raw magnitudes cannot be added.</strong> A revenue growth of 0.18 and a net margin of
/// 0.31 are different things measured on different scales; a weighted sum of them is arithmetic
/// with no meaning, and whichever component happens to have the wider spread would dominate the
/// ordering for a reason nobody chose. Comparing each subject against the population instead makes
/// every component contribute on the same footing.
/// </para>
/// <para>
/// <strong>The formula, stated rather than delegated.</strong> For a population of <c>N</c> values
/// and a subject whose value is <c>v</c>:
/// </para>
/// <code>
///   less  = how many population values are strictly LESS PREFERRED than v
///   equal = how many population values are exactly equal to v, including v itself
///
///   p = (2 x less + equal) / (2 x N)
/// </code>
/// <para>
/// "Less preferred" is where direction enters: under
/// <see cref="ScoreDirection.HigherPreferred"/> it means strictly smaller, and under
/// <see cref="ScoreDirection.LowerPreferred"/> strictly larger. The same arithmetic inverts, so
/// there is one formula rather than two.
/// </para>
/// <para>
/// <strong>Why this one.</strong> It is the mid-rank percentile: tied subjects all receive the
/// average of the positions they jointly occupy, so ties are handled by the formula rather than by
/// a rule bolted beside it. It is bounded in the open interval <c>(0, 1)</c> for every possible
/// input - the lowest possible value is <c>1/(2N)</c> and the highest <c>(2N-1)/(2N)</c> - which
/// has two consequences that matter. An extreme outlier cannot dominate a score, because its
/// component is at most one; and <strong>no component value is ever zero</strong>, so a missing
/// component could never be mistaken for a bottom-ranked one. A single-member population scores
/// <c>0.5</c>, which is the honest answer to "where does this subject sit among itself".
/// </para>
/// <para>
/// No library percentile is used. <c>PERCENTILE_CONT</c>, <c>PERCENT_RANK</c> and the various
/// statistical packages disagree with each other about interpolation and about ties, and a rank
/// that changed because a dependency did would be a rank nobody could reproduce.
/// </para>
/// </remarks>
public static class CrossSectionalNormaliser
{
    /// <summary>
    /// Normalises every value in a population at once, returning results in the population's order.
    /// </summary>
    /// <remarks>
    /// The whole population is required because a percentile is a statement about a population;
    /// there is no single-value overload, so a caller cannot normalise a subject against a
    /// comparison set it forgot to assemble.
    /// </remarks>
    public static IReadOnlyList<decimal> Normalise(
        IReadOnlyList<decimal> population,
        ScoreDirection direction)
    {
        ArgumentNullException.ThrowIfNull(population);

        if (!Enum.IsDefined(direction) || direction == ScoreDirection.Unjudged)
        {
            throw new DomainValidationException(
                nameof(direction),
                $"'{direction}' is not a direction. Normalising without one would place the "
                + "population on a scale whose preferred end nobody stated.");
        }

        if (population.Count == 0)
        {
            throw new DomainRuleViolationException(
                "CrossSectionalNormaliser.EmptyPopulation",
                "A percentile within an empty population is not a number. A score whose comparison "
                + "set is empty must be refused by the caller rather than given a default.");
        }

        var results = new decimal[population.Count];

        for (var i = 0; i < population.Count; i++)
        {
            results[i] = Percentile(population, population[i], direction);
        }

        return results;
    }

    /// <summary>
    /// One subject's position within a population, by the formula in the type's remarks.
    /// </summary>
    /// <param name="population">Every value being compared, including this subject's own.</param>
    /// <param name="value">The subject's value. Must be present in the population.</param>
    /// <param name="direction">Which end of the range this score prefers.</param>
    public static decimal Percentile(
        IReadOnlyList<decimal> population,
        decimal value,
        ScoreDirection direction)
    {
        ArgumentNullException.ThrowIfNull(population);

        if (population.Count == 0)
        {
            throw new DomainRuleViolationException(
                "CrossSectionalNormaliser.EmptyPopulation",
                "A percentile within an empty population is not a number.");
        }

        var less = 0;
        var equal = 0;

        foreach (var other in population)
        {
            var comparison = other.CompareTo(value);

            if (comparison == 0)
            {
                equal++;
                continue;
            }

            var otherIsLessPreferred = direction == ScoreDirection.HigherPreferred
                ? comparison < 0
                : comparison > 0;

            if (otherIsLessPreferred)
            {
                less++;
            }
        }

        if (equal == 0)
        {
            throw new DomainRuleViolationException(
                "CrossSectionalNormaliser.ValueNotInPopulation",
                $"{FeatureNumericPolicy.Canonical(value)} is not in the population it is being "
                + "placed within. A subject compared against a set it is not a member of is being "
                + "measured against a different question.");
        }

        // Exact base-ten arithmetic, then a declared scale so that two runs reaching the same
        // number by different orders of accumulation produce one canonical string.
        var numerator = ((2L * less) + equal) * 1m;
        var denominator = 2L * population.Count * 1m;

        return Math.Round(numerator / denominator, ResearchScoreDefinition.Precision, MidpointRounding.ToEven);
    }
}
