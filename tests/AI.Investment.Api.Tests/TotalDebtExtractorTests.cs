using System.Reflection;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Reading the sealed canonical <c>TotalDebt</c> concept out of inline XBRL, and refusing the facts
/// that look like it and are not.
/// </summary>
/// <remarks>
/// The fixtures reproduce shapes the real corpus contains, including the debt note where the
/// instrument-dimensioned figure is larger than the consolidated balance beside it.
/// </remarks>
public sealed class TotalDebtExtractorTests
{
    private const string Combined = "us-gaap:DebtLongtermAndShorttermCombinedAmount";

    private const string LongTerm = "us-gaap:LongTermDebt";

    /// <summary>
    /// The extractor reads exactly the tags the sealed mapping names, in the sealed order.
    /// </summary>
    /// <remarks>
    /// This is the guard against the two failures that would matter most: substituting a different
    /// concept for the canonical one, and synthesising a total from components. Neither can be done
    /// without this test failing, because the tag list is read back out of the normalizer that owns
    /// the sealed definition rather than restated here.
    /// </remarks>
    [Fact]
    public void The_concepts_are_exactly_the_sealed_mapping()
    {
        var mappings = typeof(SecEdgarCompanyFactsNormalizer)
            .GetField("Mappings", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

        var sealedTags = (from object mapping in (System.Collections.IEnumerable)mappings
                          let type = mapping.GetType()
                          where (string)type.GetProperty("Attribute")!.GetValue(mapping)!
                              == FinancialFigures.TotalDebt
                          select (string[])type.GetProperty("Tags")!.GetValue(mapping)!).Single();

        Assert.Equal(sealedTags, TotalDebtExtractor.Concepts);
        Assert.Equal(FinancialFigures.TotalDebt, TotalDebtExtractor.Attribute);

        // The sealed definition is two alternatives. A third would be a redefinition.
        Assert.Equal(2, TotalDebtExtractor.Concepts.Count);
    }

    /// <summary>A: the ordinary case, one undimensioned balance.</summary>
    [Fact]
    public void An_undimensioned_fact_is_the_consolidated_balance()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31") + Fact("c1", LongTerm, "748,511", scale: "3"));

        Assert.Equal(TotalDebtOutcome.ConsolidatedPresent, reading.Outcome);
        Assert.Equal(748_511_000m, reading.Consolidated!.Amount);
        Assert.Equal(new DateOnly(2021, 12, 31), reading.Consolidated.AsOfDate);
        Assert.Equal("USD", reading.Consolidated.Currency);
        Assert.Equal(DebtFactScope.ConsolidatedEntity, reading.Consolidated.Scope);
    }

    /// <summary>
    /// F: the trap. An instrument-dimensioned fact must never become the consolidated balance.
    /// </summary>
    /// <remarks>
    /// Taken from a real filing, where the dimensioned figure is the larger of the two. Choosing
    /// first, largest or sum would each be wrong.
    /// </remarks>
    [Fact]
    public void An_instrument_dimensioned_fact_is_not_the_consolidated_balance()
    {
        var reading = TotalDebtExtractor.Read(
            Units()
            + Context("c1", "2021-12-31")
            + Context("c2", "2021-12-31", "us-gaap:DebtInstrumentAxis", "tyl:CreditAgreementsMember")
            + Fact("c1", LongTerm, "748,511", scale: "3")
            + Fact("c2", LongTerm, "1,355,000", scale: "3"));

        Assert.Equal(TotalDebtOutcome.ConsolidatedPresent, reading.Outcome);
        Assert.Equal(748_511_000m, reading.Consolidated!.Amount);

        var component = reading.AllFacts.Single(fact => fact.Amount == 1_355_000_000m);

        Assert.Equal(DebtFactScope.Dimensioned, component.Scope);
        Assert.Equal("us-gaap:DebtInstrumentAxis", component.Dimension);
    }

    /// <summary>A filing that tabulates debt only by instrument yields no consolidated balance.</summary>
    [Fact]
    public void A_dimensioned_only_filing_refuses()
    {
        var reading = TotalDebtExtractor.Read(
            Units()
            + Context("c2", "2021-12-31", "us-gaap:DebtInstrumentAxis", "tyl:CreditAgreementsMember")
            + Fact("c2", LongTerm, "1,355,000", scale: "3"));

        Assert.Equal(TotalDebtOutcome.DimensionedOnly, reading.Outcome);
        Assert.Null(reading.Consolidated);
    }

