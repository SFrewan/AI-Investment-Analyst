using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Builds point-in-time market capitalisation for the identity-bound, price-covered research
/// population and evaluates the sealed clause 3/4/2 where both sides are admissible.
/// </summary>
/// <remarks>
/// <para>
/// Gated, because it reads the durable filing store and exported price, debt and split evidence.
/// Every rule it exercises - share-fact scope, calculation refusal, the sealed comparison - is
/// covered by ungated tests. This is the bulk pass that produces the stage's numbers.
/// </para>
/// <para>
/// <strong>No acquisition of any kind.</strong> Shares come from filings already held, prices and
/// debt from evidence already landed.
/// </para>
/// </remarks>
public sealed class MarketCapitalisationBulkTests
{
    internal const string GateVariable = "AIINV_MARKETCAP_BUILD";

    internal const string ScratchVariable = "AIINV_MARKETCAP_INPUTS";

    internal const string StoreVariable = "AIINV_MARKETCAP_STORE";

    internal const string ReceiptVariable = "AIINV_MARKETCAP_RECEIPT";

    internal static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;

    public MarketCapitalisationBulkTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public void Market_capitalisation_is_built_and_rule_three_four_two_evaluated()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The market-capitalisation build is off. Set {GateVariable}=1.");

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

        _output.WriteLine(FormattableString.Invariant(
            $"sealed 3/4/2: threshold {threshold}, {rule.GetProperty("Comparison").GetString()}, scale {scale}"));

        // ---- inherited identity -----------------------------------------------------------------
        var boundCode = new Dictionary<string, (string Code, DateTime From)>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(Path.Combine(scratch, "sched-crossbind-unified.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound"))
        {
            var from = DateTime.Parse(parts[5], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            if (!boundCode.TryGetValue(parts[0], out var existing) || from < existing.From)
            {
                boundCode[parts[0]] = (parts[3], from);
            }
        }

        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        // ---- evidence ---------------------------------------------------------------------------
        var prices = Series(Path.Combine(scratch, "px.txt"));
        var splits = Series(Path.Combine(scratch, "splits.txt"));
        var debt = Series(Path.Combine(scratch, "debt.txt"));
        var shares = ReadShares(store, boundCode.Keys.ToHashSet(StringComparer.Ordinal));

        _output.WriteLine(FormattableString.Invariant(
            $"price series {prices.Count}, split series {splits.Count}, debt series {debt.Count}, members with share facts {shares.Count}"));

        var withSeries = boundCode.Where(entry => prices.ContainsKey(entry.Value.Code + ".US"))
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);

        _output.WriteLine(FormattableString.Invariant(
            $"identity-bound members {boundCode.Count}, of which with a held price series {withSeries.Count}"));

        // ---- the candidate frame and the calculation --------------------------------------------
        var members = GateSixMembership.LoadAsync(WindowStart, WindowEnd).GetAwaiter().GetResult();

