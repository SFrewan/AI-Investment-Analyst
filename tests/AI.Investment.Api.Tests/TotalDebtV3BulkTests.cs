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
/// Replays V1 and V2 exactly, evaluates the V3 evidence policy over every sealed pair, and accounts
/// for every pair whose result moved.
/// </summary>
/// <remarks>
/// Gated, because it reads the durable store. The rules are covered by ungated tests; this is the
/// bulk pass that produces the stage's numbers. Nothing is acquired and the denominator is consumed
/// from the sealed receipt exactly as written.
/// </remarks>
public sealed class TotalDebtV3BulkTests
{
    internal const string GateVariable = "AIINV_DEBT_V3_BUILD";

    internal const string OutputVariable = "AIINV_DEBT_V3_OUT";

    private const DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;

    private readonly ITestOutputHelper _output;

    public TotalDebtV3BulkTests(ITestOutputHelper output) => _output = output;

    private sealed record Doc(string Cik, string Accession, string Form, DateTime Accepted, string Digest);

    private sealed record Row(
        string Cik, string Cutoff, decimal MarketCap, string Outcome, decimal? Ratio, decimal? Amount,
        DateOnly? AsOf, string? Currency, string Source, string Detail, DateTime? PublishedAtUtc, string? Accession)
    {
        public bool Computable => Outcome is "Pass" or "Fail";

        public string Family => Computable ? Outcome : "Refused";

        public int? Age(DateTime cutoff) => AsOf is { } a ? DateOnly.FromDateTime(cutoff).DayNumber - a.DayNumber : null;
    }

    [SkippableFact]
    public void Total_debt_v3_evidence_policy_is_evaluated_over_every_sealed_pair()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The total-debt V3 evaluation is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(TotalDebtBulkTests.ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(TotalDebtBulkTests.StoreVariable)!;
        var outDir = Environment.GetEnvironmentVariable(OutputVariable);

        Assert.False(string.IsNullOrWhiteSpace(scratch));
        Assert.False(string.IsNullOrWhiteSpace(store));

        // ---- definitions, pinned ------------------------------------------------------------------
        Assert.Equal(TotalDebtDefinition.V1SealedDigest, TotalDebtDefinition.V1Digest);
        Assert.Equal(TotalDebtEvidencePolicy.V2SealedDigest, TotalDebtDefinition.V2Digest);

        Line("TotalDebtV1DefinitionDigest " + TotalDebtDefinition.V1Digest);
        Line("TotalDebtV2DefinitionDigest " + TotalDebtDefinition.V2Digest);
        Line("TotalDebtEvidencePolicyV3Digest " + TotalDebtEvidencePolicy.V3Digest);

        var rule = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shariah-methodology-aaoifi-ss21.json")))
            .RootElement.GetProperty("FinancialScreenRules").EnumerateArray()
            .Single(r => r.GetProperty("Clause").GetString() == "3/4/2");

        var threshold = rule.GetProperty("Threshold").GetDecimal();
        var scale = rule.GetProperty("ResultScale").GetInt32();

        Assert.Equal(0.30m, threshold);
        Assert.Equal("AtOrBelow", rule.GetProperty("Comparison").GetString());

        var sealedPath = Path.Combine(scratch, "marketcap.sealed.txt");

        Line("InputDigest marketcap.sealed.txt " + FileDigest(sealedPath));

        var pairs = File.ReadAllLines(sealedPath).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')).ToList();
        var members = pairs.Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(2076, pairs.Count);
        Assert.Equal(54, members.Count);

        // ---- V1 and V2, recomputed and held to their sealed digests ------------------------------
        var normalized = new Dictionary<string, List<KnowableDebtPoint>>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(Path.Combine(scratch, "debt.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')).Where(p => p.Length >= 4))
        {
            if (members.Contains(parts[0])
                && DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, Utc, out var asOf)
                && DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, Utc, out var published)
                && decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
            {
                Add(normalized, parts[0], new KnowableDebtPoint(DateOnly.FromDateTime(asOf), published, value, "USD", "Normalized", "companyfacts"));
            }
        }

        var docs = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && members.Contains(p[0]))
            .Select(p => new Doc(p[0], p[1], p[2],
                DateTime.Parse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(), p[4]))
            .ToList();

        Assert.Equal(276, docs.Count);

        var v1Series = Clone(normalized);
        var v2Series = Clone(normalized);
        var facts = new Dictionary<string, List<CanonicalDebtFact>>(StringComparer.Ordinal);
        var rejects = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var formOf = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var doc in docs)
        {
            var text = File.ReadAllText(Path.Combine(store, doc.Digest[..2], doc.Digest.Substring(2, 2), doc.Digest + ".raw"));
            var v2 = TotalDebtExtractorV2.Read(text);

            formOf[doc.Accession] = doc.Form;

            if (v2.V1.Outcome == TotalDebtOutcome.ConsolidatedPresent)
            {
                var c = v2.V1.Consolidated!;

                Add(v1Series, doc.Cik, new KnowableDebtPoint(c.AsOfDate, doc.Accepted, c.Amount, c.Currency, "Raw", doc.Accession));
            }

            if (v2.Provenance != TotalDebtProvenance.None)
            {
                Add(v2Series, doc.Cik, new KnowableDebtPoint(v2.Value!.AsOfDate, doc.Accepted, v2.Value.Amount, v2.Value.Currency,
                    v2.Provenance == TotalDebtProvenance.CalculatedTotalDebtFromComponents ? "RawCalculated" : "Raw", doc.Accession));
            }

            var (read, rej) = CanonicalDebtEvidenceReader.ReadFiling(text, doc.Accession, doc.Accepted);

            AddAll(facts, doc.Cik, read);
            Bump(rejects, "filing.dimensioned", rej.Dimensioned);
            Bump(rejects, "filing.notUsGaap", rej.NotUsGaap);
            Bump(rejects, "filing.noInstant", rej.NoInstant);
            Bump(rejects, "filing.notCurrency", rej.NotCurrency);
            Bump(rejects, "filing.unusable", rej.Unusable);
            Bump(rejects, "filing.negative", rej.Negative);
            Bump(rejects, "filing.admitted", read.Count);
        }

