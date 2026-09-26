using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-R §17-§23: the sealed owner NPI research interpretation applied to the evidence
/// SHAR-DATA-1D already holds. No network, no acquisition, no database.
/// </summary>
/// <remarks>
/// Every result is a rule-level research result of clause 3/4/4 under
/// OwnerAdoptedResearchInterpretation, not a Shariah eligibility and not a verdict. Gated, because
/// it reads the durable filing store and the exported revenue and Debt V3 series.
/// </remarks>
public sealed class NpiResearchInterpretationBulkTests
{
    internal const string GateVariable = "AIINV_NPI_RESEARCH";

    private static readonly string[] NettedNonoperating = ["NonoperatingIncomeExpense", "OtherNonoperatingIncomeExpense"];

    private readonly ITestOutputHelper _output;

    public NpiResearchInterpretationBulkTests(ITestOutputHelper output) => _output = output;

    private sealed record Doc(string Cik, string Accession, string Form, DateTime Accepted, string Digest);

    private sealed record Row(string Cik, DateTime Cutoff, Rule344ResearchResult Result, int Concepts, string Family);

    [SkippableFact]
    public void The_sealed_research_interpretation_is_applied_to_held_evidence()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The NPI research replay is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(TotalDebtBulkTests.ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(TotalDebtBulkTests.StoreVariable)!;
        var revenuePath = Environment.GetEnvironmentVariable(NonPermissibleIncomeBulkTests.RevenueVariable)!;
        var debtReceipt = Environment.GetEnvironmentVariable(NonPermissibleIncomeBulkTests.DebtV3ReceiptVariable)!;
        var outDir = Environment.GetEnvironmentVariable(NonPermissibleIncomeBulkTests.OutputVariable);

        // ---- the seal, re-validated from the declarations ---------------------------------------------
        JsonElement Declaration(string name) => JsonDocument.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-review", name))).RootElement;

        var seal = NpiResearchInterpretationSeal.Validate(
            Declaration("npi-arabic-human-verification-template.json"), Declaration("npi-arabic-human-verification.json"),
            Declaration("npi-official-source-review.json"), Declaration("npi-official-source-review-v2.json"),
            Declaration("owner-npi-research-interpretation.json"),
            Declaration("owner-research-interpretation.json").GetProperty("BaseMethodologyDigest").GetString()!);

        Assert.Equal(NpiSealStatus.SealedForOfflineResearch, seal.Status);

        var interpretation = seal.Interpretation!;

        Assert.Equal(NpiResearchInterpretationTests.InterpretationDigest, interpretation.Digest());

        // The authoritative policy is untouched: no category is classified by the sealed methodology.
        Assert.False(NonPermissibleIncomeDefinition.SealedToday.IsExecutable);

        var rule = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-methodology-aaoifi-ss21.json")))
            .RootElement.GetProperty("FinancialScreenRules").EnumerateArray().Single(r => r.GetProperty("Clause").GetString() == "3/4/4");
        var threshold = rule.GetProperty("Threshold").GetDecimal();
        var comparison = Enum.Parse<ThresholdComparison>(rule.GetProperty("Comparison").GetString()!);
        var scale = rule.GetProperty("ResultScale").GetInt32();

        Assert.Equal(0.05m, threshold);
        Assert.Equal(ThresholdComparison.AtOrBelow, comparison);
        Assert.Equal(6, scale);

        var evaluator = new NpiResearchProfileEvaluator(interpretation, threshold, comparison, scale);

        Line("OwnerNpiResearchInterpretationDigest " + interpretation.Digest());
        Line("Selections " + string.Join(" ", interpretation.Selections.Values));
        Line(FormattableString.Invariant($"sealed 3/4/4: {comparison} {threshold}, scale {scale}; evaluator {NpiResearchProfileEvaluator.EvaluatorId}"));
        Line("InputDigest revenue export " + FileDigest(revenuePath));

        // ---- the research business frame ------------------------------------------------------------
        var spans = GateSixMembership.LoadAsync(MarketCapitalisationBulkTests.WindowStart, MarketCapitalisationBulkTests.WindowEnd)
            .GetAwaiter().GetResult()
            .ToDictionary(m => m.Cik,
                m => (From: m.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), To: m.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
                StringComparer.Ordinal);
        var knowable = MarketCapitalisationBulkTests.OperationalKnowable();
        var population = MarketCapitalisationBulkTests.ResearchPopulation().ToHashSet(StringComparer.Ordinal);
        var cutoffs = MarketCapitalisationBulkTests.MonthlyCutoffs();
        var pairs = new List<(string Cik, DateTime Cutoff)>();

        foreach (var cutoff in cutoffs)
        {
            foreach (var cik in population.Order(StringComparer.Ordinal))
            {
                if (spans.TryGetValue(cik, out var span) && cutoff >= span.From && cutoff <= span.To
                    && knowable.TryGetValue(cik, out var filings) && filings.Any(f => f <= cutoff))
                {
                    pairs.Add((cik, cutoff));
                }
            }
        }

        Assert.Equal(114, population.Count);
        Assert.Equal(4580, pairs.Count);
        Assert.Equal(57, cutoffs.Count);

        // ---- held evidence ----------------------------------------------------------------------------
        var revenue = new Dictionary<string, List<IncomePeriodPoint>>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(revenuePath).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')))
        {
            var currency = parts[5].Contains(", in ", StringComparison.Ordinal) ? parts[5].Split(", in ")[1].TrimEnd('.').Trim() : "unknown";

            if (!revenue.TryGetValue(parts[0], out var list))
            {
                revenue[parts[0]] = list = new List<IncomePeriodPoint>();
            }

            list.Add(new IncomePeriodPoint(DateOnly.ParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTime.Parse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                decimal.Parse(parts[3], CultureInfo.InvariantCulture), currency, parts[4]));
        }

        var docs = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(l => (l.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && population.Contains(p[0]))
            .Select(p => new Doc(p[0], p[1], p[2], DateTime.Parse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(), p[4]))
            .ToList();

        var candidates = new Dictionary<string, List<IncomeCandidateFact>>(StringComparer.Ordinal);

        foreach (var doc in docs)
        {
            var path = Path.Combine(store, doc.Digest[..2], doc.Digest.Substring(2, 2), doc.Digest + ".raw");

            Assert.True(File.Exists(path), "held filing missing: " + doc.Accession);

            if (!candidates.TryGetValue(doc.Cik, out var list))
            {
                candidates[doc.Cik] = list = new List<IncomeCandidateFact>();
            }

            list.AddRange(IncomeCandidateEvidenceReader.ReadFiling(File.ReadAllText(path), doc.Accession, doc.Accepted));
        }

        Line(FormattableString.Invariant($"held filings read {docs.Count}; members {population.Count}; network dispatches 0"));

        // ---- evaluate every pair ------------------------------------------------------------------------
        var rows = new List<Row>(pairs.Count);
        var resultLines = new List<string>(pairs.Count);
        var classificationLines = new List<string>(pairs.Count);

        foreach (var (cik, cutoff) in pairs)
        {
            var facts = candidates.TryGetValue(cik, out var f) ? f : new List<IncomeCandidateFact>();
            var result = evaluator.Evaluate(revenue.TryGetValue(cik, out var r) ? r : new List<IncomePeriodPoint>(), facts, cutoff);
            var family = string.Join("+", docs.Where(d => d.Cik == cik && d.Accepted <= cutoff)
                .Select(d => d.Form.Replace("/A", string.Empty, StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal)) is { Length: > 0 } fam ? fam : "none";

            rows.Add(new Row(cik, cutoff, result, facts.Where(x => x.PublishedAtUtc <= cutoff).Select(x => x.Concept).Distinct().Count(), family));
            resultLines.Add(ResultLine(cik, cutoff, result));
            classificationLines.Add(FormattableString.Invariant(
                $"{cik}|{cutoff:yyyy-MM-dd}|{result.Period:yyyy-MM-dd}|{result.InterestConcept}|{result.InterestLowerBound}|complete={Rule344ResearchResult.NumeratorComplete}"));
        }

        // Absence never became zero, and nothing passed: the residual category has no authority.
        Assert.DoesNotContain(rows, r => r.Result.Outcome == Rule344ResearchOutcome.ResearchPass);
        Assert.All(rows.Where(r => r.Result.InterestLowerBound is null), r => Assert.Null(r.Result.LowerBoundRatio));
        Assert.All(rows.Where(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchFail), r => Assert.True(r.Result.LowerBoundRatio > threshold));

        var resultDigest = TotalDebtDefinition.Digest("shar-review-npi-r-rule-3-4-4-research-result@1", resultLines.Order(StringComparer.Ordinal).ToList());
        var classificationDigest = TotalDebtDefinition.Digest("shar-review-npi-r-numerator-classification@1", classificationLines.Order(StringComparer.Ordinal).ToList());

        // Order invariance: every member's evidence reversed gives the same results.
        var reversedLines = pairs.Select(p => ResultLine(p.Cik, p.Cutoff, evaluator.Evaluate(
            revenue.TryGetValue(p.Cik, out var r) ? Enumerable.Reverse(r).ToList() : new List<IncomePeriodPoint>(),
            candidates.TryGetValue(p.Cik, out var f) ? Enumerable.Reverse(f).ToList() : new List<IncomeCandidateFact>(), p.Cutoff))).ToList();

        Assert.Equal(resultDigest, TotalDebtDefinition.Digest("shar-review-npi-r-rule-3-4-4-research-result@1", reversedLines.Order(StringComparer.Ordinal).ToList()));

        Line("Rule344ResearchResultDigest           " + resultDigest);
        Line("NpiNumeratorClassificationDigest      " + classificationDigest);

        // ---- readiness and results ----------------------------------------------------------------------
        int Members(Func<Row, bool> predicate) => rows.Where(predicate).Select(r => r.Cik).Distinct().Count();

        Section("readiness and results (pairs / members)");
        Line(FormattableString.Invariant($"  NumeratorReady (complete)        {rows.Count(_ => Rule344ResearchResult.NumeratorComplete)} / {Members(_ => Rule344ResearchResult.NumeratorComplete)}"));
        Line(FormattableString.Invariant($"  NumeratorLowerBoundReady         {rows.Count(r => r.Result.NumeratorLowerBoundReady)} / {Members(r => r.Result.NumeratorLowerBoundReady)}"));
        Line(FormattableString.Invariant($"  DenominatorReady                 {rows.Count(r => r.Result.DenominatorReady)} / {Members(r => r.Result.DenominatorReady)}"));
        Line(FormattableString.Invariant($"  BothSidesReady (bound + denom.)  {rows.Count(r => r.Result.DenominatorReady && r.Result.NumeratorLowerBoundReady)} / {Members(r => r.Result.DenominatorReady && r.Result.NumeratorLowerBoundReady)}"));
        Line(FormattableString.Invariant($"  Rule344ResearchComputable        {rows.Count(r => r.Result.Computable)} / {Members(r => r.Result.Computable)}"));
        Line(FormattableString.Invariant($"  ResearchPass                     {rows.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchPass)}"));
        Line(FormattableString.Invariant($"  ResearchFail                     {rows.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchFail)} / {Members(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchFail)}"));
        Line(FormattableString.Invariant($"  ResearchRefused                  {rows.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchRefused)}"));
        Line("  Rule344AuthoritativeComputablePairs 0");

        Section("refusal taxonomy (pairs)");

        foreach (var g in rows.Where(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchRefused)
            .GroupBy(r => r.Result.Refusal + " (" + r.Result.Detail + ")").OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Line(FormattableString.Invariant($"  {g.Key,-96} {g.Count(),5}"));
        }

        Section("research Fail pairs by member (cik: pairs, lower-bound ratio range, concept)");

        foreach (var g in rows.Where(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchFail).GroupBy(r => r.Cik).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Line(FormattableString.Invariant(
                $"  {g.Key} {g.Count(),4}  {g.Min(r => r.Result.LowerBoundRatio)}-{g.Max(r => r.Result.LowerBoundRatio)}  {string.Join(",", g.Select(r => r.Result.InterestConcept).Distinct().Order(StringComparer.Ordinal))}"));
        }

        // Limitation diagnostic: other revenues embedded in a netted non-operating line are outside Q5-D2's
        // denominator, which can only understate it. Counted, not corrected.
        var failWithNetted = rows.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchFail
            && candidates.TryGetValue(r.Cik, out var f) && f.Any(x => x.PublishedAtUtc <= r.Cutoff && x.PeriodEnd == r.Result.Period && NettedNonoperating.Contains(x.Concept)));

        Line(FormattableString.Invariant($"  FailPairsWithANettedNonoperatingLineInPeriod {failWithNetted}"));

        // ---- clause 3/4/2 x clause 3/4/4 -----------------------------------------------------------------
        var debtLines = File.ReadAllLines(debtReceipt).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

        Assert.Equal("778e6430dd7e78e6e296e67ce77865b4e15f03495720fb5609bcec0e9c6f6a5b",
            TotalDebtDefinition.Digest("shar-data-1c-g-total-debt-result@3", debtLines));
        Line("");
        Line("DebtV3ResultDigest (consumed, unchanged) 778e6430dd7e78e6e296e67ce77865b4e15f03495720fb5609bcec0e9c6f6a5b");

        var byPair = rows.ToDictionary(r => r.Cik + "|" + r.Cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var debtByPair = new Dictionary<string, string>(StringComparer.Ordinal);
        var matrix = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var parts in debtLines.Select(l => l.Split('|')))
        {
            var debt = parts[3] is "Pass" or "Fail" ? parts[3] : "Refused";
            var key = parts[0] + "|" + parts[1];

            debtByPair[key] = debt;

            var income = byPair.TryGetValue(key, out var row)
                ? row.Result.Outcome switch
                {
                    Rule344ResearchOutcome.ResearchPass => "Pass",
                    Rule344ResearchOutcome.ResearchFail => "Fail",
                    _ => "Refused",
                }
                : "OutsideBusinessFrame";

            Bump(matrix, "342 " + debt + " / 344 " + income);
        }

        Section("clause 3/4/2 x clause 3/4/4 research (Debt V3 market-cap-ready pairs; no overall verdict)");
        Emit(matrix);

        // ---- the 57-cutoff waterfall --------------------------------------------------------------------
        Section("per-cutoff: cutoff|BusinessReady|Rule342Computable|Rule344ResearchComputable|Pass|Fail|Refused|LowerBoundReady|DenominatorReady");

        var cutoffLines = new List<string>();

        foreach (var g in rows.GroupBy(r => r.Cutoff).OrderBy(g => g.Key))
        {
            var day = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var line = FormattableString.Invariant(
                $"{day}|{g.Count()}|{g.Count(r => debtByPair.TryGetValue(r.Cik + "|" + day, out var d) && d != "Refused")}|{g.Count(r => r.Result.Computable)}|{g.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchPass)}|{g.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchFail)}|{g.Count(r => r.Result.Outcome == Rule344ResearchOutcome.ResearchRefused)}|{g.Count(r => r.Result.NumeratorLowerBoundReady)}|{g.Count(r => r.Result.DenominatorReady)}");

            cutoffLines.Add(line);
            Line("  " + line);
        }

        Line("CutoffCoverageDigest " + TotalDebtDefinition.Digest("shar-review-npi-r-cutoff-coverage@1", cutoffLines));

        // ---- bias -------------------------------------------------------------------------------------------
        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Bias("identity cohort (active vs not active-bound)", rows, r => activeBound.Contains(r.Cik) ? "active-bound" : "not-active-bound");
        Bias("filer origin (20-F = foreign)", rows, r => r.Family.Contains("20-F", StringComparison.Ordinal) ? "foreign (20-F)" : "domestic");
        Bias("held filing family", rows, r => r.Family);
        Bias("disclosure richness (distinct candidate concepts known)", rows, r => r.Concepts switch { 0 => "0", <= 3 => "1-3", <= 6 => "4-6", _ => "7+" });
        Bias("cutoff year", rows, r => r.Cutoff.Year.ToString(CultureInfo.InvariantCulture));
        Line("");
        Line("ranking quintile: not applicable (no ranking or return data is read by this stage)");

        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllLines(Path.Combine(outDir, "npi-r-rule344-research.txt"), resultLines);
            File.WriteAllLines(Path.Combine(outDir, "npi-r-numerator-classification.txt"), classificationLines);
            File.WriteAllLines(Path.Combine(outDir, "npi-r-cutoffs.txt"), cutoffLines);
        }
    }

