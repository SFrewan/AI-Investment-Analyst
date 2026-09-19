using System.Globalization;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Opportunities.Equity;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Validation;

/// <summary>
/// Whether a forward outcome could be measured for one subject and window, and if not, why.
/// </summary>
/// <remarks>
/// <strong>No silent exclusion and no substituted zero.</strong> A subject whose outcome could not
/// be measured is reported with the reason, because outcome availability is not random: a symbol
/// with no price series, or one whose window straddles a split nobody recorded, is a particular
/// kind of company, and dropping them quietly would make the surviving population look like the
/// whole one.
/// </remarks>
public enum OutcomeEligibility
{
    /// <summary>Not judged. Never produced; present so <c>default</c> names a case.</summary>
    Unjudged = 0,

    /// <summary>A return was measured.</summary>
    Computed = 1,

    /// <summary>The subject has no price series at all.</summary>
    NoPriceSeries = 2,

    /// <summary>No session was published after the cutoff, so the window cannot open.</summary>
    MissingStartPrice = 3,

    /// <summary>The series ends before the horizon completes.</summary>
    InsufficientForwardSessions = 4,

    /// <summary>The session the window should close on has no observation.</summary>
    MissingEndPrice = 5,

    /// <summary>
    /// A split candidate falls inside the window with no corporate action to adjust by, so the
    /// price path may contain a step that is not a return.
    /// </summary>
    CorporateActionCoverageRefused = 6,

    /// <summary>
    /// The known splits were applied and a step too large to be trading remains, so a corporate
    /// action nobody recorded, or a bad row, is still in the path.
    /// </summary>
    UnexplainedPriceDiscontinuity = 7,

    /// <summary>
    /// Two knowable closes for one session disagree. Refused rather than resolved, exactly as a
    /// contradicted financial fact is.
    /// </summary>
    AmbiguousPriceObservation = 8,

    /// <summary>The window falls outside the period the platform holds prices for.</summary>
    OutsidePriceCoverage = 9,

    /// <summary>A close is zero or negative, which no return can be computed from.</summary>
    InvalidPrice = 10,

    /// <summary>The subject's symbol resolves to more than one security.</summary>
    AmbiguousSecurityIdentity = 11,

    /// <summary>The split-adjustment plan itself refused - conflicting or cancelled claims.</summary>
    SplitAdjustmentRefused = 12,

    /// <summary>A stated refusal none of the above describes.</summary>
    OtherExplicitReason = 13,
}

/// <summary>One close, as the platform holds it.</summary>
/// <param name="SessionCloseUtc">The instant the session closed.</param>
/// <param name="PublishedAtUtc">When the close became public. The only instant a cutoff may read.</param>
/// <param name="Close">The quoted close, unadjusted.</param>
/// <param name="SemanticIdentity">Source, subject, attribute, session and record - never a row id.</param>
public sealed record SessionClose(
    DateTime SessionCloseUtc,
    DateTime PublishedAtUtc,
    decimal Close,
    string SemanticIdentity);

/// <summary>A split event a vendor reported, whether or not it became a corporate action.</summary>
/// <param name="EventDate">The date the vendor stated.</param>
/// <param name="HasLandedAction">
/// Whether a <see cref="CorporateAction"/> exists for it. When false the event is real evidence of
/// a split the platform cannot adjust by.
/// </param>
/// <param name="SemanticIdentity">The candidate observation's portable identity.</param>
public sealed record SplitCandidate(DateOnly EventDate, bool HasLandedAction, string SemanticIdentity);

/// <summary>One subject's forward outcome under one label, or the reason there is none.</summary>
public sealed record OutcomeLabelResult
{
    private OutcomeLabelResult(
        string subjectKey,
        string labelDigest,
        DateTime cutoffUtc,
        OutcomeEligibility eligibility,
        decimal? forwardReturn,
        DateTime? startSessionUtc,
        DateTime? endSessionUtc,
        IReadOnlyList<string> evidence,
        IReadOnlyList<string> splitFactors,
        string detail)
    {
        SubjectKey = subjectKey;
        LabelDigest = labelDigest;
        CutoffUtc = cutoffUtc;
        Eligibility = eligibility;
        ForwardReturn = forwardReturn;
        StartSessionUtc = startSessionUtc;
        EndSessionUtc = endSessionUtc;
        Evidence = evidence;
        SplitFactors = splitFactors;
        Detail = detail;
    }

