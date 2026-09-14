using System.Globalization;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Api.Tests;

/// <summary>One stored observation, as a plain row: what the store evaluation projects and nothing more.</summary>
internal sealed record GateSixStoredObservationRow(
    string? Identifier,
    string Attribute,
    ObservationValueKind Kind,
    string Canonical,
    DateTime AsOfUtc,
    DateTime PublishedAtUtc,
    DateTime RetrievedAtUtc);

/// <summary>One ingestion run, as a plain row.</summary>
internal sealed record GateSixIngestionRunRow(
    string? Identifier,
    DataCategory Category,
    IngestionOutcome Outcome);

/// <summary>What the mapping saw and did not turn into a close or a split, counted so nothing is dropped silently.</summary>
internal sealed record GateSixStoreMappingDiagnostics(
    int PriceRows,
    int SplitRows,
    int RowsWithoutIdentifier,
    int NonNumericPriceRows,
    int NonNumericSplitRows,
    int PriceRowsSupersededAtSameInstant,
    int SplitRowsSupersededAtSameInstant);

/// <summary>The evaluation inputs for every member, and the diagnostics of the mapping that built them.</summary>
internal sealed record GateSixStoreMapping(
    IReadOnlyList<GateSixSeriesInput> Inputs,
    GateSixStoreMappingDiagnostics Diagnostics);

/// <summary>
/// Maps stored rows to Gate 6 evaluation inputs. Pure: no store, clock, environment, provider or file.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Sessions are the sealed review's.</strong> <c>PostBatchReviewTests</c> §D, which produced the sealed
/// 24 / 130 record, holds a member's sessions as the distinct dates of <em>every</em> stored <c>security.close</c>
/// observation under its identifier - with no value-kind filter and no per-instant resolution - and counts a symbol as
/// requested when a Succeeded MarketPrices run names it. Both are reproduced exactly here, so every judgement other than
/// Fault[2] is the sealed review's own.
/// </para>
/// <para>
/// <strong>Closes and splits are the production reader's.</strong> What <see cref="SplitAdjustment"/> judges is
/// resolved the way <c>PriceSeriesReader</c> resolves a stored series: numbers only, one value per
/// <c>AsOfUtc</c> instant, the latest <c>PublishedAtUtc</c> and then the latest <c>RetrievedAtUtc</c> winning, keyed by
/// the same identifier. A non-numeric row is therefore a session without a close - counted in the diagnostics, never
/// silently absent - and a numeric row whose canonical text is not a number fails the mapping outright.
/// </para>
/// </remarks>
internal static class GateSixStoreInputMapper
{
    public static GateSixStoreMapping Map(
        IReadOnlyList<GateSixMember> members,
        IReadOnlyList<GateSixStoredObservationRow> rows,
        IReadOnlyList<GateSixIngestionRunRow> runs)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(runs);

        var priceRows = rows.Where(r => r.Attribute == ObservationDeduplication.PriceAttribute).ToList();
        var splitRows = rows.Where(r => r.Attribute == ObservationDeduplication.SplitAttribute).ToList();

        // §D: every price row with an identifier contributes its date, whatever its value kind.
        var sessions = priceRows
            .Where(r => r.Identifier is not null)
            .GroupBy(r => r.Identifier!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<DateOnly>)g.Select(r => DateOnly.FromDateTime(r.AsOfUtc)).Distinct().OrderBy(d => d).ToList(),
                StringComparer.Ordinal);

        var (closes, closesSuperseded) = Resolve(priceRows, (instant, value) => new ClosingPrice(instant, value));
        var (splits, splitsSuperseded) = Resolve(splitRows, (instant, value) => new ShareSplit(instant, value));

        // §D: a symbol is requested when a Succeeded MarketPrices run names it.
        var requested = runs
            .Where(r => r.Outcome == IngestionOutcome.Succeeded
                && r.Category == DataCategory.MarketPrices
                && r.Identifier is not null)
            .Select(r => r.Identifier!)
            .ToHashSet(StringComparer.Ordinal);

        var inputs = members
            .Select(m =>
            {
                // §D: only a ready member's symbol is looked up; anyone else holds nothing.
                var symbol = m.Ready ? m.Symbol : null;

                return symbol is null
                    ? new GateSixSeriesInput(m, [], [], false, [])
                    : new GateSixSeriesInput(
                        m,
                        closes.TryGetValue(symbol, out var c) ? c : [],
                        splits.TryGetValue(symbol, out var s) ? s : [],
                        requested.Contains(symbol),
                        sessions.TryGetValue(symbol, out var d) ? d : []);
            })
            .ToList();

        var diagnostics = new GateSixStoreMappingDiagnostics(
            priceRows.Count,
            splitRows.Count,
            rows.Count(r => r.Identifier is null),
            priceRows.Count(r => r.Identifier is not null && r.Kind != ObservationValueKind.Number),
            splitRows.Count(r => r.Identifier is not null && r.Kind != ObservationValueKind.Number),
            closesSuperseded,
            splitsSuperseded);

        return new GateSixStoreMapping(inputs, diagnostics);
    }

    private static (Dictionary<string, IReadOnlyList<T>> ByIdentifier, int Superseded) Resolve<T>(
        List<GateSixStoredObservationRow> rows,
        Func<DateTime, decimal, T> create)
    {
        var numeric = rows.Where(r => r.Identifier is not null && r.Kind == ObservationValueKind.Number).ToList();

        var winners = numeric
            .GroupBy(r => (Identifier: r.Identifier!, r.AsOfUtc))
            .Select(g => g
                .OrderByDescending(r => r.PublishedAtUtc)
                .ThenByDescending(r => r.RetrievedAtUtc)
                .ThenBy(r => r.Canonical, StringComparer.Ordinal)
                .First())
            .ToList();

        var byIdentifier = winners
            .GroupBy(r => r.Identifier!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<T>)g.OrderBy(r => r.AsOfUtc).Select(r => create(r.AsOfUtc, Parse(r))).ToList(),
                StringComparer.Ordinal);

        return (byIdentifier, numeric.Count - winners.Count);
    }

    private static decimal Parse(GateSixStoredObservationRow row) =>
        decimal.TryParse(row.Canonical, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException(
                $"A numeric {row.Attribute} row for {row.Identifier} at {row.AsOfUtc.ToString("O", CultureInfo.InvariantCulture)} "
                + "does not hold a number. The mapping stops rather than dropping or guessing it.");
}
