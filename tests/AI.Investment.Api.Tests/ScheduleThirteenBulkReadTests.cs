using System.Globalization;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Infrastructure.Normalization;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Reads every acquired Schedule 13D/13G, bridges each CUSIP to the provider corpus, and measures
/// what identity that produces over the research population.
/// </summary>
/// <remarks>
/// <para>
/// Gated, because it reads a durable store and a 7.6 MB provider corpus that live outside the
/// repository. The rules it exercises are all covered by ungated tests; this is the bulk pass that
/// produces the numbers the stage reports.
/// </para>
/// <para>
/// <strong>No network.</strong> Everything read here was acquired and hash-verified beforehand.
/// </para>
/// </remarks>
public sealed class ScheduleThirteenBulkReadTests
{
    internal const string GateVariable = "AIINV_SCHED13_READ";

    internal const string ManifestVariable = "AIINV_SCHED13_MANIFEST";

    internal const string StoreVariable = "AIINV_SCHED13_STORE";

    internal const string ProviderVariable = "AIINV_PROVIDER_SYMBOLS";

    internal const string DelistedVariable = "AIINV_PROVIDER_DELISTED";

    internal const string ReceiptVariable = "AIINV_SCHED13_RECEIPT";

    private readonly ITestOutputHelper _output;

    public ScheduleThirteenBulkReadTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public void Every_acquired_schedule_is_read_and_cross_bound()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The Schedule 13D/G bulk read is off. Set {GateVariable}=1.");

        var manifestPath = Environment.GetEnvironmentVariable(ManifestVariable)!;
        var storeRoot = Environment.GetEnvironmentVariable(StoreVariable)!;
        var providerPath = Environment.GetEnvironmentVariable(ProviderVariable)!;

        Assert.False(string.IsNullOrWhiteSpace(manifestPath));
        Assert.False(string.IsNullOrWhiteSpace(storeRoot));
        Assert.False(string.IsNullOrWhiteSpace(providerPath));

        // ---- the provider corpus, indexed once ----------------------------------------------
        var providerRows = JsonDocument.Parse(File.ReadAllText(providerPath)).RootElement
            .EnumerateArray()
            .Select(row => new ProviderInstrumentRow(
                Text(row, "Code"), Text(row, "Name"), Text(row, "Exchange"),
                Text(row, "Currency"), Text(row, "Type"), Optional(row, "Isin")))
            .ToList();

        // §5: the two corpora stay distinguishable. Rows keep the source they came from, so an
        // instrument present in both is reportable rather than silently de-duplicated.
        if (Environment.GetEnvironmentVariable(DelistedVariable) is { } delistedPath
            && !string.IsNullOrWhiteSpace(delistedPath) && File.Exists(delistedPath))
        {
            var delisted = JsonDocument.Parse(File.ReadAllText(delistedPath)).RootElement
                .EnumerateArray()
                .Select(row => new ProviderInstrumentRow(
                    Text(row, "Code"), Text(row, "Name"), Text(row, "Exchange"),
                    Text(row, "Currency"), Text(row, "Type"), Optional(row, "Isin"),
                    ProviderCorpusSource.Delisted))
                .ToList();

            _output.WriteLine(FormattableString.Invariant(
                $"delisted corpus {delisted.Count} rows, {delisted.Count(r => !string.IsNullOrWhiteSpace(r.Isin))} with an Isin"));

            providerRows.AddRange(delisted);
        }

        var index = ProviderInstrumentIndex.Build(providerRows);

        _output.WriteLine(FormattableString.Invariant(
            $"provider corpus {index.Rows} rows, {index.RowsWithValidIsin} valid ISIN, {index.UniqueIsins} unique, {index.DuplicateIsins} duplicated"));


        // ---- every acquired schedule ------------------------------------------------------------
        var perMember = new Dictionary<string, List<Reading>>(StringComparer.Ordinal);
        var outcomes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var read = 0;

