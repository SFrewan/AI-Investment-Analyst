using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Measures the evidence-readiness consequence of each interpretation profile in the SHAR-REVIEW-NPI
/// option matrix, from held evidence only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is a consequence measurement, not a ranking.</strong> It counts which pairs would
/// have a complete numerator, a ready denominator, and both, under each profile, and why the rest
/// refuse. It computes no ratio and no Pass or Fail: the profiles are unselected options, and a
/// ratio under an unselected option would be a verdict nobody made.
/// </para>
/// <para>
/// Gated, because it reads the durable filing store and exported denominator series.
/// </para>
/// </remarks>
public sealed class NpiInterpretationScenarioTests
{
    internal const string GateVariable = "AIINV_NPI_SCENARIO";

    internal const string GrossProfitVariable = "AIINV_NPI_GROSS_PROFIT";

    private static readonly string[] GrossInterest = ["InvestmentIncomeInterest", "InterestIncomeOther", "InterestIncomeOperating"];

    private static readonly string[] MixedInterest = ["InvestmentIncomeInterestAndDividend", "InterestAndDividendIncomeOperating", "InterestAndOtherIncome"];

    private static readonly string[] NettedInterest = ["InterestIncomeExpenseNet", "InterestIncomeExpenseNonoperatingNet"];

    private static readonly string[] GrossOtherIncome =
        ["InvestmentIncomeInterest", "InterestIncomeOther", "InterestIncomeOperating", "InvestmentIncomeDividend", "OtherNonoperatingIncome"];

    private readonly ITestOutputHelper _output;

    public NpiInterpretationScenarioTests(ITestOutputHelper output) => _output = output;

    private sealed record Doc(string Cik, string Accession, DateTime Accepted, string Digest);

    [SkippableFact]
    public void Every_profile_is_measured_for_evidence_readiness_without_a_verdict()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The NPI interpretation scenario measurement is off. Set {GateVariable}=1.");

        var scratch = Environment.GetEnvironmentVariable(TotalDebtBulkTests.ScratchVariable)!;
        var store = Environment.GetEnvironmentVariable(TotalDebtBulkTests.StoreVariable)!;
        var revenuePath = Environment.GetEnvironmentVariable(NonPermissibleIncomeBulkTests.RevenueVariable)!;
        var grossProfitPath = Environment.GetEnvironmentVariable(GrossProfitVariable)!;

        using var reviewDocument = JsonDocument.Parse(File.ReadAllText(
            Universe.RepositoryPath("declarations", "shariah-review", "npi-official-source-review.json")));
        var review = reviewDocument.RootElement;

        // ---- the business frame ---------------------------------------------------------------------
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

        var revenue = Series(revenuePath);
        var grossProfit = Series(grossProfitPath);

        // ---- candidate facts, read once ------------------------------------------------------------------
        var candidates = new Dictionary<string, List<IncomeCandidateFact>>(StringComparer.Ordinal);

