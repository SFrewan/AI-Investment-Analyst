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
/// Completes the sealed canonical <c>TotalDebt</c> evidence over the market-capitalisation-ready
/// pairs and recomputes clause 3/4/2 on the result.
/// </summary>
/// <remarks>
/// <para>
/// Gated, because it reads the durable filing store and exported evidence. Every rule it exercises -
/// the dimensional scope, the sealed tag preference, the refusals, the comparison - is covered by
/// ungated tests. This is the bulk pass that produces the stage's numbers.
/// </para>
/// <para>
/// <strong>The denominator is consumed, never rebuilt.</strong> The market capitalisations come from
/// the sealed receipt of SHAR-DATA-1B-R exactly as that stage wrote them, so this stage cannot move
/// the denominator while repairing the numerator. Only pairs that stage recorded are evaluated.
/// </para>
/// <para>
/// <strong>No acquisition of any kind.</strong> Debt is read from filings already held and from
/// evidence already landed.
/// </para>
/// </remarks>
public sealed class TotalDebtBulkTests
{
    internal const string GateVariable = "AIINV_DEBT_BUILD";

    internal const string ScratchVariable = "AIINV_MARKETCAP_INPUTS";

    internal const string StoreVariable = "AIINV_MARKETCAP_STORE";

    internal const string ReceiptVariable = "AIINV_DEBT_RECEIPT";

    private readonly ITestOutputHelper _output;

    public TotalDebtBulkTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public void Total_debt_is_completed_and_rule_three_four_two_recomputed()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The total-debt completion build is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(StoreVariable)!;

        Assert.False(string.IsNullOrWhiteSpace(scratch));
        Assert.False(string.IsNullOrWhiteSpace(store));

        // ---- the sealed rule, read not assumed -------------------------------------------------
        var rule = JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shariah-methodology-aaoifi-ss21.json")))
            .RootElement.GetProperty("FinancialScreenRules").EnumerateArray()
            .Single(r => r.GetProperty("Clause").GetString() == "3/4/2");

        var threshold = rule.GetProperty("Threshold").GetDecimal();
        var scale = rule.GetProperty("ResultScale").GetInt32();

        Assert.Equal(0.30m, threshold);
        Assert.Equal("AtOrBelow", rule.GetProperty("Comparison").GetString());

        // The numerator aggregation is read, not assumed to match the denominator's.
        var numerator = rule.GetProperty("Numerator").EnumerateArray().Single();

        Assert.Equal("TotalDebt", numerator.GetProperty("Concept").GetString());
        Assert.Equal("LatestKnowablePeriod", numerator.GetProperty("Aggregation").GetString());
        Assert.False(numerator.GetProperty("Subtract").GetBoolean());

        var aggregation = numerator.GetProperty("Aggregation").GetString();

        _output.WriteLine(FormattableString.Invariant(
            $"sealed 3/4/2 numerator: TotalDebt, {aggregation}, threshold {threshold}, scale {scale}"));
        _output.WriteLine("sealed canonical tags: " + string.Join(" then ", TotalDebtExtractor.Concepts));

