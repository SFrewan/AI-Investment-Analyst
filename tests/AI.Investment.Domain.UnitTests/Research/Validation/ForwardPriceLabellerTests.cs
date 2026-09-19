using AI.Investment.Domain.Research.Validation;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Research.Validation;

/// <summary>
/// The forward-outcome label, attacked at every point where a split could become a return.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the one place in the platform where a wrong answer is both easy and
/// invisible.</strong> A four-for-one split quarters the quoted price overnight; a raw return
/// across it reports minus seventy-five per cent, which is indistinguishable by arithmetic from a
/// company that actually collapsed. If that number reaches a rank-correlation it will not throw,
/// will not look odd, and will quietly dominate whichever quintile the split happened to land in.
/// </para>
/// <para>
/// So each case below either proves an adjustment economically correct or proves a refusal fires.
/// The window semantics get the same treatment: a start price the cutoff had already seen would
/// let a rank be measured against a price that was fixed while the rank was being formed, which
/// is look-ahead wearing the clothes of an outcome.
/// </para>
/// </remarks>
public sealed class ForwardPriceLabellerTests
{
    /// <summary>A Monday session, chosen so the 20-session window stays inside one quarter.</summary>
    private static readonly DateTime FirstSession = OutcomeEvidence.Session(2024, 1, 1);

    /// <summary>A cutoff before the whole series, so the window opens on the first session.</summary>
    private static readonly DateTime EarlyCutoff = new(2023, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---- A: the plain case -----------------------------------------------------------------------

    [Fact]
    public void With_no_split_in_the_window_the_return_is_the_raw_price_relation()
    {
        // 100 rising by 1 a session. The window opens on the first session at 100 and closes 20
        // sessions later at 120.
        var result = OutcomeEvidence.Measure(EarlyCutoff, OutcomeEvidence.Series(FirstSession, 25, 100m, 1m));

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0.2m, result.ForwardReturn);
        Assert.Empty(result.SplitFactors);
        Assert.Equal(2, result.Evidence.Count);
    }

    // ---- B and C: known splits are economically neutral ---------------------------------------------

    [Fact]
    public void A_known_forward_split_inside_the_window_preserves_economic_continuity()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var effective = DateOnly.FromDateTime(flat[10].SessionCloseUtc);

        // The quotes quarter on the effective session, as the market's would. Nothing about the
        // company changed, so the measured return must be zero rather than minus seventy-five
        // per cent.
        var quoted = OutcomeEvidence.ApplySplitToQuotes(flat, effective, 4m, 1m);

