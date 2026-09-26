using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Replays the V1 total-debt evidence exactly, evaluates the V2 definition over the same 2,076
/// sealed pairs, and accounts for every pair whose result moved.
/// </summary>
/// <remarks>
/// <para>
/// Gated, because it reads the durable filing store and exported evidence. The rules it exercises
/// are covered by ungated tests; this is the bulk pass that produces the stage's numbers.
/// </para>
/// <para>
/// <strong>V1 is replayed before V2 is believed.</strong> The V1 receipt must hash to the digest
/// SHAR-DATA-1C sealed, from the same inputs, or nothing V2 says is compared against anything.
/// </para>
/// <para>
/// <strong>The denominator is consumed, never rebuilt</strong>, exactly as the parent consumed it,
/// and <strong>nothing is acquired</strong>: filings and companyfacts are read from the store.
/// </para>
/// </remarks>
public sealed class TotalDebtV2BulkTests
{
    internal const string GateVariable = "AIINV_DEBT_V2_BUILD";

    internal const string OutputVariable = "AIINV_DEBT_V2_OUT";

    /// <summary>The V1 result digest SHAR-DATA-1C sealed.</summary>
    internal const string V1SealedResultDigest = "7794d25181574d743df6047a639463f72b9e5685ba2e6408fcf75a9879be4281";

    private const DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;

    private readonly ITestOutputHelper _output;

    public TotalDebtV2BulkTests(ITestOutputHelper output) => _output = output;

    private sealed record Doc(string Cik, string Accession, string Form, DateTime Accepted, string Digest, string? Taxonomy);

    private sealed record PairResult(
        string Cik, string Cutoff, decimal MarketCap, string Outcome, decimal? Ratio,
        KnowableDebtPoint? Point, string Provenance)
    {
        public string Line => FormattableString.Invariant(
            $"{Cik}|{Cutoff}|{MarketCap}|{Outcome}|{Ratio}|{Point?.Amount}|{Point?.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-"}|{Point?.Currency}|{Point?.Source}");
    }

    [SkippableFact]
    public void Total_debt_v1_replays_and_v2_is_evaluated_over_every_sealed_pair()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The total-debt V2 evaluation is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(TotalDebtBulkTests.ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(TotalDebtBulkTests.StoreVariable)!;
        var outDir = Environment.GetEnvironmentVariable(OutputVariable);

        Assert.False(string.IsNullOrWhiteSpace(scratch));
        Assert.False(string.IsNullOrWhiteSpace(store));

        // ---- definitions --------------------------------------------------------------------------
        Assert.Equal(TotalDebtDefinition.V1SealedDigest, TotalDebtDefinition.V1Digest);

        Line("TotalDebtV1DefinitionDigest " + TotalDebtDefinition.V1Digest);
        Line("TotalDebtV2DefinitionDigest " + TotalDebtDefinition.V2Digest);
        Line("TotalDebtV2AuthorityDigest  " + TotalDebtDefinition.AuthorityDigest);

        // ---- the sealed rule, read not assumed ----------------------------------------------------
        var rule = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shariah-methodology-aaoifi-ss21.json")))
            .RootElement.GetProperty("FinancialScreenRules").EnumerateArray()
            .Single(r => r.GetProperty("Clause").GetString() == "3/4/2");

        var threshold = rule.GetProperty("Threshold").GetDecimal();
        var scale = rule.GetProperty("ResultScale").GetInt32();

        Assert.Equal(0.30m, threshold);
        Assert.Equal("AtOrBelow", rule.GetProperty("Comparison").GetString());
        Assert.Equal("LatestKnowablePeriod",
            rule.GetProperty("Numerator").EnumerateArray().Single().GetProperty("Aggregation").GetString());

        // ---- inputs, hashed so their identity is on the record -----------------------------------
        var sealedPath = Path.Combine(scratch, "marketcap.sealed.txt");
        var debtPath = Path.Combine(scratch, "debt.txt");

        Line("InputDigest marketcap.sealed.txt " + FileDigest(sealedPath));
        Line("InputDigest debt.txt             " + FileDigest(debtPath));

        var sealedPairs = File.ReadAllLines(sealedPath)
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')).ToList();

        Assert.Equal(2076, sealedPairs.Count);

        var members = sealedPairs.Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(54, members.Count);

        // ---- the authority, re-verified against the held companyfacts payloads --------------------
        VerifyAuthority(store);

        // ---- normalized evidence, exactly as V1 consumed it ---------------------------------------
        var normalized = new Dictionary<string, List<KnowableDebtPoint>>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(debtPath)
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')).Where(p => p.Length >= 4))
        {
            if (!members.Contains(parts[0])
                || !DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, Utc, out var asOf)
                || !DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, Utc, out var published)
                || !decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            Add(normalized, parts[0], new KnowableDebtPoint(
                DateOnly.FromDateTime(asOf), published, value, "USD", "Normalized", "companyfacts"));
        }

