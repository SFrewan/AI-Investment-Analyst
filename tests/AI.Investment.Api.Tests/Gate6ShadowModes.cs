using System.Globalization;
using AI.Investment.Domain.Opportunities.Equity;

namespace AI.Investment.Api.Tests;

/// <summary>Which split evidence a shadow evaluation judges. A comparator, never a setting.</summary>
/// <remarks>
/// <para>
/// <strong>Only <see cref="CurrentLegacy"/> is production behaviour</strong>, and it is production
/// behaviour because it is what Gate 6 already does, not because this enum says so. The other two
/// exist to answer questions DOM-3C asks - what would change if the new evidence were used, and
/// what would be lost - and DOM-3C does not authorise either of them to run anywhere but here.
/// </para>
/// </remarks>
internal enum Gate6SplitMode
{
    /// <summary>Splits as the store holds them: the divided quotient. Today's Gate 6.</summary>
    CurrentLegacy = 0,

    /// <summary>Only accepted CorporateActions. Every split without one is simply gone.</summary>
    NewOnly = 1,

    /// <summary>Accepted CorporateActions where they exist, the stored quotient elsewhere.</summary>
    HybridShadow = 2,
}

/// <summary>One accepted split CorporateAction, reduced to what Gate 6 can consume.</summary>
/// <param name="Symbol">The vendor symbol the action's Security resolves to.</param>
/// <param name="Effective">The stated effective date.</param>
/// <param name="Numerator">New shares, exactly as the archive states them.</param>
/// <param name="Denominator">Old shares, exactly as the archive states them.</param>
/// <param name="SecurityId">
/// DOM-4E: the Security the action is keyed by, as a string. Null under DOM-3C, which matched on the
/// symbol alone; supplied under DOM-4E, where the symbol is only a route to the Gate 6 member and the
/// Security decides whether the event applies at all.
/// </param>
/// <param name="SourceRecordId">
/// DOM-4E: the action's own source record, carried so a reported event can be traced back to the row
/// it came from. Never part of the match: two sources describing one event are one event.
/// </param>
internal sealed record Gate6AcceptedSplit(
    string Symbol,
    DateOnly Effective,
    decimal Numerator,
    decimal Denominator,
    string? SecurityId = null,
    string? SourceRecordId = null)
{
    /// <summary>
    /// The single decimal Gate 6 V1 takes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This division is where losslessness stops, and it is worth being exact about why.</strong>
    /// <see cref="ShareSplit"/> carries one <see langword="decimal"/> ratio, so exact halves cannot
    /// be handed to <see cref="SplitAdjustment"/> as halves; they have to be divided. What
    /// <c>corporate-action@2</c> buys at this boundary is not an undivided ratio - it is a division
    /// performed once, here, at <see langword="decimal"/>'s full 28 significant digits from the
    /// numbers the vendor actually stated, instead of a division performed by the legacy normaliser
    /// and then stored at fifteen.
    /// </para>
    /// <para>
    /// So <c>1/22</c> reaches Gate 6 as <c>0.0454545454545454545454545455</c> rather than
    /// <c>0.0454545454545455</c>. Both are rounded; the first is rounded thirteen digits later. A
    /// ratio that Gate 6 could consume without any division at all would need a change to
    /// <see cref="ShareSplit"/>, which DOM-3C does not authorise and which no measurement here
    /// requires.
    /// </para>
    /// </remarks>
    internal decimal Ratio => Numerator / Denominator;

    /// <summary>The key an accepted action is matched to a stored split by, under DOM-3C.</summary>
    internal string Key => Gate6ShadowModes.EventKey(Symbol, Effective);

    /// <summary>
    /// DOM-4E's precedence key: the Security and the effective date, never the ticker.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Why the ticker cannot be the key.</strong> DOM-4C proved five historical renames in
    /// which one vendor symbol is a survivor key carried backwards over a period when the issuer was
    /// trading under a different one. A ticker therefore does not name an instrument across time, and
    /// an event matched on it could suppress a legacy split belonging to a different Security - which
    /// is a silent double-adjustment on one series and a silent omission on another.
    /// </para>
    /// <para>
    /// Throws rather than falling back to the symbol: a fallback is exactly the ticker-only match
    /// DOM-4E §10 forbids, and a comparison that quietly used one would report a difference about
    /// Gate 6 that was really a difference about the comparator.
    /// </para>
    /// </remarks>
    internal string IdentityKey => SecurityId is { Length: > 0 } security
        ? Gate6ShadowModes.EventKey(security, Effective)
        : throw new InvalidOperationException(
            $"The accepted split {Symbol}@{Effective:yyyy-MM-dd} carries no SecurityId, so it can only be matched "
            + "by ticker. DOM-4E §10 requires an evidence-backed identity key; there is no fallback.");
}