        var v1 = EvaluateKnowable(pairs, v1Series, threshold, scale);
        var v2Rows = EvaluateKnowable(pairs, v2Series, threshold, scale);

        var v1Digest = Digest("shar-data-1c-total-debt-result@1", v1.Select(V1Line).ToList());
        var v2Digest = Digest("shar-data-1c-r-total-debt-result@2", v2Rows.Select(V2Line).ToList());

        Line("TotalDebtV1ResultDigest " + v1Digest);
        Line("TotalDebtV2ResultDigest " + v2Digest);

        Assert.Equal(TotalDebtV2BulkTests.V1SealedResultDigest, v1Digest);
        Assert.Equal(TotalDebtEvidencePolicy.V2SealedResultDigest, v2Digest);

        // ---- the companyfacts family, read from the store ----------------------------------------
        var payloads = 0;

        foreach (var file in Directory.EnumerateFiles(store, "*.raw", SearchOption.AllDirectories))
        {
            var head = new byte[40];

            using (var stream = File.OpenRead(file))
            {
                if (stream.Read(head, 0, head.Length) < head.Length)
                {
                    continue;
                }
            }

            var start = Encoding.ASCII.GetString(head);

            if (!start.StartsWith("{\"cik\":", StringComparison.Ordinal))
            {
                continue;
            }

            var cik = new string(start[7..].TakeWhile(char.IsAsciiDigit).ToArray()).PadLeft(10, '0');

            if (!members.Contains(cik))
            {
                continue;
            }

            var json = File.ReadAllText(file);

            payloads++;

            var read = CanonicalDebtEvidenceReader.ReadCompanyFacts(json);

            AddAll(facts, cik, read);
            Bump(rejects, "companyfacts.admitted", read.Count);

            using var parsed = JsonDocument.Parse(json);

            foreach (var concept in new[] { "DebtLongtermAndShorttermCombinedAmount", "LongTermDebt", "LongTermDebtCurrent", "LongTermDebtNoncurrent" })
            {
                if (parsed.RootElement.GetProperty("facts").TryGetProperty("us-gaap", out var g) && g.TryGetProperty(concept, out var e))
                {
                    foreach (var unit in e.GetProperty("units").EnumerateObject())
                    {
                        foreach (var f in unit.Value.EnumerateArray())
                        {
                            if (f.TryGetProperty("accn", out var a) && f.TryGetProperty("form", out var fm))
                            {
                                formOf.TryAdd(a.GetString()!, fm.GetString()!);
                            }
                        }
                    }
                }
            }
        }

