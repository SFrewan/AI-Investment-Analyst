using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-REVIEW-NPI-A §19-§25, §30, §33, §35: residual-authority feasibility, Q5-D2 denominator
/// integrity, the re-audit of every V1 ResearchFail, and the V2 successor result, from held
/// evidence only. No network, no database, no acquisition.
/// </summary>
public sealed partial class NpiResidualAuthorityBulkTests
{
    internal const string GateVariable = "AIINV_NPI_RESIDUAL";

    internal const string ResultV1Digest = "5f27079795bcfb7e583554cf07a1a44d8b0dd8dc479882c4a2a80989a3ec3ff2";

    internal const string ResultV2Digest = "241dd8e129180de197111989e503732cee9234e98c7acfddf7e166dd48e798a3";

    private readonly ITestOutputHelper _output;

    public NpiResidualAuthorityBulkTests(ITestOutputHelper output) => _output = output;

    private sealed record Doc(string Cik, string Accession, string Form, DateTime Accepted, string Digest);

    private sealed record Row(
        string Cik, DateTime Cutoff, Rule344ResearchTransition T, RevenueDisaggregationAssessment Segments,
        bool OwnershipDisclosure, int IncomeDisclosures, string Family);

    [GeneratedRegex(@"<ix:nonFraction\b[^>]*?\bname=""(?<name>[^""]+)""[^>]*?\bcontextRef=""(?<ctx>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex NamedFact();

    [GeneratedRegex("""<(?:\w+:)?context\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?context>""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ContextBlock();

    [GeneratedRegex("""<(?:\w+:)?endDate>\s*(?<d>\d{4}-\d{2}-\d{2})\s*<""", RegexOptions.IgnoreCase)]
    private static partial Regex EndDate();

    [GeneratedRegex("""<(?:\w+:)?startDate>\s*(?<d>\d{4}-\d{2}-\d{2})\s*<""", RegexOptions.IgnoreCase)]
    private static partial Regex StartDate();

    [GeneratedRegex("""<(?:\w+:)?(?:explicitMember|typedMember)\b""", RegexOptions.IgnoreCase)]
    private static partial Regex AnyMember();

    [SkippableFact]
    public void Residual_authority_and_denominator_integrity_are_measured_on_held_evidence()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The residual NPI authority measurement is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(TotalDebtBulkTests.ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(TotalDebtBulkTests.StoreVariable)!;
        var revenuePath = Environment.GetEnvironmentVariable(NonPermissibleIncomeBulkTests.RevenueVariable)!;
        var outDir = Environment.GetEnvironmentVariable(NonPermissibleIncomeBulkTests.OutputVariable);

        JsonElement Declaration(string name) => JsonDocument.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-review", name))).RootElement;

        // ---- inherited V1, re-validated ----------------------------------------------------------------
        var seal = NpiResearchInterpretationSeal.Validate(
            Declaration("npi-arabic-human-verification-template.json"), Declaration("npi-arabic-human-verification.json"),
            Declaration("npi-official-source-review.json"), Declaration("npi-official-source-review-v2.json"),
            Declaration("owner-npi-research-interpretation.json"),
            Declaration("owner-research-interpretation.json").GetProperty("BaseMethodologyDigest").GetString()!);

        Assert.Equal(NpiSealStatus.SealedForOfflineResearch, seal.Status);
        Assert.Equal(NpiResearchInterpretationTests.InterpretationDigest, seal.Interpretation!.Digest());

        var evaluator = new NpiResearchProfileEvaluator(seal.Interpretation, 0.05m, ThresholdComparison.AtOrBelow, 6);
        var review = Declaration("npi-residual-authority-review.json");

        Line("OwnerNpiResearchInterpretationDigest (V1, preserved) " + seal.Interpretation.Digest());
        Line("ResidualNpiAuthorityReviewDigest    " + NpiResidualAuthorityReview.ReviewDigest(review));
        Line("ResidualNpiOptionMatrixDigest       " + NpiResidualAuthorityReview.OptionMatrixDigest(review));
        Line("NpiCompletenessDefinitionDigest     " + NpiResidualCompleteness.CompletenessDefinitionDigest);
        Line("DenominatorIntegrityDefinitionDigest " + NpiResidualCompleteness.DenominatorIntegrityDefinitionDigest);

        // ---- frame and held evidence, exactly as SHAR-REVIEW-NPI-R ------------------------------------
        var spans = GateSixMembership.LoadAsync(MarketCapitalisationBulkTests.WindowStart, MarketCapitalisationBulkTests.WindowEnd)
            .GetAwaiter().GetResult()
            .ToDictionary(m => m.Cik,
                m => (From: m.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), To: m.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
                StringComparer.Ordinal);
        var knowable = MarketCapitalisationBulkTests.OperationalKnowable();
        var population = MarketCapitalisationBulkTests.ResearchPopulation().ToHashSet(StringComparer.Ordinal);
        var pairs = new List<(string Cik, DateTime Cutoff)>();

        foreach (var cutoff in MarketCapitalisationBulkTests.MonthlyCutoffs())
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

        Assert.Equal(4580, pairs.Count);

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

        var extensionIncomeKeys = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("artifacts", "verify", "shar-data-1d-income-concept-inventory.json")))
            .RootElement.EnumerateArray().Where(e => !e.GetProperty("std").GetBoolean())
            .Select(e => e.GetProperty("key").GetString()!).ToHashSet(StringComparer.Ordinal);

        var candidates = new Dictionary<string, List<IncomeCandidateFact>>(StringComparer.Ordinal);
        var segments = new Dictionary<string, List<RevenueDisaggregationFact>>(StringComparer.Ordinal);
        var extensionFacts = new Dictionary<string, List<(DateTime Published, DateOnly End, string Concept)>>(StringComparer.Ordinal);

        foreach (var doc in docs)
        {
            var text = File.ReadAllText(Path.Combine(store, doc.Digest[..2], doc.Digest.Substring(2, 2), doc.Digest + ".raw"));

            Add(candidates, doc.Cik, IncomeCandidateEvidenceReader.ReadFiling(text, doc.Accession, doc.Accepted));
            Add(segments, doc.Cik, RevenueDisaggregationReader.ReadFiling(text, doc.Accession, doc.Accepted));
            Add(extensionFacts, doc.Cik, ExtensionIncomeFacts(text, doc.Accepted, extensionIncomeKeys));
        }

        Line(FormattableString.Invariant($"held filings read {docs.Count}; members {population.Count}; network dispatches 0"));

        // ---- V1, re-executed, then V2 ------------------------------------------------------------------
        var rows = new List<Row>(pairs.Count);
        var v1Lines = new List<string>();
        var v2Lines = new List<string>();

        foreach (var (cik, cutoff) in pairs)
        {
            var facts = candidates.TryGetValue(cik, out var f) ? f : new List<IncomeCandidateFact>();
            var v1 = evaluator.Evaluate(revenue.TryGetValue(cik, out var r) ? r : new List<IncomePeriodPoint>(), facts, cutoff);
            var t = NpiResidualCompleteness.Transition(v1, facts, cutoff);
            var seg = t.V1.Period is { } period
                ? RevenueDisaggregationReader.Assess(segments.TryGetValue(cik, out var s) ? s : new List<RevenueDisaggregationFact>(), period, cutoff)
                : new RevenueDisaggregationAssessment(false, false, [], 0, false);
            var periodFacts = t.V1.Period is { } p2 ? NpiResidualCompleteness.PeriodFacts(facts, p2, cutoff) ?? [] : [];
            var family = string.Join("+", docs.Where(d => d.Cik == cik && d.Accepted <= cutoff)
                .Select(d => d.Form.Replace("/A", string.Empty, StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal)) is { Length: > 0 } fam ? fam : "none";

            rows.Add(new Row(cik, cutoff, t, seg,
                periodFacts.Any(x => NpiResidualCompleteness.OwnershipIncome.Contains(x.Concept, StringComparer.Ordinal)),
                periodFacts.Count, family));

            v1Lines.Add(ResultLine(cik, cutoff, t.V1));
            v2Lines.Add(ResultLine(cik, cutoff, t.V2) + "|" + t.Integrity.Integrity);
        }

        var v1Digest = TotalDebtDefinition.Digest("shar-review-npi-r-rule-3-4-4-research-result@1", v1Lines.Order(StringComparer.Ordinal).ToList());
        var v2Digest = TotalDebtDefinition.Digest("shar-review-npi-a-rule-3-4-4-research-result@2", v2Lines.Order(StringComparer.Ordinal).ToList());

        // V1 is preserved exactly.
        Assert.Equal(ResultV1Digest, v1Digest);

        // SHAR-REVIEW-NPI-B: V2 is the canonical research result and is pinned (0 / 55 / 4,525).
        Assert.Equal(ResultV2Digest, v2Digest);
        Assert.Equal(55, rows.Count(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchFail));
        Assert.Equal(4525, rows.Count(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchRefused));
        Assert.Equal(185, rows.Count(x => x.T.V1.Outcome == Rule344ResearchOutcome.ResearchFail));

        // V2 only adds a condition: no Refused->Fail, no Pass, and every surviving Fail has a complete D2.
        Assert.DoesNotContain(rows, x => x.T.Kind is "Refused->Fail" || x.T.V2.Outcome == Rule344ResearchOutcome.ResearchPass);
        Assert.All(rows.Where(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchFail),
            x => Assert.Equal(DenominatorIntegrity.CompleteUnderD2, x.T.Integrity.Integrity));
        Assert.All(rows, x => Assert.NotEqual(NpiNumeratorAggregate.Complete, x.T.Numerator.Aggregate));

        // Order invariance of V2.
        var reversed = pairs.Select(p =>
        {
            var facts = candidates.TryGetValue(p.Cik, out var f) ? Enumerable.Reverse(f).ToList() : new List<IncomeCandidateFact>();
            var v1 = evaluator.Evaluate(revenue.TryGetValue(p.Cik, out var r) ? Enumerable.Reverse(r).ToList() : new List<IncomePeriodPoint>(), facts, p.Cutoff);
            var t = NpiResidualCompleteness.Transition(v1, facts, p.Cutoff);

            return ResultLine(p.Cik, p.Cutoff, t.V2) + "|" + t.Integrity.Integrity;
        }).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(v2Digest, TotalDebtDefinition.Digest("shar-review-npi-a-rule-3-4-4-research-result@2", reversed));

        Line("Rule344ResearchResultV1Digest (preserved) " + v1Digest);
        Line("Rule344ResearchResultV2Digest            " + v2Digest);

        int Members(Func<Row, bool> predicate) => rows.Where(predicate).Select(x => x.Cik).Distinct().Count();
        void Count(string label, Func<Row, bool> predicate) =>
            Line(FormattableString.Invariant($"  {label,-52} pairs {rows.Count(predicate),5}  members {Members(predicate),3}"));

        // ---- §19 held-evidence feasibility ------------------------------------------------------------
        Section("held-evidence feasibility (§19)");
        Count("SegmentRevenue (activity axis)", x => x.Segments.HasActivityAxisRevenue);
        Count("ExhaustiveRevenueDisaggregation (reconciled)", x => x.Segments.ExhaustiveActivityDisaggregation);
        Count("ActivitySegmentsWithoutReconciliation", x => x.Segments.HasActivityAxisRevenue && !x.Segments.ExhaustiveActivityDisaggregation);
        Count("ActivityClassifiableSegments", x => x.Segments.ActivityClassifiable);
        Count("PotentialExplicitZeroActivityResidual", x => x.Segments.PotentialExplicitZeroActivityResidual);
        Count("OwnershipIncomeDisclosures", x => x.OwnershipDisclosure);
        Count("AssetClassificationAuthority", _ => NpiResidualCompleteness.OwnershipAssetAuthority is not null);

        Section("exhaustive axes (pairs)");
        Emit(Tally(rows.SelectMany(x => x.Segments.ExhaustiveAxes)));

        // ---- §17 numerator closure ----------------------------------------------------------------------
        Section("numerator closure aggregate (pairs)");
        Emit(Tally(rows.Select(x => x.T.Numerator.Aggregate.ToString())));
        Section("interest family (pairs)");
        Emit(Tally(rows.Select(x => x.T.Numerator.Interest.ToString())));

        // ---- §22 denominator integrity ------------------------------------------------------------------
        Section("denominator integrity over D2-ready pairs (§22)");
        Emit(Tally(rows.Where(x => x.T.V1.DenominatorReady).Select(x => x.T.Integrity.Integrity + (x.T.Integrity.ProvenUnderstated ? " (proven understated)" : string.Empty))));
        Section("netted D2-kind lines present (D2-ready pairs)");
        Emit(Tally(rows.Where(x => x.T.Integrity.Integrity == DenominatorIntegrity.NettedOtherIncome).SelectMany(x => x.T.Integrity.Lines)));

        // ---- §23 the 185-Fail re-audit ------------------------------------------------------------------
        var fails = rows.Where(x => x.T.V1.Outcome == Rule344ResearchOutcome.ResearchFail).ToList();

        Section("V1 ResearchFail re-audit (§23): member|pairs|A bound|B D2 integrity|C other-income form|D period|E currency|F understated|V2");

        foreach (var g in fails.GroupBy(x => x.Cik).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var integrities = string.Join(",", g.Select(x => x.T.Integrity.Integrity.ToString()).Distinct().Order(StringComparer.Ordinal));
            var forms = string.Join(",", g.SelectMany(x => x.T.Integrity.Lines).Distinct().Order(StringComparer.Ordinal)) is { Length: > 0 } fm ? fm : "gross only";
            var understated = g.Count(x => x.T.Integrity.ProvenUnderstated);
            var surviving = g.Count(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchFail);

            Line(FormattableString.Invariant(
                $"  {g.Key}|{g.Count()}|valid ({string.Join(",", g.Select(x => x.T.V1.InterestConcept).Distinct())})|{integrities}|{forms}|annual, aligned|aligned|proven {understated}, possible {g.Count() - surviving - understated}|Fail {surviving}, Refused {g.Count() - surviving}"));
        }

        var provenFails = fails.Where(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchFail).ToList();

        Section("lower-bound Fail after denominator integrity (§24-§25)");
        Line(FormattableString.Invariant($"  CurrentResearchFails                              {fails.Count}"));
        Line(FormattableString.Invariant($"  ProvenLowerBoundFailsAfterDenominatorIntegrity    {provenFails.Count} (members {provenFails.Select(x => x.Cik).Distinct().Count()})"));
        Line(FormattableString.Invariant($"  FailsConvertedToRefused                           {fails.Count - provenFails.Count}"));
        Line(FormattableString.Invariant($"    of which proven understated                     {fails.Count(x => x.T.Integrity.ProvenUnderstated)}"));

        foreach (var g in provenFails.GroupBy(x => x.Cik).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var ext = g.Sum(x => extensionFacts.TryGetValue(x.Cik, out var e)
                ? e.Where(v => v.Published <= x.Cutoff && v.End == x.T.V1.Period).Select(v => v.Concept).Distinct().Count() : 0);
            var names = string.Join(",", g.SelectMany(x => extensionFacts.TryGetValue(x.Cik, out var e)
                ? e.Where(v => v.Published <= x.Cutoff && v.End == x.T.V1.Period).Select(v => v.Concept) : []).Distinct().Order(StringComparer.Ordinal));

            Line(FormattableString.Invariant(
                $"  surviving {g.Key} {g.Count(),3} pairs  ratio {g.Min(x => x.T.V2.LowerBoundRatio)}-{g.Max(x => x.T.V2.LowerBoundRatio)}  issuer-extension income-like facts in period (reported, not classified): {ext} [{names}]"));
        }

        Section("transitions V1 -> V2 (§33)");
        Emit(Tally(rows.Select(x => x.T.Kind)));
        Section("V2 outcome and refusal (pairs)");
        Emit(Tally(rows.Select(x => x.T.V2.Outcome + (x.T.V2.Outcome == Rule344ResearchOutcome.ResearchRefused ? ": " + x.T.V2.Refusal : string.Empty))));

        // ---- §30 scenario coverage per residual profile ------------------------------------------------
        Section("scenario coverage per residual profile (§30; operational consequence only)");

        foreach (var profile in review.GetProperty("ScenarioProfiles").EnumerateArray())
        {
            Assert.Empty(NpiResidualAuthorityReview.SelectionProblems(review, profile.GetProperty("Selections")));

            // Neither profile has an ownership authority, and no member-to-category table exists, so no
            // family beyond interest can be established under either; the counts show that consequence.
            Line(FormattableString.Invariant(
                $"  {profile.GetProperty("Id").GetString(),-22} NumeratorComplete {rows.Count(x => x.T.Numerator.Aggregate == NpiNumeratorAggregate.Complete)}  LowerBoundOnly {rows.Count(x => x.T.Numerator.Aggregate == NpiNumeratorAggregate.LowerBoundOnly)}  DenominatorComplete {rows.Count(x => x.T.Integrity.Integrity == DenominatorIntegrity.CompleteUnderD2)}  TechnicallyComputable {rows.Count(x => x.T.V2.Computable)}  ProvenFail {rows.Count(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchFail)}  Refused {rows.Count(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchRefused)}"));
        }

        // ---- §35 bias -------------------------------------------------------------------------------------
        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Bias("identity cohort", rows, x => activeBound.Contains(x.Cik) ? "active-bound" : "not-active-bound");
        Bias("filer origin", rows, x => x.Family.Contains("20-F", StringComparison.Ordinal) ? "foreign (20-F)" : "domestic");
        Bias("held filing family", rows, x => x.Family);
        Bias("income disclosures in period", rows, x => x.IncomeDisclosures switch { 0 => "0", <= 2 => "1-2", <= 4 => "3-4", _ => "5+" });
        Bias("segment disclosure", rows, x => x.Segments.ExhaustiveActivityDisaggregation ? "exhaustive" : x.Segments.HasActivityAxisRevenue ? "partial" : "none");
        Bias("ownership disclosure", rows, x => x.OwnershipDisclosure ? "present" : "absent");
        Line("");
        Line("ranking quintile: not applicable (no point-in-time ranking is held; no return data read)");

        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllLines(Path.Combine(outDir, "npi-a-rule344-v2.txt"), v2Lines);
        }
    }

    private static IEnumerable<(DateTime Published, DateOnly End, string Concept)> ExtensionIncomeFacts(string text, DateTime accepted, HashSet<string> keys)
    {
        var annualUndimensioned = new Dictionary<string, DateOnly>(StringComparer.Ordinal);

        foreach (Match m in ContextBlock().Matches(text))
        {
            var body = m.Groups["body"].Value;

            if (!AnyMember().IsMatch(body) && StartDate().Match(body) is { Success: true } s && EndDate().Match(body) is { Success: true } e
                && DateOnly.TryParseExact(s.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                && DateOnly.TryParseExact(e.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
                && to.DayNumber - from.DayNumber is >= 350 and <= 380)
            {
                annualUndimensioned[m.Groups["id"].Value] = to;
            }
        }

        foreach (Match m in NamedFact().Matches(text))
        {
            if (keys.Contains(m.Groups["name"].Value) && annualUndimensioned.TryGetValue(m.Groups["ctx"].Value, out var end))
            {
                yield return (accepted, end, m.Groups["name"].Value);
            }
        }
    }

    private static string ResultLine(string cik, DateTime cutoff, Rule344ResearchResult r) => FormattableString.Invariant(
        $"{cik}|{cutoff:yyyy-MM-dd}|{r.Outcome}|{r.Refusal}|{r.Period:yyyy-MM-dd}|{r.Denominator}|{r.InterestLowerBound}|{r.InterestConcept}|{r.LowerBoundRatio}");

    private static void Add<T>(Dictionary<string, List<T>> map, string key, IEnumerable<T> items)
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = new List<T>();
        }

        list.AddRange(items);
    }

    private static SortedDictionary<string, int> Tally(IEnumerable<string> keys)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
        }

        return counts;
    }

    private void Bias(string title, List<Row> rows, Func<Row, string> key)
    {
        Section("bias: " + title + " (pairs: bound ready / D2 complete / segment exhaustive / ownership disclosed / V2 proven Fail)");

        foreach (var g in rows.GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var n = g.Count();

            Line(FormattableString.Invariant(
                $"  {g.Key,-20} pairs {n,5}  bound {100m * g.Count(x => x.T.V1.NumeratorLowerBoundReady) / n,4:0}%  D2complete {100m * g.Count(x => x.T.Integrity.Integrity == DenominatorIntegrity.CompleteUnderD2) / n,4:0}%  segExhaustive {100m * g.Count(x => x.Segments.ExhaustiveActivityDisaggregation) / n,4:0}%  ownership {100m * g.Count(x => x.OwnershipDisclosure) / n,4:0}%  provenFail {g.Count(x => x.T.V2.Outcome == Rule344ResearchOutcome.ResearchFail),4}  members {g.Select(x => x.Cik).Distinct().Count(),3}"));
        }
    }

    private void Emit(SortedDictionary<string, int> counts)
    {
        foreach (var (k, n) in counts)
        {
            Line(FormattableString.Invariant($"  {k,-64} {n,6}"));
        }
    }

    private void Section(string title)
    {
        _output.WriteLine("");
        _output.WriteLine(title + ":");
    }

    private void Line(string text) => _output.WriteLine(text);
}