        // ---- raw filings, read once under both definitions ----------------------------------------
        var docs = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && members.Contains(p[0]))
            .Select(p => new Doc(p[0], p[1], p[2],
                DateTime.Parse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                p[4], null))
            .ToList();

        var readings = new Dictionary<string, TotalDebtV2Reading>(StringComparer.Ordinal);
        var docInfo = new Dictionary<string, Doc>(StringComparer.Ordinal);

        foreach (var doc in docs)
        {
            var raw = Path.Combine(store, doc.Digest[..2], doc.Digest.Substring(2, 2), doc.Digest + ".raw");

            Assert.True(File.Exists(raw), "held filing missing: " + doc.Accession);

            var text = File.ReadAllText(raw);
            var reading = TotalDebtExtractorV2.Read(text);

            // The V2 reading embeds the untouched V1 reading, and must agree with a direct V1 call.
            Assert.Equal(TotalDebtExtractor.Read(text).Outcome, reading.V1.Outcome);

            readings[doc.Accession] = reading;
            docInfo[doc.Accession] = doc with { Taxonomy = Taxonomy(text) };
        }

        Assert.Equal(276, readings.Count);

        var v1Series = Clone(normalized);
        var v2Series = Clone(normalized);
        var filingOutcomes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var refusalByMemberFiling = new Dictionary<string, List<(Doc Doc, TotalDebtV2Reading Reading)>>(StringComparer.Ordinal);

        foreach (var doc in docs)
        {
            var reading = readings[doc.Accession];

            Bump(filingOutcomes, "v1." + reading.V1.Outcome);
            Bump(filingOutcomes, "v2." + (reading.Provenance != TotalDebtProvenance.None
                ? reading.Provenance.ToString()
                : "Refused." + reading.Refusal));

            if (!refusalByMemberFiling.TryGetValue(doc.Cik, out var list))
            {
                refusalByMemberFiling[doc.Cik] = list = new();
            }

            list.Add((doc, reading));

            if (reading.V1.Outcome == TotalDebtOutcome.ConsolidatedPresent)
            {
                var c = reading.V1.Consolidated!;

                Assert.True(c.AsOfDate.ToDateTime(TimeOnly.MinValue) <= doc.Accepted);

                Add(v1Series, doc.Cik, new KnowableDebtPoint(c.AsOfDate, doc.Accepted, c.Amount, c.Currency, "Raw", doc.Accession));
            }

            if (reading.Provenance == TotalDebtProvenance.DirectReportedTotalDebt)
            {
                // A direct V2 figure is the V1 figure, to the byte.
                Assert.Same(reading.V1.Consolidated, reading.Value);

                Add(v2Series, doc.Cik, new KnowableDebtPoint(
                    reading.Value!.AsOfDate, doc.Accepted, reading.Value.Amount, reading.Value.Currency, "Raw", doc.Accession));
            }
            else if (reading.Provenance == TotalDebtProvenance.CalculatedTotalDebtFromComponents)
            {
                var v = reading.Value!;

                Assert.True(v.AsOfDate.ToDateTime(TimeOnly.MinValue) <= doc.Accepted);
                Assert.Equal(2, reading.Components.Count);
                Assert.All(reading.Components, f => Assert.Equal(DebtFactScope.ConsolidatedEntity, f.Scope));
                Assert.All(reading.Components, f => Assert.Equal(v.AsOfDate, f.AsOfDate));
                Assert.All(reading.Components, f => Assert.Equal(v.Currency, f.Currency));
                Assert.Equal(reading.Components.Sum(f => f.Amount), v.Amount);
                Assert.NotEqual(TotalDebtOutcome.ConsolidatedPresent, reading.V1.Outcome);

                Add(v2Series, doc.Cik, new KnowableDebtPoint(
                    v.AsOfDate, doc.Accepted, v.Amount, v.Currency, "RawCalculated", doc.Accession));
            }
        }

        Section("filing readings (276 held filings, 54 members)");

        foreach (var (name, count) in filingOutcomes)
        {
            Line(FormattableString.Invariant($"  {name,-52} {count,5}"));
        }

        // ---- evaluate both definitions over the exact sealed pairs --------------------------------
        var v1 = Evaluate(sealedPairs, v1Series, threshold, scale);
        var v2 = Evaluate(sealedPairs, v2Series, threshold, scale);

        var v1Digest = Digest("shar-data-1c-total-debt-result@1", v1.Select(r => r.Line).ToList());

        Line("");
        Line("TotalDebtV1ResultDigest " + v1Digest);

        Assert.Equal(V1SealedResultDigest, v1Digest);

        var v2Lines = v2.Select(r => r.Line + "|" + r.Provenance).ToList();
        var v2Digest = Digest("shar-data-1c-r-total-debt-result@2", v2Lines);

        Line("TotalDebtV2ResultDigest " + v2Digest);

        // Order invariance: every series reversed yields the same V2 receipt.
        var reversed = v2Series.ToDictionary(
            kv => kv.Key, kv => Enumerable.Reverse(kv.Value).ToList(), StringComparer.Ordinal);

        Assert.Equal(v2Digest, Digest("shar-data-1c-r-total-debt-result@2",
            Evaluate(sealedPairs, reversed, threshold, scale).Select(r => r.Line + "|" + r.Provenance).ToList()));

        // ---- summaries ------------------------------------------------------------------------------
        Summary("V1", v1);
        Summary("V2", v2);

        // ---- transition matrix, every moved pair explained ----------------------------------------
        var matrix = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var explained = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var changed = new List<string>();

        foreach (var name in new[] { "Pass", "Fail", "Refused" })
        {
            foreach (var to in new[] { "Pass", "Fail", "Refused" })
            {
                matrix[name + " -> " + to] = 0;
            }
        }

        for (var i = 0; i < v1.Count; i++)
        {
            var a = v1[i];
            var b = v2[i];

            Assert.Equal(a.Cik, b.Cik);
            Assert.Equal(a.Cutoff, b.Cutoff);
            Assert.Equal(a.MarketCap, b.MarketCap);

            matrix[Family(a.Outcome) + " -> " + Family(b.Outcome)]++;

            var moved = a.Outcome != b.Outcome || a.Point?.Amount != b.Point?.Amount || a.Point?.AsOf != b.Point?.AsOf;

            if (!moved)
            {
                continue;
            }

            // Only the one semantic delta may move a pair: a calculated figure that V1 did not have.
            Assert.Equal(nameof(TotalDebtProvenance.CalculatedTotalDebtFromComponents), b.Provenance);

            var why = a.Point is null
                ? "FirstKnowableEvidenceIsCalculated"
                : b.Point!.AsOf > a.Point.AsOf
                    ? "NewerCalculatedBalanceSupersedesOlderDirect"
                    : "OtherExplicitReason";

            Assert.NotEqual("OtherExplicitReason", why);

            Bump(explained, $"{Family(a.Outcome)} -> {Family(b.Outcome)} : {why}");

            changed.Add(FormattableString.Invariant(
                $"{a.Cik}|{a.Cutoff}|{a.Outcome}->{b.Outcome}|v1 {a.Point?.Amount} @{a.Point?.AsOf:yyyy-MM-dd} {a.Point?.Source}|v2 {b.Point!.Amount} @{b.Point.AsOf:yyyy-MM-dd} {b.Point.Source} {b.Point.Accession}|{why}"));
        }

        Assert.Equal(2076, matrix.Values.Sum());

        Section("V1 -> V2 transition matrix (pairs)");

        foreach (var (name, count) in matrix)
        {
            Line(FormattableString.Invariant($"  {name,-20} {count,5}"));
        }

        Section("every moved pair, by reason");

        foreach (var (name, count) in explained)
        {
            Line(FormattableString.Invariant($"  {name,-72} {count,5}"));
        }

        Line(FormattableString.Invariant($"  moved pairs total {changed.Count}"));

        // ---- refusal taxonomy for V2 non-computable pairs -----------------------------------------
        Section("V2 refusal taxonomy (pairs)");

        var refusalPairs = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var r in v2.Where(r => r.Point is null))
        {
            var cutoff = DateTime.Parse(r.Cutoff, CultureInfo.InvariantCulture, Utc);
            var series = v2Series.TryGetValue(r.Cik, out var s) ? s : new List<KnowableDebtPoint>();
            string reason;

            if (r.Outcome == "DebtConflict")
            {
                reason = nameof(TotalDebtRefusal.ConflictingDebtFacts);
            }
            else if (series.Count > 0 && series.All(p => p.PublishedAtUtc > cutoff))
            {
                // This member has admissible debt, just not yet published at this cutoff.
                var filings = refusalByMemberFiling.TryGetValue(r.Cik, out var fl) ? fl : new();
                var latestBefore = filings.Where(f => f.Doc.Accepted <= cutoff).OrderBy(f => f.Doc.Accepted).LastOrDefault();

                reason = latestBefore.Reading is null
                    ? nameof(TotalDebtRefusal.HistoricalEvidenceTooLate) + ".NoHeldFilingBeforeCutoff"
                    : nameof(TotalDebtRefusal.HistoricalEvidenceTooLate) + "." + latestBefore.Reading.Refusal;
            }
            else
            {
                var filings = refusalByMemberFiling.TryGetValue(r.Cik, out var fl) ? fl : new();
                var latestBefore = filings.Where(f => f.Doc.Accepted <= cutoff).OrderBy(f => f.Doc.Accepted).LastOrDefault();

                reason = latestBefore.Reading is null
                    ? nameof(TotalDebtRefusal.OtherExplicitReason) + ".NoHeldFilingBeforeCutoff"
                    : latestBefore.Reading.Refusal.ToString();
            }

            Bump(refusalPairs, reason);
        }

        foreach (var (name, count) in refusalPairs)
        {
            Line(FormattableString.Invariant($"  {name,-60} {count,5}"));
        }

        Assert.Equal(v2.Count(r => r.Point is null), refusalPairs.Values.Sum());

        // ---- per-member dispositions --------------------------------------------------------------
        Section("members uncovered under V1: V2 disposition and per-filing refusals");

        var v1Ready = v1.Where(r => r.Point is not null).Select(r => r.Cik).ToHashSet(StringComparer.Ordinal);
        var v2Ready = v2.Where(r => r.Point is not null).Select(r => r.Cik).ToHashSet(StringComparer.Ordinal);

        foreach (var cik in members.Where(m => !v1Ready.Contains(m)).OrderBy(m => m, StringComparer.Ordinal))
        {
            var pairs = v2.Count(r => r.Cik == cik);
            var ready = v2.Count(r => r.Cik == cik && r.Point is not null);
            var filings = refusalByMemberFiling.TryGetValue(cik, out var fl) ? fl : new();

            Line(FormattableString.Invariant(
                $"  {cik} pairs {pairs} v2Ready {ready} {(v2Ready.Contains(cik) ? "COVERED" : "REFUSED")}"));

            foreach (var (doc, reading) in filings.OrderBy(f => f.Doc.Accepted))
            {
                Line(FormattableString.Invariant(
                    $"      {doc.Accepted:yyyy-MM-dd} {doc.Form,-6} {doc.Accession} v1 {reading.V1.Outcome} -> v2 {(reading.Provenance != TotalDebtProvenance.None ? reading.Provenance + " " + reading.Value!.Amount + " @" + reading.Value.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : reading.Refusal.ToString())}"));
            }
        }

        // ---- bias ---------------------------------------------------------------------------------
        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Bias("cutoff year", v1, v2, r => r.Cutoff[..4]);
        Bias("identity source", v1, v2, r => activeBound.Contains(r.Cik) ? "active-bound" : "delisted-recovered");
        Bias("selected evidence family (V2 only meaningful)", v1, v2,
            r => r.Point is null ? "none" : r.Point.Source == "Normalized" ? "Normalized" : docInfo[r.Point.Accession].Form);
        Bias("selected evidence taxonomy (raw only)", v1, v2,
            r => r.Point is null ? "none" : r.Point.Source == "Normalized" ? "normalized" : docInfo[r.Point.Accession].Taxonomy ?? "none");
        Bias("debt concept family", v1, v2, r => r.Point is null ? "none" : r.Provenance);

        Section("member-level readiness by identity source");

        foreach (var cohort in new[] { true, false })
        {
            var inCohort = members.Where(m => activeBound.Contains(m) == cohort).ToList();

            Line(FormattableString.Invariant(
                $"  {(cohort ? "active-bound" : "delisted-recovered"),-20} members {inCohort.Count} v1Ready {inCohort.Count(v1Ready.Contains)} v2Ready {inCohort.Count(v2Ready.Contains)}"));
        }

        // ---- receipts -----------------------------------------------------------------------------
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllLines(Path.Combine(outDir, "debt-v1-receipt.txt"), v1.Select(r => r.Line));
            File.WriteAllLines(Path.Combine(outDir, "debt-v2-receipt.txt"), v2Lines);
            File.WriteAllLines(Path.Combine(outDir, "debt-v2-moved.txt"), changed);
        }

        Assert.Equal(0, v2.Count(r => r.Outcome == "DebtConflict"));
    }

    private void Summary(string name, List<PairResult> results)
    {
        var computable = results.Where(r => r.Outcome is "Pass" or "Fail").ToList();
        var ages = computable.Select(r => Age(r)).ToList();
        var byMember = computable.GroupBy(r => r.Cik, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(Age).OrderBy(a => a).ToList(), StringComparer.Ordinal);

        Section(name + " summary");
        Line(FormattableString.Invariant($"  Pairs                     {results.Count}"));
        Line(FormattableString.Invariant($"  Computable                {computable.Count}"));
        Line(FormattableString.Invariant($"  Pass                      {results.Count(r => r.Outcome == "Pass")}"));
        Line(FormattableString.Invariant($"  Fail                      {results.Count(r => r.Outcome == "Fail")}"));
        Line(FormattableString.Invariant($"  DebtMissing               {results.Count(r => r.Outcome == "DebtMissing")}"));
        Line(FormattableString.Invariant($"  DebtConflict              {results.Count(r => r.Outcome == "DebtConflict")}"));
        Line(FormattableString.Invariant($"  FxRequired                {results.Count(r => r.Outcome == "FxRequired")}"));
        Line(FormattableString.Invariant($"  DebtReadyMembers          {byMember.Count}"));
        Line(FormattableString.Invariant($"  PassMembers               {results.Where(r => r.Outcome == "Pass").Select(r => r.Cik).Distinct().Count()}"));
        Line(FormattableString.Invariant($"  FailMembers               {results.Where(r => r.Outcome == "Fail").Select(r => r.Cik).Distinct().Count()}"));
        Line(FormattableString.Invariant($"  PairsDebtAgeOver2Years    {ages.Count(a => a > 730)}"));
        Line(FormattableString.Invariant($"  PairsDebtAgeOver5Years    {ages.Count(a => a > 1825)}"));
        Line(FormattableString.Invariant($"  PassPairsAgeOver2Years    {computable.Count(r => r.Outcome == "Pass" && Age(r) > 730)}"));
        Line(FormattableString.Invariant($"  PassPairsAgeOver5Years    {computable.Count(r => r.Outcome == "Pass" && Age(r) > 1825)}"));
        Line("  MembersEntirelyOver2Years " + string.Join(" ", byMember.Where(kv => kv.Value.All(a => a > 730)).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal)));
        Line("  MembersMedianOver2Years   " + string.Join(" ", byMember.Where(kv => kv.Value[kv.Value.Count / 2] > 730).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal)));
        Line("  ByProvenance              " + string.Join(", ", computable.GroupBy(r => r.Provenance).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + " " + g.Count())));

        if (ages.Count > 0)
        {
            ages.Sort();

            Line(FormattableString.Invariant(
                $"  debt age days: min {ages[0]}, median {ages[ages.Count / 2]}, p75 {ages[(int)(ages.Count * 0.75)]}, p90 {ages[(int)(ages.Count * 0.9)]}, max {ages[^1]}"));
        }
    }

    private void Bias(string title, List<PairResult> v1, List<PairResult> v2, Func<PairResult, string> key)
    {
        Section("bias: " + title + " (pairs, debt-ready share V1 -> V2)");

        var groups = new SortedDictionary<string, int[]>(StringComparer.Ordinal);

        for (var i = 0; i < v1.Count; i++)
        {
            // Grouping is taken from the V2 row so that V2-only evidence families are visible.
            var k = key(v2[i]);

            if (!groups.TryGetValue(k, out var row))
            {
                groups[k] = row = new int[3];
            }

            row[0]++;
            row[1] += v1[i].Point is null ? 0 : 1;
            row[2] += v2[i].Point is null ? 0 : 1;
        }

        foreach (var (k, row) in groups)
        {
            Line(FormattableString.Invariant(
                $"  {k,-40} pairs {row[0],5}  v1 {row[1],5} ({100m * row[1] / row[0]:0}%)  v2 {row[2],5} ({100m * row[2] / row[0]:0}%)"));
        }
    }

    private static List<PairResult> Evaluate(
        List<string[]> pairs, Dictionary<string, List<KnowableDebtPoint>> series, decimal threshold, int scale)
    {
        var results = new List<PairResult>(pairs.Count);

        foreach (var pair in pairs)
        {
            var cik = pair[0];
            var cutoff = DateTime.Parse(pair[1], CultureInfo.InvariantCulture, Utc);
            var marketCap = decimal.Parse(pair[2], CultureInfo.InvariantCulture);

            var selection = LatestKnowableDebt.Select(
                series.TryGetValue(cik, out var history) ? history : Array.Empty<KnowableDebtPoint>(), cutoff);

            if (selection.Status == DebtSelectionStatus.ConflictingFacts)
            {
                results.Add(new PairResult(cik, pair[1], marketCap, "DebtConflict", null, null, "None"));

                continue;
            }

            if (selection.Point is not { } point)
            {
                results.Add(new PairResult(cik, pair[1], marketCap, nameof(RuleThreeFourTwoOutcome.DebtMissing), null, null, "None"));

                continue;
            }

            // Point-in-time: nothing published after the cutoff is ever selected.
            Assert.True(point.PublishedAtUtc <= cutoff);

            var evaluated = RuleThreeFourTwoResult.Evaluate(
                KnownShareCountMarketCapitalisation.FromSealedAmount(marketCap, "USD"),
                point.Amount, point.Currency, threshold, scale);

            var provenance = point.Source switch
            {
                "RawCalculated" => nameof(TotalDebtProvenance.CalculatedTotalDebtFromComponents),
                _ => nameof(TotalDebtProvenance.DirectReportedTotalDebt),
            };

            results.Add(new PairResult(cik, pair[1], marketCap, evaluated.Outcome.ToString(), evaluated.Ratio, point, provenance));
        }

        return results;
    }

    /// <summary>Checks every held companyfacts payload that states a relied-on concept states it verbatim.</summary>
    private void VerifyAuthority(string store)
    {
        var expected = TotalDebtDefinition.AuthorityLines
            .Select(l => l.Split('|', 3))
            .ToDictionary(p => p[0]["us-gaap:".Length..], p => (Label: p[1], Description: p[2]), StringComparer.Ordinal);

        var payloads = 0;
        var statements = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var digests = new List<string>();

        foreach (var file in Directory.EnumerateFiles(store, "*.raw", SearchOption.AllDirectories))
        {
            var head = new byte[16];

            using (var stream = File.OpenRead(file))
            {
                if (stream.Read(head, 0, head.Length) < head.Length
                    || !Encoding.ASCII.GetString(head).StartsWith("{\"cik\":", StringComparison.Ordinal))
                {
                    continue;
                }
            }

            var bytes = File.ReadAllBytes(file);

            using var json = JsonDocument.Parse(bytes);

            if (!json.RootElement.TryGetProperty("facts", out var facts)
                || !facts.TryGetProperty("us-gaap", out var gaap))
            {
                continue;
            }

            payloads++;

            var carried = false;

            foreach (var (concept, text) in expected)
            {
                if (!gaap.TryGetProperty(concept, out var element))
                {
                    continue;
                }

                carried = true;

                Assert.Equal(text.Label, element.GetProperty("label").GetString());
                Assert.Equal(text.Description, element.GetProperty("description").GetString());

                Bump(statements, concept);
            }

            if (carried)
            {
                digests.Add(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            }
        }

        digests.Sort(StringComparer.Ordinal);

        Section("authority: SEC companyfacts concept definitions, held locally");
        Line(FormattableString.Invariant($"  companyfacts payloads read          {payloads}"));
        Line(FormattableString.Invariant($"  payloads stating a relied-on concept {digests.Count}"));

        foreach (var (concept, count) in statements)
        {
            Line(FormattableString.Invariant($"  {concept,-44} stated verbatim in {count} payloads, 0 variants"));
        }

        Line("  AuthorityPayloadSetDigest " + Digest("shar-data-1c-r-authority-payloads@1", digests));

        Assert.All(expected.Keys, k => Assert.True(statements.ContainsKey(k), k + " is stated by no held payload"));
    }

    private static string? Taxonomy(string document)
    {
        var at = document.IndexOf("xmlns:us-gaap=\"", StringComparison.Ordinal);

        if (at < 0)
        {
            return null;
        }

        var start = at + "xmlns:us-gaap=\"".Length;
        var end = document.IndexOf('"', start);

        return document[start..end].Replace(TotalDebtExtractorV2.UsGaapNamespacePrefix, string.Empty, StringComparison.Ordinal);
    }

    private static int Age(PairResult r) =>
        DateOnly.FromDateTime(DateTime.Parse(r.Cutoff, CultureInfo.InvariantCulture, Utc)).DayNumber - r.Point!.AsOf.DayNumber;

    private static string Family(string outcome) => outcome is "Pass" or "Fail" ? outcome : "Refused";

    private static Dictionary<string, List<KnowableDebtPoint>> Clone(Dictionary<string, List<KnowableDebtPoint>> source) =>
        source.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal);

    private static void Add(Dictionary<string, List<KnowableDebtPoint>> series, string cik, KnowableDebtPoint point)
    {
        if (!series.TryGetValue(cik, out var list))
        {
            series[cik] = list = new List<KnowableDebtPoint>();
        }

        list.Add(point);
    }

    private static void Bump(SortedDictionary<string, int> counts, string key) =>
        counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;

    private static string FileDigest(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string Digest(string schema, List<string> lines) => TotalDebtDefinition.Digest(schema, lines);

    private void Section(string title)
    {
        _output.WriteLine("");
        _output.WriteLine(title + ":");
    }

    private void Line(string text) => _output.WriteLine(text);
}