        foreach (var line in File.ReadAllLines(manifestPath).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var parts = line.Split('|');

            if (parts.Length < 6 || parts[5] == "failed" || string.IsNullOrWhiteSpace(parts[3]))
            {
                Bump(outcomes, "AcquisitionFailed");

                continue;
            }

            var path = Path.Combine(storeRoot, parts[3] + ".raw");

            if (!File.Exists(path))
            {
                Bump(outcomes, "DocumentAbsent");

                continue;
            }

            read++;

            var reading = ScheduleThirteenIdentifierExtractor.Read(File.ReadAllText(path));

            Bump(outcomes, reading.Outcome.ToString());

            if (reading.Outcome != ScheduleIdentifierOutcome.CusipPresent)
            {
                continue;
            }

            var accepted = DateTime.Parse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            if (!perMember.TryGetValue(parts[0], out var list))
            {
                perMember[parts[0]] = list = new List<Reading>();
            }

            list.Add(new Reading(reading.Cusip!, reading.ClassTitle, accepted, parts[1], parts[2]));
        }

        _output.WriteLine(FormattableString.Invariant($"documents read {read}"));
        _output.WriteLine("");

        foreach (var (name, count) in outcomes)
        {
            _output.WriteLine(FormattableString.Invariant($"  {name,-22} {count,4}"));
        }

        // ---- cross-binding, by identifier only -------------------------------------------------
        var results = new List<string>();
        var bound = 0;
        var multiple = 0;
        var noRow = 0;
        var conflicting = 0;

        // A member may state more than one CUSIP over time. That is a security transition, not a
        // contradiction, and §23 requires it be modelled as intervals rather than flattened or
        // refused. Each distinct CUSIP becomes knowable at the earliest acceptance that states it.
        var changed = 0;

        foreach (var (cik, readings) in perMember.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            var intervals = readings
                .GroupBy(reading => reading.Cusip.Value, StringComparer.Ordinal)
                .Select(group => new
                {
                    Cusip = group.First().Cusip,
                    KnowableFrom = group.Min(reading => reading.AcceptedAtUtc),
                })
                .OrderBy(entry => entry.KnowableFrom)
                .ToList();

            if (intervals.Count > 1)
            {
                changed++;
            }

            var anyBound = false;

            foreach (var interval in intervals)
            {
                var outcome = index.Find(interval.Cusip, out var rows);

                switch (outcome)
                {
                    case StableIdentifierMatchOutcome.SingleRow:
                        anyBound = true;
                        results.Add(FormattableString.Invariant(
                            $"{cik}|Bound|{interval.Cusip.Value}|{rows[0].Code}|{rows[0].Type}|{interval.KnowableFrom:O}"));

                        break;

                    case StableIdentifierMatchOutcome.MultipleRows:
                        multiple++;
                        results.Add(FormattableString.Invariant(
                            $"{cik}|MultipleProviderRows|{interval.Cusip.Value}|{string.Join(',', rows.Select(r => r.Code))}|{interval.KnowableFrom:O}"));

                        break;

                    default:
                        results.Add(FormattableString.Invariant(
                            $"{cik}|ProviderNoIsinMatch|{interval.Cusip.Value}||{interval.KnowableFrom:O}"));

                        break;
                }
            }

            if (anyBound)
            {
                bound++;
            }
            else
            {
                noRow++;
            }
        }