        var spans = members.ToDictionary(
            m => m.Cik,
            m => (From: m.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                  To: m.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
            StringComparer.Ordinal);

        var knowable = OperationalKnowable();
        var population = ResearchPopulation();
        var cutoffs = MonthlyCutoffs();

        var businessPairs = 0;
        var identityPairs = 0;
        var candidatePairs = 0;
        var shareReadyPairs = 0;
        var readyPairs = 0;
        var refusals = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var ruleOutcomes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var readyMembers = new HashSet<string>(StringComparer.Ordinal);
        var ruleMembers = new HashSet<string>(StringComparer.Ordinal);
        var passMembers = new HashSet<string>(StringComparer.Ordinal);
        var ages = new List<int>();
        var waterfall = new List<string>();
        var receipt = new List<string>();

        foreach (var cutoff in cutoffs)
        {
            int b = 0, i = 0, c = 0, s = 0, r = 0;

            foreach (var cik in population)
            {
                if (!spans.TryGetValue(cik, out var span) || cutoff < span.From || cutoff > span.To)
                {
                    continue;
                }

                if (!knowable.TryGetValue(cik, out var filings) || !filings.Any(f => f <= cutoff))
                {
                    continue;
                }

                b++;
                businessPairs++;

                if (!boundCode.TryGetValue(cik, out var binding) || binding.From > cutoff)
                {
                    continue;
                }

                i++;
                identityPairs++;

                var symbol = binding.Code + ".US";

                if (!prices.TryGetValue(symbol, out var series))
                {
                    continue;
                }

                var price = Latest(series, cutoff);

                if (price is null)
                {
                    Bump(refusals, nameof(MarketCapitalisationStatus.MissingPrice));

                    continue;
                }

                c++;
                candidatePairs++;

                var count = shares.TryGetValue(cik, out var facts) ? Latest(facts, cutoff) : null;

                if (count is null)
                {
                    Bump(refusals, nameof(MarketCapitalisationStatus.MissingShareCount));

                    continue;
                }

                s++;
                shareReadyPairs++;

                // §20: a split between the share-count date and the price session makes the two
                // incompatible. The window is specific; a split elsewhere is irrelevant.
                if (splits.TryGetValue(symbol, out var events)
                    && events.Any(e => e.AsOf > count.AsOf && e.AsOf <= price.AsOf))
                {
                    Bump(refusals, nameof(MarketCapitalisationStatus.CorporateActionCoverageRefused));

                    continue;
                }

                var cap = KnownShareCountMarketCapitalisation.Compute(
                    count.Amount,
                    DateOnly.FromDateTime(count.AsOf),
                    count.Published,
                    price.Amount,
                    DateOnly.FromDateTime(price.AsOf),
                    "USD");

                if (!cap.IsReady)
                {
                    Bump(refusals, cap.Status.ToString());

                    continue;
                }

                r++;
                readyPairs++;
                readyMembers.Add(cik);
                ages.Add(cap.ShareCountAgeDays!.Value);

                var debtValue = debt.TryGetValue(cik, out var debtSeries) ? Latest(debtSeries, cutoff) : null;

                var evaluated = RuleThreeFourTwoResult.Evaluate(
                    cap, debtValue?.Amount, debtValue is null ? null : "USD", threshold, scale);

                Bump(ruleOutcomes, evaluated.Outcome.ToString());

                if (evaluated.Outcome is RuleThreeFourTwoOutcome.Pass or RuleThreeFourTwoOutcome.Fail)
                {
                    ruleMembers.Add(cik);

                    if (evaluated.Outcome == RuleThreeFourTwoOutcome.Pass)
                    {
                        passMembers.Add(cik);
                    }
                }

                receipt.Add(FormattableString.Invariant(
                    $"{cik}|{cutoff:yyyy-MM-dd}|{cap.Amount}|{evaluated.Outcome}|{evaluated.Ratio}"));
            }

            waterfall.Add(FormattableString.Invariant($"{cutoff:yyyy-MM-dd}|{b}|{i}|{c}|{s}|{r}"));
        }

        // ---- report -------------------------------------------------------------------------------
        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant($"BusinessPITPairs        {businessPairs}"));
        _output.WriteLine(FormattableString.Invariant($"IdentityReadyPairs      {identityPairs}"));
        _output.WriteLine(FormattableString.Invariant($"MarketCapCandidatePairs {candidatePairs}"));
        _output.WriteLine(FormattableString.Invariant($"ShareCountReadyPairs    {shareReadyPairs}"));
        _output.WriteLine(FormattableString.Invariant($"MarketCapReadyPairs     {readyPairs}"));
        _output.WriteLine(FormattableString.Invariant($"MarketCapReadyMembers   {readyMembers.Count}"));
        _output.WriteLine("");
        _output.WriteLine("market-cap refusals:");

        foreach (var (name, count) in refusals)
        {
            _output.WriteLine(FormattableString.Invariant($"  {name,-34} {count,5}"));
        }

        _output.WriteLine("");
        _output.WriteLine("clause 3/4/2 outcomes (pairs):");

