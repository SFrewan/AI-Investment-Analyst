using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Domain.Research.Ranking;
using AI.Investment.Domain.Research.Validation;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Score V1 ranked at every scheduled historical cutoff, against what actually happened next.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The order of operations is the safety property.</strong> Every ranking is built and
/// digested from evidence knowable at its cutoff before any forward price is read for it, and the
/// two meet only in <see cref="SealedRankingWithOutcomes"/>. Nothing in the scoring path can see
/// a return, which is asserted structurally by <c>Int1dValidationRuleTests</c> and demonstrated
/// here at scale.
/// </para>
/// <para>
/// <strong>Read-only, four queries, nothing persisted.</strong> The whole evidence base is read
/// once and sliced in memory per cutoff: fifty monthly rankings each re-querying three hundred
/// thousand rows would be the N+1 this stage is told to avoid, at a scale where it stops being
/// merely slow.
/// </para>
/// <para>
/// <strong>This measures association, not profit.</strong> No capital, no position, no cost, no
/// rebalancing. A positive spread here says the higher-scored half of a cross-section happened to
/// move more than the lower-scored half over a fixed window.
/// </para>
/// </remarks>
public sealed class Int1dHistoricalValidationCanaryTests
{
    internal const string GateVariable = "AIINV_VALIDATION_CANARY_INT1D";

    internal const string ConnectionStringVariable = "AIINV_VALIDATION_CANARY_INT1D_DB";

    internal const string ReceiptVariable = "AIINV_VALIDATION_CANARY_INT1D_RECEIPT";