        foreach (var doc in JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath("declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(l => (l.GetString() ?? string.Empty).Split('|'))
            .Where(p => p.Length == 6 && population.Contains(p[0]))
            .Select(p => new Doc(p[0], p[1], DateTime.Parse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(), p[4])))
        {
            var text = File.ReadAllText(Path.Combine(store, doc.Digest[..2], doc.Digest.Substring(2, 2), doc.Digest + ".raw"));

            if (!candidates.TryGetValue(doc.Cik, out var list))
            {
                candidates[doc.Cik] = list = new List<IncomeCandidateFact>();
            }

            list.AddRange(IncomeCandidateEvidenceReader.ReadFiling(text, doc.Accession, doc.Accepted));
        }

        var activeBound = File.ReadAllLines(Path.Combine(scratch, "sched-crossbind.txt"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|'))
            .Where(p => p[1] == "Bound").Select(p => p[0]).ToHashSet(StringComparer.Ordinal);

        var resultLines = new List<string>();

        foreach (var profile in review.GetProperty("ScenarioProfiles").EnumerateArray())
        {
            var id = profile.GetProperty("Id").GetString()!;
            var selections = profile.GetProperty("Selections");
            var choice = NpiOfficialSourceReview.QuestionIds.ToDictionary(q => q, q => selections.GetProperty(q).GetString()!, StringComparer.Ordinal);

            // Every profile names defined options only.
            foreach (var (q, option) in choice)
            {
                Assert.Contains(review.GetProperty("Options").EnumerateArray(),
                    o => o.GetProperty("Id").GetString() == option && o.GetProperty("Question").GetString() == q);
            }

            var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int numComplete = 0, denReady = 0, computable = 0, zeroOrNegativeDen = 0, conflicts = 0;
            var numMembers = new HashSet<string>(StringComparer.Ordinal);
            var denMembers = new HashSet<string>(StringComparer.Ordinal);
            var compMembers = new HashSet<string>(StringComparer.Ordinal);
            var cohort = new SortedDictionary<string, int[]>(StringComparer.Ordinal);

            foreach (var (cik, cutoff) in pairs)
            {
                var facts = (candidates.TryGetValue(cik, out var f) ? f : new List<IncomeCandidateFact>())
                    .Where(x => x.PublishedAtUtc <= cutoff && IsAnnual(x)).ToList();

                var (denOk, denPeriod, denCurrency, denReason) = Denominator(choice, cik, cutoff, revenue, grossProfit, facts);
                var (numOk, numReason) = denPeriod is { } period ? Numerator(choice, facts.Where(x => x.PeriodEnd == period).ToList(), denCurrency)
                    : Numerator(choice, new List<IncomeCandidateFact>(), null);

                if (denReason is "NotPositive")
                {
                    zeroOrNegativeDen++;
                }

                if (denReason is "ConflictingFacts" || numReason is "ConflictingFacts")
                {
                    conflicts++;
                }

                var group = activeBound.Contains(cik) ? "active-bound" : "not-active-bound";

                if (!cohort.TryGetValue(group, out var row))
                {
                    cohort[group] = row = new int[2];
                }

                row[0]++;

                if (numOk)
                {
                    numComplete++;
                    numMembers.Add(cik);
                }

                if (denOk)
                {
                    denReady++;
                    denMembers.Add(cik);
                }

                if (numOk && denOk)
                {
                    computable++;
                    compMembers.Add(cik);
                    row[1]++;
                }
                else
                {
                    Bump(reasons, !numOk ? "numerator:" + numReason : "denominator:" + denReason);
                }
            }

            Section("profile " + id + "  (" + string.Join(" ", choice.Values) + ")");
            Line(FormattableString.Invariant($"  NumeratorCompletePairs {numComplete} ({numMembers.Count} members)"));
            Line(FormattableString.Invariant($"  DenominatorReadyPairs  {denReady} ({denMembers.Count} members)  zero/negative {zeroOrNegativeDen}"));
            Line(FormattableString.Invariant($"  TechnicallyComputablePairs {computable} ({compMembers.Count} members)  conflicts {conflicts}"));

            foreach (var (k, n) in reasons)
            {
                Line(FormattableString.Invariant($"    refused {k,-48} {n,5}"));
            }

            foreach (var (k, r) in cohort)
            {
                Line(FormattableString.Invariant($"    cohort {k,-18} pairs {r[0],5} computable {r[1],5} ({100m * r[1] / r[0]:0}%)"));
            }

            resultLines.Add(FormattableString.Invariant($"{id}|{numComplete}|{numMembers.Count}|{denReady}|{denMembers.Count}|{computable}|{compMembers.Count}|{zeroOrNegativeDen}|{conflicts}|")
                + string.Join(",", reasons.Select(kv => kv.Key + "=" + kv.Value)));
        }

        var digest = TotalDebtDefinition.Digest("shar-review-npi-scenario-coverage@1", resultLines.Order(StringComparer.Ordinal).ToList());

        Line("");
        Line("NpiScenarioCoverageDigest " + digest);

        // The authoritative profile computes nothing, as the sealed policy requires.
        var authoritative = resultLines.Single(l => l.StartsWith("P0-AUTHORITATIVE|", StringComparison.Ordinal)).Split('|');

        Assert.All(authoritative.Skip(1).Take(6), field => Assert.Equal("0", field));
    }

    private static (bool Ok, DateOnly? Period, string? Currency, string Reason) Denominator(
        Dictionary<string, string> choice, string cik, DateTime cutoff,
        Dictionary<string, List<IncomePeriodPoint>> revenue, Dictionary<string, List<IncomePeriodPoint>> grossProfit,
        List<IncomeCandidateFact> facts)
    {
        var d = choice["Q5"];

        if (d.EndsWith("UNRESOLVED", StringComparison.Ordinal))
        {
            return (false, null, null, "UnresolvedQuestion:Q5");
        }

        if (choice["Q6"].EndsWith("UNRESOLVED", StringComparison.Ordinal))
        {
            return (false, null, null, "UnresolvedQuestion:Q6");
        }

        var source = d == "Q5-D3" ? grossProfit : revenue;
        var selected = LatestKnowableIncomePeriod.Select(source.TryGetValue(cik, out var s) ? s : new List<IncomePeriodPoint>(), cutoff);

        if (selected.Status != IncomeDenominatorStatus.Selected)
        {
            return (false, selected.Point?.PeriodEnd, selected.Point?.Currency, selected.Status.ToString());
        }

        var point = selected.Point!;

        if (d is "Q5-D1" or "Q5-D3")
        {
            return (true, point.PeriodEnd, point.Currency, "Selected");
        }

        var concepts = d == "Q5-D2" ? GrossOtherIncome : ["NonoperatingIncomeExpense"];
        var extra = Latest(facts.Where(x => x.PeriodEnd == point.PeriodEnd && concepts.Contains(x.Concept)).ToList());

        if (extra is null)
        {
            return (false, point.PeriodEnd, point.Currency, "ConflictingFacts");
        }

        if (extra.Count == 0)
        {
            return (false, point.PeriodEnd, point.Currency, d == "Q5-D2" ? "OtherIncomeNotDisclosed" : "NonoperatingTotalNotDisclosed");
        }

        if (extra.Any(x => x.Currency != point.Currency))
        {
            return (false, point.PeriodEnd, point.Currency, "CurrencyMismatch");
        }

        if (d == "Q5-D2" && extra.Any(x => x.Amount < 0m))
        {
            return (false, point.PeriodEnd, point.Currency, "NegativeGrossOtherIncome");
        }

        return point.Amount + extra.Sum(x => x.Amount) > 0m
            ? (true, point.PeriodEnd, point.Currency, "Selected")
            : (false, point.PeriodEnd, point.Currency, "NotPositive");
    }

    private static (bool Ok, string Reason) Numerator(Dictionary<string, string> choice, List<IncomeCandidateFact> facts, string? currency)
    {
        foreach (var q in new[] { "Q1", "Q2", "Q3", "Q4", "Q7" })
        {
            if (choice[q].EndsWith("UNRESOLVED", StringComparison.Ordinal))
            {
                return (false, "UnresolvedQuestion:" + q);
            }
        }

        if (choice["Q1"] == "Q1-B" || choice["Q7"] == "Q7-B")
        {
            return (false, "NoSealedActivityClassificationAuthority");
        }

        var latest = Latest(facts);

        if (latest is null)
        {
            return (false, "ConflictingFacts");
        }

        var gross = latest.Where(x => GrossInterest.Contains(x.Concept)).ToList();
        var mixed = latest.Where(x => MixedInterest.Contains(x.Concept)).ToList();
        var netted = latest.Where(x => NettedInterest.Contains(x.Concept)).ToList();
        var used = new List<IncomeCandidateFact>();

        if (mixed.Count > 0)
        {
            if (choice["Q3"] == "Q3-A")
            {
                return (false, "MixedIncome");
            }

            if (gross.Count > 0)
            {
                return (false, "MixedOverlapsGross");
            }

            used.AddRange(mixed);
        }
        else if (gross.Count > 0)
        {
            used.AddRange(gross);
        }
        else if (netted.Count > 0)
        {
            if (choice["Q4"] == "Q4-A")
            {
                return (false, "NettedOnly");
            }

            if (netted.Any(x => x.Amount < 0m))
            {
                return (false, "NegativeNetted");
            }

            used.AddRange(netted);
        }
        else
        {
            return (false, "NoInterestDisclosure");
        }

        if (used.Any(x => x.Amount < 0m))
        {
            return (false, "NegativeGross");
        }

        return used.All(x => x.Currency == currency) ? (true, "Complete") : (false, "CurrencyMismatch");
    }

    /// <summary>The newest publication of each concept; null when same-day values disagree.</summary>
    private static List<IncomeCandidateFact>? Latest(List<IncomeCandidateFact> facts)
    {
        var result = new List<IncomeCandidateFact>();

        foreach (var g in facts.GroupBy(x => x.Concept, StringComparer.Ordinal))
        {
            var newest = g.Max(x => DateOnly.FromDateTime(x.PublishedAtUtc));
            var same = g.Where(x => DateOnly.FromDateTime(x.PublishedAtUtc) == newest).ToList();

            if (same.Select(x => (x.Amount, x.Currency)).Distinct().Count() > 1)
            {
                return null;
            }

            result.Add(same.OrderBy(x => x.Accession, StringComparer.Ordinal).First());
        }

        return result;
    }

    private static bool IsAnnual(IncomeCandidateFact fact)
    {
        var days = fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;

        return days is >= 350 and <= 380;
    }

    private static Dictionary<string, List<IncomePeriodPoint>> Series(string path)
    {
        var series = new Dictionary<string, List<IncomePeriodPoint>>(StringComparer.Ordinal);

        foreach (var parts in File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Split('|')))
        {
            var currency = parts[5].Contains(", in ", StringComparison.Ordinal) ? parts[5].Split(", in ")[1].TrimEnd('.').Trim() : "unknown";

            if (!series.TryGetValue(parts[0], out var list))
            {
                series[parts[0]] = list = new List<IncomePeriodPoint>();
            }

            list.Add(new IncomePeriodPoint(DateOnly.ParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTime.Parse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                decimal.Parse(parts[3], CultureInfo.InvariantCulture), currency, parts[4]));
        }

        return series;
    }

    private static void Bump(SortedDictionary<string, int> counts, string key) =>
        counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;

    private void Section(string title)
    {
        _output.WriteLine("");
        _output.WriteLine(title + ":");
    }

    private void Line(string text) => _output.WriteLine(text);
}