        conflicting = changed;

        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant($"members with a usable common-equity CUSIP {perMember.Count}"));
        _output.WriteLine(FormattableString.Invariant($"  cross-bound to exactly one provider row  {bound}"));
        _output.WriteLine(FormattableString.Invariant($"  matched multiple provider rows           {multiple}"));
        _output.WriteLine(FormattableString.Invariant($"  no provider row carries the ISIN         {noRow}"));
        _output.WriteLine(FormattableString.Invariant($"  members whose CUSIP changed over time   {conflicting}"));

        if (Environment.GetEnvironmentVariable(ReceiptVariable) is { } receipt
            && !string.IsNullOrWhiteSpace(receipt))
        {
            File.WriteAllLines(receipt, results);
        }

        // ---- §38 and §39: pair-level readiness over the authoritative 4,580 --------------------
        var boundFrom = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        foreach (var row in results.Select(r => r.Split('|')).Where(r => r[1] == "Bound"))
        {
            var from = DateTime.Parse(row[5], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();

            boundFrom[row[0]] = boundFrom.TryGetValue(row[0], out var existing) && existing < from
                ? existing
                : from;
        }

        var members = GateSixMembership.LoadAsync(
            new DateTime(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc)).GetAwaiter().GetResult();

        var spans = members.ToDictionary(
            m => m.Cik,
            m => (From: m.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                  To: m.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
            StringComparer.Ordinal);

        var knowable = OperationalKnowable();
        var cutoffs = MonthlyCutoffs();

        var pit = 0;
        var ready = 0;
        var retrospective = 0;
        var perCutoff = new List<string>();

        foreach (var cutoff in cutoffs)
        {
            var eligible = 0;
            var identified = 0;

            foreach (var cik in perMemberPopulation())
            {
                if (!spans.TryGetValue(cik, out var span) || cutoff < span.From || cutoff > span.To)
                {
                    continue;
                }

                if (!knowable.TryGetValue(cik, out var instants) || !instants.Any(i => i <= cutoff))
                {
                    continue;
                }

                eligible++;
                pit++;

                if (!boundFrom.TryGetValue(cik, out var from))
                {
                    continue;
                }

                // §21: the identifier must have been knowable by the cutoff. A later Schedule
                // never makes an earlier pair ready.
                if (from <= cutoff)
                {
                    identified++;
                    ready++;
                }
                else
                {
                    retrospective++;
                }
            }

            perCutoff.Add(FormattableString.Invariant($"{cutoff:yyyy-MM-dd}|{eligible}|{identified}"));
        }

        _output.WriteLine("");
        _output.WriteLine(FormattableString.Invariant($"point-in-time frame        {pit}"));
        _output.WriteLine(FormattableString.Invariant($"  IdentityReadyPairs       {ready}"));
        _output.WriteLine(FormattableString.Invariant($"  RetrospectiveOnlyPairs   {retrospective}"));
        _output.WriteLine(FormattableString.Invariant($"  IdentityMissingPairs     {pit - ready - retrospective}"));
        _output.WriteLine("");
        _output.WriteLine("per-cutoff coverage (cutoff|eligible|identity-ready):");

        foreach (var row in perCutoff.Where((_, i) => i % 6 == 0))
        {
            _output.WriteLine("  " + row);
        }

        Assert.Equal(4580, pit);
        Assert.True(read > 0);
        Assert.Equal(index.Rows, providerRows.Count);

        IEnumerable<string> perMemberPopulation() => ResearchPopulation();
    }

    private static List<string> ResearchPopulation() => JsonDocument
        .Parse(File.ReadAllText(Universe.RepositoryPath(
            "declarations", "shariah-research-price-identity-bindings.json")))
        .RootElement.GetProperty("Bindings").EnumerateArray()
        .Select(row => row.GetProperty("Cik").GetString()!)
        .ToList();

    private static Dictionary<string, List<DateTime>> OperationalKnowable()
    {
        var map = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);

        foreach (var parts in JsonDocument.Parse(File.ReadAllText(Universe.RepositoryPath(
                "declarations", "shar-data-1a-business-evidence-acquisition.json")))
            .RootElement.GetProperty("Documents").EnumerateArray()
            .Select(line => (line.GetString() ?? string.Empty).Split('|'))
            .Where(parts => parts.Length == 6))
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

    private static List<DateTime> MonthlyCutoffs()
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

    private sealed record Reading(
        StableSecurityIdentifier Cusip, string? ClassTitle, DateTime AcceptedAtUtc, string Form, string Accession);

    private static void Bump(SortedDictionary<string, int> counts, string key) =>
        counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string? Optional(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
