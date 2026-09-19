using System.Globalization;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Research.Features;

namespace AI.Investment.Domain.Research.Ranking;

/// <summary>
/// Turns a completed feature run into a deterministic research ranking under one score definition.
/// </summary>
/// <remarks>
/// <para>
/// <strong>It reads <see cref="FeatureResult"/>s and nothing else.</strong> No store, no clock, no
/// provider, no model, no corporate-action reader, no database. The ranking is a pure function of
/// the definition and the run, which is what makes two environments holding the same evidence
/// produce byte-identical digests - and what makes it impossible for the ranking layer to disagree
/// with the feature layer about what was knowable at the cutoff.
/// </para>
/// <para>
/// <strong>The order of everything is declared.</strong> Subjects are enumerated in ordinal key
/// order, components in ordinal key order, and the percentile formula is order-independent by
/// construction. Nothing here depends on the order PostgreSQL happened to return rows in, which is
/// the defect that makes a ranking irreproducible in exactly the way nobody notices.
/// </para>
/// <para>
/// <strong>A rank is not a recommendation.</strong> The output says a subject placed twelfth of two
/// hundred and seventy-six under a named definition at a named cutoff. It does not say the subject
/// should be bought, held, sold or sized, and nothing in this type produces an expected return, a
/// probability or a position.
/// </para>
/// </remarks>
public sealed class ResearchRankingEngine
{
    public ResearchRankingEngine(ResearchScoreDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        Definition = definition;
    }

    public ResearchScoreDefinition Definition { get; }

    /// <summary>
    /// Ranks every subject in the run's universe, or states why each was not ranked.
    /// </summary>
    /// <param name="run">A completed INT-1B feature run over the universe at one cutoff.</param>
    /// <param name="sealedUniverseMembers">
    /// How many members the sealed manifest names across the whole window. Carried as a
    /// denominator so a reader can see how much of the sealed universe existed at this cutoff.
    /// </param>
    /// <param name="ambiguity">
    /// The facts the point-in-time selector refused because two knowable versions disagreed.
    /// Supplying it changes no score and no rank; it only lets a refusal be reported as the
    /// contradiction it is rather than as the absence it looks like by the time the feature layer
    /// sees it. Omitting it is the conservative reading, not an assertion that nothing was
    /// ambiguous.
    /// </param>
    public ResearchRanking Rank(
        FeatureRun run,
        int sealedUniverseMembers,
        AmbiguityIndex? ambiguity = null)
    {
        ArgumentNullException.ThrowIfNull(run);

        var ambiguous = ambiguity ?? AmbiguityIndex.Empty;

        if (run.Request.Scope != Definition.SubjectScope)
        {
            throw new DomainRuleViolationException(
                "ResearchRankingEngine.SubjectScopeMismatch",
                $"'{Definition.Key}' ranks {Definition.SubjectScope} subjects; the run is over "
                + $"{run.Request.Scope} subjects. Ranking one kind of subject by another's "
                + "identifiers produces a list keyed by nothing.");
        }

        var results = Index(run);

        // The confidence feature is required to be in the run for the same reason a component is:
        // evaluating against an absent feature would report every subject's confidence as refused
        // for a reason about the caller rather than about the evidence.
        RequireInRun(results, EvidenceConfidenceRules.Feature, "evidence confidence");

        foreach (var component in Definition.Components)
        {
            RequireInRun(results, component.Feature, "a score component");
        }

        var subjects = run.Request.Universe
            .Distinct(StringComparer.Ordinal)
            .OrderBy(subject => subject, StringComparer.Ordinal)
            .ToList();

        var eligibility = subjects.ToDictionary(
            subject => subject,
            subject => Judge(subject, results, ambiguous),
            StringComparer.Ordinal);

        var confidence = subjects.ToDictionary(
            subject => subject,
            subject => EvidenceConfidenceRules.Classify(
                subject,
                Result(results, EvidenceConfidenceRules.Feature, subject),
                AnyRequiredInputAmbiguous(subject, results, ambiguous)),
            StringComparer.Ordinal);

        var eligible = subjects
            .Where(subject => eligibility[subject].IsEligible)
            .ToList();

        var inputDigest = InputDigest(run, subjects, eligible, results, eligibility, ambiguous);

        if (eligible.Count == 0)
        {
            // No comparison population means no percentile, and a percentile within an empty
            // population is not a number. Every subject is reported with its own refusal rather
            // than given a default score.
            return new ResearchRanking(
                Definition,
                run.Request.Cutoff,
                run.Request.UniverseScope,
                RankingDenominators.Of(sealedUniverseMembers, subjects.Count, 0, 0),
                subjects
                    .Select(subject => ResearchRankingOutcome.Refused(eligibility[subject], confidence[subject]))
                    .ToList(),
                inputDigest);
        }

        var components = Score(eligible, results);
        var scores = Combine(eligible, components);
        var ranks = Rank(scores);

        var outcomes = subjects
            .Select(subject => eligibility[subject].IsEligible
                ? ResearchRankingOutcome.Scored(
                    eligibility[subject],
                    confidence[subject],
                    scores[subject],
                    ranks[subject],
                    components[subject])
                : ResearchRankingOutcome.Refused(eligibility[subject], confidence[subject]))
            .ToList();

        return new ResearchRanking(
            Definition,
            run.Request.Cutoff,
            run.Request.UniverseScope,
            RankingDenominators.Of(sealedUniverseMembers, subjects.Count, eligible.Count, eligible.Count),
            outcomes,
            inputDigest);
    }

