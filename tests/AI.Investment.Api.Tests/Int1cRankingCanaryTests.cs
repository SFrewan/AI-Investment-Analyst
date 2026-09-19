using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Score V1 over the sealed universe, end to end, against a real database, read-only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The denominators are the point, exactly as they were for INT-1B.</strong> A ranking
/// reported as "rank 12" without saying of how many, out of how many eligible, out of how much of
/// the universe, is a number that reads as authoritative and says almost nothing. So the canary
/// publishes all four populations at every cutoff and asserts that they are four different
/// figures.
/// </para>
/// <para>
/// <strong>Read-only, and structurally so.</strong> The session is pinned to
/// <c>default_transaction_read_only=on</c> and the test asserts the server agrees. Nothing is
/// persisted: a ranking is a value, compared and written to a receipt, which is this stage's
/// persistence decision rather than an omission. An unvalidated research model has no business
/// leaving state behind.
/// </para>
/// <para>
/// <strong>Three cutoffs, one definition.</strong> The definition digest must be identical at all
/// three - the question did not change - while the input and result digests must differ, because
/// what was knowable did. And the same run repeated with every enumeration reversed must
/// reproduce to the byte, which is what proves the ordering does not depend on the order
/// PostgreSQL returned rows in.
/// </para>
/// </remarks>
public sealed class Int1cRankingCanaryTests
{
    internal const string GateVariable = "AIINV_RANKING_CANARY_INT1C";

    internal const string ConnectionStringVariable = "AIINV_RANKING_CANARY_INT1C_DB";

    internal const string ReceiptVariable = "AIINV_RANKING_CANARY_INT1C_RECEIPT";

    /// <summary>The INT-1A canonical cutoff, so every stage can be read against the others.</summary>
    private static readonly DateTime CanonicalCutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime EarlyCutoff = new(2022, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime MiddleCutoff = new(2023, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public Int1cRankingCanaryTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Score_v1_ranks_deterministically_and_reports_every_denominator()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1C ranking canary is off. Set {GateVariable}=1 and {ConnectionStringVariable} "
            + "to a read-only connection to run it.");

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;

        Assert.Contains("default_transaction_read_only=on", connectionString, StringComparison.OrdinalIgnoreCase);

        await using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
            new ScopedWriteAuthorization());

        Assert.Equal(
            "on",
            await context.Database.SqlQueryRaw<string>(
                "select current_setting('transaction_read_only') as \"Value\"").SingleAsync());

        var database = await context.Database
            .SqlQueryRaw<string>("select current_database() as \"Value\"").SingleAsync();

        _output.WriteLine($"INT-1C ranking canary target: {database} (read-only session confirmed)");

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var windows = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        var sealedMembers = members.Select(member => member.Cik).Distinct(StringComparer.Ordinal).Count();

        _output.WriteLine($"sealed manifest: {sealedMembers} members");

        var stopwatch = Stopwatch.StartNew();
        var queries = 0;
        var runs = new List<CanaryRanking>();

        foreach (var cutoff in new[] { EarlyCutoff, MiddleCutoff, CanonicalCutoff })
        {
            var universe = MembersAt(windows, cutoff);
            var candidates = await CandidatesAsync(context, universe, cutoff);

            queries++;

            runs.Add(Measure(cutoff, windows, universe, candidates, sealedMembers));

            Report(runs[^1]);
        }

        var canonical = runs.Single(entry => entry.Cutoff == CanonicalCutoff);

        // ---- order invariance -----------------------------------------------------------------
        //
        // Everything that could carry an accidental order is reversed: the rows as they arrived,
        // the universe, and the feature catalogue the engine walks.
        var reverseUniverse = Enumerable.Reverse(MembersAt(windows, CanonicalCutoff)).ToList();
        var reverseCandidates = await CandidatesAsync(context, reverseUniverse, CanonicalCutoff);

        queries++;

        var shuffled = Measure(
            CanonicalCutoff,
            windows,
            reverseUniverse,
            Enumerable.Reverse(reverseCandidates).ToList(),
            sealedMembers,
            reverseCatalogue: true);

