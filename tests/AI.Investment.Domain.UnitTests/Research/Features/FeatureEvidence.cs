using System.Globalization;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.UnitTests.Research.Features;

/// <summary>
/// Hand-built evidence for the feature tests, routed through the real selector.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing here shortcuts the point-in-time rule.</strong> A snapshot is always built by
/// running <see cref="PointInTimeSelector"/> over candidates, exactly as the canary does, so a test
/// that expects a datum to be excluded is testing the selector the production path uses rather than
/// a convenient stand-in.
/// </para>
/// <para>
/// The admissibility rulings mirror what INT-1A measured against production: financials and closes
/// are admissible, and the company profile is not.
/// </para>
/// </remarks>
internal static class FeatureEvidence
{
    internal static readonly DateTime Cutoff2024 = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    internal static KnowledgeCutoff Cutoff => KnowledgeCutoff.At(Cutoff2024);

    /// <summary>The rulings, as measured in production and restated in INT-1A.</summary>
    internal static EvidenceAdmissibility Admissibility { get; } = EvidenceAdmissibility.Of(
    [
        new EvidenceFamilyRuling(
            ResearchSources.SecEdgar, ResearchSources.FinancialsPrefix,
            PublicationSemantics.IndependentlyEstablished, "649,597 rows measured: zero with all three equal."),

        new EvidenceFamilyRuling(
            ResearchSources.EodhdEod, ResearchSources.SecurityClose,
            PublicationSemantics.IndependentlyEstablished, "405,898 rows measured: median lag 0.17 days."),

        new EvidenceFamilyRuling(
            ResearchSources.SecEdgar, ResearchSources.CompanyProfilePrefix,
            PublicationSemantics.CollapsedToRetrievalInstant,
            "6,439 rows measured: 100% have period, publication and retrieval identical."),
    ]);

    internal static DateTime Day(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// One candidate datum, with an explicit source-record id so revisions can be distinguished.
    /// </summary>
    internal static ResearchCandidate Datum(
        string subject,
        string attribute,
        DateTime period,
        DateTime published,
        decimal value,
        string source = ResearchSources.SecEdgar,
        string record = "r1")
    {
        var periodText = period.ToString("O", CultureInfo.InvariantCulture);

        return new ResearchCandidate(
            SemanticIdentity: $"{source}|{subject}|{attribute}|{periodText}|{record}",
            LogicalFactKey: $"{subject}|{attribute}|{periodText}",
            SubjectKey: subject,
            SourceId: source,
            Attribute: attribute,
            PeriodUtc: period,
            PublishedAtUtc: published,
            ValueCanonical: value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>A textual datum, for the cases where a feature meets something that is not a number.</summary>
    internal static ResearchCandidate Text(
        string subject,
        string attribute,
        DateTime instant,
        string value,
        string source = ResearchSources.SecEdgar) =>
        new(SemanticIdentity: $"{source}|{subject}|{attribute}|{instant:O}|profile",
            LogicalFactKey: $"{subject}|{attribute}|{instant:O}",
            SubjectKey: subject,
            SourceId: source,
            Attribute: attribute,
            PeriodUtc: instant,
            PublishedAtUtc: instant,
            ValueCanonical: value);

    /// <summary>One annual revenue figure, published the following spring.</summary>
    internal static ResearchCandidate AnnualRevenue(
        string subject, int year, decimal value, string record = "r1") =>
        Datum(subject, FinancialFigures.Revenue, Day(year, 12, 31), Day(year + 1, 3, 1), value, record: record);

    /// <summary>The whole pipeline: candidates, the real selector, a snapshot.</summary>
    internal static ResearchInputSnapshot Snapshot(
        IEnumerable<ResearchCandidate> candidates,
        DateTime? cutoff = null,
        IReadOnlyList<UniverseWindow>? universe = null)
    {
        var horizon = KnowledgeCutoff.At(cutoff ?? Cutoff2024);

        var selections = PointInTimeSelector.Select(horizon, Admissibility, universe ?? [], candidates);

        return ResearchInputSnapshot.From(horizon, selections);
    }

    /// <summary>A company-scope run over a stated universe.</summary>
    internal static FeatureRun Run(
        ResearchInputSnapshot snapshot,
        IReadOnlyCollection<string> universe,
        IEnumerable<IResearchFeature>? catalogue = null) =>
        new FeatureEngine(catalogue ?? ResearchFeatureCatalogue.Company).Run(
            new FeatureRunRequest(
                snapshot.Cutoff, "test-universe", FeatureSubjectScope.Company, universe),
            snapshot);

    /// <summary>One feature's verdict on one subject, out of a completed run.</summary>
    internal static FeatureResult Result(FeatureRun run, MetricId feature, string subject) =>
        run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == feature.Value)
            .Results
            .Single(result => string.Equals(result.SubjectKey, subject, StringComparison.Ordinal));
}
