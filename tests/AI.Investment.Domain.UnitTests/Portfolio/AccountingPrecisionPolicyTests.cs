using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Portfolio;

/// <summary>
/// PAPER-PRECISION-1: AccountingPrecisionPolicyV1 - residual-preserving cost relief at 4 dp, ToEven, a full close relieving
/// the rest. Conservation (relieved + remaining = previous) is exact at every step; nothing is approximated.
/// </summary>
public sealed class AccountingPrecisionPolicyTests
{
    private static readonly Currency Usd = Currency.Usd;

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    private static bool FourDp(decimal value) => decimal.Round(value, 4) == value;

    /// <summary>The PAPER-ENABLEMENT-1 finding: 10 of 70 at 7007.</summary>
    [Fact]
    public void Ten_of_seventy_relieves_exactly_1001_and_the_old_factor_first_form_was_the_defect()
    {
        // The defect, kept visible: dividing first truncates 10/70 at 28 digits, and the product is not a 4-dp amount.
        var oldForm = M(7007m).MultiplyBy(10m / 70m).Amount;
        Assert.False(FourDp(oldForm));
        Assert.NotEqual(1001m, oldForm);

        Assert.Equal(M(1001m), AccountingPrecisionPolicyV1.RelievedCost(M(7007m), 70m, 10m));

        var position = Position.Flat("CPA", Usd).Acquire(70m, M(7007m)).Dispose(10m, M(1078.92m));

        Assert.Equal((60m, 6006m, 77.92m), (position.Quantity, position.CostBasis.Amount, position.RealisedPnL.Amount));
        Assert.True(FourDp(position.CostBasis.Amount) && FourDp(position.RealisedPnL.Amount));
    }

    [Theory]
    [InlineData(7000.007, "1,3,7,10,11,13")]
    [InlineData(1000, "1,1,1,1,1,1")]
    [InlineData(100.03, "3,13,29")]
    [InlineData(0.0007, "1,2,3,4,5,6")]
    public void Repeated_partial_sales_conserve_cost_exactly_and_the_close_absorbs_the_residual(decimal cost, string sales)
    {
        var held = 70m;
        var carrying = M(cost);
        var original = carrying;
        var relievedTotal = M(0m);

        foreach (var sold in sales.Split(',').Select(s => decimal.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).Append(-1m))
        {
            var quantity = sold < 0m ? held : sold;
            var relieved = AccountingPrecisionPolicyV1.RelievedCost(carrying, held, quantity);
            var remaining = carrying.Subtract(relieved);

            Assert.Equal(carrying, relieved.Add(remaining));
            Assert.True(FourDp(relieved.Amount) && FourDp(remaining.Amount));
            Assert.True(relieved.Amount >= 0m && remaining.Amount >= 0m);

            relievedTotal = relievedTotal.Add(relieved);
            carrying = remaining;
            held -= quantity;
        }

        Assert.Equal((0m, 0m), (held, carrying.Amount));
        Assert.Equal(original, relievedTotal);
    }

    [Fact]
    public void A_position_sold_in_any_order_ends_with_the_same_total_realised_result()
    {
        static Position Sell(params decimal[] quantities)
        {
            var position = Position.Flat("CPA", Usd).Acquire(70m, M(7000.007m));

            foreach (var q in quantities)
            {
                position = position.Dispose(q, M(q * 101.0001m));
            }

            return position;
        }

        var a = Sell(10m, 20m, 40m);
        var b = Sell(20m, 10m, 40m);

        // Intermediate reliefs may differ by deterministic rounding; the totals cannot, because the close relieves the rest.
        Assert.Equal(M(1000.001m), AccountingPrecisionPolicyV1.RelievedCost(M(7000.007m), 70m, 10m));
        Assert.Equal(M(2000.002m), AccountingPrecisionPolicyV1.RelievedCost(M(7000.007m), 70m, 20m));
        Assert.Equal((0m, 0m), (a.Quantity, a.CostBasis.Amount));
        Assert.Equal(a.RealisedPnL, b.RealisedPnL);
        Assert.Equal(70m * 101.0001m - 7000.007m, a.RealisedPnL.Amount);
    }

    [Fact]
    public void A_one_unit_residual_never_becomes_phantom_or_negative_cost()
    {
        // 0.0001 over 3 units: selling 2 rounds 0.0000667 up to the whole 0.0001 - never past it - and the last unit carries 0.
        var position = Position.Flat("CPA", Usd).Acquire(3m, M(0.0001m));
        position = position.Dispose(2m, M(0.0002m));
        Assert.Equal((1m, 0m), (position.Quantity, position.CostBasis.Amount));
        Assert.True(position.CostBasis.Amount >= 0m);
        position = position.Dispose(1m, M(0.0001m));
        Assert.Equal((0m, 0m), (position.Quantity, position.CostBasis.Amount));
        Assert.Equal(0.0003m - 0.0001m, position.RealisedPnL.Amount);

        for (var held = 2; held <= 9; held++)
        {
            var c = M(0.0001m);
            Assert.True(AccountingPrecisionPolicyV1.RelievedCost(c, held, 1m).Amount <= c.Amount);
        }
    }

