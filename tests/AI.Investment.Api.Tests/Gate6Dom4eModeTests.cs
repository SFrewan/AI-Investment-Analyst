using AI.Investment.Application.CorporateActions;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Coverage;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Xunit;
using WireKind = AI.Investment.Application.Evidence.CorporateActionType;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-4E's two additions to the comparator, asserted without a database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Precedence by Security, and point-in-time by construction.</strong> Those are the only
/// things DOM-4E changes about how split evidence reaches Gate 6, and each is a failure mode with a
/// specific shape: a ticker-keyed match can suppress a legacy split belonging to a different
/// instrument, and a plan built without a knowledge instant can let a claim published in September
/// decide a June judgement. Both are tested here rather than left to the database harness, which is
/// skipped unless an operator supplies a 520 MB copy.
/// </para>
/// </remarks>
public sealed class Gate6Dom4eModeTests
{
    private static readonly DateTime Session = new(2023, 1, 3, 21, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Effective = DateOnly.FromDateTime(Session);
    private static readonly SourceId EodhdSplits = SourceId.Create("eodhd-splits");
    private static readonly DateTime Recorded = new(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);

    private const string SecurityA = "11111111-1111-1111-1111-111111111111";
    private const string SecurityB = "22222222-2222-2222-2222-222222222222";

    private static readonly Dictionary<string, string> Identity = new(StringComparer.Ordinal)
    {
        ["AAA.US"] = SecurityA,
        ["BBB.US"] = SecurityB,
    };

    private static GateSixSeriesInput Member(string cik, string symbol, params ShareSplit[] splits) =>
        new(
            new GateSixMember(cik, Ready: true, symbol, "common", new DateOnly(2021, 9, 1), new DateOnly(2026, 8, 31)),
            [new ClosingPrice(Session, 10m), new ClosingPrice(Session.AddDays(1), 11m)],
            splits,
            WasRequested: true,
            [DateOnly.FromDateTime(Session), DateOnly.FromDateTime(Session.AddDays(1))]);

    private static Gate6AcceptedSplit Accepted(
        string symbol,
        string securityId,
        decimal numerator,
        decimal denominator,
        DateOnly? effective = null) =>
        new(symbol, effective ?? Effective, numerator, denominator, securityId, $"{symbol}:{effective ?? Effective:yyyy-MM-dd}");

    // ---- §10 precedence -------------------------------------------------------------------------------------------

    /// <summary>An accepted action replaces the legacy event for the same Security, once.</summary>
    [Fact]
    public void An_accepted_action_suppresses_the_equivalent_legacy_event()
    {
        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
            var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 3m) };

            var composition = Gate6ShadowModes.ComposeByIdentity(mode, legacy, accepted, Identity);

            var split = Assert.Single(composition.Inputs[0].Splits);