    // ---- eligibility ---------------------------------------------------------------------------

    /// <summary>
    /// One subject's verdict: eligible only when every required component computed, otherwise the
    /// most categorical refusal among them.
    /// </summary>
    private RankingEligibilityResult Judge(
        string subject,
        Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> results,
        AmbiguityIndex ambiguity)
    {
        var refusals = new List<(RankingEligibility Eligibility, string Feature, string Detail)>();

        foreach (var component in Definition.Components)
        {
            var result = Result(results, component.Feature, subject);

            if (result is null)
            {
                refusals.Add((
                    RankingEligibility.OtherExplicitReason,
                    component.Feature.Key.Value,
                    "The run produced no result at all for this subject and feature."));

                continue;
            }

            if (result.IsComputed && result.Value is not null)
            {
                continue;
            }

            // A contradicted fact reaches the feature layer as an absence, because the selector
            // included neither version. Left alone the subject would be reported as though nobody
            // had filed the figure, which is a coverage gap more acquisition would close - and
            // this is not one. The selector's own refusal is what distinguishes them.
            if (ambiguity.Affects(subject, component.Feature))
            {
                refusals.Add((
                    RankingEligibility.AmbiguousRequiredFeature,
                    component.Feature.Key.Value,
                    $"'{component.Feature.Key}' was {result.Status} because the point-in-time "
                    + "selector refused a fact it requires: two knowable versions disagree and "
                    + "nothing in the evidence chooses between them. Refused rather than resolved."));

                continue;
            }

            refusals.Add((
                RankingEligibilityRules.From(result.Status),
                component.Feature.Key.Value,
                result.Detail));
        }

        if (refusals.Count == 0)
        {
            return new RankingEligibilityResult(
                subject,
                RankingEligibility.Eligible,
                string.Empty,
                $"Every one of the {Definition.Components.Count} required components computed.");
        }

        // Declared severity, then feature key, so the reported reason never depends on the order
        // the definition happened to list its components in.
        var worst = refusals
            .OrderBy(refusal => RankingEligibilityRules.Severity(refusal.Eligibility))
            .ThenBy(refusal => refusal.Feature, StringComparer.Ordinal)
            .First();

        return new RankingEligibilityResult(subject, worst.Eligibility, worst.Feature, worst.Detail);
    }

