using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Reading <c>dei:EntityCommonStockSharesOutstanding</c> out of inline XBRL, and refusing the
/// facts that look like it and are not.
/// </summary>
/// <remarks>
/// The fixtures reproduce shapes the real corpus contains, including the two-fact cover page where
/// one context is undimensioned and the other is a subsidiary.
/// </remarks>
public sealed class SharesOutstandingExtractorTests
{
    private const string Concept = "dei:EntityCommonStockSharesOutstanding";

    /// <summary>The ordinary case: one undimensioned fact on one instant.</summary>
    [Fact]
    public void An_undimensioned_fact_is_the_issuer_total()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("c1", "2022-02-17") + Fact("c1", "64,770,730"));

        Assert.Equal(SharesOutstandingOutcome.EntityTotalPresent, reading.Outcome);
        Assert.Equal(64_770_730m, reading.EntityTotal!.Shares);
        Assert.Equal(new DateOnly(2022, 2, 17), reading.EntityTotal.AsOfDate);
        Assert.Equal(SharesFactScope.EntityTotal, reading.EntityTotal.Scope);
    }

    /// <summary>
    /// The trap: a subsidiary-dimensioned fact must never become the issuer total.
    /// </summary>
    /// <remarks>
    /// Taken from a real filing. 64,770,730 is undimensioned and 689,437 sits on
    /// <c>srt:ConsolidatedEntitiesAxis</c>. Choosing first, largest or sum would each be wrong.
    /// </remarks>
    [Fact]
    public void A_subsidiary_dimensioned_fact_is_not_the_issuer_total()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("c1", "2022-02-17")
            + Context("c2", "2022-02-17", "srt:ConsolidatedEntitiesAxis", "srt:SubsidiariesMember")
            + Fact("c1", "64,770,730")
            + Fact("c2", "689,437"));

        Assert.Equal(SharesOutstandingOutcome.EntityTotalPresent, reading.Outcome);
        Assert.Equal(64_770_730m, reading.EntityTotal!.Shares);

        // The other fact is kept, classified, and is not a share class either.
        var other = reading.AllFacts.Single(f => f.Shares == 689_437m);

        Assert.Equal(SharesFactScope.OtherDimension, other.Scope);
        Assert.Empty(reading.ClassFacts);
    }

    /// <summary>Class-dimensioned facts are classes, returned separately and never summed here.</summary>
    [Fact]
    public void Class_dimensioned_facts_are_returned_as_classes()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("a", "2023-03-01", "us-gaap:StatementClassOfStockAxis", "us-gaap:CommonClassAMember")
            + Context("b", "2023-03-01", "us-gaap:StatementClassOfStockAxis", "us-gaap:CommonClassBMember")
            + Fact("a", "10,000,000") + Fact("b", "2,500,000"));

        Assert.Equal(SharesOutstandingOutcome.ClassFactsOnly, reading.Outcome);
        Assert.Null(reading.EntityTotal);
        Assert.Equal(2, reading.ClassFacts.Count);
        Assert.All(reading.ClassFacts, fact => Assert.Equal(SharesFactScope.ShareClass, fact.Scope));
    }

    /// <summary>Two disagreeing undimensioned facts on one instant refuse rather than pick.</summary>
    [Fact]
    public void Conflicting_entity_totals_refuse()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("c1", "2022-02-17") + Context("c2", "2022-02-17")
            + Fact("c1", "64,770,730") + Fact("c2", "64,770,731"));

        Assert.Equal(SharesOutstandingOutcome.ConflictingEntityTotals, reading.Outcome);
        Assert.Null(reading.EntityTotal);
    }

    /// <summary>The later instant wins when a filing restates its cover-page count.</summary>
    [Fact]
    public void The_latest_instant_wins()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("old", "2022-02-17") + Context("new", "2022-05-02")
            + Fact("old", "64,770,730") + Fact("new", "65,000,000"));

        Assert.Equal(SharesOutstandingOutcome.EntityTotalPresent, reading.Outcome);
        Assert.Equal(65_000_000m, reading.EntityTotal!.Shares);
        Assert.Equal(new DateOnly(2022, 5, 2), reading.EntityTotal.AsOfDate);
    }

    /// <summary>A reporting scale is applied, in decimal.</summary>
    [Fact]
    public void A_reporting_scale_is_applied()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("c1", "2024-01-31") + Fact("c1", "12.5", scale: "6"));

        Assert.Equal(SharesOutstandingOutcome.EntityTotalPresent, reading.Outcome);
        Assert.Equal(12_500_000m, reading.EntityTotal!.Shares);
    }

    /// <summary>Zero, negative and unusable values are refused, never repaired.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("-1,000")]
    [InlineData("n/a")]
    [InlineData("")]
    public void An_unusable_value_is_refused(string value)
    {
        var reading = SharesOutstandingExtractor.Read(Context("c1", "2024-01-31") + Fact("c1", value));

        Assert.NotEqual(SharesOutstandingOutcome.EntityTotalPresent, reading.Outcome);
        Assert.Null(reading.EntityTotal);
    }

    /// <summary>A negative sign attribute is honoured, and then refused as a share count.</summary>
    [Fact]
    public void A_negative_signed_value_is_refused()
    {
        var reading = SharesOutstandingExtractor.Read(
            Context("c1", "2024-01-31") + Fact("c1", "1,000", sign: "-"));

        Assert.Null(reading.EntityTotal);
    }

    /// <summary>A fact whose context has no instant cannot be dated, so it cannot be used.</summary>
    [Fact]
    public void A_fact_with_no_resolvable_instant_is_refused()
    {
        var reading = SharesOutstandingExtractor.Read(
            "<xbrli:context id=\"c1\"><xbrli:period></xbrli:period></xbrli:context>"
            + Fact("c1", "1,000,000"));

        Assert.Equal(SharesOutstandingOutcome.ContextUnresolved, reading.Outcome);
        Assert.Null(reading.EntityTotal);
    }

    /// <summary>A: the EPS weighted-average concepts are a different fact and are never read.</summary>
    [Theory]
    [InlineData("us-gaap:WeightedAverageNumberOfSharesOutstandingBasic")]
    [InlineData("us-gaap:WeightedAverageNumberOfDilutedSharesOutstanding")]
    public void An_eps_weighted_average_concept_is_never_read(string concept)
    {
        var document = Context("c1", "2024-01-31")
            + $"<ix:nonFraction unitRef=\"shares\" contextRef=\"c1\" name=\"{concept}\" scale=\"0\">99,999,999</ix:nonFraction>";

        var reading = SharesOutstandingExtractor.Read(document);

        Assert.Equal(SharesOutstandingOutcome.NoFact, reading.Outcome);
        Assert.Null(reading.EntityTotal);
        Assert.Empty(reading.AllFacts);
    }

    /// <summary>Reading does not depend on the order facts appear in.</summary>
    [Fact]
    public void The_reading_is_order_invariant()
    {
        var forward = SharesOutstandingExtractor.Read(
            Context("c1", "2022-02-17")
            + Context("c2", "2022-02-17", "srt:ConsolidatedEntitiesAxis", "srt:SubsidiariesMember")
            + Fact("c1", "64,770,730") + Fact("c2", "689,437"));

        var reversed = SharesOutstandingExtractor.Read(
            Context("c2", "2022-02-17", "srt:ConsolidatedEntitiesAxis", "srt:SubsidiariesMember")
            + Context("c1", "2022-02-17")
            + Fact("c2", "689,437") + Fact("c1", "64,770,730"));

        Assert.Equal(forward.Outcome, reversed.Outcome);
        Assert.Equal(forward.EntityTotal!.Shares, reversed.EntityTotal!.Shares);
    }

    /// <summary>The defaults refuse.</summary>
    [Fact]
    public void The_defaults_refuse()
    {
        Assert.Equal(SharesOutstandingOutcome.NoFact, default);
        Assert.Equal(SharesFactScope.Unclassified, default);
        Assert.Equal(SharesOutstandingOutcome.NoFact, SharesOutstandingExtractor.Read(null).Outcome);
        Assert.Equal("SharesOutstandingExtractor@1", SharesOutstandingExtractor.ExtractorId);
    }

    // ---- fixtures -------------------------------------------------------------------------------

    private static string Context(string id, string instant, string? dimension = null, string? member = null)
    {
        var segment = dimension is null
            ? string.Empty
            : $"<xbrli:segment><xbrldi:explicitMember dimension=\"{dimension}\">{member}</xbrldi:explicitMember></xbrli:segment>";

        return $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier>0001040971</xbrli:identifier>{segment}"
            + $"</xbrli:entity><xbrli:period><xbrli:instant>{instant}</xbrli:instant></xbrli:period></xbrli:context>";
    }

    private static string Fact(string contextRef, string value, string scale = "0", string? sign = null)
    {
        var signAttr = sign is null ? string.Empty : $" sign=\"{sign}\"";

        return $"<ix:nonFraction unitRef=\"shares\" contextRef=\"{contextRef}\" decimals=\"INF\" "
            + $"name=\"{Concept}\" format=\"ixt:num-dot-decimal\" scale=\"{scale}\"{signAttr}>{value}</ix:nonFraction>";
    }
}
