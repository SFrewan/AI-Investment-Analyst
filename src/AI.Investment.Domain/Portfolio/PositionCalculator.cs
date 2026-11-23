using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Portfolio;

/// <summary>
/// Replays position events into positions. Deterministic, and the only place that does it.
/// </summary>
/// <remarks>
/// <para>
/// One implementation, used by the read model, by the exposure provider that feeds the limit engine
/// and by every test. Two replays that disagreed would mean the number a concentration ceiling is
/// compared against was not the number an operator was shown.
/// </para>
/// <para>
/// <strong>Order is by occurrence, then by the venue's reference.</strong> The timestamp alone is
/// not a total order - two fills of the same instrument can share one - and a replay whose result
/// depended on the order rows came back from a database would be a position that changed when an
/// index did. The reference is unique, so the composite is total.
/// </para>
/// <para>
/// A disposal that exceeds the holding refuses rather than being clamped. Clamping would silently
/// convert a defect - a fill applied against the wrong instrument, a missing acquisition - into a
/// plausible position.
/// </para>
/// </remarks>
public static class PositionCalculator
{
    /// <summary>Every instrument that has ever had an event, closed positions included.</summary>
    /// <remarks>
    /// Closed positions are kept in the result rather than dropped: their realised profit is part of
    /// the portfolio's account of itself, and an instrument that vanished the moment it was sold
    /// would take that with it.
    /// </remarks>
    public static IReadOnlyList<Position> Replay(IEnumerable<PositionEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        var byInstrument = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);

        foreach (var change in Ordered(events))
        {
            var current = byInstrument.TryGetValue(change.Instrument, out var existing)
                ? existing
                : Position.Flat(change.Instrument, change.Price.Currency);

            byInstrument[change.Instrument] = Apply(current, change);
        }

        return byInstrument.Values
            .OrderBy(position => position.Instrument, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>One instrument's position, or a flat one when it has no events.</summary>
    public static Position ReplayFor(
        string instrument,
        Currency currency,
        IEnumerable<PositionEvent> events)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instrument);
        ArgumentNullException.ThrowIfNull(currency);
        ArgumentNullException.ThrowIfNull(events);

        var relevant = events.Where(e =>
            string.Equals(e.Instrument, instrument.Trim(), StringComparison.OrdinalIgnoreCase));

        var position = Position.Flat(instrument.Trim(), currency);

        foreach (var change in Ordered(relevant))
        {
            position = Apply(position, change);
        }