        foreach (var (name, count) in ruleOutcomes)
        {
            _output.WriteLine(FormattableString.Invariant($"  {name,-28} {count,5}"));
        }

        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant(
            $"Rule342ComputableMembers {ruleMembers.Count}, PassMembers {passMembers.Count}"));

        if (ages.Count > 0)
        {
            ages.Sort();

            _output.WriteLine("");
            _output.WriteLine(FormattableString.Invariant($"share-count age days: min {ages[0]}, median {ages[ages.Count / 2]}, p90 {ages[(int)(ages.Count * 0.9)]}, max {ages[^1]}"));


        }

        // ---- §38 delisted-versus-active readiness -----------------------------------------------
        var activeReady = readyMembers.Count(m => activeBound.Contains(m));
        var delistedReady = readyMembers.Count - activeReady;
        var activeCandidates = withSeries.Count(m => activeBound.Contains(m));

        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant($"market-cap ready by identity source: active-bound {activeReady} of {activeCandidates}, delisted-recovered {delistedReady} of {withSeries.Count - activeCandidates}"));



        _output.WriteLine("");
        _output.WriteLine("per-cutoff waterfall: cutoff, business, identity, candidate, shares, marketcap");

        foreach (var row in waterfall.Where((_, ix) => ix % 6 == 0))
        {
            _output.WriteLine("  " + row);
        }

        if (Environment.GetEnvironmentVariable(ReceiptVariable) is { } path && !string.IsNullOrWhiteSpace(path))
        {
            File.WriteAllLines(path, receipt);
            File.WriteAllLines(path + ".waterfall", waterfall);
        }

        Assert.Equal(4580, businessPairs);
        Assert.True(readyPairs > 0);
        Assert.True(readyPairs <= candidatePairs);
    }

    // ---- inputs ------------------------------------------------------------------------------------

    private sealed record Point(DateTime AsOf, DateTime Published, decimal Amount);

    private static void Bump(SortedDictionary<string, int> counts, string key) =>
        counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;

    /// <summary>The latest point whose publication instant is at or before the cutoff.</summary>
    /// <remarks>Publication time, never as-of time. That distinction is the whole point-in-time rule.</remarks>
    private static Point? Latest(List<Point> series, DateTime cutoff)
    {
        Point? best = null;

        foreach (var point in series)
        {
            if (point.Published > cutoff)
            {
                continue;
            }

            if (best is null || point.AsOf > best.AsOf
                || (point.AsOf == best.AsOf && point.Published > best.Published))
            {
                best = point;
            }
        }

        return best;
    }

    private static Dictionary<string, List<Point>> Series(string path)
    {
        var map = new Dictionary<string, List<Point>>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p.Length >= 4))
        {
            if (!DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var asOf)
                || !DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var published)
                || !decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            if (!map.TryGetValue(parts[0], out var list))
            {
                map[parts[0]] = list = new List<Point>();
            }

            list.Add(new Point(asOf, published, value));
        }

        return map;
    }

    /// <summary>
    /// Share counts read from the filings already held, keyed by company.
    /// </summary>
    /// <remarks>
    /// The filing's SEC acceptance instant is the publication time. A count that speaks about April
    /// becomes usable only once the filing stating it was accepted, which is what §4 requires.
    /// </remarks>
    private static Dictionary<string, List<Point>> ReadShares(string store, HashSet<string> wanted)
    {
        var map = new Dictionary<string, List<Point>>(StringComparer.Ordinal);

        foreach (var parts in JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && wanted.Contains(p[0])))
        {
            var digest = parts[4];
            var path = Path.Combine(store, digest[..2], digest.Substring(2, 2), digest + ".raw");

            if (!File.Exists(path))
            {
                continue;
            }

            var reading = SharesOutstandingExtractor.Read(File.ReadAllText(path));

            if (reading.Outcome != SharesOutstandingOutcome.EntityTotalPresent)
            {
                continue;
            }

            var accepted = DateTime.Parse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            if (!map.TryGetValue(parts[0], out var list))
            {
                map[parts[0]] = list = new List<Point>();
            }

            list.Add(new Point(
                reading.EntityTotal!.AsOfDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                accepted,
                reading.EntityTotal.Shares));
        }

        return map;
    }

    internal static List<string> ResearchPopulation() => JsonDocument
        .Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shariah-research-price-identity-bindings.json")))
        .RootElement.GetProperty("Bindings").EnumerateArray()
        .Select(row => row.GetProperty("Cik").GetString()!)
        .ToList();

    internal static Dictionary<string, List<DateTime>> OperationalKnowable()
    {
        var map = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);

        foreach (var parts in JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6))
        {
            var instant = DateTime.Parse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            if (!map.TryGetValue(parts[0], out var list))
            {
                map[parts[0]] = list = new List<DateTime>();
            }

            list.Add(instant);
        }

        return map;
    }

    internal static List<DateTime> MonthlyCutoffs()
    {
        var cutoffs = new List<DateTime>();
        var cursor = new DateTime(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var last = new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);

        while (true)
        {
            var end = new DateTime(
                cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month),
                0, 0, 0, DateTimeKind.Utc);

            if (end > last)
            {
                break;
            }

            cutoffs.Add(end);
            cursor = cursor.AddMonths(1);
        }

        return cutoffs;
    }
}
