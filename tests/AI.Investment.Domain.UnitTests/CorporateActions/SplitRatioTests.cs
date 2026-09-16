using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Exceptions;
using Xunit;

namespace AI.Investment.Domain.UnitTests.CorporateActions;

/// <summary>
/// The ratio: two exact halves, a stated orientation, and no floating point anywhere.
/// </summary>
public sealed class SplitRatioTests
{
    [Fact]
    public void A_two_for_one_keeps_both_halves_as_stated()
    {
        var ratio = SplitRatio.Create(2m, 1m);

        Assert.Equal(2m, ratio.NewShares);
        Assert.Equal(1m, ratio.OldShares);
        Assert.False(ratio.IsReverse);
        Assert.Equal("2/1", ratio.Canonical);
    }

    [Fact]
    public void A_one_for_eight_reverse_split_is_the_smaller_numerator_never_a_negative()
    {
        var ratio = SplitRatio.Create(1m, 8m);

        Assert.Equal(1m, ratio.NewShares);
        Assert.Equal(8m, ratio.OldShares);
        Assert.True(ratio.IsReverse);
        Assert.Equal("1/8", ratio.Canonical);
    }

    /// <summary>
    /// The reason the type holds two numbers. One-for-three has no exact decimal quotient, so a
    /// model that stored the quotient would round on the way in, permanently and invisibly.
    /// </summary>
    [Fact]
    public void A_one_for_three_survives_exactly_which_a_stored_quotient_could_not()
    {
        var ratio = SplitRatio.Create(1m, 3m);

        Assert.Equal(1m, ratio.NewShares);
        Assert.Equal(3m, ratio.OldShares);

        // The quotient the old representation would have kept is not exact...
        var quotient = 1m / 3m;
        Assert.NotEqual(1m, quotient * 3m);

        // ...while the halves restate the count exactly.
        Assert.Equal(1m, ratio.NewShares * 3m / ratio.OldShares);
    }

    [Fact]
    public void Orientation_is_never_ambiguous()
    {
        // The same two numbers the other way round are a different event, and say so.
        Assert.False(SplitRatio.Create(8m, 1m).IsReverse);
        Assert.True(SplitRatio.Create(1m, 8m).IsReverse);
        Assert.NotEqual(SplitRatio.Create(8m, 1m), SplitRatio.Create(1m, 8m));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-2, 1)]
    [InlineData(1, -2)]
    [InlineData(0, 0)]
    public void A_zero_or_negative_half_is_refused(decimal newShares, decimal oldShares)
    {
        Assert.Throws<DomainValidationException>(() => SplitRatio.Create(newShares, oldShares));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(2.5, 2.5)]
    public void A_ratio_of_one_to_one_is_refused_because_it_restates_nothing(decimal newShares, decimal oldShares)
    {
        Assert.Throws<DomainRuleViolationException>(() => SplitRatio.Create(newShares, oldShares));
    }

    [Fact]
    public void Record_equality_compares_the_halves_as_stated()
    {
        // Different statements, even though they are the same proportion. This matters: the
        // fingerprint is folded from the canonical text, and 2/1 must not collide with 4/2.
        Assert.NotEqual(SplitRatio.Create(2m, 1m), SplitRatio.Create(4m, 2m));
        Assert.NotEqual(SplitRatio.Create(2m, 1m).Canonical, SplitRatio.Create(4m, 2m).Canonical);
    }

    [Fact]
    public void Proportion_comparison_is_cross_multiplied_so_nothing_is_reduced_or_rounded()
    {
        Assert.True(SplitRatio.Create(2m, 1m).HasSameProportionAs(SplitRatio.Create(4m, 2m)));
        Assert.True(SplitRatio.Create(1m, 3m).HasSameProportionAs(SplitRatio.Create(2m, 6m)));
        Assert.False(SplitRatio.Create(2m, 1m).HasSameProportionAs(SplitRatio.Create(3m, 1m)));
        Assert.False(SplitRatio.Create(2m, 1m).HasSameProportionAs(null));
    }

    /// <summary>
    /// The vendor's own text, which is what the existing splits normaliser reads.
    /// </summary>
    [Theory]
    [InlineData("4.000000/1.000000", 4, 1)]
    [InlineData("1.000000/8.000000", 1, 8)]
    [InlineData("3/2", 3, 2)]
    public void The_vendor_new_over_old_text_parses(string text, decimal newShares, decimal oldShares)
    {
        Assert.True(SplitRatio.TryParse(text, out var ratio));
        Assert.Equal(newShares, ratio!.NewShares);
        Assert.Equal(oldShares, ratio.OldShares);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("4")]
    [InlineData("/1")]
    [InlineData("4/")]
    [InlineData("0/1")]
    [InlineData("4/0")]
    [InlineData("-4/1")]
    [InlineData("1/1")]
    [InlineData("four/one")]
    public void An_unreadable_or_meaningless_ratio_returns_false_rather_than_throwing(string? text)
    {
        Assert.False(SplitRatio.TryParse(text, out var ratio));
        Assert.Null(ratio);
    }

    /// <summary>
    /// The canonical text is hashed into a fingerprint, so it must not vary with the host's
    /// formatting conventions: a decimal separator that changed with the machine would make the
    /// same vendor row look like a new claim on a different host.
    /// </summary>
    /// <remarks>
    /// This asserts the produced text rather than switching culture, because the solution builds
    /// with <c>InvariantGlobalization</c> and no other culture can be constructed in this process -
    /// <c>new CultureInfo("de-DE")</c> throws <c>CultureNotFoundException</c>. That setting is the
    /// first line of defence; the explicit <c>InvariantCulture</c> in <c>Canonical</c> is the second,
    /// and it is the one that would still hold if the setting were ever relaxed.
    /// </remarks>
    /// <summary>
    /// A decimal remembers its scale, and the database column hands back the padded form. If the
    /// canonical text carried that scale, the same claim would fingerprint differently before and
    /// after a round-trip, and re-ingesting it would look like a new claim instead of a duplicate.
    /// </summary>
    [Theory]
    [InlineData("1", "3")]
    [InlineData("1.0000000000", "3.0000000000")]
    [InlineData("1.00", "3.000")]
    public void The_canonical_text_does_not_depend_on_the_decimal_scale(string newShares, string oldShares)
    {
        var ratio = SplitRatio.Create(
            decimal.Parse(newShares, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(oldShares, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal("1/3", ratio.Canonical);
    }

    [Fact]
    public void A_fractional_ratio_keeps_its_significant_digits()
    {
        Assert.Equal("1.5/1", SplitRatio.Create(1.50000m, 1.0m).Canonical);
        Assert.Equal("0.125/1", SplitRatio.Create(0.1250000m, 1m).Canonical);
        Assert.Equal("7/2", SplitRatio.Create(7.000m, 2.00m).Canonical);
    }

    [Fact]
    public void The_canonical_text_uses_an_invariant_decimal_separator()
    {
        Assert.Equal("1.5/1", SplitRatio.Create(1.5m, 1m).Canonical);
        Assert.Equal("0.125/1", SplitRatio.Create(0.125m, 1m).Canonical);

        Assert.DoesNotContain(",", SplitRatio.Create(1.5m, 1m).Canonical, StringComparison.Ordinal);
    }
}