        return position;
    }

    private static Position Apply(Position position, PositionEvent change) =>
        change.Change switch
        {
            PositionChange.Acquired => position.Acquire(change.Quantity, change.Notional),
            PositionChange.Disposed => position.Dispose(change.Quantity, change.Notional),

            // Unreachable: the event refuses to be constructed with any other value. Stated so
            // that a future member added to the enum fails here rather than being ignored.
            _ => throw new DomainRuleViolationException(
                "PositionCalculator.UnknownChange",
                $"A position event carries an unrecognised change: {change.Change}."),
        };

    /// <summary>
    /// PAPER-FOUNDATION-1-R: positions keyed authoritatively by SecurityId. An event without a SecurityId is
    /// returned as <see cref="SecurityPositions.LegacyIdentityUnresolved"/> and is never folded into a
    /// position by its instrument label - one ticker on two securities stays two positions, and a renamed
    /// ticker on one security stays one.
    /// </summary>
    public static SecurityPositions ReplayBySecurity(IEnumerable<PositionEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        var materialised = events.ToList();
        var bySecurity = new SortedDictionary<Guid, Position>();

        foreach (var change in Ordered(materialised.Where(e => e.SecurityId is not null)))
        {
            var id = change.SecurityId!.Value;
            var current = bySecurity.TryGetValue(id.Value, out var existing)
                ? existing
                : Position.Flat(id, change.Instrument, change.Price.Currency);

            bySecurity[id.Value] = Apply(current, change);
        }

        return new SecurityPositions(
            bySecurity.Values.ToList(),
            materialised.Where(e => e.SecurityId is null).ToList());
    }

    /// <summary>
    /// PAPER-HARDENING-1B: continues <see cref="ReplayBySecurity"/> from positions already folded through
    /// <paramref name="boundary"/> - the last event of the folded prefix in replay order - with the tail events after it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The replay order is unchanged: time first, then sequence, then venue reference. An incremental fold equals the full
    /// replay only when every tail event sorts AFTER the prefix. A tail event that sorts at or before the boundary - a later
    /// sequence with an earlier time, for instance - would be interleaved into the prefix by a full replay and would change
    /// every disposal after it, so it is never folded on top: <c>PaperSnapshotPositionOrderViolated</c> is thrown and the
    /// caller must resume from an earlier point (or rebuild from the authoritative history).
    /// </para>
    /// <para>The result holds every security ever held, closed positions included, exactly as the full replay does.</para>
    /// </remarks>
    public static SecurityPositions ResumeBySecurity(IEnumerable<Position> prefix, PositionOrderBoundary? boundary, IEnumerable<PositionEvent> tail)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(tail);

        var materialised = tail.ToList();
        var bySecurity = new SortedDictionary<Guid, Position>();

        foreach (var p in prefix)
        {
            var id = p.SecurityId ?? throw new DomainRuleViolationException("PositionCalculator.PrefixWithoutIdentity", "A resumed prefix position needs its SecurityId.");

            if (!bySecurity.TryAdd(id.Value, p))
            {
                throw new DomainRuleViolationException("PositionCalculator.PrefixDuplicate", $"Security {id.Value:D} appears twice in a resumed prefix.");
            }
        }

        foreach (var change in Ordered(materialised.Where(e => e.SecurityId is not null)))
        {
            if (boundary is not null && boundary.SortsAtOrAfter(change))
            {
                throw new DomainRuleViolationException(
                    PositionOrderBoundary.ViolationCode,
                    $"PaperSnapshotPositionOrderViolated: position event {change.VenueReference} (sequence {change.Sequence}, {change.OccurredAtUtc:O}) sorts at or before the " +
                    $"folded prefix's boundary ({boundary}); a full replay would interleave it, so it is never folded on top.");
            }

            var id = change.SecurityId!.Value;
            var current = bySecurity.TryGetValue(id.Value, out var existing)
                ? existing
                : Position.Flat(id, change.Instrument, change.Price.Currency);

            bySecurity[id.Value] = Apply(current, change);
        }

        return new SecurityPositions(
            bySecurity.Values.ToList(),
            materialised.Where(e => e.SecurityId is null).ToList());
    }

    /// <summary>The last event in replay order - the boundary a fold of these events has reached - or null when there are none.</summary>
    public static PositionOrderBoundary? LastInReplayOrder(IEnumerable<PositionEvent> events, PositionOrderBoundary? after = null)
    {
        ArgumentNullException.ThrowIfNull(events);

        var last = Ordered(events).LastOrDefault();

        if (last is null)
        {
            return after;
        }

        var candidate = PositionOrderBoundary.Of(last);

        return after is null || Compare(candidate, after) > 0 ? candidate : after;
    }

    /// <summary>The replay comparison, exactly <see cref="Ordered"/>'s: time, then sequence (absent first), then venue reference.</summary>
    internal static int Compare(PositionOrderBoundary a, PositionOrderBoundary b)
    {
        var byTime = a.OccurredAtUtc.CompareTo(b.OccurredAtUtc);

        if (byTime != 0)
        {
            return byTime;
        }

        var bySequence = (a.Sequence ?? long.MinValue).CompareTo(b.Sequence ?? long.MinValue);

        return bySequence != 0 ? bySequence : string.CompareOrdinal(a.VenueReference, b.VenueReference);
    }

    /// <summary>
    /// Replay order: the instant, then the explicit sequence (absent on legacy events, which therefore keep
    /// exactly their previous order), then the venue reference as a stable final tie-break.
    /// </summary>
    private static IEnumerable<PositionEvent> Ordered(IEnumerable<PositionEvent> events) =>
        events
            .OrderBy(e => e.OccurredAtUtc)
            .ThenBy(e => e.Sequence ?? long.MinValue)
            .ThenBy(e => e.VenueReference, StringComparer.Ordinal);
}

/// <summary>
/// PAPER-HARDENING-1B: a position in the replay order of <see cref="PositionCalculator"/> - the (time, sequence, venue
/// reference) of the last event a fold has consumed. A snapshot stores it so a resumed fold can prove that every tail event
/// sorts after everything already folded.
/// </summary>
public sealed record PositionOrderBoundary(DateTime OccurredAtUtc, long? Sequence, string VenueReference)
{
    public const string ViolationCode = "PaperAccount.SnapshotPositionOrderViolated";

    public static PositionOrderBoundary Of(PositionEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);

        return new(e.OccurredAtUtc, e.Sequence, e.VenueReference);
    }

    /// <summary>True when <paramref name="e"/> sorts at or before this boundary in replay order: it cannot be folded on top.</summary>
    public bool SortsAtOrAfter(PositionEvent e) => PositionCalculator.Compare(Of(e), this) <= 0;

    public override string ToString() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{OccurredAtUtc:O}|{Sequence}|{VenueReference}");
}

/// <summary>
/// Positions keyed by SecurityId, and the events that could not be keyed because they carry no SecurityId.
/// The legacy events are surfaced, never discarded and never guessed.
/// </summary>
public sealed record SecurityPositions(IReadOnlyList<Position> Positions, IReadOnlyList<PositionEvent> LegacyIdentityUnresolved)
{
    /// <summary>The position for a security, or a flat one when none has been held.</summary>
    public Position For(AI.Investment.Domain.Securities.SecurityId securityId, Currency currency) =>
        Positions.FirstOrDefault(p => p.SecurityId == securityId) ?? Position.Flat(securityId, string.Empty, currency);
}