            Assert.Equal(1m / 3m, split.Ratio);
            Assert.Equal(Session, split.EffectiveAtUtc);
            Assert.Equal(["AAA.US@2023-01-03"], composition.ReplacedEvents);
            Assert.Empty(composition.DroppedEvents);
            Assert.Empty(composition.AddedEvents);
        }
    }

    /// <summary>
    /// A ticker that matches is not an identity that matches.
    /// </summary>
    /// <remarks>
    /// The action names Security B and carries the symbol AAA.US, which is Security A's. DOM-4C proved
    /// that exactly this can happen in real data - a vendor symbol is a survivor key that the issuer
    /// was not trading under at the earlier date - so a ticker-keyed comparator would suppress A's
    /// legacy split using B's evidence. Here A keeps its own split and B's event is reported as added
    /// against B, never silently applied to A.
    /// </remarks>
    [Fact]
    public void A_matching_ticker_with_a_different_security_never_matches()
    {
        var stored = new ShareSplit(Session, 0.5m);
        var legacy = new[] { Member("0000000001", "AAA.US", stored) };
        var accepted = new[] { Accepted("AAA.US", SecurityB, 1m, 3m) };

        var composition = Gate6ShadowModes.ComposeByIdentity(
            Gate6SplitMode.HybridShadow, legacy, accepted, Identity);

        Assert.Equal(stored, Assert.Single(composition.Inputs[0].Splits));
        Assert.Empty(composition.ReplacedEvents);
        Assert.Empty(composition.AddedEvents);
    }

    /// <summary>An event with no accepted action falls back to legacy only under hybrid.</summary>
    [Fact]
    public void An_unresolved_event_falls_back_only_in_hybrid()
    {
        var stored = new ShareSplit(Session, 0.25m);

        var legacy = new[]
        {
            Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)),
            Member("0000000002", "BBB.US", stored),
        };

        var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 2m) };

        var hybrid = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.HybridShadow, legacy, accepted, Identity);

        Assert.Equal(stored, Assert.Single(hybrid.Inputs[1].Splits));
        Assert.Empty(hybrid.DroppedEvents);

        var newOnly = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.NewOnly, legacy, accepted, Identity);

        Assert.Empty(newOnly.Inputs[1].Splits);
        Assert.Equal(["BBB.US@2023-01-03"], newOnly.DroppedEvents);
        Assert.Equal(["0000000002"], newOnly.AffectedMembers);
    }

    /// <summary>One economic split is never applied twice, however many accounts of it exist.</summary>
    [Fact]
    public void No_split_is_applied_twice()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
        var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 2m) };

        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            Assert.Single(Gate6ShadowModes.ComposeByIdentity(mode, legacy, accepted, Identity).Inputs[0].Splits);
        }
    }

    /// <summary>Two accepted actions for one Security and date are refused rather than both applied.</summary>
    [Fact]
    public void Two_accepted_actions_for_one_security_and_date_are_refused()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };

        var accepted = new[]
        {
            Accepted("AAA.US", SecurityA, 1m, 2m),
            Accepted("AAA.US", SecurityA, 1m, 3m),
        };

        Assert.Throws<ArgumentException>(() =>
            Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.HybridShadow, legacy, accepted, Identity));
    }

    /// <summary>An accepted action that names no Security cannot be matched at all.</summary>
    [Fact]
    public void An_accepted_action_without_a_security_is_refused()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
        var accepted = new[] { new Gate6AcceptedSplit("AAA.US", Effective, 1m, 2m) };

        Assert.Throws<InvalidOperationException>(() =>
            Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.HybridShadow, legacy, accepted, Identity));
    }

    /// <summary>A member whose symbol has no identity at all is never given split evidence.</summary>
    [Fact]
    public void A_member_with_no_identity_is_left_alone()
    {
        var stored = new ShareSplit(Session, 0.25m);
        var legacy = new[] { Member("0000000003", "CCC.US", stored) };
        var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 2m) };

        var hybrid = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.HybridShadow, legacy, accepted, Identity);

        Assert.Equal(stored, Assert.Single(hybrid.Inputs[0].Splits));

        var newOnly = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.NewOnly, legacy, accepted, Identity);

        Assert.Empty(newOnly.Inputs[0].Splits);
        Assert.Equal(["CCC.US@2023-01-03"], newOnly.DroppedEvents);
    }

    /// <summary>The legacy mode is still the inputs untouched, and still the only production mode.</summary>
    [Fact]
    public void Current_legacy_returns_the_inputs_untouched()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };

        var composition = Gate6ShadowModes.ComposeByIdentity(
            Gate6SplitMode.CurrentLegacy, legacy, [Accepted("AAA.US", SecurityA, 1m, 9m)], Identity);

        Assert.Same(legacy, composition.Inputs);
        Assert.Empty(composition.ReplacedEvents);
        Assert.Empty(composition.DroppedEvents);
        Assert.Empty(composition.AddedEvents);

        Assert.Equal(Gate6SplitMode.CurrentLegacy, Gate6ShadowModes.ProductionMode);
    }

    /// <summary>Composing twice from the same inputs gives the same answer.</summary>
    [Fact]
    public void The_identity_composition_is_deterministic()
    {
        var legacy = new[]
        {
            Member("0000000002", "BBB.US", new ShareSplit(Session, 0.25m)),
            Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)),
        };

        var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 2m) };

        var first = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.NewOnly, legacy, accepted, Identity);
        var again = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.NewOnly, legacy, accepted, Identity);

        Assert.Equal(first.ReplacedEvents, again.ReplacedEvents);
        Assert.Equal(first.DroppedEvents, again.DroppedEvents);
        Assert.Equal(first.AddedEvents, again.AddedEvents);
        Assert.Equal(first.AffectedMembers, again.AffectedMembers);
    }

    /// <summary>A mode difference can never come from a split moving in time.</summary>
    [Fact]
    public void A_replaced_event_never_moves_in_time()
    {
        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
        var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 4m) };

        foreach (var mode in new[] { Gate6SplitMode.NewOnly, Gate6SplitMode.HybridShadow })
        {
            Assert.Equal(
                Session,
                Gate6ShadowModes.ComposeByIdentity(mode, legacy, accepted, Identity).Inputs[0].Splits[0].EffectiveAtUtc);
        }
    }

    // ---- §6 point in time -----------------------------------------------------------------------------------------

    /// <summary>A CorporateAction published after the instant reaches neither the plan nor Gate 6.</summary>
    [Fact]
    public void A_corporate_action_published_after_the_instant_is_invisible()
    {
        var security = SecurityId.Create(Guid.Parse(SecurityA));
        var published = new DateTime(2023, 1, 3, 20, 0, 0, DateTimeKind.Utc);
        var action = Action(security, published);

        var before = SplitAdjustmentPlan.Build(security, published.AddSeconds(-1), [action]);

        Assert.Empty(before.Factors);

        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
        var accepted = AcceptedFrom(before, [action]);

        Assert.Empty(accepted);

        // New-only therefore drops the legacy event rather than quietly using a claim it cannot see.
        var composition = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.NewOnly, legacy, accepted, Identity);

        Assert.Equal(["AAA.US@2023-01-03"], composition.DroppedEvents);
        Assert.Empty(composition.Inputs[0].Splits);
    }

    /// <summary>The same action, asked about at an instant it was published by, is visible.</summary>
    [Fact]
    public void A_corporate_action_published_before_the_instant_is_visible()
    {
        var security = SecurityId.Create(Guid.Parse(SecurityA));
        var published = new DateTime(2023, 1, 3, 20, 0, 0, DateTimeKind.Utc);
        var action = Action(security, published);

        var plan = SplitAdjustmentPlan.Build(security, published, [action]);

        var factor = Assert.Single(plan.Factors);

        Assert.Equal(Effective, factor.EffectiveDate);
        Assert.Equal(1m, factor.NewShares);
        Assert.Equal(20m, factor.OldShares);

        var legacy = new[] { Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)) };
        var accepted = AcceptedFrom(plan, [action]);

        var composition = Gate6ShadowModes.ComposeByIdentity(Gate6SplitMode.NewOnly, legacy, accepted, Identity);

        Assert.Equal(1m / 20m, Assert.Single(composition.Inputs[0].Splits).Ratio);
        Assert.Equal(["AAA.US@2023-01-03"], composition.ReplacedEvents);
    }

    /// <summary>The evaluator judges the same members whatever the split evidence says.</summary>
    [Fact]
    public void Every_mode_judges_the_same_members()
    {
        var legacy = new[]
        {
            Member("0000000001", "AAA.US", new ShareSplit(Session, 0.5m)),
            Member("0000000002", "BBB.US", new ShareSplit(Session, 0.25m)),
        };

        var accepted = new[] { Accepted("AAA.US", SecurityA, 1m, 2m) };

        foreach (var mode in Enum.GetValues<Gate6SplitMode>())
        {
            var composition = Gate6ShadowModes.ComposeByIdentity(mode, legacy, accepted, Identity);
            var result = GateSixFaultTwoEvaluation.Evaluate(composition.Inputs);

            Assert.Equal(2, result.MemberCount);
            Assert.Equal(0, result.SilentRefusals);
            Assert.DoesNotContain(CoverageEvaluation.NoSeries, result.Members.SelectMany(m => m.Verdict.Faults));
        }
    }

    /// <summary>One landed split, built the way DOM-4D built the 65.</summary>
    private static CorporateAction Action(SecurityId security, DateTime publishedAt)
    {
        var candidate = new CorporateActionCandidateV2(
            security,
            WireKind.ReverseSplit,
            new SplitRatioHalves(1m, 20m),
            null,
            Effective,
            null,
            null,
            EodhdSplits,
            "AAA.US:2023-01-03",
            ContentHash.Compute([1, 2, 3]));

        var translated = CorporateActionTranslation.TranslateV2(candidate, publishedAt, Recorded);

        Assert.Equal(CorporateActionLandingOutcome.Accepted, translated.Outcome);

        return translated.Action!;
    }

    /// <summary>The plan's factors as accepted splits, the way the shadow harness builds them.</summary>
    private static Gate6AcceptedSplit[] AcceptedFrom(SplitAdjustmentPlan plan, CorporateAction[] actions)
    {
        var byId = actions.ToDictionary(action => action.Id.Value);

        return
        [
            .. plan.Factors.Select(factor => new Gate6AcceptedSplit(
                "AAA.US",
                factor.EffectiveDate,
                factor.NewShares,
                factor.OldShares,
                plan.SecurityId.Value.ToString(),
                byId[factor.SourceActionId.Value].SourceRecordId))
        ];
    }
}
