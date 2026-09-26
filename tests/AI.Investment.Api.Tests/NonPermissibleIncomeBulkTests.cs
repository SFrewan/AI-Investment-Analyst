using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Measures clause 3/4/4 over the research business frame: what local evidence exists, what the
/// sealed definition can establish from it, and why every pair that refuses refuses.
/// </summary>
/// <remarks>
/// <para>
/// Gated, because it reads the durable filing store and an exported denominator series. Nothing is
/// acquired and nothing is written.
/// </para>
/// <para>
/// <strong>The population is the business frame, not the market-cap frame.</strong> Clause 3/4/4
/// needs neither a market capitalisation nor debt, so its population is the research business
/// frame - 114 members, 4,580 point-in-time pairs - and no debt or market-cap outcome selects it.
/// </para>
/// </remarks>
public sealed class NonPermissibleIncomeBulkTests
{
    internal const string GateVariable = "AIINV_NPI_BUILD";

    internal const string RevenueVariable = "AIINV_NPI_REVENUE";

    internal const string DebtV3ReceiptVariable = "AIINV_NPI_DEBT_V3_RECEIPT";

    internal const string OutputVariable = "AIINV_NPI_OUT";

    private const DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;

    private readonly ITestOutputHelper _output;

    public NonPermissibleIncomeBulkTests(ITestOutputHelper output) => _output = output;

    private sealed record Doc(string Cik, string Accession, string Form, DateTime Accepted, string Digest);