        Assert.True(
            canonical.Ranking.ReproducedBy(shuffled.Ranking),
            "a ranking that moves when the rows arrive in a different order is one nobody can reproduce");

        Assert.Equal(
            canonical.Ranking.Ranked.Select(outcome => (outcome.SubjectKey, outcome.ResearchRank)),
            shuffled.Ranking.Ranked.Select(outcome => (outcome.SubjectKey, outcome.ResearchRank)));

        stopwatch.Stop();

        AssertNoLeakage(runs);
        AssertDenominators(canonical);
        AssertNothingWasImputed(canonical);
        AssertConfidenceMatchesThePrimitive(canonical);

        WriteReceipt(database, runs, shuffled, queries, stopwatch.Elapsed);
    }

    // ---- the read ------------------------------------------------------------------------------

    /// <summary>
    /// Every financial and profile observation for the universe at one cutoff, in one query.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One set-based query for the whole universe. Three hundred round trips to rank three hundred
    /// subjects stops being merely slow at research scale, and the ranking needs the whole
    /// comparison population in memory anyway.
    /// </para>
    /// <para>
    /// <c>company.sic</c> is fetched deliberately even though nothing reads it. It is the family
    /// INT-1A measured as historically inadmissible, so including it makes the canary demonstrate
    /// the refusal firing against real rows rather than asserting that it would.
    /// </para>
    /// </remarks>
    private static async Task<List<ResearchCandidate>> CandidatesAsync(
        AppDbContext context,
        IReadOnlyCollection<string> universe,
        DateTime cutoff)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && universe.Contains(o.Subject.Identifier)
                && o.Provenance.PublishedAtUtc <= cutoff
                && (o.Attribute.StartsWith("financials.") || o.Attribute == "company.sic"))
            .Select(o => new
            {
                o.Subject.Identifier,
                o.Attribute,
                o.Value.Canonical,
                o.Provenance.SourceId,
                o.Provenance.SourceRecordId,
                o.Provenance.AsOfUtc,
                o.Provenance.PublishedAtUtc,
            })
            .ToListAsync();

        return rows
            .Select(row =>
            {
                var period = row.AsOfUtc.ToString("O", CultureInfo.InvariantCulture);
                var record = row.SourceRecordId ?? "(none)";

                return new ResearchCandidate(
                    SemanticIdentity: $"{row.SourceId.Value}|{row.Identifier}|{row.Attribute}|{period}|{record}",
                    LogicalFactKey: $"{row.Identifier}|{row.Attribute}|{period}",
                    SubjectKey: row.Identifier!,
                    SourceId: row.SourceId.Value,
                    Attribute: row.Attribute,
                    PeriodUtc: row.AsOfUtc,
                    PublishedAtUtc: row.PublishedAtUtc,
                    ValueCanonical: row.Canonical);
            })
            .ToList();
    }

    // ---- one measured ranking --------------------------------------------------------------------

    /// <summary>
    /// The whole pipeline at one cutoff: selector, features, ambiguity index, ranking.
    /// </summary>
    /// <remarks>
    /// The selector runs once and its output is used twice - for the snapshot the features read
    /// and for the ambiguity index the ranking consults - so the two cannot describe different
    /// evidence.
    /// </remarks>
    private static CanaryRanking Measure(
        DateTime cutoff,
        List<UniverseWindow> windows,
        List<string> universe,
        List<ResearchCandidate> candidates,
        int sealedMembers,
        bool reverseCatalogue = false)
    {
        var horizon = KnowledgeCutoff.At(cutoff);

        var selections = PointInTimeSelector.Select(
            horizon, Int1bFeatureCanaryTests.Admissibility(), windows, candidates);

        var snapshot = ResearchInputSnapshot.From(horizon, selections);

        var catalogue = reverseCatalogue
            ? ResearchFeatureCatalogue.Company.Reverse().ToList()
            : ResearchFeatureCatalogue.Company.ToList();

        var run = new FeatureEngine(catalogue).Run(
            new FeatureRunRequest(horizon, "sample400-2021-2026", FeatureSubjectScope.Company, universe),
            snapshot);

        var ranking = new ResearchRankingEngine(ResearchScoreCatalogue.V1).Rank(run, sealedMembers);

        return new CanaryRanking(cutoff, run, ranking, snapshot, candidates.Count, snapshot.Count);
    }

    private sealed record CanaryRanking(
        DateTime Cutoff,
        FeatureRun Run,
        ResearchRanking Ranking,
        ResearchInputSnapshot Snapshot,
        int Candidates,
        int Admitted);

    /// <summary>The sealed members whose membership span covers this instant.</summary>
    private static List<string> MembersAt(IReadOnlyList<UniverseWindow> windows, DateTime cutoff) => windows
        .Where(window => window.Covers(cutoff))
        .Select(window => window.SubjectKey)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(subject => subject, StringComparer.Ordinal)
        .ToList();

    // ---- what must hold ----------------------------------------------------------------------------

    /// <summary>
    /// The question did not change across cutoffs; what was knowable did; and nothing leaked.
    /// </summary>
    private static void AssertNoLeakage(List<CanaryRanking> runs)
    {
        Assert.Single(runs.Select(entry => entry.Ranking.DefinitionDigest).Distinct(StringComparer.Ordinal));

        Assert.Equal(
            runs.Count,
            runs.Select(entry => entry.Ranking.InputDigest).Distinct(StringComparer.Ordinal).Count());

        Assert.Equal(
            runs.Count,
            runs.Select(entry => entry.Ranking.ResultDigest()).Distinct(StringComparer.Ordinal).Count());

        foreach (var entry in runs)
        {
            // Every component a rank rests on was published before the cutoff that admitted it.
            // This is the invariant that cannot have exceptions: a single violation makes every
            // later backtest a measurement of the future.
            var ranked = entry.Ranking.Ranked.Select(outcome => outcome.SubjectKey).ToHashSet(StringComparer.Ordinal);

            Assert.All(
                entry.Run.AllResults.Where(result => result.IsComputed && ranked.Contains(result.SubjectKey)),
                result => Assert.True(
                    result.EvidenceAvailableAtUtc <= entry.Cutoff,
                    $"{result.FeatureKey}[{result.SubjectKey}] rests on evidence published "
                    + $"{result.EvidenceAvailableAtUtc:O}, after the cutoff {entry.Cutoff:O}"));
        }
    }

    /// <summary>All four populations are published, and they are four different numbers.</summary>
    private static void AssertDenominators(CanaryRanking entry)
    {
        var denominators = entry.Ranking.Denominators;

        Assert.True(
            denominators.UniverseAtCutoff < denominators.SealedUniverseMembers,
            "the sealed manifest names members who had already ceased by this cutoff; if that stops "
            + "being true the two denominators have merged and this canary proves less than it says");

        Assert.True(denominators.RankingEligible <= denominators.UniverseAtCutoff);
        Assert.Equal(denominators.RankingEligible, denominators.Ranked);

        // Every universe member has an outcome, and every outcome has a stated verdict.
        Assert.Equal(denominators.UniverseAtCutoff, entry.Ranking.Outcomes.Count);

        Assert.DoesNotContain(
            entry.Ranking.Outcomes,
            outcome => outcome.Eligibility.Eligibility == RankingEligibility.Unjudged);

        Assert.Equal(
            denominators.UniverseAtCutoff,
            entry.Ranking.ByEligibility.Values.Sum());

        Assert.Equal("UniverseAtCutoff", denominators.EligibleOfUniverse.DenominatorName);
        Assert.Equal("SealedUniverseMembers", denominators.UniverseOfSealed.DenominatorName);
    }

    /// <summary>Nothing missing became a number, and nothing ranked is outside the open unit interval.</summary>
    private static void AssertNothingWasImputed(CanaryRanking entry)
    {
        Assert.All(
            entry.Ranking.Outcomes.Where(outcome => !outcome.IsRanked),
            outcome =>
            {
                Assert.Null(outcome.ResearchOpportunityScore);
                Assert.Empty(outcome.Components);
            });

        Assert.All(
            entry.Ranking.Ranked,
            outcome =>
            {
                Assert.Equal(
                    ResearchScoreCatalogue.V1.Components.Count,
                    outcome.Components.Count);

                Assert.True(
                    outcome.ResearchOpportunityScore > 0m && outcome.ResearchOpportunityScore < 1m,
                    $"{outcome.SubjectKey} scored {outcome.ResearchOpportunityScore}, outside (0, 1)");

                Assert.All(
                    outcome.Components,
                    component => Assert.True(component.Normalised > 0m && component.Normalised < 1m));
            });

        // Competition rank: the best rank is 1, the worst is at most the ranked count, and the
        // number of distinct ranks equals the number of distinct scores.
        var ranks = entry.Ranking.Ranked.Select(outcome => outcome.ResearchRank!.Value).ToList();

        Assert.Equal(1, ranks.Min());
        Assert.True(ranks.Max() <= entry.Ranking.Denominators.Ranked);

        Assert.Equal(
            entry.Ranking.Ranked.Select(outcome => outcome.ResearchOpportunityScore).Distinct().Count(),
            ranks.Distinct().Count());
    }

    /// <summary>
    /// Evidence confidence says exactly what the corroboration primitive says, and no more.
    /// </summary>
    private void AssertConfidenceMatchesThePrimitive(CanaryRanking entry)
    {
        var primitive = SignalPrimitiveEvaluator
            .Evaluate(ResearchSignalPrimitives.InputQualityPass, entry.Run)
            .ToDictionary(result => result.SubjectKey, result => result.Verdict, StringComparer.Ordinal);

        foreach (var outcome in entry.Ranking.Outcomes)
        {
            Assert.Equal(
                primitive[outcome.SubjectKey] == SignalVerdict.Pass,
                outcome.Confidence.CorroborationPrimitivePasses);
        }

        // The measured state of this installation: one admissible family at Company scope, so the
        // primitive fails for everybody and nothing here pretends otherwise. Asserted rather than
        // narrated, so a future stage that genuinely adds a second family makes this fail and
        // forces the claim to be re-examined instead of silently inheriting it.
        Assert.DoesNotContain(
            entry.Ranking.Outcomes,
            outcome => outcome.Confidence.Confidence == EvidenceConfidence.CorroboratedMultiFamily);

        _output.WriteLine(
            "  input-quality-pass: "
            + $"{primitive.Count(pair => pair.Value == SignalVerdict.Pass)} pass, "
            + $"{primitive.Count(pair => pair.Value == SignalVerdict.Fail)} fail, "
            + $"{primitive.Count(pair => pair.Value == SignalVerdict.Refused)} refused");
    }

    // ---- reporting -------------------------------------------------------------------------------------

    private void Report(CanaryRanking entry)
    {
        var ranking = entry.Ranking;
        var denominators = ranking.Denominators;

        _output.WriteLine($"cutoff {entry.Cutoff:yyyy-MM-dd}: {denominators}");
        _output.WriteLine($"  candidates {entry.Candidates}, admitted {entry.Admitted}");
        _output.WriteLine($"  definition {ranking.DefinitionDigest}");
        _output.WriteLine($"  input      {ranking.InputDigest}");
        _output.WriteLine($"  result     {ranking.ResultDigest()}");

        foreach (var pair in ranking.ByEligibility.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal))
        {
            _output.WriteLine($"  eligibility {pair.Key}: {pair.Value}");
        }

        foreach (var pair in ranking.ByConfidence.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal))
        {
            _output.WriteLine($"  confidence {pair.Key}: {pair.Value}");
        }

        _output.WriteLine(
            $"  ambiguous facts: {entry.Snapshot.Ambiguities.Count} across "
            + $"{entry.Snapshot.Ambiguities.Select(fact => fact.SubjectKey).Distinct(StringComparer.Ordinal).Count()} subjects");

        // Broken out by attribute, because the figure depends entirely on which attributes were
        // read. INT-1A's coverage canary reads financials.revenue and company.sic only; this one
        // reads the whole financial family, so the two report different totals about the same
        // database and both are correct.
        foreach (var family in entry.Snapshot.Ambiguities
            .GroupBy(fact => fact.Attribute, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            _output.WriteLine($"    ambiguous {family.Key}: {family.Count()}");
        }

        foreach (var blocked in ranking.Outcomes
            .Where(outcome => outcome.Eligibility.Eligibility == RankingEligibility.AmbiguousRequiredFeature))
        {
            _output.WriteLine(
                $"    ranking blocked by ambiguity: {blocked.SubjectKey} via "
                + $"{blocked.Eligibility.DecidedByFeature}; facts "
                + string.Join(", ", entry.Snapshot.AmbiguousFor(blocked.SubjectKey).Select(fact => fact.LogicalFactKey)));
        }

        if (ranking.Ranked.Count == 0)
        {
            return;
        }

        // Highest, median and lowest Score V1. Verification samples, not recommendations: nothing
        // here says a subject should be bought, and the score has never been tested against any
        // future outcome.
        var ordered = ranking.Ranked;
        var median = ordered[ordered.Count / 2];

        _output.WriteLine($"  highest Score V1: {ordered[0]}");
        _output.WriteLine($"  median  Score V1: {median}");
        _output.WriteLine($"  lowest  Score V1: {ordered[^1]}");

        var scores = ordered.Select(outcome => outcome.ResearchOpportunityScore!.Value).OrderBy(s => s).ToList();

        _output.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  distribution: min {scores[0]:0.######}, q1 {scores[scores.Count / 4]:0.######}, "
                + $"median {scores[scores.Count / 2]:0.######}, "
                + $"q3 {scores[scores.Count * 3 / 4]:0.######}, max {scores[^1]:0.######}, "
                + $"{scores.Distinct().Count()} distinct of {scores.Count}"));
    }

    private void WriteReceipt(
        string database,
        List<CanaryRanking> runs,
        CanaryRanking shuffled,
        int queries,
        TimeSpan elapsed)
    {
        var receiptPath = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(receiptPath))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Database"] = database,
            ["ScoreDefinitionKey"] = ResearchScoreCatalogue.V1.Key,
            ["ScoreDefinitionVersion"] = ResearchScoreCatalogue.V1.Version.ToString(),
            ["ScoreDefinitionDigest"] = runs[0].Ranking.DefinitionDigest,
            ["WeightProvenance"] = ResearchScoreCatalogue.WeightProvenance,
            ["Components"] = ResearchScoreCatalogue.V1.Components
                .Select(component => $"{component.Feature.Key}|{component.Direction}|{component.Weight}")
                .ToList(),
            ["Queries"] = queries,
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
            ["OrderInvariantResultDigest"] = shuffled.Ranking.ResultDigest(),
        };

        foreach (var entry in runs)
        {
            var key = entry.Cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var ranking = entry.Ranking;

            receipt[$"{key}_SealedUniverseMembers"] = ranking.Denominators.SealedUniverseMembers;
            receipt[$"{key}_UniverseAtCutoff"] = ranking.Denominators.UniverseAtCutoff;
            receipt[$"{key}_RankingEligible"] = ranking.Denominators.RankingEligible;
            receipt[$"{key}_Ranked"] = ranking.Denominators.Ranked;
            receipt[$"{key}_Candidates"] = entry.Candidates;
            receipt[$"{key}_Admitted"] = entry.Admitted;
            receipt[$"{key}_InputDigest"] = ranking.InputDigest;
            receipt[$"{key}_ResultDigest"] = ranking.ResultDigest();
            receipt[$"{key}_FeatureInputDigest"] = entry.Run.InputDigest;
            receipt[$"{key}_FeatureResultDigest"] = entry.Run.ResultDigest();
            receipt[$"{key}_FeatureCatalogueDigest"] = entry.Run.CatalogueDigest;
            receipt[$"{key}_AmbiguousFacts"] = entry.Snapshot.Ambiguities.Count;
            receipt[$"{key}_AmbiguousSubjects"] = entry.Snapshot.Ambiguities.Select(f => f.SubjectKey).Distinct(StringComparer.Ordinal).Count();

            foreach (var family in entry.Snapshot.Ambiguities.GroupBy(fact => fact.Attribute, StringComparer.Ordinal))
            {
                receipt[$"{key}_Ambiguous_{family.Key}"] = family.Count();
            }

            receipt[$"{key}_AmbiguityBlockedSubjects"] = ranking.Outcomes
                .Where(outcome => outcome.Eligibility.Eligibility == RankingEligibility.AmbiguousRequiredFeature)
                .Select(outcome => $"{outcome.SubjectKey}|{outcome.Eligibility.DecidedByFeature}")
                .ToList();

            foreach (var pair in ranking.ByEligibility)
            {
                receipt[$"{key}_Eligibility_{pair.Key}"] = pair.Value;
            }

            foreach (var pair in ranking.ByConfidence)
            {
                receipt[$"{key}_Confidence_{pair.Key}"] = pair.Value;
            }

            if (ranking.Ranked.Count == 0)
            {
                continue;
            }

            var scores = ranking.Ranked
                .Select(outcome => outcome.ResearchOpportunityScore!.Value)
                .OrderBy(score => score)
                .ToList();

            receipt[$"{key}_ScoreMin"] = scores[0].ToString(CultureInfo.InvariantCulture);
            receipt[$"{key}_ScoreQ1"] = scores[scores.Count / 4].ToString(CultureInfo.InvariantCulture);
            receipt[$"{key}_ScoreMedian"] = scores[scores.Count / 2].ToString(CultureInfo.InvariantCulture);
            receipt[$"{key}_ScoreQ3"] = scores[scores.Count * 3 / 4].ToString(CultureInfo.InvariantCulture);
            receipt[$"{key}_ScoreMax"] = scores[^1].ToString(CultureInfo.InvariantCulture);
            receipt[$"{key}_DistinctScores"] = scores.Distinct().Count();
            receipt[$"{key}_DistinctRanks"] = ranking.Ranked.Select(o => o.ResearchRank).Distinct().Count();
            receipt[$"{key}_TiedSubjects"] = ranking.Ranked.Count - scores.Distinct().Count();

            // The three verification samples, named so nobody can read them as advice.
            receipt[$"{key}_HighestScoreV1"] = ranking.Ranked[0].ToString();
            receipt[$"{key}_MedianScoreV1"] = ranking.Ranked[ranking.Ranked.Count / 2].ToString();
            receipt[$"{key}_LowestScoreV1"] = ranking.Ranked[^1].ToString();

            foreach (var component in ResearchScoreCatalogue.V1.Components)
            {
                var contributions = ranking.Ranked
                    .SelectMany(outcome => outcome.Components)
                    .Where(scored => scored.FeatureKey == component.Feature.Key.Value)
                    .Select(scored => scored.Contribution)
                    .ToList();

                receipt[$"{key}_Contribution_{component.Feature.Key}_Min"] =
                    contributions.Min().ToString(CultureInfo.InvariantCulture);

                receipt[$"{key}_Contribution_{component.Feature.Key}_Max"] =
                    contributions.Max().ToString(CultureInfo.InvariantCulture);

                // How much of the composite's leading decile this component alone would have
                // chosen. A component that reproduced the whole decile by itself would be the
                // score, with the other one along for the ride.
                var decile = Math.Max(1, ranking.Ranked.Count / 10);

                var compositeTop = ranking.Ranked
                    .Take(decile)
                    .Select(outcome => outcome.SubjectKey)
                    .ToHashSet(StringComparer.Ordinal);

                var componentTop = ranking.Ranked
                    .OrderByDescending(outcome => outcome.Components
                        .Single(scored => scored.FeatureKey == component.Feature.Key.Value).Normalised)
                    .ThenBy(outcome => outcome.SubjectKey, StringComparer.Ordinal)
                    .Take(decile)
                    .Select(outcome => outcome.SubjectKey)
                    .ToHashSet(StringComparer.Ordinal);

                receipt[$"{key}_TopDecileOverlap_{component.Feature.Key}"] =
                    $"{compositeTop.Intersect(componentTop, StringComparer.Ordinal).Count()}/{decile}";
            }

            // Subjects the two components read in opposite directions - one above the population
            // midpoint, the other below. Proof that they are measuring different things, and that
            // the composite is not one of them wearing two names.
            receipt[$"{key}_ComponentsDisagree"] = ranking.Ranked.Count(outcome =>
                outcome.Components.Any(scored => scored.Normalised > 0.5m)
                && outcome.Components.Any(scored => scored.Normalised < 0.5m));
        }

        File.WriteAllText(receiptPath, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {receiptPath}");
    }
}
