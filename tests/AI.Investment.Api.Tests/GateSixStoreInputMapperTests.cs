using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Sources;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That stored rows become evaluation inputs exactly as the sealed review and the production reader would read them -
/// database-free, with every branch that can change an evaluation covered.
/// </summary>
public sealed class GateSixStoreInputMapperTests
{
    private const string Price = ObservationDeduplication.PriceAttribute;
    private const string Split = ObservationDeduplication.SplitAttribute;

    private static readonly DateOnly SpanFrom = new(2024, 1, 1);
    private static readonly DateOnly SpanTo = new(2024, 1, 31);

    private static readonly GateSixMember Ready = new("0000000001", true, "AAA.US", "Common Stock", SpanFrom, SpanTo);

    [Fact]
    public void Numeric_price_rows_become_ordered_closes_and_sessions()
    {
        var mapping = Map([Ready], [Row(Price, "2024-01-03", "10.5"), Row(Price, "2024-01-02", "10"), Row(Price, "2024-01-04", "11")], [Succeeded("AAA.US")]);

        var input = Assert.Single(mapping.Inputs);
        Assert.Equal([10m, 10.5m, 11m], input.Closes.Select(c => c.Close));
        Assert.Equal([At("2024-01-02"), At("2024-01-03"), At("2024-01-04")], input.Closes.Select(c => c.SessionCloseUtc));
        Assert.Equal([D("2024-01-02"), D("2024-01-03"), D("2024-01-04")], input.Sessions);
        Assert.True(input.WasRequested);
    }

    /// <summary>
    /// The sealed review holds every stored close's date as a session whatever its value kind; the production reader
    /// judges numbers only. A non-numeric row is therefore a session without a close - and it is counted.
    /// </summary>
    [Fact]
    public void A_non_numeric_price_row_is_a_session_without_a_close_and_is_counted()
    {
        var mapping = Map([Ready], [Row(Price, "2024-01-02", "10"), Row(Price, "2024-01-03", "n/a", ObservationValueKind.Text)], [Succeeded("AAA.US")]);

        var input = Assert.Single(mapping.Inputs);
        Assert.Equal([D("2024-01-02"), D("2024-01-03")], input.Sessions);
        Assert.Equal([10m], input.Closes.Select(c => c.Close));
        Assert.Equal(1, mapping.Diagnostics.NonNumericPriceRows);
    }

    [Fact]
    public void A_numeric_row_that_does_not_hold_a_number_stops_the_mapping()
    {
        Assert.Throws<InvalidOperationException>(() => Map([Ready], [Row(Price, "2024-01-02", "ten")], [Succeeded("AAA.US")]));
        Assert.Throws<InvalidOperationException>(() => Map([Ready], [Row(Split, "2024-01-02", "")], [Succeeded("AAA.US")]));
    }

    [Fact]
    public void Two_rows_at_one_instant_resolve_to_the_latest_published_then_the_latest_retrieved()
    {
        var instant = At("2024-01-02");

        var mapping = Map(
            [Ready],
            [
                Row(Price, instant, "10", published: instant.AddHours(1), retrieved: instant.AddDays(3)),
                Row(Price, instant, "12", published: instant.AddHours(2), retrieved: instant.AddDays(1)),
                Row(Price, instant, "11", published: instant.AddHours(2), retrieved: instant.AddDays(2)),
            ],
            [Succeeded("AAA.US")]);

        var input = Assert.Single(mapping.Inputs);
        Assert.Equal([11m], input.Closes.Select(c => c.Close));
        Assert.Equal([D("2024-01-02")], input.Sessions);
        Assert.Equal(2, mapping.Diagnostics.PriceRowsSupersededAtSameInstant);
    }

    [Fact]
    public void An_exact_tie_resolves_deterministically_whatever_the_row_order()
    {
        var instant = At("2024-01-02");
        List<GateSixStoredObservationRow> rows = [Row(Price, instant, "12"), Row(Price, instant, "11")];

        var forward = Assert.Single(Map([Ready], rows, [Succeeded("AAA.US")]).Inputs).Closes.Single().Close;
        var reversed = Assert.Single(Map([Ready], [.. rows.AsEnumerable().Reverse()], [Succeeded("AAA.US")]).Inputs).Closes.Single().Close;

        Assert.Equal(forward, reversed);
    }

