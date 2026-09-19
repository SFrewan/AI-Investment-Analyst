using System.Text;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Research.Validation;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Domain.UnitTests.Research.Validation;

/// <summary>
/// Hand-built price paths and split evidence for the outcome-label tests.
/// </summary>
/// <remarks>
/// <para>
/// The sessions mirror what production holds: a close at 16:00 New York, published four hours
/// later, one row per weekday. The four-hour publication lag is the detail the start-price rule
/// turns on, so it is reproduced exactly rather than approximated.
/// </para>
/// <para>
/// Splits are built through the real <see cref="SplitAdjustmentPlan"/> from real
/// <see cref="CorporateAction"/>s, so a test that expects an adjustment is exercising the
/// production arithmetic rather than a stand-in.
/// </para>
/// </remarks>
internal static class OutcomeEvidence
{
    internal static readonly SecurityId Security = SecurityId.New();

    /// <summary>The publication lag every close in production carries.</summary>
    internal static readonly TimeSpan PublicationLag = TimeSpan.FromHours(4);

    internal const string Symbol = "TEST.US";

    /// <summary>A weekday session close at 16:00 New York, expressed in UTC summer time.</summary>
    internal static DateTime Session(int year, int month, int day) =>
        new(year, month, day, 20, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A run of consecutive weekday sessions, each a fixed step from the last.
    /// </summary>
    /// <param name="start">The first session date.</param>
    /// <param name="count">How many sessions.</param>
    /// <param name="first">The first close.</param>
    /// <param name="step">Added to the close at each subsequent session.</param>
    internal static List<SessionClose> Series(
        DateTime start,
        int count,
        decimal first,
        decimal step = 0m)
    {
        var closes = new List<SessionClose>(count);
        var cursor = start;
        var close = first;

        for (var i = 0; i < count; i++)
        {
            while (cursor.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                cursor = cursor.AddDays(1);
            }

            closes.Add(new SessionClose(
                cursor,
                cursor + PublicationLag,
                close,
                $"eodhd-eod|{Symbol}|security.close|{cursor:O}|{Symbol}"));

            cursor = cursor.AddDays(1);
            close += step;
        }

        return closes;
    }

    /// <summary>Restates every close from a date onward, as a split would.</summary>
    /// <remarks>
    /// Multiplying the quoted price by old/new is what the market does: a four-for-one split
    /// quarters the price and quadruples the shares, leaving the holding worth the same.
    /// </remarks>
    internal static List<SessionClose> ApplySplitToQuotes(
        List<SessionClose> series,
        DateOnly effective,
        decimal newShares,
        decimal oldShares) =>
        series
            .Select(close => DateOnly.FromDateTime(close.SessionCloseUtc) >= effective
                ? close with { Close = close.Close * oldShares / newShares }
                : close)
            .ToList();

    /// <summary>A landed corporate action for the test security.</summary>
    internal static CorporateAction Split(
        DateOnly effective,
        decimal newShares,
        decimal oldShares,
        DateTime? publishedAtUtc = null)
    {
        var published = publishedAtUtc
            ?? effective.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-30);

        return CorporateAction.Record(
            CorporateActionId.New(),
            Security,
            newShares < oldShares ? CorporateActionType.ReverseSplit : CorporateActionType.Split,
            CorporateActionDates.Create(effective, published, published.AddDays(1)),
            CorporateActionEvidence.Create(
                SourceId.Create("eodhd-splits"),
                $"{Symbol}:{effective:yyyy-MM-dd}",
                ContentHash.Compute(Encoding.UTF8.GetBytes(
                    $"{Symbol}|{effective:yyyy-MM-dd}|{newShares}/{oldShares}")),
                normalizationRule: "splits@1"),
            SplitRatio.Create(newShares, oldShares));
    }

    /// <summary>A split-adjustment plan over the stated actions, as at the end of the window.</summary>
    internal static SplitAdjustmentPlan Plan(params CorporateAction[] actions) =>
        SplitAdjustmentPlan.Build(
            Security,
            new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            actions);

    /// <summary>A vendor split candidate, resolved or not.</summary>
    internal static SplitCandidate Candidate(DateOnly eventDate, bool landed) =>
        new(eventDate, landed, $"eodhd-splits|{Symbol}|security.split-ratio|{eventDate:yyyy-MM-dd}|{Symbol}");

    /// <summary>The 20-session label, which every test uses unless it says otherwise.</summary>
    internal static OutcomeLabelDefinition Label20 => OutcomeLabelDefinition.PreRegistered[0];

    internal static OutcomeLabelDefinition Label60 => OutcomeLabelDefinition.PreRegistered[1];

    /// <summary>Measures a window with the real labeller.</summary>
    internal static OutcomeLabelResult Measure(
        DateTime cutoffUtc,
        List<SessionClose> series,
        IReadOnlyList<SplitCandidate>? candidates = null,
        SplitAdjustmentPlan? plan = null,
        OutcomeLabelDefinition? label = null) =>
        ForwardPriceLabeller.Measure(
            label ?? Label20, Symbol, cutoffUtc, series, candidates ?? [], plan);
}
