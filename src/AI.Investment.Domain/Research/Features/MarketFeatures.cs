using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research.Features;

/// <summary>
/// How many trading sessions the platform observed for a security in a fixed trailing window.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A count of observations, not a price.</strong> That is what makes it safe without
/// corporate actions: a split changes what a close <em>means</em>, but it does not change whether
/// there was a session on a given day. The same number comes out whether or not the instrument
/// split during the window.
/// </para>
/// <para>
/// The window is counted backwards from the cutoff on the period each close describes - the
/// session date - because the question is about sessions rather than about when the vendor
/// published them. Admissibility was already settled on publication, upstream.
/// </para>
/// </remarks>
public sealed class SessionsObservedFeature : ResearchFeature
{
    /// <summary>A calendar year of sessions, which for a US listing is about 252 of them.</summary>
    public const int WindowDays = 365;

    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.SessionsObserved,
        CalculationVersion.Create(1, 0),
        $"How many distinct session dates within the {WindowDays} days ending at the cutoff the "
        + "platform holds an admitted security.close observation for. A count of sessions, never a price.",
        [new FeatureInputRequirement(ResearchSources.EodhdEod, ResearchSources.SecurityClose, 1)],
        FeatureSubjectScope.Security,
        UnitOfMeasure.Count,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.HigherMeansMoreEvidence,
        "none - a count of sessions, not a ratio",
        temporalWindowDays: WindowDays);

    public SessionsObservedFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var from = snapshot.Cutoff.AsOfUtc.AddDays(-WindowDays);

        var inWindow = Closes(snapshot, subjectKey)
            .Where(datum => datum.PeriodUtc > from && datum.PeriodUtc <= snapshot.Cutoff.AsOfUtc)
            .ToList();

        if (inWindow.Count == 0)
        {
            return Refuse(
                snapshot,
                subjectKey,
                FeatureStatus.InsufficientHistory,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Admitted closes exist but none falls in the {WindowDays} days ending "
                    + $"{snapshot.Cutoff}. A window with nothing in it is not a window with zero sessions."));
        }

        var sessions = inWindow.Select(datum => datum.PeriodUtc.Date).Distinct().Count();

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Count(sessions),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{sessions} distinct session dates observed in the {WindowDays} days ending {snapshot.Cutoff}."),
            inWindow);
    }

    internal static List<ResearchDatum> Closes(ResearchInputSnapshot snapshot, string subjectKey) =>
        snapshot.For(subjectKey, ResearchSources.SecurityClose)
            .Where(datum => string.Equals(datum.SourceId, ResearchSources.EodhdEod, StringComparison.Ordinal))
            .OrderBy(datum => datum.PeriodUtc)
            .ThenBy(datum => datum.SemanticIdentity, StringComparer.Ordinal)
            .ToList();
}

/// <summary>
/// How many whole days before the cutoff the most recent observed session fell.
/// </summary>
/// <remarks>
/// A freshness statement about the price record, and nothing else. It is unaffected by splits for
/// the same reason the session count is: the date of a session does not move when the shares do.
/// A large value means the platform's price picture was stale at the cutoff - which is a fact about
/// the record, not a view about the instrument.
/// </remarks>
public sealed class LatestCloseAgeFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.LatestCloseAgeDays,
        CalculationVersion.Create(1, 0),
        "Whole days between the most recent admitted security.close session date and the knowledge "
        + "cutoff. A statement about the freshness of the price record, never about the price.",
        [new FeatureInputRequirement(ResearchSources.EodhdEod, ResearchSources.SecurityClose, 1)],
        FeatureSubjectScope.Security,
        UnitOfMeasure.Days,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.None,
        FeatureOrdinality.HigherMeansStalerEvidence,
        "none - an elapsed duration, not a ratio");

    public LatestCloseAgeFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var closes = SessionsObservedFeature.Closes(snapshot, subjectKey);
        var latest = closes[^1];

        var age = FeatureNumericPolicy.WholeDaysBetween(
            latest.PeriodUtc.Date == latest.PeriodUtc
                ? latest.PeriodUtc
                : latest.PeriodUtc.Date.ToUniversalTime(),
            snapshot.Cutoff.AsOfUtc);

        return Value(
            snapshot,
            subjectKey,
            MetricValue.Days(age),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Most recent admitted session {latest.PeriodUtc:yyyy-MM-dd}, {age} whole days before "
                + $"the cutoff."),
            [latest]);
    }
}

/// <summary>
/// The refusal probe: a feature that genuinely needs corporate actions and therefore cannot run.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It is in the catalogue on purpose.</strong> A guard that says "no feature depends on
/// corporate actions" is satisfied trivially by a catalogue that contains no such feature, and a
/// refusal path that is never taken is a refusal path nobody has tested. This one declares
/// <see cref="CorporateActionsDependency.Required"/>, so the engine refuses it for every subject
/// with <see cref="FeatureStatus.CorporateActionCoverageRequired"/> before any arithmetic happens.
/// </para>
/// <para>
/// <strong>And it cannot be made to compute by mistake.</strong>
/// <see cref="Compute"/> throws rather than returning a value: the engine is supposed to have
/// refused already, so reaching the body at all means the gate has been removed, and that is a
/// defect rather than a number.
/// </para>
/// <para>
/// The arithmetic it would do - a close a year ago against a close at the cutoff - is exactly the
/// shape a split corrupts. Twenty-three Gate 6-relevant split events currently have no
/// <c>CorporateAction</c>, so a two-for-one split inside the window would show as a 50% fall.
/// </para>
/// </remarks>
public sealed class PriceChangeOneYearFeature : ResearchFeature
{
    public static FeatureDefinition Contract { get; } = FeatureDefinition.Create(
        ResearchFeatureKeys.PriceChangeOneYear,
        CalculationVersion.Create(1, 0),
        "The proportional change in security.close over the year ending at the cutoff. Requires "
        + "split adjustment: an unadjusted two-for-one split inside the window reads as a 50% fall. "
        + "Declared Required and refused in this build.",
        [new FeatureInputRequirement(ResearchSources.EodhdEod, ResearchSources.SecurityClose, 2)],
        FeatureSubjectScope.Security,
        UnitOfMeasure.Ratio,
        MissingDataPolicy.RefuseAndReport,
        RevisionPolicy.LatestKnowableAtCutoff,
        CorporateActionsDependency.Required,
        FeatureOrdinality.NoSemanticOrdering,
        "the close one year before the cutoff",
        temporalWindowDays: SessionsObservedFeature.WindowDays);

    public PriceChangeOneYearFeature()
        : base(Contract)
    {
    }

    public override FeatureResult Compute(ResearchInputSnapshot snapshot, string subjectKey) =>
        throw new DomainRuleViolationException(
            "PriceChangeOneYear.NotComputableWithoutCorporateActions",
            $"'{Contract.Key}' declares CorporateActionsDependency = "
            + $"{CorporateActionsDependency.Required} and the engine refuses it before reaching any "
            + "arithmetic. Arriving here means that gate was removed, which would ship a price change "
            + "that is wrong by whatever the split ratio was, for every instrument that split.");
}