/// <summary>What composing a mode did, counted so nothing is replaced or dropped in silence.</summary>
internal sealed record Gate6ModeComposition(
    Gate6SplitMode Mode,
    IReadOnlyList<GateSixSeriesInput> Inputs,
    IReadOnlyList<string> ReplacedEvents,
    IReadOnlyList<string> DroppedEvents,
    IReadOnlyList<string> AddedEvents,
    IReadOnlyList<string> AffectedMembers);

/// <summary>
/// Builds the three shadow evaluations' inputs from one set of legacy inputs and the accepted actions.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Pure, and deliberately confined to the test assembly.</strong> Nothing under <c>src/</c>
/// references this type, and <c>Gate6ShadowActivationGuardTests</c> asserts that. That is the whole
/// of DOM-3C §21's guard and it is stronger than a flag: a hybrid path cannot be switched on in
/// production by accident because no production assembly can name it.
/// </para>
/// <para>
/// <strong>Events are matched by symbol and effective date, never unioned.</strong> A stored split
/// and an accepted CorporateAction for the same symbol on the same date are one event with two
/// accounts of its ratio, so the composition replaces the ratio rather than adding a second split -
/// which is what would double-apply it. Anything genuinely unmatched is counted as added or
/// dropped and named, never folded quietly into a total.
/// </para>
/// <para>
/// <strong>Only the ratio ever changes.</strong> A replaced event keeps the stored session instant,
/// so a mode difference cannot come from a split moving in time. That matters because
/// <c>SplitAdjustment</c>'s continuity walk compares consecutive sessions: if the instant moved, a
/// changed verdict could not be attributed to the ratio.
/// </para>
/// </remarks>
internal static class Gate6ShadowModes
{
    /// <summary>The only mode that describes production. Constant, and not configurable.</summary>
    internal static Gate6SplitMode ProductionMode => Gate6SplitMode.CurrentLegacy;

    /// <summary>Whether a mode exists solely to be compared against production.</summary>
    internal static bool IsDiagnosticOnly(Gate6SplitMode mode) => mode != ProductionMode;

    /// <summary>The canonical identity of one split event.</summary>
    internal static string EventKey(string symbol, DateOnly effective) =>
        string.Create(CultureInfo.InvariantCulture, $"{symbol}@{effective:yyyy-MM-dd}");

    /// <summary>
    /// Refuses to let a diagnostic mode be treated as production behaviour.
    /// </summary>
    /// <remarks>
    /// Called wherever a mode reaches something that writes or decides. It cannot prevent a future
    /// author from copying the composition into production code, which is why the architecture test
    /// exists as well; it does prevent this comparator from being handed a mode and acting on it.
    /// </remarks>
    internal static void EnsureNotProductionBehaviour(Gate6SplitMode mode)
    {
        if (IsDiagnosticOnly(mode))
        {
            throw new InvalidOperationException(
                $"{mode} is a DOM-3C shadow comparator, not Gate 6 behaviour. It may be evaluated and reported; "
                + "it may not decide anything. Turning it into the production path needs an architecture stage, "
                + "because a hybrid can hide incomplete CorporateAction coverage indefinitely.");
        }
    }

    /// <summary>Builds one mode's evaluation inputs.</summary>
    /// <param name="mode">Which comparison to compose.</param>
    /// <param name="legacy">The inputs the store mapper produced - today's Gate 6 inputs.</param>
    /// <param name="accepted">Every accepted split CorporateAction, already resolved to a symbol.</param>
    internal static Gate6ModeComposition Compose(
        Gate6SplitMode mode,
        IReadOnlyList<GateSixSeriesInput> legacy,
        IReadOnlyList<Gate6AcceptedSplit> accepted)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        ArgumentNullException.ThrowIfNull(accepted);