        var result = OutcomeEvidence.Measure(
            EarlyCutoff,
            quoted,
            [OutcomeEvidence.Candidate(effective, landed: true)],
            OutcomeEvidence.Plan(OutcomeEvidence.Split(effective, 4m, 1m)));

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0m, result.ForwardReturn);
        Assert.Equal($"{effective:yyyy-MM-dd}=4/1", Assert.Single(result.SplitFactors));
    }

    [Fact]
    public void A_known_reverse_split_inside_the_window_preserves_economic_continuity()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 25, 2m);
        var effective = DateOnly.FromDateTime(flat[10].SessionCloseUtc);

        // One-for-ten: the quote multiplies by ten and the holding is unchanged.
        var quoted = OutcomeEvidence.ApplySplitToQuotes(flat, effective, 1m, 10m);

        Assert.Equal(20m, quoted[^1].Close);

        var result = OutcomeEvidence.Measure(
            EarlyCutoff,
            quoted,
            [OutcomeEvidence.Candidate(effective, landed: true)],
            OutcomeEvidence.Plan(OutcomeEvidence.Split(effective, 1m, 10m)));

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0m, result.ForwardReturn);
        Assert.Equal($"{effective:yyyy-MM-dd}=1/10", Assert.Single(result.SplitFactors));
    }

    [Fact]
    public void A_known_split_and_a_real_move_are_separated_correctly()
    {
        // Genuine 10% appreciation, and a two-for-one on top of it. The label must report 10%.
        var rising = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var effective = DateOnly.FromDateTime(rising[10].SessionCloseUtc);

        var quoted = OutcomeEvidence
            .ApplySplitToQuotes(rising, effective, 2m, 1m)
            .Select((close, index) => index >= 20 ? close with { Close = close.Close * 1.1m } : close)
            .ToList();

        var result = OutcomeEvidence.Measure(
            EarlyCutoff,
            quoted,
            [OutcomeEvidence.Candidate(effective, landed: true)],
            OutcomeEvidence.Plan(OutcomeEvidence.Split(effective, 2m, 1m)));

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0.1m, result.ForwardReturn);
    }

    // ---- D, E, F: the unresolved-split rule is window-specific ---------------------------------------

    [Fact]
    public void An_unresolved_split_inside_the_window_refuses_the_label()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var effective = DateOnly.FromDateTime(flat[10].SessionCloseUtc);

        var result = OutcomeEvidence.Measure(
            EarlyCutoff,
            OutcomeEvidence.ApplySplitToQuotes(flat, effective, 4m, 1m),
            [OutcomeEvidence.Candidate(effective, landed: false)],
            plan: null);

        Assert.Equal(OutcomeEligibility.CorporateActionCoverageRefused, result.Eligibility);
        Assert.Null(result.ForwardReturn);
        Assert.Contains("no corporate action", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_unresolved_split_before_the_window_does_not_poison_a_later_safe_window()
    {
        // The coverage rule is window-specific on purpose: a symbol with an unrecorded 2022 split
        // is not thereby disqualified from every later measurement, and treating it as if it were
        // would shrink the evaluable population for no evidential reason.
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m, 1m);
        var before = DateOnly.FromDateTime(FirstSession.AddDays(-30));

        var result = OutcomeEvidence.Measure(
            EarlyCutoff, flat, [OutcomeEvidence.Candidate(before, landed: false)]);

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0.2m, result.ForwardReturn);
    }

    [Fact]
    public void An_unresolved_split_after_the_window_does_not_poison_an_earlier_safe_window()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 40, 100m, 1m);
        var after = DateOnly.FromDateTime(flat[30].SessionCloseUtc);

        var result = OutcomeEvidence.Measure(
            EarlyCutoff, flat, [OutcomeEvidence.Candidate(after, landed: false)]);

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0.2m, result.ForwardReturn);
    }

    [Fact]
    public void A_split_effective_on_the_opening_session_is_already_in_that_quote()
    {
        // The boundary is open at the start and closed at the end. A split effective on the
        // opening session has already restated the price the window opens at, so applying it
        // again would invent a move that never happened.
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var opening = DateOnly.FromDateTime(flat[0].SessionCloseUtc);

        var result = OutcomeEvidence.Measure(
            EarlyCutoff,
            flat,
            [OutcomeEvidence.Candidate(opening, landed: true)],
            OutcomeEvidence.Plan(OutcomeEvidence.Split(opening, 4m, 1m)));

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(0m, result.ForwardReturn);
        Assert.Empty(result.SplitFactors);
    }

    /// <summary>A split nobody ever reported is still caught, by the path's own continuity.</summary>
    /// <remarks>
    /// The third guard, and the only one that does not depend on having been told. A step larger
    /// than the sealed tolerance is a corporate action the platform never heard about or a bad
    /// row, and both are indistinguishable from a real collapse by arithmetic alone.
    /// </remarks>
    [Fact]
    public void A_split_nobody_reported_is_caught_as_an_unexplained_discontinuity()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var effective = DateOnly.FromDateTime(flat[10].SessionCloseUtc);

        // Quotes quarter, and there is no candidate and no action to explain it.
        var result = OutcomeEvidence.Measure(
            EarlyCutoff, OutcomeEvidence.ApplySplitToQuotes(flat, effective, 4m, 1m));

        Assert.Equal(OutcomeEligibility.UnexplainedPriceDiscontinuity, result.Eligibility);
        Assert.Null(result.ForwardReturn);
    }

    // ---- the start-price rule ------------------------------------------------------------------------

    [Fact]
    public void The_window_opens_on_the_first_session_published_strictly_after_the_cutoff()
    {
        var series = OutcomeEvidence.Series(FirstSession, 30, 100m, 1m);

        // A cutoff exactly at a session's publication instant. That close was public at the
        // cutoff - the selector would have admitted it - so the window must open on the next one.
        var cutoff = series[5].PublishedAtUtc;

        var result = OutcomeEvidence.Measure(cutoff, series);

        Assert.Equal(OutcomeEligibility.Computed, result.Eligibility);
        Assert.Equal(series[6].SessionCloseUtc, result.StartSessionUtc);
        Assert.Equal(series[26].SessionCloseUtc, result.EndSessionUtc);
    }

    [Fact]
    public void A_cutoff_inside_the_publication_lag_still_cannot_use_that_session()
    {
        var series = OutcomeEvidence.Series(FirstSession, 30, 100m, 1m);

        // The close printed at 16:00 New York and becomes public four hours later. A cutoff
        // standing between the two has not seen it - and must not be able to trade against it.
        var cutoff = series[5].SessionCloseUtc.AddHours(1);

        var result = OutcomeEvidence.Measure(cutoff, series);

        Assert.Equal(series[5].SessionCloseUtc, result.StartSessionUtc);

        // Which is the honest reading: at that instant the price had printed but was not yet
        // published, so it is the first close the cutoff had NOT already seen.
        Assert.True(series[5].PublishedAtUtc > cutoff);
    }

    [Fact]
    public void The_window_never_opens_on_a_close_the_cutoff_had_already_seen()
    {
        var series = OutcomeEvidence.Series(FirstSession, 40, 100m, 1m);

        foreach (var index in new[] { 0, 3, 9, 15 })
        {
            var cutoff = series[index].PublishedAtUtc;
            var result = OutcomeEvidence.Measure(cutoff, series);

            Assert.True(result.IsComputed, $"probe at index {index} produced {result.Eligibility}");

            Assert.True(
                result.StartSessionUtc > series[index].SessionCloseUtc,
                $"the window opened on a session whose close was public at {cutoff:O}");
        }
    }

    // ---- G, H, I: missing and invalid prices -----------------------------------------------------------

    [Fact]
    public void A_series_with_no_session_after_the_cutoff_refuses_the_label()
    {
        var series = OutcomeEvidence.Series(FirstSession, 25, 100m);

        var result = OutcomeEvidence.Measure(series[^1].PublishedAtUtc, series);

        Assert.Equal(OutcomeEligibility.MissingStartPrice, result.Eligibility);
        Assert.Null(result.ForwardReturn);
    }

    [Fact]
    public void A_series_too_short_for_the_horizon_refuses_the_label()
    {
        var result = OutcomeEvidence.Measure(EarlyCutoff, OutcomeEvidence.Series(FirstSession, 15, 100m));

        Assert.Equal(OutcomeEligibility.InsufficientForwardSessions, result.Eligibility);
        Assert.Null(result.ForwardReturn);

        // And it is a different refusal from having no series at all, because the two call for
        // different responses.
        Assert.Equal(
            OutcomeEligibility.NoPriceSeries,
            OutcomeEvidence.Measure(EarlyCutoff, []).Eligibility);
    }

    [Fact]
    public void The_sixty_session_horizon_needs_more_sessions_than_the_twenty()
    {
        var series = OutcomeEvidence.Series(FirstSession, 40, 100m, 1m);

        Assert.Equal(
            OutcomeEligibility.Computed,
            OutcomeEvidence.Measure(EarlyCutoff, series, label: OutcomeEvidence.Label20).Eligibility);

        Assert.Equal(
            OutcomeEligibility.InsufficientForwardSessions,
            OutcomeEvidence.Measure(EarlyCutoff, series, label: OutcomeEvidence.Label60).Eligibility);
    }

    [Fact]
    public void A_non_positive_close_inside_the_window_refuses_the_label()
    {
        var series = OutcomeEvidence.Series(FirstSession, 25, 100m);
        series[7] = series[7] with { Close = 0m };

        var result = OutcomeEvidence.Measure(EarlyCutoff, series);

        Assert.Equal(OutcomeEligibility.InvalidPrice, result.Eligibility);
        Assert.Null(result.ForwardReturn);
    }

    [Fact]
    public void Two_disagreeing_closes_for_one_session_refuse_the_label()
    {
        // The price family's own ambiguity, and production holds exactly one instance of it.
        // Refused rather than resolved, for the same reason a contradicted financial fact is.
        var series = OutcomeEvidence.Series(FirstSession, 25, 100m);

        series.Add(series[7] with
        {
            Close = 250m,
            SemanticIdentity = series[7].SemanticIdentity + "|second",
        });

        var result = OutcomeEvidence.Measure(EarlyCutoff, series);

        Assert.Equal(OutcomeEligibility.AmbiguousPriceObservation, result.Eligibility);
        Assert.Null(result.ForwardReturn);
    }

    [Fact]
    public void A_refused_split_adjustment_plan_refuses_the_label()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var effective = DateOnly.FromDateTime(flat[10].SessionCloseUtc);

        // Two unsuperseded claims disagreeing about the ratio. The plan refuses rather than
        // choosing, and the label inherits the refusal rather than picking a factor.
        var plan = OutcomeEvidence.Plan(
            OutcomeEvidence.Split(effective, 4m, 1m),
            OutcomeEvidence.Split(effective, 2m, 1m));

        Assert.True(plan.IsRefused);

        var result = OutcomeEvidence.Measure(
            EarlyCutoff, flat, [OutcomeEvidence.Candidate(effective, landed: true)], plan);

        Assert.Equal(OutcomeEligibility.SplitAdjustmentRefused, result.Eligibility);
        Assert.Null(result.ForwardReturn);
    }

    // ---- J, K, L: nothing incidental reaches the answer ---------------------------------------------------

    [Fact]
    public void Shuffling_the_price_rows_changes_nothing()
    {
        var series = OutcomeEvidence.Series(FirstSession, 25, 100m, 1m);

        var forward = OutcomeEvidence.Measure(EarlyCutoff, series);
        var reversed = OutcomeEvidence.Measure(EarlyCutoff, Enumerable.Reverse(series).ToList());

        Assert.Equal(forward.ForwardReturn, reversed.ForwardReturn);
        Assert.Equal(forward.Canonical(), reversed.Canonical());
    }

    [Fact]
    public void Shuffling_the_split_evidence_changes_nothing()
    {
        var flat = OutcomeEvidence.Series(FirstSession, 25, 100m);
        var first = DateOnly.FromDateTime(flat[5].SessionCloseUtc);
        var second = DateOnly.FromDateTime(flat[15].SessionCloseUtc);

        var quoted = OutcomeEvidence.ApplySplitToQuotes(
            OutcomeEvidence.ApplySplitToQuotes(flat, first, 2m, 1m), second, 3m, 1m);

        var actions = new[]
        {
            OutcomeEvidence.Split(first, 2m, 1m),
            OutcomeEvidence.Split(second, 3m, 1m),
        };

        var candidates = new[]
        {
            OutcomeEvidence.Candidate(first, landed: true),
            OutcomeEvidence.Candidate(second, landed: true),
        };

        var forward = OutcomeEvidence.Measure(
            EarlyCutoff, quoted, candidates, OutcomeEvidence.Plan(actions));

        var reversed = OutcomeEvidence.Measure(
            EarlyCutoff, quoted, candidates.Reverse().ToList(), OutcomeEvidence.Plan(actions.Reverse().ToArray()));

        Assert.Equal(OutcomeEligibility.Computed, forward.Eligibility);
        Assert.Equal(0m, forward.ForwardReturn);
        Assert.Equal(forward.Canonical(), reversed.Canonical());
        Assert.Equal(2, forward.SplitFactors.Count);
    }

    [Fact]
    public void The_canonical_form_carries_no_row_identifier()
    {
        var result = OutcomeEvidence.Measure(EarlyCutoff, OutcomeEvidence.Series(FirstSession, 25, 100m, 1m));

        foreach (var line in result.Canonical())
        {
            Assert.False(Guid.TryParse(line.Split('=').Last(), out _));
            Assert.DoesNotContain(Environment.MachineName, line, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- the label contract itself ---------------------------------------------------------------------------

    [Fact]
    public void Changing_the_horizon_changes_the_label_identity()
    {
        Assert.NotEqual(OutcomeEvidence.Label20.Digest(), OutcomeEvidence.Label60.Digest());

        Assert.Equal("h20", OutcomeEvidence.Label20.Horizon.Canonical());
        Assert.Equal("h60", OutcomeEvidence.Label60.Horizon.Canonical());
    }

    [Fact]
    public void A_total_shareholder_return_cannot_be_declared()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(
            () => OutcomeLabelDefinition.Create(
                ForwardHorizon.Sessions20,
                OutcomeReturnKind.TotalShareholderReturn,
                StartPriceRule.FirstSessionPublishedStrictlyAfterCutoff,
                MissingPricePolicy.RefuseAndReport,
                UnresolvedActionPolicy.RefuseWindow));
    }

    [Fact]
    public void A_raw_close_return_across_a_split_cannot_be_declared()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(
            () => OutcomeLabelDefinition.Create(
                ForwardHorizon.Sessions20,
                OutcomeReturnKind.RawCloseOnly,
                StartPriceRule.FirstSessionPublishedStrictlyAfterCutoff,
                MissingPricePolicy.RefuseAndReport,
                UnresolvedActionPolicy.RefuseWindow));
    }

    [Fact]
    public void Assuming_an_unrecorded_split_did_not_happen_cannot_be_declared()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainRuleViolationException>(
            () => OutcomeLabelDefinition.Create(
                ForwardHorizon.Sessions20,
                OutcomeReturnKind.SplitAdjustedPriceOnly,
                StartPriceRule.FirstSessionPublishedStrictlyAfterCutoff,
                MissingPricePolicy.RefuseAndReport,
                UnresolvedActionPolicy.AssumeNoSplit));
    }

    [Fact]
    public void A_local_cutoff_is_refused()
    {
        Assert.Throws<AI.Investment.Domain.Exceptions.DomainValidationException>(
            () => OutcomeEvidence.Measure(
                new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Local),
                OutcomeEvidence.Series(FirstSession, 25, 100m)));
    }
}