    private static string ResultLine(string cik, DateTime cutoff, Rule344ResearchResult r) => FormattableString.Invariant(
        $"{cik}|{cutoff:yyyy-MM-dd}|{r.Outcome}|{r.Refusal}|{r.Period:yyyy-MM-dd}|{r.Denominator}|{r.InterestLowerBound}|{r.InterestConcept}|{r.LowerBoundRatio}");

    private void Bias(string title, List<Row> rows, Func<Row, string> key)
    {
        Section("bias: " + title + " (pairs: lower-bound ready / denominator ready / computable / Fail)");

        foreach (var g in rows.GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var n = g.Count();

            Line(FormattableString.Invariant(
                $"  {g.Key,-24} pairs {n,5}  bound {100m * g.Count(r => r.Result.NumeratorLowerBoundReady) / n,5:0}%  denominator {100m * g.Count(r => r.Result.DenominatorReady) / n,5:0}%  computable {g.Count(r => r.Result.Computable),4} ({100m * g.Count(r => r.Result.Computable) / n,4:0.0}%)  members {g.Select(r => r.Cik).Distinct().Count(),3}"));
        }
    }

    private void Emit(SortedDictionary<string, int> counts)
    {
        foreach (var (k, n) in counts)
        {
            Line(FormattableString.Invariant($"  {k,-48} {n,6}"));
        }
    }

    private static void Bump(SortedDictionary<string, int> counts, string key) =>
        counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;

    private static string FileDigest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private void Section(string title)
    {
        _output.WriteLine("");
        _output.WriteLine(title + ":");
    }

    private void Line(string text) => _output.WriteLine(text);
}