    [Fact]
    public void Midpoints_round_to_even_not_away_from_zero()
    {
        // 0.0005 x 1 / 2 = 0.00025 -> 0.0002 (ToEven); AwayFromZero would give 0.0003.
        Assert.Equal(M(0.0002m), AccountingPrecisionPolicyV1.RelievedCost(M(0.0005m), 2m, 1m));
        // 0.0007 x 1 / 2 = 0.00035 -> 0.0004 (ToEven).
        Assert.Equal(M(0.0004m), AccountingPrecisionPolicyV1.RelievedCost(M(0.0007m), 2m, 1m));
        Assert.Equal(MidpointRounding.ToEven, AccountingPrecisionPolicyV1.Rounding);
        Assert.Equal(("accounting-precision@1", 4, 8), (AccountingPrecisionPolicyV1.Version, AccountingPrecisionPolicyV1.AmountScale, AccountingPrecisionPolicyV1.QuantityScale));
    }

    [Fact]
    public void Boundary_values_are_exact_and_out_of_range_values_are_not_representable()
    {
        var huge = M(AccountingPrecisionPolicyV1.MaxAmount);
        var relieved = AccountingPrecisionPolicyV1.RelievedCost(huge, 3m, 1m);
        Assert.Equal(huge, relieved.Add(huge.Subtract(relieved)));
        Assert.True(AccountingPrecisionPolicyV1.IsRepresentableAmount(relieved.Amount));

        var tiny = AccountingPrecisionPolicyV1.RelievedCost(M(0.0001m), 9_999_999_999m, 0.00000001m);
        Assert.Equal(0m, tiny.Amount);

        Assert.True(AccountingPrecisionPolicyV1.IsRepresentableAmount(AccountingPrecisionPolicyV1.MaxAmount));
        Assert.False(AccountingPrecisionPolicyV1.IsRepresentableAmount(AccountingPrecisionPolicyV1.MaxAmount + 0.0001m));
        Assert.False(AccountingPrecisionPolicyV1.IsRepresentableAmount(0.00001m));
        Assert.True(AccountingPrecisionPolicyV1.IsRepresentableQuantity(AccountingPrecisionPolicyV1.MaxQuantity));
        Assert.False(AccountingPrecisionPolicyV1.IsRepresentableQuantity(AccountingPrecisionPolicyV1.MaxQuantity + 0.00000001m));
        Assert.False(AccountingPrecisionPolicyV1.IsRepresentableQuantity(0.000000001m));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(11, 10)]
    [InlineData(1, 0)]
    public void Invalid_disposals_are_refused(decimal sold, decimal held)
    {
        Assert.Throws<DomainValidationException>(() => AccountingPrecisionPolicyV1.RelievedCost(M(100m), held, sold));
    }

    [Fact]
    public void Negative_carrying_cost_is_refused_for_the_long_only_model()
    {
        Assert.Throws<DomainRuleViolationException>(() => AccountingPrecisionPolicyV1.RelievedCost(M(-1m), 10m, 1m));
    }

    [Fact]
    public void Five_hundred_seeded_random_histories_conserve_cost_exactly()
    {
        var random = new Random(20261123);

        for (var trial = 0; trial < 500; trial++)
        {
            var units = random.Next(2, 400);
            var position = Position.Flat("CPA", Usd).Acquire(units, M(random.Next(1, 10_000_000) / 10_000m));
            var acquired = position.CostBasis;
            var relieved = M(0m);

            while (position.Quantity > 0m)
            {
                var sold = Math.Min(position.Quantity, random.Next(1, units));
                var before = position.CostBasis;
                var expected = AccountingPrecisionPolicyV1.RelievedCost(before, position.Quantity, sold);
                position = position.Dispose(sold, M(sold));

                Assert.Equal(before, expected.Add(position.CostBasis));
                Assert.True(FourDp(position.CostBasis.Amount) && position.CostBasis.Amount >= 0m);
                relieved = relieved.Add(expected);
            }

            Assert.Equal(0m, position.CostBasis.Amount);
            Assert.Equal(acquired, relieved);
            Assert.Equal(M(units).Subtract(acquired), position.RealisedPnL);
        }
    }
}