    /// <summary>
    /// B: the sealed tags are alternatives in preference order, and are never added together.
    /// </summary>
    [Fact]
    public void The_preferred_tag_wins_and_nothing_is_summed()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31")
            + Fact("c1", Combined, "900,000", scale: "3")
            + Fact("c1", LongTerm, "748,511", scale: "3"));

        Assert.Equal(TotalDebtOutcome.ConsolidatedPresent, reading.Outcome);
        Assert.Equal(900_000_000m, reading.Consolidated!.Amount);
        Assert.Equal("DebtLongtermAndShorttermCombinedAmount", reading.Consolidated.Concept);

        // The synthesis the sealed definition forbids would have produced this.
        Assert.NotEqual(1_648_511_000m, reading.Consolidated.Amount);
    }

    /// <summary>A concept the sealed definition does not name is never read, however similar.</summary>
    [Theory]
    [InlineData("us-gaap:LongTermDebtNoncurrent")]
    [InlineData("us-gaap:LongTermDebtCurrent")]
    [InlineData("us-gaap:ShortTermBorrowings")]
    [InlineData("us-gaap:Liabilities")]
    [InlineData("us-gaap:DebtCurrent")]
    public void A_concept_outside_the_sealed_definition_is_never_read(string concept)
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31") + Fact("c1", concept, "123,456", scale: "3"));

        Assert.Equal(TotalDebtOutcome.NoFact, reading.Outcome);
        Assert.Null(reading.Consolidated);
        Assert.Empty(reading.AllFacts);
    }

    /// <summary>The latest instant wins: a balance sheet carries last year's comparative beside it.</summary>
    [Fact]
    public void The_latest_instant_wins_over_the_comparative()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("prior", "2020-12-31") + Context("current", "2021-12-31")
            + Fact("prior", LongTerm, "600,000", scale: "3")
            + Fact("current", LongTerm, "748,511", scale: "3"));

        Assert.Equal(748_511_000m, reading.Consolidated!.Amount);
        Assert.Equal(new DateOnly(2021, 12, 31), reading.Consolidated.AsOfDate);
    }

    /// <summary>G: two undimensioned facts on one instant that disagree refuse rather than pick.</summary>
    [Fact]
    public void Conflicting_consolidated_facts_refuse()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31") + Context("c2", "2021-12-31")
            + Fact("c1", LongTerm, "748,511", scale: "3")
            + Fact("c2", LongTerm, "748,512", scale: "3"));

        Assert.Equal(TotalDebtOutcome.ConflictingConsolidatedFacts, reading.Outcome);
        Assert.Null(reading.Consolidated);
    }

    /// <summary>H: an equivalent duplicate is one fact reported twice, and collapses deterministically.</summary>
    [Fact]
    public void An_equivalent_duplicate_collapses()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31") + Context("c2", "2021-12-31")
            + Fact("c1", LongTerm, "748,511", scale: "3")
            + Fact("c2", LongTerm, "748,511", scale: "3"));

        Assert.Equal(TotalDebtOutcome.ConsolidatedPresent, reading.Outcome);
        Assert.Equal(748_511_000m, reading.Consolidated!.Amount);
    }

    /// <summary>The source currency is read and preserved, never assumed to be dollars.</summary>
    [Fact]
    public void A_foreign_currency_is_preserved_as_read()
    {
        var reading = TotalDebtExtractor.Read(
            Units("eur", "EUR") + Context("c1", "2021-12-31")
            + Fact("c1", LongTerm, "500,000", scale: "3", unit: "eur"));

        Assert.Equal(TotalDebtOutcome.ConsolidatedPresent, reading.Outcome);
        Assert.Equal("EUR", reading.Consolidated!.Currency);
        Assert.Equal(500_000_000m, reading.Consolidated.Amount);
    }

    /// <summary>One instant reported in two currencies is a conflict, not a conversion opportunity.</summary>
    [Fact]
    public void Two_currencies_on_one_instant_refuse()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Units("eur", "EUR") + Context("c1", "2021-12-31") + Context("c2", "2021-12-31")
            + Fact("c1", LongTerm, "500,000", scale: "3")
            + Fact("c2", LongTerm, "500,000", scale: "3", unit: "eur"));

        Assert.Equal(TotalDebtOutcome.ConflictingConsolidatedFacts, reading.Outcome);
        Assert.Null(reading.Consolidated);
    }

    /// <summary>A per-share or otherwise compound unit is not a currency and is refused.</summary>
    [Fact]
    public void A_ratio_unit_is_refused()
    {
        const string PerShare =
            "<xbrli:unit id=\"usdPerShare\"><xbrli:divide><xbrli:unitNumerator>"
            + "<xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unitNumerator><xbrli:unitDenominator>"
            + "<xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unitDenominator></xbrli:divide></xbrli:unit>";

        var reading = TotalDebtExtractor.Read(
            PerShare + Context("c1", "2021-12-31")
            + Fact("c1", LongTerm, "12.50", unit: "usdPerShare"));

        Assert.Equal(TotalDebtOutcome.UnitUnresolved, reading.Outcome);
        Assert.Null(reading.Consolidated);
    }

    /// <summary>N: a negative balance is refused, and never made positive.</summary>
    [Fact]
    public void A_negative_balance_is_refused_and_not_absolute_valued()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31")
            + Fact("c1", LongTerm, "748,511", scale: "3", sign: "-"));

        Assert.Equal(TotalDebtOutcome.InvalidValue, reading.Outcome);
        Assert.Null(reading.Consolidated);
        Assert.DoesNotContain(reading.AllFacts, fact => fact.Amount == 748_511_000m);
    }

    /// <summary>Zero and unreadable values are refused, never repaired.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("-1,000")]
    [InlineData("n/a")]
    [InlineData("")]
    public void An_unusable_value_is_refused(string value)
    {
        var reading = TotalDebtExtractor.Read(
            Units() + Context("c1", "2021-12-31") + Fact("c1", LongTerm, value));

        Assert.NotEqual(TotalDebtOutcome.ConsolidatedPresent, reading.Outcome);
        Assert.Null(reading.Consolidated);
    }

    /// <summary>A fact whose context has no instant cannot be dated, so it cannot be used.</summary>
    [Fact]
    public void A_fact_with_no_resolvable_instant_is_refused()
    {
        var reading = TotalDebtExtractor.Read(
            Units() + "<xbrli:context id=\"c1\"><xbrli:period></xbrli:period></xbrli:context>"
            + Fact("c1", LongTerm, "748,511", scale: "3"));

        Assert.Equal(TotalDebtOutcome.ContextUnresolved, reading.Outcome);
        Assert.Null(reading.Consolidated);
    }

    /// <summary>Reading does not depend on the order facts appear in.</summary>
    [Fact]
    public void The_reading_is_order_invariant()
    {
        const string C1 = "2021-12-31";

        var forward = TotalDebtExtractor.Read(
            Units() + Context("c1", C1)
            + Context("c2", C1, "us-gaap:DebtInstrumentAxis", "tyl:CreditAgreementsMember")
            + Context("prior", "2020-12-31")
            + Fact("c1", LongTerm, "748,511", scale: "3")
            + Fact("c2", LongTerm, "1,355,000", scale: "3")
            + Fact("prior", LongTerm, "600,000", scale: "3"));

        var reversed = TotalDebtExtractor.Read(
            Units() + Context("prior", "2020-12-31")
            + Context("c2", C1, "us-gaap:DebtInstrumentAxis", "tyl:CreditAgreementsMember")
            + Context("c1", C1)
            + Fact("prior", LongTerm, "600,000", scale: "3")
            + Fact("c2", LongTerm, "1,355,000", scale: "3")
            + Fact("c1", LongTerm, "748,511", scale: "3"));

        Assert.Equal(forward.Outcome, reversed.Outcome);
        Assert.Equal(forward.Consolidated!.Amount, reversed.Consolidated!.Amount);
        Assert.Equal(forward.AllFacts.Count, reversed.AllFacts.Count);
    }

    /// <summary>The defaults refuse.</summary>
    [Fact]
    public void The_defaults_refuse()
    {
        Assert.Equal(TotalDebtOutcome.NoFact, default);
        Assert.Equal(DebtFactScope.Unclassified, default);
        Assert.Equal(TotalDebtOutcome.NoFact, TotalDebtExtractor.Read(null).Outcome);
        Assert.Equal(TotalDebtOutcome.NoFact, TotalDebtExtractor.Read("   ").Outcome);
        Assert.Equal("TotalDebtExtractor@1", TotalDebtExtractor.ExtractorId);
    }

    // ---- fixtures -------------------------------------------------------------------------------

    private static string Units(string id = "usd", string code = "USD") =>
        $"<xbrli:unit id=\"{id}\"><xbrli:measure>iso4217:{code}</xbrli:measure></xbrli:unit>";

    private static string Context(string id, string instant, string? dimension = null, string? member = null)
    {
        var segment = dimension is null
            ? string.Empty
            : $"<xbrli:segment><xbrldi:explicitMember dimension=\"{dimension}\">{member}</xbrldi:explicitMember></xbrli:segment>";

        return $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier>0000860731</xbrli:identifier>{segment}"
            + $"</xbrli:entity><xbrli:period><xbrli:instant>{instant}</xbrli:instant></xbrli:period></xbrli:context>";
    }

    private static string Fact(
        string contextRef, string concept, string value,
        string scale = "0", string? sign = null, string unit = "usd")
    {
        var signAttr = sign is null ? string.Empty : $" sign=\"{sign}\"";

        return $"<ix:nonFraction unitRef=\"{unit}\" contextRef=\"{contextRef}\" decimals=\"-3\" "
            + $"name=\"{concept}\" format=\"ixt:num-dot-decimal\" scale=\"{scale}\"{signAttr}>{value}</ix:nonFraction>";
    }
}