        Assert.Equal(54, payloads);

        Section("V3 evidence universe");

        foreach (var (name, count) in rejects)
        {
            Line(FormattableString.Invariant($"  {name,-28} {count,6}"));
        }

        // ---- V3 over every pair --------------------------------------------------------------------
        var selections = new List<DebtEvidenceSelection>(pairs.Count);
        var v3 = EvaluatePolicy(pairs, facts, threshold, scale, selections);
        var v3Lines = v3.Select(V3Line).ToList();
        var v3Digest = Digest("shar-data-1c-g-total-debt-result@3", v3Lines);

        Line("");
        Line("TotalDebtV3ResultDigest " + v3Digest);

        // Order invariance: every member's facts reversed gives the same receipt.
        var reversed = facts.ToDictionary(kv => kv.Key, kv => Enumerable.Reverse(kv.Value).ToList(), StringComparer.Ordinal);

        Assert.Equal(v3Digest, Digest("shar-data-1c-g-total-debt-result@3",
            EvaluatePolicy(pairs, reversed, threshold, scale, new List<DebtEvidenceSelection>()).Select(V3Line).ToList()));

        // Point-in-time: nothing selected was published after its cutoff, and nothing selected is zero.
        foreach (var r in v3.Where(r => r.Amount is not null))
        {
            Assert.True(r.PublishedAtUtc <= DateTime.Parse(r.Cutoff, CultureInfo.InvariantCulture, Utc));
            Assert.True(r.Amount > 0m);
        }

        Summary("V1", v1, pairs);
        Summary("V2", v2Rows, pairs);
        Summary("V3", v3, pairs);

        Section("V3 status (pairs)");

        foreach (var g in v3.GroupBy(r => r.Outcome + " / " + r.Source).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Line(FormattableString.Invariant($"  {g.Key,-56} {g.Count(),5}"));
        }

        // ---- the prior contradiction set, reproduced from V2's own selections -----------------------
        Section("V2 direct selections judged by V3 at V2's own filing and date");

        var byDate = facts.ToDictionary(kv => kv.Key,
            kv => kv.Value.GroupBy(f => (f.Accession, f.Instant)).ToDictionary(g => g.Key, g => g.ToList()), StringComparer.Ordinal);
        var contradicted = new List<(Row V2, DebtEvidenceState State)>();

        foreach (var r in v2Rows.Where(r => r.Amount is not null && r.Detail == nameof(TotalDebtProvenance.DirectReportedTotalDebt)))
        {
            var day = DateOnly.FromDateTime(r.PublishedAtUtc!.Value);
            var accessions = facts[r.Cik]
                .Where(f => f.Instant == r.AsOf && f.Amount == r.Amount
                    && f.Concept is CanonicalDebtConcept.CombinedLongAndShortTerm or CanonicalDebtConcept.LongTerm
                    && (r.Source == "Raw" ? f.Accession == r.Accession : DateOnly.FromDateTime(f.PublishedAtUtc) == day))
                .Select(f => f.Accession).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();

            Assert.NotEmpty(accessions);

            foreach (var accession in accessions)
            {
                var state = DebtEvidencePolicyV3.Classify(byDate[r.Cik][(accession, r.AsOf!.Value)]).Single();

                if (state.Class is DebtStateClass.CanonicalDebtConflict or DebtStateClass.PrecisionUnresolved)
                {
                    contradicted.Add((r, state));
                }
            }
        }