    [SkippableFact]
    public void Clause_three_four_four_evidence_is_measured_over_the_research_business_frame()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The clause 3/4/4 evidence measurement is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(TotalDebtBulkTests.ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(TotalDebtBulkTests.StoreVariable)!;
        var revenuePath = Environment.GetEnvironmentVariable(RevenueVariable)!;
        var debtReceipt = Environment.GetEnvironmentVariable(DebtV3ReceiptVariable)!;
        var outDir = Environment.GetEnvironmentVariable(OutputVariable);

        // ---- the sealed rule ------------------------------------------------------------------------
        var rule = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shariah-methodology-aaoifi-ss21.json")))
            .RootElement.GetProperty("FinancialScreenRules").EnumerateArray().Single(r => r.GetProperty("Clause").GetString() == "3/4/4");

        var threshold = rule.GetProperty("Threshold").GetDecimal();
        var comparison = Enum.Parse<ThresholdComparison>(rule.GetProperty("Comparison").GetString()!);
        var scale = rule.GetProperty("ResultScale").GetInt32();

        Line(FormattableString.Invariant($"sealed 3/4/4: NonPermissibleIncome / Revenue {comparison} {threshold}, scale {scale}"));
        Line("NonPermissibleIncomeDefinitionDigest " + NonPermissibleIncomeDefinitions.NumeratorDigest);
        Line("TotalIncomeDefinitionDigest          " + NonPermissibleIncomeDefinitions.DenominatorDigest);
        Line("Rule344DefinitionDigest              " + NonPermissibleIncomeDefinitions.RuleDigest);
        Line("InputDigest revenue export            " + FileDigest(revenuePath));

        // ---- the research business frame, exactly as SHAR-DATA-1B-R built it ------------------------
        var spans = GateSixMembership.LoadAsync(MarketCapitalisationBulkTests.WindowStart, MarketCapitalisationBulkTests.WindowEnd)
            .GetAwaiter().GetResult()
            .ToDictionary(m => m.Cik,
                m => (From: m.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), To: m.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
                StringComparer.Ordinal);
        var knowable = MarketCapitalisationBulkTests.OperationalKnowable();
        var population = MarketCapitalisationBulkTests.ResearchPopulation();
        var cutoffs = MarketCapitalisationBulkTests.MonthlyCutoffs();

        var pairs = new List<(string Cik, DateTime Cutoff)>();

        foreach (var cutoff in cutoffs)
        {
            foreach (var cik in population)
            {
                if (spans.TryGetValue(cik, out var span) && cutoff >= span.From && cutoff <= span.To
                    && knowable.TryGetValue(cik, out var filings) && filings.Any(f => f <= cutoff))
                {
                    pairs.Add((cik, cutoff));
                }
            }
        }

        var members = pairs.Select(p => p.Cik).ToHashSet(StringComparer.Ordinal);

        // 114 research members; 107 of them have at least one point-in-time pair in the window.
        Assert.Equal(114, population.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(4580, pairs.Count);
        Assert.Equal(57, cutoffs.Count);

        Line(FormattableString.Invariant(
            $"ResearchMembers {population.Distinct(StringComparer.Ordinal).Count()}, members with a PIT pair {members.Count}, ResearchPITPairs {pairs.Count}"));
        Line("  members without any PIT pair: " + string.Join(" ", population.Distinct(StringComparer.Ordinal).Where(m => !members.Contains(m)).Order(StringComparer.Ordinal)));

        var populationSet = population.ToHashSet(StringComparer.Ordinal);

        // ---- the denominator series, exported read-only from the normalized layer --------------------
        var revenue = new Dictionary<string, List<IncomePeriodPoint>>(StringComparer.Ordinal);
        var tags = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(revenuePath).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')))
        {
            Assert.Contains(parts[0], populationSet);

            var tag = parts[5].Split('\'') is { Length: > 1 } quoted ? quoted[1] : "unknown";
            var currency = parts[5].Contains(", in ", StringComparison.Ordinal) ? parts[5].Split(", in ")[1].TrimEnd('.').Trim() : "unknown";

            Bump(tags, tag + " " + currency);
            Add(revenue, parts[0], new IncomePeriodPoint(
                DateOnly.ParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTime.Parse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                decimal.Parse(parts[3], CultureInfo.InvariantCulture), currency, parts[4]));
        }

        Section("denominator evidence (normalized annual financials.revenue)");

        foreach (var (k, n) in tags)
        {
            Line(FormattableString.Invariant($"  {k,-70} {n,6}"));
        }

        // ---- local income-candidate evidence, pre-indexed by member -----------------------------------
        var docs = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(l => (l.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && populationSet.Contains(p[0]))
            .Select(p => new Doc(p[0], p[1], p[2], DateTime.Parse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(), p[4]))
            .ToList();

        var candidates = new Dictionary<string, List<IncomeCandidateFact>>(StringComparer.Ordinal);
        var conceptMembers = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var formOf = docs.ToDictionary(d => d.Accession, d => d.Form, StringComparer.Ordinal);
        long bytes = 0;

        foreach (var doc in docs)
        {
            var path = Path.Combine(store, doc.Digest[..2], doc.Digest.Substring(2, 2), doc.Digest + ".raw");

            Assert.True(File.Exists(path), "held filing missing: " + doc.Accession);

            var text = File.ReadAllText(path);

            bytes += text.Length;

            foreach (var fact in IncomeCandidateEvidenceReader.ReadFiling(text, doc.Accession, doc.Accepted))
            {
                Assert.Equal(IncomeEvidenceClass.AccountingCandidateOnly, fact.Class);

                if (!candidates.TryGetValue(doc.Cik, out var list))
                {
                    candidates[doc.Cik] = list = new List<IncomeCandidateFact>();
                }

                list.Add(fact);

                if (!conceptMembers.TryGetValue(fact.Concept, out var set))
                {
                    conceptMembers[fact.Concept] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                set.Add(doc.Cik);
            }
        }

        Section(FormattableString.Invariant($"income-candidate evidence ({docs.Count} held filings, {bytes} chars, {populationSet.Count} members)"));

        foreach (var c in IncomeCandidateEvidenceReader.Candidates)
        {
            var n = conceptMembers.TryGetValue(c.Concept, out var set) ? set.Count : 0;

            Line(FormattableString.Invariant($"  {c.Concept,-40} {c.Composition,-16} members {n,3}   classification: AccountingCandidateOnly"));
        }

        // ---- evaluate every pair ------------------------------------------------------------------------
        var definition = NonPermissibleIncomeDefinition.SealedToday;
        var npiLines = new List<string>();
        var denLines = new List<string>();
        var ruleLines = new List<string>();
        var numStatus = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var denStatus = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var ruleStatus = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var rows = new List<(string Cik, DateTime Cutoff, bool AnyCandidate, bool Mixed, bool Netted, bool NumComplete, bool DenReady, RuleThreeFourFourOutcome Outcome)>();

        foreach (var (cik, cutoff) in pairs)
        {
            var known = (candidates.TryGetValue(cik, out var list) ? list : new List<IncomeCandidateFact>())
                .Where(f => f.PublishedAtUtc <= cutoff).ToList();

            // Candidate facts enter the numerator only as what they are: unclassified accounting evidence.
            var evidence = known.Select(f => new NonPermissibleIncomeEvidence(
                cik, f.PeriodStart, f.PeriodEnd, f.PublishedAtUtc, f.Concept, f.Amount, f.Currency, f.Accession,
                f.Class, null, NpiProvenance.DirectReported, false)).ToList();

            var numerator = NonPermissibleIncomeNumerator.Evaluate(definition, evidence, cutoff);
            var denominator = LatestKnowableIncomePeriod.Select(revenue.TryGetValue(cik, out var r) ? r : new List<IncomePeriodPoint>(), cutoff);
            var result = RuleThreeFourFourResult.Evaluate(numerator, denominator.Status == IncomeDenominatorStatus.Selected ? denominator.Point!.Amount : null,
                denominator.Point?.Currency, threshold, comparison, scale);

            Bump(numStatus, numerator.Status.ToString());
            Bump(denStatus, denominator.Status.ToString());
            Bump(ruleStatus, result.Outcome.ToString());

            var day = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            npiLines.Add($"{cik}|{day}|{numerator.Status}|{numerator.Amount}");
            denLines.Add(FormattableString.Invariant($"{cik}|{day}|{denominator.Status}|{denominator.Point?.Amount}|{denominator.Point?.PeriodEnd:yyyy-MM-dd}|{denominator.Point?.Currency}"));
            ruleLines.Add(FormattableString.Invariant($"{cik}|{day}|{result.Outcome}|{result.Ratio}"));

            rows.Add((cik, cutoff, known.Count > 0,
                known.Any(f => f.Composition == IncomeCandidateComposition.Mixed),
                known.Any(f => f.Composition == IncomeCandidateComposition.Netted),
                numerator.IsEstablished, denominator.Status == IncomeDenominatorStatus.Selected, result.Outcome));
        }

        var npiDigest = TotalDebtDefinition.Digest("shar-data-1d-npi-result@1", npiLines);
        var denDigest = TotalDebtDefinition.Digest("shar-data-1d-total-income-result@1", denLines);
        var ruleDigest = TotalDebtDefinition.Digest("shar-data-1d-rule-3-4-4-result@1", ruleLines);

        Line("");
        Line("NonPermissibleIncomeEvidenceResultDigest " + npiDigest);
        Line("TotalIncomeEvidenceResultDigest          " + denDigest);
        Line("Rule344ResearchResultDigest              " + ruleDigest);

        // Order invariance: every member's denominator series reversed gives the same denominator result.
        var reversed = revenue.ToDictionary(kv => kv.Key, kv => Enumerable.Reverse(kv.Value).ToList(), StringComparer.Ordinal);

        Assert.Equal(denDigest, TotalDebtDefinition.Digest("shar-data-1d-total-income-result@1", pairs.Select(p =>
        {
            var d = LatestKnowableIncomePeriod.Select(reversed.TryGetValue(p.Cik, out var x) ? x : new List<IncomePeriodPoint>(), p.Cutoff);

            return FormattableString.Invariant($"{p.Cik}|{p.Cutoff:yyyy-MM-dd}|{d.Status}|{d.Point?.Amount}|{d.Point?.PeriodEnd:yyyy-MM-dd}|{d.Point?.Currency}");
        }).ToList()));

        // Absence never became zero, and nothing was computed without an established numerator.
        Assert.DoesNotContain(npiLines, l => l.EndsWith("|0", StringComparison.Ordinal));
        Assert.All(rows, r => Assert.False(r.NumComplete));
        Assert.DoesNotContain(rows, r => r.Outcome is RuleThreeFourFourOutcome.Pass or RuleThreeFourFourOutcome.Fail);

        Section("numerator status (pairs)");
        Emit(numStatus);
        Section("denominator status (pairs)");
        Emit(denStatus);
        Section("Rule 3/4/4 outcome (pairs)");
        Emit(ruleStatus);

        Section("local coverage");
        Line(FormattableString.Invariant($"  NpiCandidateMembers / Pairs                 {populationSet.Count} ({members.Count} with a pair) / {pairs.Count}"));
        Line(FormattableString.Invariant($"  MembersWithAnyRelevantDisclosure            {rows.Where(r => r.AnyCandidate).Select(r => r.Cik).Distinct().Count()}"));
        Line(FormattableString.Invariant($"  PairsWithAnyRelevantDisclosure              {rows.Count(r => r.AnyCandidate)}"));
        Line(FormattableString.Invariant($"  PairsWithAMixedCandidate                    {rows.Count(r => r.Mixed)}"));
        Line(FormattableString.Invariant($"  PairsWithANettedCandidate                   {rows.Count(r => r.Netted)}"));
        Line("  MembersWithExplicitClassifiableNpiEvidence  0");
        Line(FormattableString.Invariant($"  MembersWithCompleteNpiNumerator             {rows.Where(r => r.NumComplete).Select(r => r.Cik).Distinct().Count()}"));
        Line(FormattableString.Invariant($"  PairsWithCompleteNumerator                  {rows.Count(r => r.NumComplete)}"));
        Line(FormattableString.Invariant($"  MembersWithDenominator                      {rows.Where(r => r.DenReady).Select(r => r.Cik).Distinct().Count()}"));
        Line(FormattableString.Invariant($"  PairsWithDenominator                        {rows.Count(r => r.DenReady)}"));
        Line(FormattableString.Invariant($"  Rule344ComputablePairs                      {rows.Count(r => r.Outcome is RuleThreeFourFourOutcome.Pass or RuleThreeFourFourOutcome.Fail)}"));

        // ---- the 57-cutoff waterfall ------------------------------------------------------------------------
        Section("per-cutoff: cutoff|BusinessReady|AnyCandidate|NumeratorComplete|DenominatorReady|Computable|Pass|Fail");

        foreach (var g in rows.GroupBy(r => r.Cutoff).OrderBy(g => g.Key))
        {
            Line(FormattableString.Invariant(
                $"  {g.Key:yyyy-MM-dd}|{g.Count()}|{g.Count(r => r.AnyCandidate)}|{g.Count(r => r.NumComplete)}|{g.Count(r => r.DenReady)}|{g.Count(r => r.Outcome is RuleThreeFourFourOutcome.Pass or RuleThreeFourFourOutcome.Fail)}|{g.Count(r => r.Outcome == RuleThreeFourFourOutcome.Pass)}|{g.Count(r => r.Outcome == RuleThreeFourFourOutcome.Fail)}"));
        }

        // ---- bias -------------------------------------------------------------------------------------------
        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Bias("identity cohort", rows, r => activeBound.Contains(r.Cik) ? "active-bound" : "not-active-bound");
        Bias("cutoff year", rows, r => r.Cutoff.Year.ToString(CultureInfo.InvariantCulture));
        Bias("held filing family", rows, r => string.Join("+", docs.Where(d => d.Cik == r.Cik && d.Accepted <= r.Cutoff)
            .Select(d => d.Form.Replace("/A", string.Empty, StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal)) is { Length: > 0 } f ? f : "none");

        // ---- clause 3/4/2 x clause 3/4/4 over the market-cap-ready pairs --------------------------------------
        var debtLines = File.ReadAllLines(debtReceipt).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

        Assert.Equal("778e6430dd7e78e6e296e67ce77865b4e15f03495720fb5609bcec0e9c6f6a5b",
            TotalDebtDefinition.Digest("shar-data-1c-g-total-debt-result@3", debtLines));
        Line("");
        Line("DebtV3ResultDigest (consumed, unchanged) 778e6430dd7e78e6e296e67ce77865b4e15f03495720fb5609bcec0e9c6f6a5b");

        var ruleByPair = rows.ToDictionary(r => r.Cik + "|" + r.Cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r => r.Outcome, StringComparer.Ordinal);
        var matrix = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var parts in debtLines.Select(l => l.Split('|')))
        {
            var debt = parts[3] is "Pass" or "Fail" ? parts[3] : "Refused";
            var income = ruleByPair.TryGetValue(parts[0] + "|" + parts[1], out var o)
                ? o is RuleThreeFourFourOutcome.Pass or RuleThreeFourFourOutcome.Fail ? o.ToString() : "Refused"
                : "OutsideBusinessFrame";

            Bump(matrix, "3/4/2 " + debt + " x 3/4/4 " + income);
        }

        Section("clause 3/4/2 x clause 3/4/4 (market-cap-ready pairs)");
        Emit(matrix);

        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllLines(Path.Combine(outDir, "npi-numerator.txt"), npiLines);
            File.WriteAllLines(Path.Combine(outDir, "npi-denominator.txt"), denLines);
            File.WriteAllLines(Path.Combine(outDir, "npi-rule344.txt"), ruleLines);
        }
    }

    private void Bias(string title, List<(string Cik, DateTime Cutoff, bool AnyCandidate, bool Mixed, bool Netted, bool NumComplete, bool DenReady, RuleThreeFourFourOutcome Outcome)> rows,
        Func<(string Cik, DateTime Cutoff, bool AnyCandidate, bool Mixed, bool Netted, bool NumComplete, bool DenReady, RuleThreeFourFourOutcome Outcome), string> key)
    {
        Section("bias: " + title + " (pairs: any candidate / denominator ready / computable)");

        foreach (var g in rows.GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var n = g.Count();

            Line(FormattableString.Invariant(
                $"  {g.Key,-28} pairs {n,5}  candidate {100m * g.Count(r => r.AnyCandidate) / n,5:0}%  denominator {100m * g.Count(r => r.DenReady) / n,5:0}%  computable {g.Count(r => r.Outcome is RuleThreeFourFourOutcome.Pass or RuleThreeFourFourOutcome.Fail),4}"));
        }
    }

    private void Emit(SortedDictionary<string, int> counts)
    {
        foreach (var (k, n) in counts)
        {
            Line(FormattableString.Invariant($"  {k,-48} {n,6}"));
        }
    }

    private static void Add(Dictionary<string, List<IncomePeriodPoint>> series, string cik, IncomePeriodPoint point)
    {
        if (!series.TryGetValue(cik, out var list))
        {
            series[cik] = list = new List<IncomePeriodPoint>();
        }

        list.Add(point);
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