        var duplicate = accepted.GroupBy(a => a.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);

        if (duplicate is not null)
        {
            throw new ArgumentException(
                $"Two accepted CorporateActions share the event {duplicate.Key}. One event cannot be applied twice.",
                nameof(accepted));
        }

        if (mode == Gate6SplitMode.CurrentLegacy)
        {
            return new Gate6ModeComposition(mode, legacy, [], [], [], []);
        }

        var bySymbol = accepted
            .GroupBy(a => a.Symbol, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Gate6AcceptedSplit>)[.. g], StringComparer.Ordinal);

        var replaced = new List<string>();
        var dropped = new List<string>();
        var added = new List<string>();
        var affected = new List<string>();
        var inputs = new List<GateSixSeriesInput>(legacy.Count);
        var consumed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var input in legacy)
        {
            var symbol = input.Member.Symbol;

            if (symbol is null || !bySymbol.TryGetValue(symbol, out var actions))
            {
                // No accepted evidence for this member at all.
                if (mode == Gate6SplitMode.NewOnly && input.Splits.Count > 0 && symbol is not null)
                {
                    // New-only drops them, and every one is named rather than counted away.
                    dropped.AddRange(input.Splits.Select(s => EventKey(symbol, DateOnly.FromDateTime(s.EffectiveAtUtc))));
                    affected.Add(input.Member.Cik);
                    inputs.Add(input with { Splits = [] });
                    continue;
                }

                inputs.Add(input);
                continue;
            }

            var byKey = actions.ToDictionary(a => a.Key, StringComparer.Ordinal);
            var splits = new List<ShareSplit>();
            var changed = false;

            foreach (var stored in input.Splits)
            {
                var key = EventKey(symbol, DateOnly.FromDateTime(stored.EffectiveAtUtc));

                if (byKey.TryGetValue(key, out var action))
                {
                    consumed.Add(key);
                    splits.Add(stored with { Ratio = action.Ratio });

                    if (stored.Ratio != action.Ratio)
                    {
                        replaced.Add(key);
                        changed = true;
                    }

                    continue;
                }

                if (mode == Gate6SplitMode.NewOnly)
                {
                    dropped.Add(key);
                    changed = true;
                    continue;
                }

                splits.Add(stored);
            }

            foreach (var action in actions.Where(a => !consumed.Contains(a.Key)))
            {
                // An accepted action the store holds no split for. Added, and named.
                consumed.Add(action.Key);
                added.Add(action.Key);
                changed = true;

                splits.Add(new ShareSplit(
                    action.Effective.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                    action.Ratio));
            }

            if (changed)
            {
                affected.Add(input.Member.Cik);
            }

            inputs.Add(input with { Splits = [.. splits.OrderBy(s => s.EffectiveAtUtc)] });
        }

        return new Gate6ModeComposition(
            mode,
            inputs,
            [.. replaced.Order(StringComparer.Ordinal)],
            [.. dropped.Order(StringComparer.Ordinal)],
            [.. added.Order(StringComparer.Ordinal)],
            [.. affected.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// DOM-4E: the same composition, with precedence decided by Security rather than by ticker.
    /// </summary>
    /// <param name="mode">Which comparison to compose.</param>
    /// <param name="legacy">The inputs the store mapper produced - today's Gate 6 inputs.</param>
    /// <param name="accepted">Every accepted split CorporateAction, each naming its Security.</param>
    /// <param name="securityIdBySymbol">
    /// The evidence-backed join from a Gate 6 member's vendor symbol to a Security, read from the
    /// identifier table the identity stages wrote. A symbol absent from it has no identity-backed
    /// split evidence at all, which is a state to be reported rather than filled in.
    /// </param>
    /// <remarks>
    /// <para>
    /// <strong>This is the one addition DOM-4E makes to the comparator.</strong> Everything else -
    /// matching rather than unioning, keeping the stored instant, naming every dropped and added
    /// event - is DOM-3C's and is preserved exactly, because those are the properties that make a
    /// measured difference a difference about Gate 6 rather than about the composition.
    /// </para>
    /// <para>
    /// <strong>Why the key had to change.</strong> DOM-3C compared nineteen events over fifteen
    /// symbols with no rename among them, so a symbol was a serviceable stand-in for an instrument.
    /// DOM-4E compares sixty-five events that include four belonging to a symbol DOM-4C proved is a
    /// survivor key carried backwards across a ticker change. Keyed on the ticker, such an event can
    /// suppress a legacy split that belongs to a different Security; keyed on the Security, it
    /// cannot. The symbol survives only as the route to the member and as the name in the report.
    /// </para>
    /// <para>
    /// <strong>An unmapped member is left alone, never guessed at.</strong> Under
    /// <see cref="Gate6SplitMode.NewOnly"/> its stored splits are dropped and named, which is the
    /// honest statement that the new path has no evidence for it - §17's coverage delta is computed
    /// from exactly those names.
    /// </para>
    /// </remarks>
    internal static Gate6ModeComposition ComposeByIdentity(
        Gate6SplitMode mode,
        IReadOnlyList<GateSixSeriesInput> legacy,
        IReadOnlyList<Gate6AcceptedSplit> accepted,
        IReadOnlyDictionary<string, string> securityIdBySymbol)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(securityIdBySymbol);

        // IdentityKey throws for an action that names no Security, so this also proves every one does.
        var duplicate = accepted.GroupBy(a => a.IdentityKey, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);

        if (duplicate is not null)
        {
            throw new ArgumentException(
                $"Two accepted CorporateActions share the Security-and-date event {duplicate.Key}. One event cannot "
                + "be applied twice.",
                nameof(accepted));
        }

        if (mode == Gate6SplitMode.CurrentLegacy)
        {
            return new Gate6ModeComposition(mode, legacy, [], [], [], []);
        }

        var bySecurity = accepted
            .GroupBy(a => a.SecurityId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Gate6AcceptedSplit>)[.. g], StringComparer.Ordinal);

        var replaced = new List<string>();
        var dropped = new List<string>();
        var added = new List<string>();
        var affected = new List<string>();
        var inputs = new List<GateSixSeriesInput>(legacy.Count);

        foreach (var input in legacy)
        {
            var symbol = input.Member.Symbol;

            var security = symbol is not null && securityIdBySymbol.TryGetValue(symbol, out var resolved)
                ? resolved
                : null;

            if (security is null || !bySecurity.TryGetValue(security, out var actions))
            {
                // No identity-backed evidence for this member's Security.
                if (mode == Gate6SplitMode.NewOnly && input.Splits.Count > 0 && symbol is not null)
                {
                    dropped.AddRange(input.Splits.Select(s => EventKey(symbol, DateOnly.FromDateTime(s.EffectiveAtUtc))));
                    affected.Add(input.Member.Cik);
                    inputs.Add(input with { Splits = [] });
                    continue;
                }

                inputs.Add(input);
                continue;
            }

            var byDate = actions.ToDictionary(a => a.Effective);
            var consumed = new HashSet<DateOnly>();
            var splits = new List<ShareSplit>();
            var changed = false;

            foreach (var stored in input.Splits)
            {
                var effective = DateOnly.FromDateTime(stored.EffectiveAtUtc);

                if (byDate.TryGetValue(effective, out var action))
                {
                    consumed.Add(effective);

                    // The stored instant is kept, so only the ratio can move a verdict.
                    splits.Add(stored with { Ratio = action.Ratio });

                    if (stored.Ratio != action.Ratio)
                    {
                        replaced.Add(EventKey(symbol!, effective));
                        changed = true;
                    }

                    continue;
                }

                if (mode == Gate6SplitMode.NewOnly)
                {
                    dropped.Add(EventKey(symbol!, effective));
                    changed = true;
                    continue;
                }

                splits.Add(stored);
            }

            foreach (var action in actions.Where(a => !consumed.Contains(a.Effective)))
            {
                added.Add(EventKey(symbol!, action.Effective));
                changed = true;

                splits.Add(new ShareSplit(
                    action.Effective.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                    action.Ratio));
            }

            if (changed)
            {
                affected.Add(input.Member.Cik);
            }

            inputs.Add(input with { Splits = [.. splits.OrderBy(s => s.EffectiveAtUtc)] });
        }

        return new Gate6ModeComposition(
            mode,
            inputs,
            [.. replaced.Order(StringComparer.Ordinal)],
            [.. dropped.Order(StringComparer.Ordinal)],
            [.. added.Order(StringComparer.Ordinal)],
            [.. affected.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }
}