    [Fact]
    public void Two_instants_on_one_date_are_one_session_and_two_closes_as_the_reader_and_the_review_hold_them()
    {
        var mapping = Map([Ready], [Row(Price, At("2024-01-02"), "10"), Row(Price, At("2024-01-02").AddHours(-1), "10.1")], [Succeeded("AAA.US")]);

        var input = Assert.Single(mapping.Inputs);
        Assert.Equal([D("2024-01-02")], input.Sessions);
        Assert.Equal(2, input.Closes.Count);
    }

    [Fact]
    public void Splits_are_keyed_by_the_same_identifier_and_never_add_sessions()
    {
        var mapping = Map(
            [Ready],
            [Row(Price, "2024-01-02", "10"), Row(Split, "2024-01-05", "0.125"), Row(Split, "2024-01-05", "0.125", identifier: "BBB.US"), Row(Split, "2024-01-06", "x", ObservationValueKind.Text)],
            [Succeeded("AAA.US")]);

        var input = Assert.Single(mapping.Inputs);
        Assert.Equal([0.125m], input.Splits.Select(s => s.Ratio));
        Assert.Equal([At("2024-01-05")], input.Splits.Select(s => s.EffectiveAtUtc));
        Assert.Equal([D("2024-01-02")], input.Sessions);
        Assert.Equal(1, mapping.Diagnostics.NonNumericSplitRows);
    }

    [Fact]
    public void Rows_without_an_identifier_or_under_another_attribute_are_not_inputs()
    {
        var mapping = Map(
            [Ready],
            [Row(Price, "2024-01-02", "10", identifier: null), Row("security.volume", "2024-01-02", "5000")],
            [Succeeded("AAA.US")]);

        var input = Assert.Single(mapping.Inputs);
        Assert.Empty(input.Closes);
        Assert.Empty(input.Sessions!);
        Assert.Equal(1, mapping.Diagnostics.RowsWithoutIdentifier);
        Assert.Equal(1, mapping.Diagnostics.PriceRows);
    }

    [Fact]
    public void A_member_with_no_stored_rows_has_empty_inputs_and_keeps_its_request_state()
    {
        var input = Assert.Single(Map([Ready], [], [Succeeded("AAA.US")]).Inputs);

        Assert.Empty(input.Closes);
        Assert.Empty(input.Splits);
        Assert.Empty(input.Sessions!);
        Assert.True(input.WasRequested);
    }

    [Fact]
    public void Only_a_succeeded_market_prices_run_naming_the_symbol_marks_it_requested()
    {
        GateSixIngestionRunRow[] runs =
        [
            new("AAA.US", DataCategory.MarketPrices, IngestionOutcome.Failed),
            new("AAA.US", DataCategory.MarketPrices, IngestionOutcome.Refused),
            new("AAA.US", DataCategory.MarketPrices, IngestionOutcome.PartiallySucceeded),
            new(null, DataCategory.MarketPrices, IngestionOutcome.Succeeded),
            new("BBB.US", DataCategory.MarketPrices, IngestionOutcome.Succeeded),
        ];

        Assert.False(Assert.Single(Map([Ready], [], runs).Inputs).WasRequested);

        var otherCategory = Enum.GetValues<DataCategory>().First(c => c != DataCategory.MarketPrices);
        Assert.False(Assert.Single(Map([Ready], [], [new("AAA.US", otherCategory, IngestionOutcome.Succeeded)]).Inputs).WasRequested);

        Assert.True(Assert.Single(Map([Ready], [], [.. runs, Succeeded("AAA.US")]).Inputs).WasRequested);
    }

    [Fact]
    public void A_member_that_is_not_ready_or_has_no_symbol_holds_nothing_whatever_is_stored()
    {
        var notReady = Ready with { Cik = "0000000002", Ready = false };
        var noSymbol = Ready with { Cik = "0000000003", Symbol = null };

        var mapping = Map([notReady, noSymbol], [Row(Price, "2024-01-02", "10"), Row(Split, "2024-01-02", "2")], [Succeeded("AAA.US")]);

        foreach (var input in mapping.Inputs)
        {
            Assert.Empty(input.Closes);
            Assert.Empty(input.Splits);
            Assert.Empty(input.Sessions!);
            Assert.False(input.WasRequested);
        }
    }