        var contradictedPairs = contradicted.Select(c => c.V2.Cik + "|" + c.V2.Cutoff).Distinct().ToList();

        Line(FormattableString.Invariant(
            $"  V2 pairs whose selected direct figure is contradicted in its own filing: {contradictedPairs.Count} pairs, {contradicted.Select(c => c.V2.Cik).Distinct().Count()} members"));

        foreach (var cls in new[] { DebtStateClass.CanonicalDebtConflict, DebtStateClass.PrecisionUnresolved })
        {
            var set = contradicted.Where(c => c.State.Class == cls).Select(c => c.V2.Cik + "|" + c.V2.Cutoff).Distinct().ToList();

            Line(FormattableString.Invariant($"    {cls,-24} {set.Count} pairs"));
        }

        Line(FormattableString.Invariant(
            $"    of which V2 Pass {contradicted.Where(c => c.V2.Outcome == "Pass").Select(c => c.V2.Cik + "|" + c.V2.Cutoff).Distinct().Count()}"));

        foreach (var g in contradicted.GroupBy(c => (c.V2.Cik, c.State.Accession, c.State.Instant, c.State.Class, c.State.Reason)))
        {
            var sample = facts[g.Key.Cik].Where(f => f.Accession == g.Key.Accession && f.Instant == g.Key.Instant)
                .OrderBy(f => f.Concept).ThenBy(f => f.Source, StringComparer.Ordinal).ToList();

            Line(FormattableString.Invariant(
                $"  {g.Key.Cik} {g.Key.Instant:yyyy-MM-dd} {g.Key.Accession} {g.Key.Class} pairs {g.Count()} ({string.Join(",", g.Select(c => c.V2.Cutoff))})"));
            Line("      " + g.Key.Reason);

            foreach (var f in sample)
            {
                Line(FormattableString.Invariant(
                    $"      {f.Concept,-26} {f.Amount,16} {f.Currency} decimals {(f.Decimals is null ? "none" : f.Decimals == int.MaxValue ? "INF" : f.Decimals.Value.ToString(CultureInfo.InvariantCulture))} {f.Source} published {f.PublishedAtUtc:yyyy-MM-ddTHH:mm:ssZ}"));
            }

            var v3At = g.Select(c => v3.Single(x => x.Cik == c.V2.Cik && x.Cutoff == c.V2.Cutoff)).ToList();

            Line("      V2 -> V3: " + string.Join(", ", g.Zip(v3At, (c, x) => c.V2.Cutoff + " " + c.V2.Outcome + "->" + x.Outcome + "/" + x.Source)));
        }

        // ---- transitions, every one explained -------------------------------------------------------
        var matrix = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var why = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var moved = new List<string>();

        foreach (var from in new[] { "Pass", "Fail", "Refused" })
        {
            foreach (var to in new[] { "Pass", "Fail", "Refused" })
            {
                matrix[from + " -> " + to] = 0;
            }
        }