    /// <summary>The security symbol the outcome is about.</summary>
    public string SubjectKey { get; }

    public string LabelDigest { get; }

    public DateTime CutoffUtc { get; }

    public OutcomeEligibility Eligibility { get; }

    /// <summary>
    /// The split-adjusted price return, or null. Never zero for a refusal.
    /// </summary>
    public decimal? ForwardReturn { get; }

    public DateTime? StartSessionUtc { get; }

    public DateTime? EndSessionUtc { get; }

    /// <summary>The semantic identities of the two closes the return was measured between.</summary>
    public IReadOnlyList<string> Evidence { get; }

    /// <summary>The splits applied, canonically, so the adjustment can be checked by hand.</summary>
    public IReadOnlyList<string> SplitFactors { get; }

    public string Detail { get; }

    public bool IsComputed => Eligibility == OutcomeEligibility.Computed;

    internal static OutcomeLabelResult Refused(
        string subjectKey,
        string labelDigest,
        DateTime cutoffUtc,
        OutcomeEligibility eligibility,
        string detail) =>
        new(subjectKey, labelDigest, cutoffUtc, eligibility, null, null, null, [], [], detail);

    internal static OutcomeLabelResult Computed(
        string subjectKey,
        string labelDigest,
        DateTime cutoffUtc,
        decimal forwardReturn,
        DateTime startSessionUtc,
        DateTime endSessionUtc,
        IReadOnlyList<string> evidence,
        IReadOnlyList<string> splitFactors,
        string detail) =>
        new(subjectKey, labelDigest, cutoffUtc, OutcomeEligibility.Computed, forwardReturn,
            startSessionUtc, endSessionUtc, evidence, splitFactors, detail);

    public IReadOnlyList<string> Canonical() =>
    [
        $"subject={SubjectKey}",
        $"label={LabelDigest}",
        $"cutoff={CutoffUtc.ToString("O", CultureInfo.InvariantCulture)}",
        $"eligibility={Eligibility}",
        $"start={StartSessionUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "none"}",
        $"end={EndSessionUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "none"}",
        $"return={(ForwardReturn is null ? "none" : FeatureNumericPolicy.Canonical(ForwardReturn.Value))}",
        .. SplitFactors.Select(factor => $"split={factor}"),
        .. Evidence.Select(identity => $"evidence={identity}"),
    ];

    public override string ToString() => IsComputed
        ? string.Create(CultureInfo.InvariantCulture, $"{SubjectKey}: {ForwardReturn:0.####}")
        : $"{SubjectKey}: {Eligibility}";
}

