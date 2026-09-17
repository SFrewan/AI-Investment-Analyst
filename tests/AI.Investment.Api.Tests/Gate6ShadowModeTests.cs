using AI.Investment.Domain.Opportunities.Equity;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The shadow comparator's rules, asserted without a database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What these guard is the comparison itself.</strong> A comparator that could apply a
/// split twice, or drop one without saying so, or quietly move a split in time, would produce a
/// difference that looked like evidence about Gate 6 and was actually evidence about the
/// comparator. Each of those is a test here.
/// </para>
/// <para>
/// <strong>And what they guard against is the comparator becoming behaviour.</strong> DOM-3C §21 is
/// explicit that a hybrid path may hide incomplete CorporateAction coverage indefinitely, so
/// <c>NewOnly</c> and <c>HybridShadow</c> must stay diagnostics. The refusal is asserted here; that
/// no production assembly can even name them is asserted in the architecture tests.
/// </para>
/// </remarks>
public sealed class Gate6ShadowModeTests
{
    private static readonly DateTime Session = new(2023, 1, 3, 21, 0, 0, DateTimeKind.Utc);

    private static GateSixSeriesInput Member(string cik, string symbol, params ShareSplit[] splits) =>
        new(
            new GateSixMember(cik, Ready: true, symbol, "common", new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31)),
            [new ClosingPrice(Session, 10m), new ClosingPrice(Session.AddDays(1), 11m)],
            splits,
            WasRequested: true,
            [DateOnly.FromDateTime(Session), DateOnly.FromDateTime(Session.AddDays(1))]);

    [Fact]
    public void Current_legacy_returns_the_inputs_untouched()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };

        var composition = Gate6ShadowModes.Compose(Gate6SplitMode.CurrentLegacy, legacy, []);

        Assert.Same(legacy, composition.Inputs);
        Assert.Empty(composition.ReplacedEvents);
        Assert.Empty(composition.DroppedEvents);
        Assert.Empty(composition.AddedEvents);
        Assert.Empty(composition.AffectedMembers);
    }

    /// <summary>A stored split and an accepted action on the same date are one event, not two.</summary>
    /// <remarks>
    /// This is the test that would fail if the composition unioned instead of matching. A union
    /// would leave two splits on the same date and restate the series twice, which looks exactly
    /// like a discontinuity the new evidence caused.
    /// </remarks>
    [Fact]
    public void A_matched_event_replaces_the_ratio_and_is_never_applied_twice()
    {
        // A loop rather than a Theory: the mode is internal, and widening it to satisfy xUnit's
        // public InlineData would make the comparator more visible than the architecture rule allows.
        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
            var accepted = new[] { new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 3m) };

            var composition = Gate6ShadowModes.Compose(mode, legacy, accepted);

            var split = Assert.Single(composition.Inputs[0].Splits);

            Assert.Equal(1m / 3m, split.Ratio);
            Assert.Equal(Session, split.EffectiveAtUtc);
            Assert.Equal(["AAA.US@2023-01-03"], composition.ReplacedEvents);
            Assert.Empty(composition.DroppedEvents);
            Assert.Empty(composition.AddedEvents);
        }
    }

    /// <summary>A replaced event keeps its instant, so only the ratio can change a verdict.</summary>
    [Fact]
    public void A_replaced_event_never_moves_in_time()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
        var accepted = new[] { new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 4m) };

        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            Assert.Equal(Session, Gate6ShadowModes.Compose(mode, legacy, accepted).Inputs[0].Splits[0].EffectiveAtUtc);
        }
    }

    /// <summary>
    /// New-only drops every split without an accepted action, and names every one it drops.
    /// </summary>
    /// <remarks>
    /// DOM-3C §19 forbids filling the gap from legacy data behind the scenes, and §26 requires that
    /// full replacement cannot silently ignore unresolved split evidence. Both come down to this:
    /// the dropped events are returned, by name, so a caller cannot report a comparison without
    /// also reporting what the comparison threw away.
    /// </remarks>
    [Fact]
    public void New_only_drops_unmatched_splits_and_names_each_one()
    {
        var legacy = new[]
        {
            Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)),
            Member("0000000002", "BBB.US", new ShareSplit(Session, 0.25m)),
        };

        var accepted = new[] { new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 2m) };

        var composition = Gate6ShadowModes.Compose(Gate6SplitMode.NewOnly, legacy, accepted);

        Assert.Equal(["BBB.US@2023-01-03"], composition.DroppedEvents);
        Assert.Equal(["0000000002"], composition.AffectedMembers);
        Assert.Empty(composition.Inputs[1].Splits);
        Assert.Single(composition.Inputs[0].Splits);
    }

    /// <summary>Hybrid keeps a split it has no accepted action for, and changes nothing about it.</summary>
    [Fact]
    public void Hybrid_keeps_an_unmatched_split_exactly_as_stored()
    {
        var stored = new ShareSplit(Session, 0.25m);

        var legacy = new[]
        {
            Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)),
            Member("0000000002", "BBB.US", stored),
        };

        var accepted = new[] { new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 2m) };

        var composition = Gate6ShadowModes.Compose(Gate6SplitMode.HybridShadow, legacy, accepted);

        Assert.Empty(composition.DroppedEvents);
        Assert.Equal(stored, Assert.Single(composition.Inputs[1].Splits));
    }

    /// <summary>An accepted action the store holds no split for is added, and counted as added.</summary>
    [Fact]
    public void An_accepted_action_without_a_stored_split_is_added_and_counted()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };

        var accepted = new[]
        {
            new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 2m),
            new Gate6AcceptedSplit("AAA.US", new DateOnly(2024, 5, 16), 1m, 8m),
        };

        var composition = Gate6ShadowModes.Compose(Gate6SplitMode.HybridShadow, legacy, accepted);

        Assert.Equal(["AAA.US@2024-05-16"], composition.AddedEvents);
        Assert.Equal(2, composition.Inputs[0].Splits.Count);
    }

    /// <summary>Two accepted actions for one event are refused rather than both applied.</summary>
    [Fact]
    public void Two_accepted_actions_for_the_same_event_are_refused()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };

        var accepted = new[]
        {
            new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 2m),
            new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 3m),
        };

        Assert.Throws<ArgumentException>(() =>
            Gate6ShadowModes.Compose(Gate6SplitMode.HybridShadow, legacy, accepted));
    }

    /// <summary>Composing twice from the same inputs gives the same answer.</summary>
    [Fact]
    public void Composition_is_deterministic()
    {
        var legacy = new[]
        {
            Member("0000000002", "BBB.US", new ShareSplit(Session, 0.25m)),
            Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)),
        };

        var accepted = new[] { new Gate6AcceptedSplit("AAA.US", DateOnly.FromDateTime(Session), 1m, 2m) };

        var first = Gate6ShadowModes.Compose(Gate6SplitMode.NewOnly, legacy, accepted);
        var again = Gate6ShadowModes.Compose(Gate6SplitMode.NewOnly, legacy, accepted);

        Assert.Equal(first.ReplacedEvents, again.ReplacedEvents);
        Assert.Equal(first.DroppedEvents, again.DroppedEvents);
        Assert.Equal(first.AddedEvents, again.AddedEvents);
        Assert.Equal(first.AffectedMembers, again.AffectedMembers);
    }

    /// <summary>A member with no symbol is never given split evidence by any mode.</summary>
    [Fact]
    public void A_member_without_a_symbol_is_left_alone()
    {
        GateSixSeriesInput unready = new(
            new GateSixMember("0000000003", Ready: false, null, null, new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31)),
            [],
            [],
            WasRequested: false,
            []);

        foreach (var mode in Enum.GetValues<Gate6SplitMode>())
        {
            var composition = Gate6ShadowModes.Compose(mode, [unready], []);

            Assert.Empty(Assert.Single(composition.Inputs).Splits);
            Assert.Empty(composition.AffectedMembers);
        }
    }

    /// <summary>Only the legacy mode is production, and the other two refuse to be treated as such.</summary>
    [Fact]
    public void A_diagnostic_mode_refuses_to_be_gate_six_behaviour()
    {
        Assert.Equal(Gate6SplitMode.CurrentLegacy, Gate6ShadowModes.ProductionMode);
        Assert.False(Gate6ShadowModes.IsDiagnosticOnly(Gate6SplitMode.CurrentLegacy));

        Gate6ShadowModes.EnsureNotProductionBehaviour(Gate6SplitMode.CurrentLegacy);

        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            Assert.True(Gate6ShadowModes.IsDiagnosticOnly(mode));
            Assert.Throws<InvalidOperationException>(() => Gate6ShadowModes.EnsureNotProductionBehaviour(mode));
        }
    }
}