        for (var i = 0; i < pairs.Count; i++)
        {
            var a = v2Rows[i];
            var b = v3[i];
            var sel = selections[i];

            Assert.Equal(a.MarketCap, b.MarketCap);

            matrix[a.Family + " -> " + b.Family]++;

            if (!a.Computable || !b.Computable)
            {
                Bump(reasons, (a.Computable ? "Computable" : a.Outcome) + " -> " + (b.Computable ? "Computable" : b.Source), 1);
            }

            if (a.Family == b.Family && a.Amount == b.Amount && a.AsOf == b.AsOf)
            {
                continue;
            }

            string reason;
            var family = b.Accession is null ? "-" : formOf.ContainsKey(b.Accession) && docs.Any(d => d.Accession == b.Accession) ? "held-filing" : "companyfacts";

            if (b.Source is nameof(DebtEvidenceStatus.CanonicalDebtConflict) or nameof(DebtEvidenceStatus.PrecisionUnresolved))
            {
                reason = "G1 " + b.Source;
            }
            else if (b.Source == nameof(DebtEvidenceStatus.SupersededByNewerIncompleteDebtEvidence))
            {
                reason = "G4 " + (sel.Reason.Contains("zero", StringComparison.Ordinal) ? "newer zero-total statement" : "newer incomplete components");
            }
            else if (!b.Computable && a.Amount == 0m)
            {
                reason = "sealed zero rule applied to the normalized path (" + b.Source + ")";
            }
            else if (b.Computable && a.Amount == 0m)
            {
                reason = "sealed zero rule applied to the normalized path; " + (b.AsOf > a.AsOf ? "newer" : "older") + " complete total selected";
            }
            else if (b.Computable && a.Amount is null)
            {
                reason = "G5 first complete evidence (" + family + ", " + b.Detail + ")";
            }
            else if (b.Computable && b.AsOf > a.AsOf)
            {
                reason = "G5 newer complete evidence (" + family + ", " + b.Detail + ")";
            }
            else
            {
                reason = "UNEXPLAINED";
            }

            Bump(why, a.Family + " -> " + b.Family + " : " + reason, 1);
            moved.Add(FormattableString.Invariant(
                $"{a.Cik}|{a.Cutoff}|{a.Outcome}->{b.Outcome}|v2 {a.Amount} @{a.AsOf:yyyy-MM-dd} {a.Source}|v3 {b.Amount} @{b.AsOf:yyyy-MM-dd} {b.Source} {b.Accession}|{reason}"));
        }

        Assert.Equal(2076, matrix.Values.Sum());
        Assert.DoesNotContain(why.Keys, k => k.EndsWith("UNEXPLAINED", StringComparison.Ordinal));

        // No contradicted pair may turn into a result at the contradicted date: the larger figure is never chosen.
        foreach (var (row, state) in contradicted)
        {
            var after = v3.Single(x => x.Cik == row.Cik && x.Cutoff == row.Cutoff);

            Assert.False(after.Computable && after.AsOf == state.Instant, row.Cik + " " + row.Cutoff);
        }

        Section("V2 -> V3 transition matrix (pairs)");

        foreach (var (k, n) in matrix)
        {
            Line(FormattableString.Invariant($"  {k,-20} {n,5}"));
        }

        Section("every moved pair, by reason");

        foreach (var (k, n) in why)
        {
            Line(FormattableString.Invariant($"  {k,-100} {n,5}"));
        }

        Line(FormattableString.Invariant($"  moved pairs total {moved.Count}"));

        Section("refusal reason transitions V2 -> V3 (pairs not computable on either side)");

        foreach (var (k, n) in reasons)
        {
            Line(FormattableString.Invariant($"  {k,-80} {n,5}"));
        }

        // ---- supersession impact -------------------------------------------------------------------
        Section("G4 supersession impact");

        var superseded = Enumerable.Range(0, pairs.Count)
            .Where(i => v3[i].Source == nameof(DebtEvidenceStatus.SupersededByNewerIncompleteDebtEvidence)).ToList();

        Line(FormattableString.Invariant(
            $"  pairs {superseded.Count}, members {superseded.Select(i => v3[i].Cik).Distinct().Count()}; V2 was Pass {superseded.Count(i => v2Rows[i].Outcome == "Pass")}, Fail {superseded.Count(i => v2Rows[i].Outcome == "Fail")}, refused {superseded.Count(i => !v2Rows[i].Computable)}"));

        var removedAges = superseded.Where(i => v2Rows[i].Computable)
            .Select(i => v2Rows[i].Age(DateTime.Parse(pairs[i][1], CultureInfo.InvariantCulture, Utc))!.Value).OrderBy(a => a).ToList();

