using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Domain.UnitTests.Research.Features;

namespace AI.Investment.Domain.UnitTests.Research.Ranking;

/// <summary>
/// Hand-built universes for the ranking tests, routed through the real feature pipeline.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing here fabricates a <see cref="FeatureResult"/> for the engine to rank.</strong>
/// Every run below is built from candidate observations, put through the real point-in-time
/// selector and the real feature engine, so a ranking test that expects a subject to be refused is
/// testing the refusal the production path produces rather than one a test helper invented.
/// </para>
/// <para>
/// A company is described by the smallest evidence that makes Score V1 computable: two consecutive
/// annual revenues, so growth has a prior period, and a net income for the later year, so the
/// margin has a numerator sharing a period with its denominator.
/// </para>
/// </remarks>
internal static class RankingEvidence
{
    internal static readonly DateTime Cutoff = FeatureEvidence.Cutoff2024;

    /// <summary>The whole evidence for one company: two revenue years and one net income.</summary>
    /// <remarks>
    /// <paramref name="priorRevenue"/> and <paramref name="revenue"/> are the 2022 and 2023 annual
    /// figures, published the following March, so both are knowable at the 2024-06-30 cutoff and
    /// the year-on-year window between them is the 365-day gap the feature requires.
    /// </remarks>
    internal static IEnumerable<ResearchCandidate> Company(
        string subject,
        decimal priorRevenue,
        decimal revenue,
        decimal netIncome)
    {
        yield return FeatureEvidence.AnnualRevenue(subject, 2022, priorRevenue);
        yield return FeatureEvidence.AnnualRevenue(subject, 2023, revenue);

        yield return FeatureEvidence.Datum(
            subject,
            FinancialFigures.NetIncome,
            FeatureEvidence.Day(2023, 12, 31),
            FeatureEvidence.Day(2024, 3, 1),
            netIncome);
    }

    /// <summary>A company with revenue but no net income, so the margin component cannot compute.</summary>
    internal static IEnumerable<ResearchCandidate> WithoutNetIncome(
        string subject,
        decimal priorRevenue,
        decimal revenue)
    {
        yield return FeatureEvidence.AnnualRevenue(subject, 2022, priorRevenue);
        yield return FeatureEvidence.AnnualRevenue(subject, 2023, revenue);
    }

    /// <summary>A company with one revenue year, so year-on-year growth has nothing to compare to.</summary>
    internal static IEnumerable<ResearchCandidate> WithoutPriorRevenue(
        string subject,
        decimal revenue,
        decimal netIncome)
    {
        yield return FeatureEvidence.AnnualRevenue(subject, 2023, revenue);

        yield return FeatureEvidence.Datum(
            subject,
            FinancialFigures.NetIncome,
            FeatureEvidence.Day(2023, 12, 31),
            FeatureEvidence.Day(2024, 3, 1),
            netIncome);
    }

    /// <summary>
    /// A second admitted evidence family for a company, so corroborated confidence can be exercised.
    /// </summary>
    /// <remarks>
    /// A family is the source plus the attribute's leading segment, so an admissible datum from
    /// the market family gives the subject two. Contrived on purpose: no company in the sealed
    /// universe has a second admissible family, which is the whole reason the confidence tiers
    /// exist, and a tier no test can reach is a tier nobody has checked.
    /// </remarks>
    internal static ResearchCandidate SecondFamily(string subject) => FeatureEvidence.Datum(
        subject,
        ResearchSources.SecurityClose,
        FeatureEvidence.Day(2024, 6, 28),
        FeatureEvidence.Day(2024, 6, 28),
        123.45m,
        source: ResearchSources.EodhdEod);

    /// <summary>A company-scope feature run over the stated universe at the 2024 cutoff.</summary>
    internal static FeatureRun Run(
        IEnumerable<ResearchCandidate> candidates,
        IReadOnlyCollection<string> universe,
        DateTime? cutoff = null,
        IReadOnlyList<UniverseWindow>? windows = null) =>
        new FeatureEngine(ResearchFeatureCatalogue.Company).Run(
            new FeatureRunRequest(
                KnowledgeCutoff.At(cutoff ?? Cutoff),
                "test-universe",
                FeatureSubjectScope.Company,
                universe),
            FeatureEvidence.Snapshot(candidates, cutoff, windows));

    /// <summary>
    /// A run plus the selector's ambiguity refusals, as an operational caller would assemble them.
    /// </summary>
    /// <remarks>
    /// The selector is invoked once and its output used twice - for the snapshot the features read
    /// and for the index the ranking consults - so the two cannot describe different evidence.
    /// </remarks>
    internal static (FeatureRun Run, AmbiguityIndex Ambiguity) RunWithAmbiguity(
        IEnumerable<ResearchCandidate> candidates,
        IReadOnlyCollection<string> universe,
        DateTime? cutoff = null,
        IReadOnlyList<UniverseWindow>? windows = null)
    {
        var horizon = KnowledgeCutoff.At(cutoff ?? Cutoff);

        var selections = PointInTimeSelector.Select(
            horizon, FeatureEvidence.Admissibility, windows ?? [], candidates);

        var run = new FeatureEngine(ResearchFeatureCatalogue.Company).Run(
            new FeatureRunRequest(horizon, "test-universe", FeatureSubjectScope.Company, universe),
            ResearchInputSnapshot.From(horizon, selections));

        return (run, AmbiguityIndex.From(selections));
    }

    /// <summary>Score V1 applied to a run, with the sealed-universe denominator supplied.</summary>
    internal static ResearchRanking Rank(
        FeatureRun run,
        int sealedMembers = 400,
        AmbiguityIndex? ambiguity = null) =>
        new ResearchRankingEngine(ResearchScoreCatalogue.V1).Rank(run, sealedMembers, ambiguity);

    /// <summary>One subject's outcome from a completed ranking.</summary>
    internal static ResearchRankingOutcome Outcome(ResearchRanking ranking, string subject) =>
        ranking.Outcomes.Single(entry => string.Equals(entry.SubjectKey, subject, StringComparison.Ordinal));
}