/// <summary>
/// Measures a split-safe forward price return, or refuses the window.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The safety rule is the load-bearing part, and it is window-specific.</strong> A symbol
/// with an unrecorded split in 2022 is not thereby disqualified from a 2024 window: what matters
/// is only whether something unaccounted-for touches <em>this</em> interval. That keeps the
/// evaluable population honest without pretending corporate-action coverage is complete, which
/// globally it is not.
/// </para>
/// <para>
/// <strong>Three independent guards, because each catches what the others cannot.</strong> A
/// vendor split candidate with no corporate action refuses the window outright - the platform
/// knows a split happened and cannot adjust for it. The known splits are then applied by
/// <see cref="SplitAdjustment"/>, which is the authoritative transformation and not reimplemented
/// here. And the adjusted path is walked for a remaining step too large to be trading, which
/// catches a split no vendor ever told us about. Silence is not evidence of absence, so the third
/// guard exists precisely because the first two only know what they were told.
/// </para>
/// <para>
/// <strong>No clock, no store, no provider, no model.</strong> The label is a function of the
/// prices, the candidates, the actions and the cutoff.
/// </para>
/// </remarks>
public static class ForwardPriceLabeller
{
    /// <summary>
    /// Measures one subject's forward return, or states why it could not be measured.
    /// </summary>
    /// <param name="definition">The versioned label rule.</param>
    /// <param name="subjectKey">The security symbol.</param>
    /// <param name="cutoffUtc">The ranking knowledge cutoff. The window opens strictly after it.</param>
    /// <param name="series">Every close the platform holds for the subject, in any order.</param>
    /// <param name="candidates">Every vendor split event for the subject, in any order.</param>
    /// <param name="plan">
    /// The split-adjustment plan for the subject's security, or null when the symbol resolves to
    /// no registered security. A null plan is not an assertion that no split occurred - the
    /// candidates carry that question - it only means there is nothing to adjust by.
    /// </param>
    public static OutcomeLabelResult Measure(
        OutcomeLabelDefinition definition,
        string subjectKey,
        DateTime cutoffUtc,
        IReadOnlyList<SessionClose> series,
        IReadOnlyList<SplitCandidate> candidates,
        SplitAdjustmentPlan? plan)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(candidates);

        if (cutoffUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(
                nameof(cutoffUtc),
                "A knowledge cutoff must be UTC. A local instant would make the window's opening "
                + "session depend on where the machine was.");
        }

        var digest = definition.Digest();

        OutcomeLabelResult Refuse(OutcomeEligibility eligibility, string detail) =>
            OutcomeLabelResult.Refused(subjectKey, digest, cutoffUtc, eligibility, detail);

        if (series.Count == 0)
        {
            return Refuse(
                OutcomeEligibility.NoPriceSeries,
                $"'{subjectKey}' has no close observations at all, so no window can be opened.");
        }

        // Two knowable closes for one session that disagree. Refused rather than resolved, for the
        // same reason a contradicted financial fact is: nothing in the evidence chooses.
        var contradicted = series
            .GroupBy(close => close.SessionCloseUtc)
            .Where(group => group.Select(close => close.Close).Distinct().Count() > 1)
            .Select(group => group.Key)
            .OrderBy(session => session)
            .ToList();

        var ordered = series
            .OrderBy(close => close.SessionCloseUtc)
            .ThenBy(close => close.SemanticIdentity, StringComparer.Ordinal)
            .ToList();

        // Strictly after the cutoff, and on PUBLICATION rather than on the session instant. A
        // close prints at 16:00 New York and becomes public four hours later; a cutoff standing
        // between those two instants has not seen it, and opening a window on it would let a rank
        // be measured against a price that was already fixed while the rank was being formed.
        var startIndex = ordered.FindIndex(close => close.PublishedAtUtc > cutoffUtc);

        if (startIndex < 0)
        {
            return Refuse(
                OutcomeEligibility.MissingStartPrice,
                $"No close for '{subjectKey}' was published after {cutoffUtc:O}; the series ends at "
                + $"{ordered[^1].SessionCloseUtc:O}.");
        }

        var endIndex = startIndex + definition.Horizon.Sessions;

        if (endIndex >= ordered.Count)
        {
            return Refuse(
                OutcomeEligibility.InsufficientForwardSessions,
                $"'{subjectKey}' has {ordered.Count - startIndex - 1} sessions after the window "
                + $"opened and the horizon needs {definition.Horizon.Sessions}.");
        }

        var window = ordered.GetRange(startIndex, definition.Horizon.Sessions + 1);
        var start = window[0];
        var end = window[^1];

        if (contradicted.Any(session => session >= start.SessionCloseUtc && session <= end.SessionCloseUtc))
        {
            return Refuse(
                OutcomeEligibility.AmbiguousPriceObservation,
                $"Two knowable closes disagree for a session inside the window for '{subjectKey}'. "
                + "Nothing in the evidence chooses between them, so the outcome is refused rather "
                + "than measured against one of them.");
        }