        if (removedAges.Count > 0)
        {
            Line(FormattableString.Invariant(
                $"  V2 debt age removed (days): min {removedAges[0]}, median {removedAges[removedAges.Count / 2]}, max {removedAges[^1]}; >2y {removedAges.Count(a => a > 730)}, >5y {removedAges.Count(a => a > 1825)}"));
        }

        foreach (var g in superseded.GroupBy(i => v3[i].Cik).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var first = g.Min(i => pairs[i][1]);
            var sel = selections[g.First(i => pairs[i][1] == first)];

            Line(FormattableString.Invariant(
                $"  {g.Key} pairs {g.Count()} (V2 Pass {g.Count(i => v2Rows[i].Outcome == "Pass")} Fail {g.Count(i => v2Rows[i].Outcome == "Fail")}) first {first}: newer {sel.LatestInstant:yyyy-MM-dd} in {string.Join(",", sel.LatestStates.Select(s => s.Accession + " published " + s.PublishedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " [" + s.Reason + "]"))}"));
        }

        // ---- conflict intervals ----------------------------------------------------------------------
        Section("conflict intervals (CanonicalDebtConflict / PrecisionUnresolved)");

        foreach (var g in Enumerable.Range(0, pairs.Count).GroupBy(i => pairs[i][0]).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var ordered = g.OrderBy(i => pairs[i][1], StringComparer.Ordinal).ToList();

            for (var k = 0; k < ordered.Count; k++)
            {
                var status = selections[ordered[k]].Status;

                if (status is not (DebtEvidenceStatus.CanonicalDebtConflict or DebtEvidenceStatus.PrecisionUnresolved))
                {
                    continue;
                }

                var startState = selections[ordered[k]];
                var end = k;

                while (end + 1 < ordered.Count && selections[ordered[end + 1]].Status == status
                    && selections[ordered[end + 1]].LatestInstant == startState.LatestInstant)
                {
                    end++;
                }

                var next = end + 1 < ordered.Count ? selections[ordered[end + 1]] : null;

                Line(FormattableString.Invariant(
                    $"  {g.Key} {status} {startState.LatestInstant:yyyy-MM-dd}: starts {startState.LatestStates.Min(s => s.PublishedAtUtc):yyyy-MM-dd}, cutoffs {pairs[ordered[k]][1]}..{pairs[ordered[end]][1]} ({end - k + 1}), ends {(next is null ? "open" : next.LatestStates.Min(s => s.PublishedAtUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " -> " + next.Status + " @" + next.LatestInstant?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}"));

                k = end;
            }
        }

        // ---- per-cutoff coverage and bias -----------------------------------------------------------
        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Section("per-cutoff: cutoff, pairs, computable V1/V2/V3, pass V1/V2/V3");

        foreach (var g in Enumerable.Range(0, pairs.Count).GroupBy(i => pairs[i][1]).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Line(FormattableString.Invariant(
                $"  {g.Key}|{g.Count()}|{g.Count(i => v1[i].Computable)}|{g.Count(i => v2Rows[i].Computable)}|{g.Count(i => v3[i].Computable)}|{g.Count(i => v1[i].Outcome == "Pass")}|{g.Count(i => v2Rows[i].Outcome == "Pass")}|{g.Count(i => v3[i].Outcome == "Pass")}"));
        }

        Bias("cutoff year", pairs, v2Rows, v3, i => pairs[i][1][..4]);
        Bias("identity source", pairs, v2Rows, v3, i => activeBound.Contains(pairs[i][0]) ? "active-bound" : "delisted-recovered");
        Bias("V2 debt concept family", pairs, v2Rows, v3, i => v2Rows[i].Amount is null ? "none" : v2Rows[i].Detail);
        Bias("V3 selected evidence form", pairs, v2Rows, v3,
            i => v3[i].Accession is { } a ? (formOf.TryGetValue(a, out var f) ? f : "unknown") : "refused:" + v3[i].Source);