    /// <summary>Shuffles every enumeration, to prove the result cannot depend on arrival order.</summary>
    internal const string ShuffleVariable = "AIINV_VALIDATION_CANARY_INT1D_SHUFFLE";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public Int1dHistoricalValidationCanaryTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Score_v1_is_evaluated_against_split_safe_forward_outcomes()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1D historical validation canary is off. Set {GateVariable}=1 and "
            + $"{ConnectionStringVariable} to a read-only connection to run it.");

        var shuffle = string.Equals(
            Environment.GetEnvironmentVariable(ShuffleVariable), "1", StringComparison.Ordinal);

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

        _output.WriteLine($"INT-1D validation canary target: {database} (read-only, shuffle={shuffle})");

        var stopwatch = Stopwatch.StartNew();
        var queries = 0;

        // ---- the universe ----------------------------------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var windows = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        var sealedMembers = members.Select(member => member.Cik).Distinct(StringComparer.Ordinal).Count();

        var symbolByCik = members
            .Where(member => member.Symbol is not null)
            .GroupBy(member => member.Cik, StringComparer.Ordinal)
            .Where(group => group.Select(member => member.Symbol!).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Symbol!, StringComparer.Ordinal);

        // ---- everything the evaluation stands on, read once -------------------------------------
        var financials = await FinancialCandidatesAsync(context, symbolByCik.Keys.Concat(members.Select(m => m.Cik)).Distinct(StringComparer.Ordinal).ToList());
        queries++;

        var closes = await ClosesAsync(context);
        queries++;

        var splitCandidates = await SplitCandidatesAsync(context);
        queries++;

        var actions = await ActionsAsync(context);
        queries++;

        if (shuffle)
        {
            // Reversal rather than a random shuffle: deterministic, and it inverts every ordering
            // the reads happened to arrive in at once.
            financials.Reverse();
            splitCandidates = splitCandidates.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<SplitCandidate>)Enumerable.Reverse(pair.Value).ToList(),
                StringComparer.Ordinal);

            closes = closes.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<SessionClose>)Enumerable.Reverse(pair.Value).ToList(),
                StringComparer.Ordinal);

            actions.Reverse();
        }

        _output.WriteLine(
            $"read: {financials.Count} financial candidates, "
            + $"{closes.Sum(pair => pair.Value.Count)} closes across {closes.Count} symbols, "
            + $"{splitCandidates.Sum(pair => pair.Value.Count)} split candidates, {actions.Count} actions");

        // ---- the schedule, derived mechanically and sealed before any outcome -------------------
        var sessions = closes.Values
            .SelectMany(series => series)
            .Select(close => close.SessionCloseUtc)
            .Distinct()
            .OrderBy(session => session)
            .ToList();

        var longest = ForwardHorizon.PreRegistered.Max(horizon => horizon.Sessions);

        // The latest cutoff whose longest horizon still completes inside the price coverage. Taken
        // from the market's own session calendar rather than from a count of calendar days.
        var latestSupported = sessions[^(longest + 1)];

        var earliestSupported = new[] { WindowStart, sessions[0] }.Max();

        var schedule = BacktestSchedule.Between(earliestSupported, latestSupported);

        _output.WriteLine($"schedule: {schedule}");
        _output.WriteLine($"  first {schedule.FirstCutoffUtc:yyyy-MM-dd}, last {schedule.LastCutoffUtc:yyyy-MM-dd}");
        _output.WriteLine($"  digest {schedule.Digest()}");
        _output.WriteLine($"  earliest supported {earliestSupported:yyyy-MM-dd}, latest {latestSupported:yyyy-MM-dd}");

        // ---- rank, then and only then measure ----------------------------------------------------
        var labels = OutcomeLabelDefinition.PreRegistered;
        var plans = new Dictionary<string, SplitAdjustmentPlan>(StringComparer.Ordinal);
        var joined = new Dictionary<(DateTime, string), SealedRankingWithOutcomes>();
        var rankingMs = 0L;
        var labelMs = 0L;
        var labelEvaluations = 0;

        foreach (var scheduled in schedule.Rankings)
        {
            var rankTimer = Stopwatch.StartNew();

            var cutoff = scheduled.CutoffUtc;
            var horizon = KnowledgeCutoff.At(cutoff);
            var universe = MembersAt(windows, cutoff);

            // The predictor half. Nothing below this point in the loop body has been read yet.
            var snapshot = ResearchInputSnapshot.From(
                horizon,
                PointInTimeSelector.Select(
                    horizon,
                    Int1bFeatureCanaryTests.Admissibility(),
                    windows,
                    financials.Where(candidate => candidate.PublishedAtUtc <= cutoff)));

            var run = new FeatureEngine(ResearchFeatureCatalogue.Company).Run(
                new FeatureRunRequest(horizon, "sample400-2021-2026", FeatureSubjectScope.Company, universe),
                snapshot);

            var ranking = new ResearchRankingEngine(ResearchScoreCatalogue.V1).Rank(run, sealedMembers);

            // Sealed: the digest is taken here, before a single forward price is consulted.
            var sealedDigest = ranking.ResultDigest();

            rankTimer.Stop();
            rankingMs += rankTimer.ElapsedMilliseconds;

            var labelTimer = Stopwatch.StartNew();

            foreach (var label in labels)
            {
                var outcomes = new Dictionary<string, OutcomeLabelResult>(StringComparer.Ordinal);

                foreach (var symbol in ranking.Outcomes
                    .Where(outcome => outcome.IsRanked)
                    .Select(outcome => symbolByCik.GetValueOrDefault(outcome.SubjectKey))
                    .Where(symbol => symbol is not null)
                    .Distinct(StringComparer.Ordinal))
                {
                    if (outcomes.ContainsKey(symbol!))
                    {
                        continue;
                    }

                    outcomes[symbol!] = ForwardPriceLabeller.Measure(
                        label,
                        symbol!,
                        cutoff,
                        closes.GetValueOrDefault(symbol!, []),
                        splitCandidates.GetValueOrDefault(symbol!, []),
                        Plan(plans, actions, symbol!, cutoff));

                    labelEvaluations++;
                }

                joined[(cutoff, label.Horizon.Canonical())] =
                    new SealedRankingWithOutcomes(ranking, outcomes, symbolByCik);
            }

            labelTimer.Stop();
            labelMs += labelTimer.ElapsedMilliseconds;

            // The ranking's identity is unchanged by having had outcomes attached to it.
            Assert.Equal(sealedDigest, ranking.ResultDigest());
        }

        // ---- evaluate ----------------------------------------------------------------------------
        var evaluationTimer = Stopwatch.StartNew();

        var result = new HistoricalValidationEngine(schedule, labels).Evaluate(joined);

        evaluationTimer.Stop();
        stopwatch.Stop();

        Report(result, schedule);

        AssertDenominatorsAndRefusalsAreExplicit(result, schedule);
        AssertNoOutcomeBecameZero(joined);

        WriteReceipt(
            database, result, schedule, labels, queries, labelEvaluations,
            rankingMs, labelMs, evaluationTimer.ElapsedMilliseconds, stopwatch.Elapsed,
            financials.Count, closes.Sum(pair => pair.Value.Count), actions.Count);
    }

    // ---- reads ---------------------------------------------------------------------------------

    /// <summary>Every financial and profile observation for the sealed universe, once.</summary>
    private static async Task<List<ResearchCandidate>> FinancialCandidatesAsync(
        AppDbContext context,
        IReadOnlyCollection<string> universe)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && universe.Contains(o.Subject.Identifier)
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

    /// <summary>Every close, by symbol, once.</summary>
    private static async Task<Dictionary<string, IReadOnlyList<SessionClose>>> ClosesAsync(AppDbContext context)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Security"
                && o.Subject.Identifier != null
                && o.Attribute == "security.close")
            .Select(o => new
            {
                o.Subject.Identifier,
                o.Value.Canonical,
                o.Provenance.SourceId,
                o.Provenance.SourceRecordId,
                o.Provenance.AsOfUtc,
                o.Provenance.PublishedAtUtc,
            })
            .ToListAsync();

        return rows
            .Select(row => new
            {
                Symbol = row.Identifier!,
                Close = new SessionClose(
                    row.AsOfUtc,
                    row.PublishedAtUtc,
                    decimal.Parse(row.Canonical, NumberStyles.Float, CultureInfo.InvariantCulture),
                    $"{row.SourceId.Value}|{row.Identifier}|security.close|"
                    + $"{row.AsOfUtc.ToString("O", CultureInfo.InvariantCulture)}|{row.SourceRecordId ?? "(none)"}"),
            })
            .GroupBy(entry => entry.Symbol, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<SessionClose>)group
                    .Select(entry => entry.Close)
                    .OrderBy(close => close.SessionCloseUtc)
                    .ThenBy(close => close.SemanticIdentity, StringComparer.Ordinal)
                    .ToList(),
                StringComparer.Ordinal);
    }

    /// <summary>
    /// Every vendor split event, by symbol, with whether a corporate action landed for it.
    /// </summary>
    /// <remarks>
    /// The candidate corpus is the authority on which splits are <em>known to exist</em>; the
    /// corporate-action table is the authority on which can be <em>adjusted for</em>. The gap
    /// between them is the evidence debt, and it is what makes a window unsafe.
    /// </remarks>
    private static async Task<Dictionary<string, IReadOnlyList<SplitCandidate>>> SplitCandidatesAsync(
        AppDbContext context)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Attribute == "security.split-ratio" && o.Subject.Identifier != null)
            .Select(o => new
            {
                o.Subject.Identifier,
                o.Provenance.AsOfUtc,
                o.Provenance.SourceId,
                o.Provenance.SourceRecordId,
            })
            .ToListAsync();

        // The symbol-to-action join runs in SQL because SecurityIdentifier is owned by Security
        // rather than being an entity of its own, so there is no navigable key to join on.
        var landedKeys = (await context.Database
            .SqlQueryRaw<string>(
                "select si.value || '|' || to_char(ca.effective_date, 'YYYY-MM-DD') as \"Value\" "
                + "from corporate_actions ca "
                + "join security_identifiers si on si.security_id = ca.security_id")
            .ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        return rows
            .Select(row =>
            {
                var date = DateOnly.FromDateTime(row.AsOfUtc);

                return new
                {
                    Symbol = row.Identifier!,
                    Candidate = new SplitCandidate(
                        date,
                        landedKeys.Contains($"{row.Identifier}|{date:yyyy-MM-dd}"),
                        $"{row.SourceId.Value}|{row.Identifier}|security.split-ratio|"
                        + $"{row.AsOfUtc.ToString("O", CultureInfo.InvariantCulture)}|{row.SourceRecordId ?? "(none)"}"),
                };
            })
            .GroupBy(entry => entry.Symbol, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<SplitCandidate>)group
                    .Select(entry => entry.Candidate)
                    .OrderBy(candidate => candidate.EventDate)
                    .ThenBy(candidate => candidate.SemanticIdentity, StringComparer.Ordinal)
                    .ToList(),
                StringComparer.Ordinal);
    }

    /// <summary>Every corporate action, with the symbol it belongs to.</summary>
    private static async Task<List<(string Symbol, CorporateAction Action)>> ActionsAsync(AppDbContext context)
    {
        var actions = await context.CorporateActions.AsNoTracking().ToListAsync();

        // Read in SQL for the same reason the landed-key join is: SecurityIdentifier is owned by
        // Security, so there is no entity to join against from here.
        var pairs = await context.Database
            .SqlQueryRaw<string>(
                "select security_id::text || '|' || value as \"Value\" from security_identifiers")
            .ToListAsync();

        var bySecurity = pairs
            .Select(pair => pair.Split('|', 2))
            .GroupBy(parts => Guid.Parse(parts[0]))
            .ToDictionary(group => group.Key, group => group.Select(parts => parts[1]).ToList());

        return actions
            .SelectMany(action => bySecurity
                .GetValueOrDefault(action.SecurityId.Value, new List<string>())
                .Select(symbol => (Symbol: symbol, Action: action)))
            .ToList();
    }

    /// <summary>
    /// The split-adjustment plan for a symbol as known at a cutoff, memoised per symbol.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built as at the <em>end</em> of the price coverage rather than at the ranking cutoff, and
    /// deliberately. A split that took effect inside the window but was published afterwards is
    /// still a real restatement of the quoted price, and refusing to adjust for it would report
    /// the ratio as a return. The look-ahead that matters is in the <em>predictor</em>, which
    /// cannot see any of this; an outcome measured today is allowed to know what the market did.
    /// </para>
    /// </remarks>
    private static SplitAdjustmentPlan? Plan(
        Dictionary<string, SplitAdjustmentPlan> cache,
        List<(string Symbol, CorporateAction Action)> actions,
        string symbol,
        DateTime cutoff)
    {
        if (cache.TryGetValue(symbol, out var cached))
        {
            return cached;
        }

        var forSymbol = actions
            .Where(entry => string.Equals(entry.Symbol, symbol, StringComparison.Ordinal))
            .Select(entry => entry.Action)
            .ToList();

        if (forSymbol.Count == 0)
        {
            return null;
        }

        var plan = SplitAdjustmentPlan.Build(
            forSymbol[0].SecurityId,
            new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            forSymbol);

        cache[symbol] = plan;

        return plan;
    }

    private static List<string> MembersAt(IReadOnlyList<UniverseWindow> windows, DateTime cutoff) => windows
        .Where(window => window.Covers(cutoff))
        .Select(window => window.SubjectKey)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(subject => subject, StringComparer.Ordinal)
        .ToList();

    // ---- what must hold ----------------------------------------------------------------------------

    private static void AssertDenominatorsAndRefusalsAreExplicit(
        HistoricalValidationResult result,
        BacktestSchedule schedule)
    {
        Assert.Equal(schedule.Rankings.Count * ForwardHorizon.PreRegistered.Count, result.Points.Count);

        foreach (var point in result.Points)
        {
            var d = point.Denominators;

            Assert.True(d.UniverseAtCutoff <= d.SealedUniverseMembers);
            Assert.True(d.RankingEligible <= d.UniverseAtCutoff);
            Assert.True(d.Evaluated <= d.RankingEligible);
            Assert.Equal(d.OutcomeEligible, d.Evaluated);

            // Every ranked subject either produced an outcome or is counted under a named refusal.
            Assert.Equal(
                d.RankingEligible,
                d.Evaluated + point.OutcomeRefusals.Values.Sum());

            Assert.DoesNotContain(point.OutcomeRefusals.Keys, reason => reason == OutcomeEligibility.Unjudged);
            Assert.DoesNotContain(point.OutcomeRefusals.Keys, reason => reason == OutcomeEligibility.Computed);
        }
    }

    private static void AssertNoOutcomeBecameZero(
        Dictionary<(DateTime, string), SealedRankingWithOutcomes> joined)
    {
        foreach (var entry in joined.Values)
        {
            Assert.All(
                entry.Outcomes.Values.Where(outcome => !outcome.IsComputed),
                outcome =>
                {
                    Assert.Null(outcome.ForwardReturn);
                    Assert.Empty(outcome.Evidence);
                });
        }
    }

    // ---- reporting ------------------------------------------------------------------------------------

    private void Report(HistoricalValidationResult result, BacktestSchedule schedule)
    {
        _output.WriteLine($"score definition {result.ScoreDefinitionDigest}");
        _output.WriteLine($"schedule         {result.ScheduleDigest}");

        foreach (var digest in result.LabelDigests)
        {
            _output.WriteLine($"label            {digest}");
        }

        _output.WriteLine($"RESULT DIGEST    {result.Digest()}");
        _output.WriteLine($"partitions: {schedule.DevelopmentCount}/{schedule.ValidationCount}/{schedule.HoldoutCount}");

        foreach (var summary in result.Summaries)
        {
            _output.WriteLine($"  {summary}");
            _output.WriteLine(
                $"    coverage {summary.OutcomeCoverage}, monotonic {summary.DatesMonotonic}/{summary.Dates}, "
                + $"positive spreads {summary.DatesWithPositiveSpread}/{summary.Dates}");
        }

        var refusals = result.Points
            .SelectMany(point => point.OutcomeRefusals)
            .GroupBy(pair => pair.Key)
            .ToDictionary(group => group.Key, group => group.Sum(pair => pair.Value));

        foreach (var refusal in refusals.OrderByDescending(pair => pair.Value))
        {
            _output.WriteLine($"  refusal {refusal.Key}: {refusal.Value}");
        }

        _output.WriteLine($"  bias: {result.Bias}");
    }

    private void WriteReceipt(
        string database,
        HistoricalValidationResult result,
        BacktestSchedule schedule,
        IReadOnlyList<OutcomeLabelDefinition> labels,
        int queries,
        int labelEvaluations,
        long rankingMs,
        long labelMs,
        long evaluationMs,
        TimeSpan elapsed,
        int financialRows,
        int closeRows,
        int actionRows)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Database"] = database,
            ["HistoricalValidationResultDigest"] = result.Digest(),
            ["ScoreDefinitionDigest"] = result.ScoreDefinitionDigest,
            ["BacktestScheduleDigest"] = result.ScheduleDigest,
            ["OutcomeLabelDigests"] = result.LabelDigests.ToList(),
            ["LabelStatement"] = labels[0].Statement,
            ["ScheduleFirstCutoff"] = schedule.FirstCutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["ScheduleLastCutoff"] = schedule.LastCutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["RankingDates"] = schedule.Rankings.Count,
            ["DevelopmentDates"] = schedule.DevelopmentCount,
            ["ValidationDates"] = schedule.ValidationCount,
            ["HoldoutDates"] = schedule.HoldoutCount,
            ["DevelopmentRange"] = Range(schedule, BacktestPartition.Development),
            ["ValidationRange"] = Range(schedule, BacktestPartition.Validation),
            ["HoldoutRange"] = Range(schedule, BacktestPartition.Holdout),
            ["Queries"] = queries,
            ["FinancialRowsRead"] = financialRows,
            ["CloseRowsRead"] = closeRows,
            ["CorporateActionRowsRead"] = actionRows,
            ["LabelEvaluations"] = labelEvaluations,
            ["RankingMs"] = rankingMs,
            ["LabelMs"] = labelMs,
            ["EvaluationMs"] = evaluationMs,
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
            ["BiasStatement"] = result.Bias.Statement,
            ["BiasCoverageOverall"] = result.Bias.CoverageRateOverall.ToString(CultureInfo.InvariantCulture),
            ["BiasCoverageByQuintile"] = result.Bias.CoverageRateByScoreQuintile
                .Select(rate => rate.ToString(CultureInfo.InvariantCulture)).ToList(),
            ["BiasMaxQuintileGap"] = result.Bias.MaxQuintileCoverageGap.ToString(CultureInfo.InvariantCulture),
            ["BiasVaries"] = result.Bias.CoverageVariesAcrossQuintiles,
            ["BiasMinDateCoverage"] = result.Bias.MinDateCoverageRate.ToString(CultureInfo.InvariantCulture),
            ["BiasMaxDateCoverage"] = result.Bias.MaxDateCoverageRate.ToString(CultureInfo.InvariantCulture),
        };

        foreach (var summary in result.Summaries)
        {
            var key = $"{summary.Partition}_{summary.Horizon}";

            receipt[$"{key}_Dates"] = summary.Dates;
            receipt[$"{key}_DefinedCorrelations"] = summary.DatesWithDefinedCorrelation;
            receipt[$"{key}_PositiveCorrelations"] = summary.DatesWithPositiveCorrelation;
            receipt[$"{key}_PositiveSpreads"] = summary.DatesWithPositiveSpread;
            receipt[$"{key}_MonotonicDates"] = summary.DatesMonotonic;
            receipt[$"{key}_MedianSpearman"] = summary.MedianSpearman?.ToString(CultureInfo.InvariantCulture) ?? "undefined";
            receipt[$"{key}_MedianTopMinusBottom"] = summary.MedianTopMinusBottom?.ToString(CultureInfo.InvariantCulture) ?? "undefined";
            receipt[$"{key}_Evaluated"] = summary.TotalEvaluated;
            receipt[$"{key}_RankingEligible"] = summary.TotalRankingEligible;
            receipt[$"{key}_PositiveCorrelationShare"] = summary.PositiveCorrelationShare?.ToString(CultureInfo.InvariantCulture) ?? "undefined";
        }

        var refusals = result.Points
            .SelectMany(point => point.OutcomeRefusals)
            .GroupBy(pair => pair.Key)
            .ToDictionary(group => group.Key, group => group.Sum(pair => pair.Value));

        foreach (var refusal in refusals)
        {
            receipt[$"Refusal_{refusal.Key}"] = refusal.Value;
        }

        // The last quintile table at each horizon, so a reader can see the shape rather than only
        // the spread. Verification detail, never a recommendation.
        foreach (var horizon in ForwardHorizon.PreRegistered.Select(h => h.Canonical()))
        {
            var last = result.Points
                .Where(point => point.Horizon == horizon && point.Buckets.Count > 0)
                .OrderBy(point => point.CutoffUtc)
                .LastOrDefault();

            if (last is null)
            {
                continue;
            }

            receipt[$"LastQuintiles_{horizon}_Cutoff"] = last.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            receipt[$"LastQuintiles_{horizon}"] = last.Buckets
                .Select(bucket => $"Q{bucket.Bucket} n={bucket.Count} median={bucket.MedianReturn.ToString(CultureInfo.InvariantCulture)}")
                .ToList();
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }

    private static string Range(BacktestSchedule schedule, BacktestPartition partition)
    {
        var dates = schedule.Partition(partition);

        return dates.Count == 0
            ? "none"
            : $"{dates[0]:yyyy-MM-dd}..{dates[^1]:yyyy-MM-dd}";
    }
}