    private bool AnyRequiredInputAmbiguous(
        string subject,
        Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> results,
        AmbiguityIndex ambiguity) =>
        Definition.Components.Any(component =>
            Result(results, component.Feature, subject)?.Status == FeatureStatus.AmbiguousInput
            || (Result(results, component.Feature, subject)?.IsComputed != true
                && ambiguity.Affects(subject, component.Feature)));

    // ---- scoring -------------------------------------------------------------------------------

    /// <summary>
    /// Each component normalised across the eligible population, for every eligible subject.
    /// </summary>
    /// <remarks>
    /// The comparison population is assembled once per component from exactly the eligible
    /// subjects, so every subject is placed against the same set. Building it per subject, or from
    /// whatever values happened to be loaded, is how a cross-sectional score stops being
    /// cross-sectional.
    /// </remarks>
    private Dictionary<string, List<ScoredComponent>> Score(
        List<string> eligible,
        Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> results)
    {
        var scored = eligible.ToDictionary(
            subject => subject,
            _ => new List<ScoredComponent>(Definition.Components.Count),
            StringComparer.Ordinal);

        foreach (var component in Definition.Components)
        {
            var raw = eligible
                .Select(subject => Result(results, component.Feature, subject)!.Value!)
                .ToList();

            var population = raw.Select(value => value.Amount).ToList();
            var positions = CrossSectionalNormaliser.Normalise(population, component.Direction);

            for (var i = 0; i < eligible.Count; i++)
            {
                var contribution = Math.Round(
                    component.Weight * positions[i],
                    ResearchScoreDefinition.Precision,
                    MidpointRounding.ToEven);

                scored[eligible[i]].Add(new ScoredComponent(
                    component.Feature.Key.Value,
                    component.Direction,
                    component.Weight,
                    raw[i],
                    positions[i],
                    contribution));
            }
        }

        // Components arrive in the definition's order, which is already ordinal by key.
        return scored;
    }

    private static Dictionary<string, decimal> Combine(
        List<string> eligible,
        Dictionary<string, List<ScoredComponent>> components) =>
        eligible.ToDictionary(
            subject => subject,
            subject => Math.Round(
                components[subject].Sum(component => component.Contribution),
                ResearchScoreDefinition.Precision,
                MidpointRounding.ToEven),
            StringComparer.Ordinal);

    /// <summary>
    /// Competition rank over the scores, best first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Tied subjects receive the same rank - the lowest of the positions they jointly occupy - and
    /// the next distinct score skips the ranks the tie consumed, so four subjects scoring
    /// 0.9, 0.8, 0.8, 0.7 rank 1, 2, 2, 4. The alternative would be to break the tie by something,
    /// and there is nothing honest to break it by: two subjects with identical scores under this
    /// definition are identical under this definition.
    /// </para>
    /// <para>
    /// Subject key orders the walk so the assignment is deterministic, but it never separates a
    /// tie into different ranks. It is a display order inside an equal group, not a tie-breaker.
    /// </para>
    /// </remarks>
    private static Dictionary<string, int> Rank(Dictionary<string, decimal> scores)
    {
        var ordered = scores
            .OrderByDescending(entry => entry.Value)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .ToList();

        var ranks = new Dictionary<string, int>(ordered.Count, StringComparer.Ordinal);
        var rank = 0;
        decimal? previous = null;

        for (var i = 0; i < ordered.Count; i++)
        {
            if (previous is null || ordered[i].Value != previous.Value)
            {
                rank = i + 1;
                previous = ordered[i].Value;
            }

            ranks[ordered[i].Key] = rank;
        }

        return ranks;
    }

    // ---- digests -------------------------------------------------------------------------------

