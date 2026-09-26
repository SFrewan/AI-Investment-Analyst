using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Reading the subject security's CUSIP and class out of a Schedule 13D/13G cover page.
/// </summary>
/// <remarks>
/// The fixtures below reproduce the shapes the real corpus actually contains - a plain
/// alphanumeric CUSIP, a space-grouped one, a header repetition, and the markup entities filers'
/// tooling emits - without embedding whole filings.
/// </remarks>
public sealed class ScheduleThirteenExtractorTests
{
    /// <summary>A: the ordinary cover page, exactly as fuboTV's Schedule prints it.</summary>
    [Fact]
    public void A_cover_page_yields_its_cusip_and_class()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(
            "<p>fuboTV Inc</p><p>(Name of Issuer)</p><p>Common Stock</p>"
            + "<p>(Title of Class of Securities)</p><p>35953D104</p><p>(CUSIP Number)</p>");

        Assert.Equal(ScheduleIdentifierOutcome.CusipPresent, reading.Outcome);
        Assert.Equal("35953D104", reading.Cusip!.Value);
        Assert.Equal("Common Stock", reading.ClassTitle);
    }

    /// <summary>A space-grouped CUSIP is the same CUSIP.</summary>
    [Fact]
    public void A_space_grouped_cusip_normalises()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(
            "Common Stock, $0.0001 par value (Title of Class&nbsp;of Securities) 918640 301 (CUSIP Number)");

        Assert.Equal(ScheduleIdentifierOutcome.CusipPresent, reading.Outcome);
        Assert.Equal("918640301", reading.Cusip!.Value);
        Assert.Equal("918640 301", reading.RawCusipText);
        Assert.Contains("par value", reading.ClassTitle!, StringComparison.Ordinal);
    }

    /// <summary>A hyphen-grouped CUSIP, as the JCTCF filing writes it.</summary>
    [Fact]
    public void A_hyphen_grouped_cusip_normalises()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read("CUSIP No. 47733C-20-7");

        Assert.Equal(ScheduleIdentifierOutcome.CusipPresent, reading.Outcome);
        Assert.Equal("47733C207", reading.Cusip!.Value);
    }

    /// <summary>The same CUSIP repeated in page headers is still one CUSIP.</summary>
    [Fact]
    public void A_repeated_cusip_is_not_a_multiple()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(
            "Common Stock (Title of Class of Securities) 384313508 (CUSIP Number) "
            + "... CUSIP No. 384313508 (1) Names of reporting persons BlackRock, Inc. "
            + "... CUSIP No. 384313508 (2) Check the appropriate box");

        Assert.Equal(ScheduleIdentifierOutcome.CusipPresent, reading.Outcome);
        Assert.Single(reading.AllValidCusips);
        Assert.Equal("384313508", reading.Cusip!.Value);
    }

    /// <summary>E: a schedule with no CUSIP yields none, and never an empty identifier.</summary>
    [Theory]
    [InlineData("Common Stock (Title of Class of Securities) (CUSIP Number)")]
    [InlineData("<p>Name of Issuer</p>")]
    [InlineData("")]
    [InlineData(null)]
    public void A_missing_cusip_is_missing(string? document)
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(document);

        Assert.Equal(ScheduleIdentifierOutcome.CusipMissing, reading.Outcome);
        Assert.Null(reading.Cusip);
        Assert.Empty(reading.AllValidCusips);
    }

    /// <summary>F: a CUSIP-shaped value that fails its checksum is malformed, not repaired.</summary>
    [Fact]
    public void A_bad_checksum_is_malformed()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read("CUSIP No. 384313509");

        Assert.Equal(ScheduleIdentifierOutcome.CusipMalformed, reading.Outcome);
        Assert.Null(reading.Cusip);
        Assert.Empty(reading.AllValidCusips);
    }

    /// <summary>I: two distinct valid CUSIPs with no class mapping is ambiguous, never the first.</summary>
    [Fact]
    public void Two_distinct_cusips_are_ambiguous()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(
            "CUSIP No. 384313508 and also CUSIP No. 35953D104");

        Assert.Equal(ScheduleIdentifierOutcome.CusipMultiple, reading.Outcome);
        Assert.Null(reading.Cusip);
        Assert.Equal(2, reading.AllValidCusips.Count);

        // Canonically ordered, so the reading does not depend on which appeared first.
        Assert.Equal(reading.AllValidCusips.OrderBy(v => v, StringComparer.Ordinal), reading.AllValidCusips);
    }

    /// <summary>
    /// A nine-character token far from any CUSIP label is not picked up.
    /// </summary>
    /// <remarks>
    /// This is what keeps an address, a share count or an exhibit reference from becoming an
    /// identifier. The CUSIP is found by its label, not by its shape.
    /// </remarks>
    [Fact]
    public void A_lookalike_token_away_from_the_label_is_ignored()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(
            "P.O. Box 300 Giddings, Texas 789421234 "
            + new string(' ', 400)
            + "739128106 (CUSIP Number)");

        Assert.Equal(ScheduleIdentifierOutcome.CusipPresent, reading.Outcome);
        Assert.Equal("739128106", reading.Cusip!.Value);
        Assert.Single(reading.AllValidCusips);
    }

    /// <summary>The reading does not depend on markup noise.</summary>
    [Fact]
    public void Markup_and_entities_do_not_change_the_reading()
    {
        var plain = ScheduleThirteenIdentifierExtractor.Read(
            "Common Stock (Title of Class of Securities) 739128106 (CUSIP Number)");

        var marked = ScheduleThirteenIdentifierExtractor.Read(
            "<div><span>Common Stock</span>&nbsp;<i>(Title of Class&#8199;of Securities)</i>"
            + "&nbsp;&nbsp;<b>739128106</b>&#8201;<span>(CUSIP Number)</span></div>");

        Assert.Equal(plain.Outcome, marked.Outcome);
        Assert.Equal(plain.Cusip!.Value, marked.Cusip!.Value);
    }

    /// <summary>
    /// The extracted CUSIP bridges to the ISIN the provider corpus publishes.
    /// </summary>
    /// <remarks>
    /// The end-to-end point of the stage, on a real pair: Powell's Schedule states 739128106, and
    /// the provider's row for that instrument carries US7391281067. The two were established from
    /// independent sources and agree.
    /// </remarks>
    [Fact]
    public void An_extracted_cusip_bridges_to_the_provider_isin()
    {
        var reading = ScheduleThirteenIdentifierExtractor.Read(
            "Common Stock, par value (Title of Class of Securities) 739128106 (CUSIP Number)");

        var isin = reading.Cusip!.ToUnitedStatesIsin();

        Assert.NotNull(isin);
        Assert.Equal("US7391281067", isin!.Value);

        var index = ProviderInstrumentIndex.Build(new[]
        {
            new ProviderInstrumentRow("POWL", "Powell Industries Inc", "NASDAQ", "USD", "Common Stock", "US7391281067"),
        });

        Assert.Equal(StableIdentifierMatchOutcome.SingleRow, index.Find(reading.Cusip, out var rows));
        Assert.Equal("POWL", rows.Single().Code);
    }

    /// <summary>The default outcome is missing.</summary>
    [Fact]
    public void The_default_outcome_is_missing()
    {
        Assert.Equal(ScheduleIdentifierOutcome.CusipMissing, default);
        Assert.Equal("ScheduleThirteenIdentifierExtractor@1", ScheduleThirteenIdentifierExtractor.ExtractorId);
    }
}