    [Fact]
    public void Members_keep_their_span_and_order_and_the_mapping_is_order_independent()
    {
        var other = new GateSixMember("0000000009", true, "ZZZ.US", null, new DateOnly(2023, 5, 1), new DateOnly(2025, 6, 30));
        List<GateSixStoredObservationRow> rows = [Row(Price, "2024-01-03", "11"), Row(Price, "2024-01-02", "10", identifier: "ZZZ.US"), Row(Price, "2024-01-02", "10")];

        var forward = Map([Ready, other], rows, [Succeeded("AAA.US")]);
        var reversed = Map([Ready, other], [.. rows.AsEnumerable().Reverse()], [Succeeded("AAA.US")]);

        Assert.Equal([Ready, other], forward.Inputs.Select(i => i.Member));
        Assert.Equal(new DateOnly(2023, 5, 1), forward.Inputs[1].Member.SpanFrom);

        var a = GateSixFaultTwoEvaluation.Evaluate(forward.Inputs);
        var b = GateSixFaultTwoEvaluation.Evaluate(reversed.Inputs);

        Assert.Equal(a.InputsDigest, b.InputsDigest);
        Assert.Equal(a.ResultDigest, b.ResultDigest);
    }

    /// <summary>
    /// The sessions equal the sealed review's own derivation (<c>PostBatchReviewTests</c> §D, restated independently
    /// here): the distinct <c>AsOfUtc</c> dates of every price row, grouped by identifier, with no kind filter.
    /// </summary>
    [Fact]
    public void Sessions_equal_the_sealed_review_derivation_for_every_member()
    {
        var b = Ready with { Cik = "0000000004", Symbol = "BBB.US" };

        List<GateSixStoredObservationRow> rows =
        [
            Row(Price, "2024-01-02", "10"), Row(Price, "2024-01-03", "10.1"), Row(Price, "2024-01-03", "10.2", published: At("2024-01-03").AddHours(3)),
            Row(Price, "2024-01-04", "x", ObservationValueKind.Text), Row(Price, "2024-01-02", "5", identifier: "BBB.US"),
            Row(Split, "2024-01-09", "2"), Row(Price, "2024-01-10", "10", identifier: null),
        ];

        var mapping = Map([Ready, b], rows, [Succeeded("AAA.US"), Succeeded("BBB.US")]);

        // §D, verbatim in effect: prices.Where(Identifier is not null).GroupBy(Identifier).Select(dates.Distinct()).
        var sealedReview = rows
            .Where(r => r.Attribute == Price && r.Identifier is not null)
            .GroupBy(r => r.Identifier!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => DateOnly.FromDateTime(r.AsOfUtc)).Distinct().OrderBy(d => d).ToList(), StringComparer.Ordinal);

        foreach (var input in mapping.Inputs)
        {
            Assert.Equal(sealedReview[input.Member.Symbol!], input.Sessions);
        }
    }

    private static GateSixStoreMapping Map(
        IReadOnlyList<GateSixMember> members,
        IReadOnlyList<GateSixStoredObservationRow> rows,
        IReadOnlyList<GateSixIngestionRunRow> runs) =>
        GateSixStoreInputMapper.Map(members, rows, runs);

    private static GateSixIngestionRunRow Succeeded(string identifier) =>
        new(identifier, DataCategory.MarketPrices, IngestionOutcome.Succeeded);

    private static GateSixStoredObservationRow Row(
        string attribute,
        string date,
        string canonical,
        ObservationValueKind kind = ObservationValueKind.Number,
        string? identifier = "AAA.US",
        DateTime? published = null,
        DateTime? retrieved = null) =>
        Row(attribute, At(date), canonical, kind, identifier, published, retrieved);

    private static GateSixStoredObservationRow Row(
        string attribute,
        DateTime instant,
        string canonical,
        ObservationValueKind kind = ObservationValueKind.Number,
        string? identifier = "AAA.US",
        DateTime? published = null,
        DateTime? retrieved = null) =>
        new(identifier, attribute, kind, canonical, instant, published ?? instant.AddMinutes(15), retrieved ?? instant.AddDays(1));

    private static DateOnly D(string date) => DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime At(string date) => D(date).ToDateTime(new TimeOnly(21, 0), DateTimeKind.Utc);
}