        Section("member-level readiness by identity source (V2 -> V3)");

        foreach (var cohort in new[] { true, false })
        {
            var inCohort = members.Where(m => activeBound.Contains(m) == cohort).ToList();

            Line(FormattableString.Invariant(
                $"  {(cohort ? "active-bound" : "delisted-recovered"),-20} members {inCohort.Count} v2 {inCohort.Count(m => v2Rows.Any(r => r.Cik == m && r.Computable))} v3 {inCohort.Count(m => v3.Any(r => r.Cik == m && r.Computable))}"));
        }

        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllLines(Path.Combine(outDir, "debt-v3-receipt.txt"), v3Lines);
            File.WriteAllLines(Path.Combine(outDir, "debt-v3-moved.txt"), moved);
        }
    }

    private static List<Row> EvaluatePolicy(
        List<string[]> pairs, Dictionary<string, List<CanonicalDebtFact>> facts, decimal threshold, int scale,
        List<DebtEvidenceSelection> selections)
    {
        var rows = new List<Row>(pairs.Count);

        foreach (var pair in pairs)
        {
            var cutoff = DateTime.Parse(pair[1], CultureInfo.InvariantCulture, Utc);
            var marketCap = decimal.Parse(pair[2], CultureInfo.InvariantCulture);
            var selection = DebtEvidencePolicyV3.Select(
                facts.TryGetValue(pair[0], out var f) ? f : new List<CanonicalDebtFact>(), cutoff);

            selections.Add(selection);

            if (!selection.IsSelected)
            {
                rows.Add(new Row(pair[0], pair[1], marketCap, "Refused", null, null, null, null, selection.Status.ToString(), "-", null, null));

                continue;
            }

            var s = selection.State!;
            var evaluated = RuleThreeFourTwoResult.Evaluate(
                KnownShareCountMarketCapitalisation.FromSealedAmount(marketCap, "USD"), s.Amount!.Value, s.Currency!, threshold, scale);

            rows.Add(new Row(pair[0], pair[1], marketCap, evaluated.Outcome.ToString(), evaluated.Ratio, s.Amount, s.Instant, s.Currency,
                selection.Status.ToString(), s.Class == DebtStateClass.CompleteCalculated ? "Calculated" : "Direct" + (s.Corroborated ? "+corroborated" : string.Empty),
                s.PublishedAtUtc, s.Accession));
        }

        return rows;
    }

    private static List<Row> EvaluateKnowable(
        List<string[]> pairs, Dictionary<string, List<KnowableDebtPoint>> series, decimal threshold, int scale)
    {
        var rows = new List<Row>(pairs.Count);

        foreach (var pair in pairs)
        {
            var cutoff = DateTime.Parse(pair[1], CultureInfo.InvariantCulture, Utc);
            var marketCap = decimal.Parse(pair[2], CultureInfo.InvariantCulture);
            var selection = LatestKnowableDebt.Select(series.TryGetValue(pair[0], out var h) ? h : Array.Empty<KnowableDebtPoint>(), cutoff);

            if (selection.Status == DebtSelectionStatus.ConflictingFacts)
            {
                rows.Add(new Row(pair[0], pair[1], marketCap, "DebtConflict", null, null, null, null, "-", "None", null, null));

                continue;
            }

            if (selection.Point is not { } p)
            {
                rows.Add(new Row(pair[0], pair[1], marketCap, "DebtMissing", null, null, null, null, "-", "None", null, null));

                continue;
            }

            var evaluated = RuleThreeFourTwoResult.Evaluate(
                KnownShareCountMarketCapitalisation.FromSealedAmount(marketCap, "USD"), p.Amount, p.Currency, threshold, scale);

            rows.Add(new Row(pair[0], pair[1], marketCap, evaluated.Outcome.ToString(), evaluated.Ratio, p.Amount, p.AsOf, p.Currency,
                p.Source, p.Source == "RawCalculated" ? nameof(TotalDebtProvenance.CalculatedTotalDebtFromComponents) : nameof(TotalDebtProvenance.DirectReportedTotalDebt),
                p.PublishedAtUtc, p.Accession));
        }

        return rows;
    }

    private static string V1Line(Row r) => FormattableString.Invariant(
        $"{r.Cik}|{r.Cutoff}|{r.MarketCap}|{r.Outcome}|{r.Ratio}|{r.Amount}|{r.AsOf?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-"}|{r.Currency}|{(r.Source == "-" ? null : r.Source)}");

    private static string V2Line(Row r) => V1Line(r) + "|" + r.Detail;

    private static string V3Line(Row r) => FormattableString.Invariant(
        $"{r.Cik}|{r.Cutoff}|{r.MarketCap}|{r.Outcome}|{r.Ratio}|{r.Amount}|{r.AsOf?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-"}|{r.Currency}|{r.Source}|{r.Detail}|{r.Accession}");

    private void Summary(string name, List<Row> rows, List<string[]> pairs)
    {
        var ages = new List<int>();
        var byMember = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].Computable)
            {
                continue;
            }

            var age = rows[i].Age(DateTime.Parse(pairs[i][1], CultureInfo.InvariantCulture, Utc))!.Value;

            ages.Add(age);

            if (!byMember.TryGetValue(rows[i].Cik, out var list))
            {
                byMember[rows[i].Cik] = list = new List<int>();
            }

            list.Add(age);
        }

        Section(name + " summary");
        Line(FormattableString.Invariant(
            $"  computable {rows.Count(r => r.Computable)}, pass {rows.Count(r => r.Outcome == "Pass")}, fail {rows.Count(r => r.Outcome == "Fail")}, refused {rows.Count(r => !r.Computable)}"));
        Line(FormattableString.Invariant(
            $"  members computable {byMember.Count}, pass {rows.Where(r => r.Outcome == "Pass").Select(r => r.Cik).Distinct().Count()}, fail {rows.Where(r => r.Outcome == "Fail").Select(r => r.Cik).Distinct().Count()}"));
        Line(FormattableString.Invariant(
            $"  debt age >2y {ages.Count(a => a > 730)}, >5y {ages.Count(a => a > 1825)}; members entirely >2y {byMember.Count(kv => kv.Value.All(a => a > 730))}, median >2y {byMember.Count(kv => kv.Value.OrderBy(a => a).ElementAt(kv.Value.Count / 2) > 730)}"));
        Line(FormattableString.Invariant($"  pairs selecting a zero total {rows.Count(r => r.Amount == 0m)}"));
    }

    private void Bias(string title, List<string[]> pairs, List<Row> v2, List<Row> v3, Func<int, string> key)
    {
        Section("bias: " + title + " (pairs; computable V2 -> V3)");

        foreach (var g in Enumerable.Range(0, pairs.Count).GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var n = g.Count();
            var a = g.Count(i => v2[i].Computable);
            var b = g.Count(i => v3[i].Computable);

            Line(FormattableString.Invariant($"  {g.Key,-44} pairs {n,5}  v2 {a,5} ({100m * a / n:0}%)  v3 {b,5} ({100m * b / n:0}%)"));
        }
    }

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

    private static void AddAll(Dictionary<string, List<CanonicalDebtFact>> facts, string cik, IEnumerable<CanonicalDebtFact> read)
    {
        if (!facts.TryGetValue(cik, out var list))
        {
            facts[cik] = list = new List<CanonicalDebtFact>();
        }

        list.AddRange(read);
    }

    private static void Bump(SortedDictionary<string, int> counts, string key, int by) =>
        counts[key] = (counts.TryGetValue(key, out var n) ? n : 0) + by;

    private static string FileDigest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string Digest(string schema, List<string> lines) => TotalDebtDefinition.Digest(schema, lines);

    private void Section(string title)
    {
        _output.WriteLine("");
        _output.WriteLine(title + ":");
    }

    private void Line(string text) => _output.WriteLine(text);
}