    /// <summary>
    /// The semantic identity of exactly what the ranking stood on.
    /// </summary>
    /// <remarks>
    /// Binds the cutoff, the definition, every required feature's version and digest, every
    /// subject's feature status and canonical value, every eligibility decision, and the
    /// comparison population each component was normalised against. It binds no run id, no
    /// surrogate key, no execution instant, no machine and no database name - and it is built from
    /// key-ordered enumerations, so the order rows arrived in cannot reach it.
    /// </remarks>
    private string InputDigest(
        FeatureRun run,
        List<string> subjects,
        List<string> eligible,
        Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> results,
        Dictionary<string, RankingEligibilityResult> eligibility,
        AmbiguityIndex ambiguity)
    {
        var lines = new List<string>
        {
            $"definition={Definition.Digest()}",
            $"cutoff={run.Request.Cutoff}",
            $"universe={run.Request.UniverseScope}",
            $"scope={run.Request.Scope}",
            $"universe-size={subjects.Count.ToString(CultureInfo.InvariantCulture)}",
            $"eligible-size={eligible.Count.ToString(CultureInfo.InvariantCulture)}",
        };

        // The contradictions the selector refused are part of what the ranking stood on: two
        // environments that disagreed about which facts were ambiguous would produce different
        // refusals from identical-looking evidence.
        lines.AddRange(ambiguity.Canonical());

        var read = Definition.Components
            .Select(component => component.Feature)
            .Append(EvidenceConfidenceRules.Feature)
            .GroupBy(feature => feature.Key.Value, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(feature => feature.Key.Value, StringComparer.Ordinal)
            .ToList();

        foreach (var feature in read)
        {
            lines.Add($"reads={feature.Key.Value}|{feature.AlgorithmVersion}|{feature.Digest()}");
        }

        foreach (var subject in subjects)
        {
            lines.Add($"eligibility|{subject}|{eligibility[subject].Eligibility}"
                + $"|{eligibility[subject].DecidedByFeature}");

            foreach (var feature in read)
            {
                var result = Result(results, feature, subject);

                var value = result?.IsComputed == true && result.Value is not null
                    ? FeatureNumericPolicy.Canonical(result.Value)
                    : "none";

                var available = result?.EvidenceAvailableAtUtc?.ToString("O", CultureInfo.InvariantCulture)
                    ?? "none";

                lines.Add($"input|{subject}|{feature.Key.Value}"
                    + $"|{result?.Status.ToString() ?? "Absent"}|{value}|{available}");
            }
        }

        // The comparison population, stated explicitly rather than left implicit in the subject
        // lines, because it is the population - not the subject's own value - that decides where a
        // percentile lands.
        foreach (var component in Definition.Components)
        {
            var population = eligible
                .Select(subject => FeatureNumericPolicy.Canonical(
                    Result(results, component.Feature, subject)!.Value!.Amount))
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();

            lines.Add($"population|{component.Feature.Key.Value}|{component.Direction}"
                + $"|{population.Count.ToString(CultureInfo.InvariantCulture)}");

            lines.AddRange(population.Select(value => $"population-value|{component.Feature.Key.Value}|{value}"));
        }

        return ResearchDigest.Of("int1c-score-input@1", lines);
    }

    // ---- reading the run -----------------------------------------------------------------------

    private static Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> Index(FeatureRun run) =>
        run.Outcomes.ToDictionary(
            outcome => outcome.Definition.Key.Value,
            outcome => (IReadOnlyDictionary<string, FeatureResult>)outcome.Results.ToDictionary(
                result => result.SubjectKey, result => result, StringComparer.Ordinal),
            StringComparer.Ordinal);

    private static FeatureResult? Result(
        Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> results,
        FeatureDefinition feature,
        string subject) =>
        results.TryGetValue(feature.Key.Value, out var bySubject)
            && bySubject.TryGetValue(subject, out var result)
                ? result
                : null;

    private void RequireInRun(
        Dictionary<string, IReadOnlyDictionary<string, FeatureResult>> results,
        FeatureDefinition feature,
        string role)
    {
        if (!results.ContainsKey(feature.Key.Value))
        {
            throw new DomainRuleViolationException(
                "ResearchRankingEngine.FeatureNotInRun",
                $"'{Definition.Key}' needs '{feature.Key}' as {role}, and this run did not compute "
                + "it. Ranking against an absent feature would refuse every subject for a reason "
                + "about the caller rather than about the evidence.");
        }
    }
}