        // ---- the sealed denominator, consumed as written ----------------------------------------
        var sealedPairs = File.ReadAllLines(Path.Combine(scratch, "marketcap.sealed.txt"))
            .Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.Split('|')).ToList();

        Assert.Equal(2076, sealedPairs.Count);

        var sealedMembers = sealedPairs.Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(54, sealedMembers.Count);

        // ---- debt evidence: already-normalized, plus the durable raw corpus ---------------------
        var series = new Dictionary<string, List<KnowableDebtPoint>>(StringComparer.Ordinal);
        var normalizedRows = 0;

        foreach (var parts in File.ReadAllLines(Path.Combine(scratch, "debt.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')).Where(p => p.Length >= 4))
        {
            if (!sealedMembers.Contains(parts[0])
                || !DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, Utc, out var asOf)
                || !DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, Utc, out var published)
                || !decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            Add(series, parts[0], new KnowableDebtPoint(
                DateOnly.FromDateTime(asOf), published, value, "USD", "Normalized", "companyfacts"));

            normalizedRows++;
        }

        var scanned = 0;
        var rawFactsFound = 0;
        var rawOutcomes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var formOfMember = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var parts in JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && sealedMembers.Contains(p[0])))
        {
            var digest = parts[4];
            var raw = Path.Combine(store, digest[..2], digest.Substring(2, 2), digest + ".raw");

            if (!File.Exists(raw))
            {
                continue;
            }

            scanned++;

            var reading = TotalDebtExtractor.Read(File.ReadAllText(raw));

            Bump(rawOutcomes, reading.Outcome.ToString());

            if (reading.Outcome != TotalDebtOutcome.ConsolidatedPresent)
            {
                continue;
            }

            var accepted = DateTime.Parse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            // A filing states a balance it could not have known before it was accepted.
            Assert.True(reading.Consolidated!.AsOfDate.ToDateTime(TimeOnly.MinValue) <= accepted);

            Add(series, parts[0], new KnowableDebtPoint(
                reading.Consolidated.AsOfDate, accepted, reading.Consolidated.Amount,
                reading.Consolidated.Currency, "Raw", parts[1]));

            formOfMember[parts[0]] = parts[2];
            rawFactsFound++;
        }

        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant($"NormalizedDebtRowsInScope {normalizedRows}"));
        _output.WriteLine(FormattableString.Invariant($"DurableFilingsScanned     {scanned}"));
        _output.WriteLine(FormattableString.Invariant($"RawConsolidatedFacts      {rawFactsFound}"));
        _output.WriteLine("");
        _output.WriteLine("raw reading outcomes:");

        foreach (var (name, count) in rawOutcomes)
        {
            _output.WriteLine(FormattableString.Invariant($"  {name,-32} {count,5}"));
        }

        // ---- recompute clause 3/4/2 over the exact sealed pairs ---------------------------------
        var outcomes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var sources = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var computableMembers = new HashSet<string>(StringComparer.Ordinal);
        var passMembers = new HashSet<string>(StringComparer.Ordinal);
        var failMembers = new HashSet<string>(StringComparer.Ordinal);
        var debtReadyMembers = new HashSet<string>(StringComparer.Ordinal);
        var conflictMembers = new HashSet<string>(StringComparer.Ordinal);
        var fxMembers = new HashSet<string>(StringComparer.Ordinal);
        var ages = new List<int>();
        var byCutoff = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var receipt = new List<string>();

        foreach (var pair in sealedPairs)
        {
            var cik = pair[0];
            var cutoff = DateTime.Parse(pair[1], CultureInfo.InvariantCulture, Utc);
            var marketCap = decimal.Parse(pair[2], CultureInfo.InvariantCulture);

            if (!byCutoff.TryGetValue(pair[1], out var row))
            {
                byCutoff[pair[1]] = row = new int[4];
            }

            row[0]++;

            var selection = LatestKnowableDebt.Select(
                series.TryGetValue(cik, out var history) ? history : Array.Empty<KnowableDebtPoint>(),
                cutoff);

            var selected = selection.Point;

            string outcome;
            decimal? ratio = null;

            if (selection.Status == DebtSelectionStatus.ConflictingFacts)
            {
                outcome = "DebtConflict";
                conflictMembers.Add(cik);
            }
            else if (selected is null)
            {
                outcome = nameof(RuleThreeFourTwoOutcome.DebtMissing);
            }
            else
            {
                row[1]++;
                debtReadyMembers.Add(cik);
                Bump(sources, selected.Source);
                ages.Add(DateOnly.FromDateTime(cutoff).DayNumber - selected.AsOf.DayNumber);

                // The denominator is reconstituted from the sealed receipt, never recomputed.
                var evaluated = RuleThreeFourTwoResult.Evaluate(
                    KnownShareCountMarketCapitalisation.FromSealedAmount(marketCap, "USD"),
                    selected.Amount, selected.Currency, threshold, scale);

                outcome = evaluated.Outcome.ToString();
                ratio = evaluated.Ratio;

                if (evaluated.Outcome is RuleThreeFourTwoOutcome.Pass or RuleThreeFourTwoOutcome.Fail)
                {
                    row[2]++;
                    computableMembers.Add(cik);

                    if (evaluated.Outcome == RuleThreeFourTwoOutcome.Pass)
                    {
                        row[3]++;
                        passMembers.Add(cik);
                    }
                    else
                    {
                        failMembers.Add(cik);
                    }
                }

                if (evaluated.Outcome == RuleThreeFourTwoOutcome.FxRequired)
                {
                    fxMembers.Add(cik);
                }
            }

            Bump(outcomes, outcome);

            var asOf = selected?.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-";

            receipt.Add(FormattableString.Invariant(
                $"{cik}|{pair[1]}|{marketCap}|{outcome}|{ratio}|{selected?.Amount}|{asOf}|{selected?.Currency}|{selected?.Source}"));
        }

        // ---- report -------------------------------------------------------------------------------
        _output.WriteLine("");
        _output.WriteLine("clause 3/4/2 outcomes (pairs), after debt completion:");

        foreach (var (name, count) in outcomes)
        {
            _output.WriteLine(FormattableString.Invariant($"  {name,-28} {count,5}"));
        }

        _output.WriteLine("");
        _output.WriteLine("selected debt evidence by source:");

        foreach (var (name, count) in sources)
        {
            _output.WriteLine(FormattableString.Invariant($"  {name,-16} {count,5}"));
        }

        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant($"DebtReadyMembersAfter    {debtReadyMembers.Count}"));
        _output.WriteLine(FormattableString.Invariant($"Rule342ComputableMembers {computableMembers.Count}"));
        _output.WriteLine(FormattableString.Invariant($"Rule342PassMembers       {passMembers.Count}"));
        _output.WriteLine(FormattableString.Invariant($"Rule342FailMembers       {failMembers.Count}"));
        _output.WriteLine(FormattableString.Invariant($"DebtConflictMembers      {conflictMembers.Count}"));
        _output.WriteLine(FormattableString.Invariant($"FxRequiredMembers        {fxMembers.Count}"));

        if (ages.Count > 0)
        {
            ages.Sort();

            _output.WriteLine("");
            var median = ages[ages.Count / 2];
            var p75 = ages[(int)(ages.Count * 0.75)];
            var p90 = ages[(int)(ages.Count * 0.9)];
            var p95 = ages[(int)(ages.Count * 0.95)];

            _output.WriteLine(FormattableString.Invariant(
                $"debt age days: min {ages[0]}, median {median}, p75 {p75}, p90 {p90}, p95 {p95}, max {ages[^1]}"));
        }

        _output.WriteLine("");
        _output.WriteLine("per-cutoff: cutoff, marketCapReady, debtReady, computable, pass");

        foreach (var (cutoff, row) in byCutoff)
        {
            _output.WriteLine(FormattableString.Invariant(
                $"  {cutoff}|{row[0]}|{row[1]}|{row[2]}|{row[3]}"));
        }

        // ---- the digests that make this reproducible ---------------------------------------------
        var resultDigest = Digest("shar-data-1c-total-debt-result@1", receipt);

        _output.WriteLine("");
        _output.WriteLine("TotalDebtEvidenceDefinitionDigest " + Digest(
            "shar-data-1c-total-debt-definition@1",
            new List<string>
            {
                "attribute=" + TotalDebtExtractor.Attribute,
                "extractor=" + TotalDebtExtractor.ExtractorId,
                "concepts=" + string.Join(",", TotalDebtExtractor.Concepts),
                "scope=undimensioned-consolidated-only",
                "selector=LatestKnowablePeriod",
                "publication=accession-acceptance-instant",
                "synthesis=none",
            }));

        _output.WriteLine("TotalDebtEvidenceResultDigest     " + resultDigest);

        if (Environment.GetEnvironmentVariable(ReceiptVariable) is { } path && !string.IsNullOrWhiteSpace(path))
        {
            File.WriteAllLines(path, receipt);
        }

        Assert.Equal(2076, receipt.Count);
        Assert.True(computableMembers.Count <= 54);

        // A member passes at one cutoff and fails at another as its leverage moves, so the two sets
        // overlap by design. What must hold is that neither contains a member the rule could not
        // evaluate at all.
        Assert.Empty(passMembers.Except(computableMembers, StringComparer.Ordinal));
        Assert.Empty(failMembers.Except(computableMembers, StringComparer.Ordinal));
        Assert.Empty(computableMembers.Except(debtReadyMembers, StringComparer.Ordinal));
    }

    private const DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;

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

        /// <summary>
    /// The repository's universal semantic-identity rule, restated because the Domain helper that
    /// owns it is internal to that assembly.
    /// </summary>
    /// <remarks>
    /// Schema, then the line count, then the lines, joined by newlines and hashed. The count is part
    /// of the input so a truncated list can never hash to the same value as a complete one.
    /// </remarks>
    private static string Digest(string schema, List<string> lines)
    {
        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines)
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }
}