        if (window.Any(close => close.Close <= 0m))
        {
            return Refuse(
                OutcomeEligibility.InvalidPrice,
                $"A close inside the window for '{subjectKey}' is zero or negative.");
        }

        // The window in dates, for matching split events. Open at the start session and closed at
        // the end: a split effective on the opening session is already in that session's quote, so
        // it restates nothing inside the window.
        var from = DateOnly.FromDateTime(start.SessionCloseUtc);
        var to = DateOnly.FromDateTime(end.SessionCloseUtc);

        var inWindow = candidates
            .Where(candidate => candidate.EventDate > from && candidate.EventDate <= to)
            .OrderBy(candidate => candidate.EventDate)
            .ThenBy(candidate => candidate.SemanticIdentity, StringComparer.Ordinal)
            .ToList();

        var unaccounted = inWindow.Where(candidate => !candidate.HasLandedAction).ToList();

        if (unaccounted.Count > 0)
        {
            return Refuse(
                OutcomeEligibility.CorporateActionCoverageRefused,
                $"{unaccounted.Count} split event(s) fall inside the window for '{subjectKey}' with "
                + $"no corporate action to adjust by: "
                + $"{string.Join(", ", unaccounted.Select(c => c.EventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))}. "
                + "A raw return across a split reports the ratio as performance.");
        }

        if (plan is { IsRefused: true })
        {
            return Refuse(
                OutcomeEligibility.SplitAdjustmentRefused,
                $"The split-adjustment plan for '{subjectKey}' refused: {plan.Refusal}. {plan.Detail}");
        }

        // Only the splits effective inside the window matter to a return between its two ends:
        // anything before the start restates both closes equally and cancels.
        var applicable = (plan?.Factors ?? [])
            .Where(factor => factor.EffectiveDate > from && factor.EffectiveDate <= to)
            .OrderBy(factor => factor.EffectiveDate)
            .ToList();

        var splits = applicable
            .Select(factor => new ShareSplit(
                factor.EffectiveDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                factor.NewShares / factor.OldShares))
            .ToList();

        // The authoritative transformation, not a second formula. It restates the path into one
        // share basis and walks it for a step no known split explains.
        var adjusted = SplitAdjustment.Apply(
            window.Select(close => new ClosingPrice(close.SessionCloseUtc, close.Close)).ToList(),
            splits,
            OutcomeLabelDefinition.MaxUnexplainedMove);

        if (!adjusted.IsUsable)
        {
            return Refuse(
                adjusted.Refusal == SeriesRefusal.UnexplainedDiscontinuity
                    ? OutcomeEligibility.UnexplainedPriceDiscontinuity
                    : OutcomeEligibility.InvalidPrice,
                $"The price path for '{subjectKey}' could not be made continuous: {adjusted.Explanation}");
        }

        var adjustedStart = adjusted.Prices[0].Close;
        var adjustedEnd = adjusted.Prices[^1].Close;

        if (adjustedStart <= 0m)
        {
            return Refuse(
                OutcomeEligibility.InvalidPrice,
                $"The restated opening close for '{subjectKey}' is not positive.");
        }

        var forwardReturn = Math.Round(
            (adjustedEnd / adjustedStart) - 1m,
            OutcomeLabelDefinition.Precision,
            MidpointRounding.ToEven);

        return OutcomeLabelResult.Computed(
            subjectKey,
            digest,
            cutoffUtc,
            forwardReturn,
            start.SessionCloseUtc,
            end.SessionCloseUtc,
            [start.SemanticIdentity, end.SemanticIdentity],
            applicable
                .Select(factor => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{factor.EffectiveDate:yyyy-MM-dd}={SplitRatio.Create(factor.NewShares, factor.OldShares).Canonical}"))
                .ToList(),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{definition.Horizon.Sessions} sessions from {start.SessionCloseUtc:yyyy-MM-dd} to "
                + $"{end.SessionCloseUtc:yyyy-MM-dd}, {applicable.Count} split(s) applied. "
                + $"Price only - excludes dividends."));
    }
}
