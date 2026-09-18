using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Which of the sealed 400 need what, derived rather than assumed.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The arithmetic 400 - 37 = 363 is not a target set.</strong> It says how many members
/// lack revenue; it does not say which of them the platform could serve from bytes it already
/// holds, which of them need a provider request, and which of them cannot be targeted at all. Each
/// of those leads to different work, and a stage that fetched 363 documents because of a
/// subtraction would refetch whatever it already had.
/// </para>
/// <para>
/// So every sealed member is classified into exactly one bucket from three measured sources: the
/// sealed manifest, production's observations, and the durable raw-evidence manifest. The buckets
/// sum to 400 and the test refuses to pass if they do not - a member that disappeared between two
/// of those sources is the failure this accounting exists to catch.
/// </para>
/// <para>
/// Read-only. It derives and reports; it acquires nothing.
/// </para>
/// </remarks>
public sealed class Int1cTargetDerivationTests
{
    internal const string GateVariable = "AIINV_TARGETS_INT1CPRIME";

    internal const string ConnectionStringVariable = "AIINV_TARGETS_INT1CPRIME_DB";

    internal const string OutputVariable = "AIINV_TARGETS_INT1CPRIME_OUT";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    private static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    /// <summary>
    /// The line items the INT-1B fundamental features actually read.
    /// </summary>
    /// <remarks>
    /// Coverage is measured against these rather than against revenue alone. Revenue is one input
    /// to one feature, and a business that reports no revenue line under US-GAAP is not therefore
    /// uncovered - it may still support a margin, a ratio or a balance-sheet feature.
    /// </remarks>
    internal static readonly string[] FundamentalAttributes =
    [
        FinancialFigures.Revenue,
        FinancialFigures.NetIncome,
        FinancialFigures.TotalAssets,
        FinancialFigures.CurrentLiabilities,
        FinancialFigures.TotalEquity,
        FinancialFigures.CurrentAssets,
    ];

    private readonly ITestOutputHelper _output;

    public Int1cTargetDerivationTests(ITestOutputHelper output) => _output = output;

    /// <summary>One sealed member and everything known about its financial evidence.</summary>
    internal sealed record MemberState(
        string Cik,
        bool Ready,
        int FinancialObservations,
        int DistinctFinancialAttributes,
        int DistinctAnnualRevenuePeriods,
        bool HasDurableRawCompanyFacts,
        string Bucket);

    [SkippableFact]
    public async Task The_sealed_four_hundred_are_classified_and_account_for_every_member()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1C' target derivation is off. Set {GateVariable}=1 and {ConnectionStringVariable}.");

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

        // ---- source 1: the sealed manifest ---------------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        Assert.Equal(400, members.Count);
        Assert.Equal(400, members.Select(m => m.Cik).Distinct(StringComparer.Ordinal).Count());

        // ---- source 2: what production holds, per member ---------------------------------------
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && o.Provenance.SourceId == SecEdgar
                && o.Attribute.StartsWith("financials."))
            .Select(o => new
            {
                Cik = o.Subject.Identifier!,
                o.Attribute,
                Period = o.Provenance.AsOfUtc,
            })
            .ToListAsync();

        var byMember = rows
            .GroupBy(row => row.Cik, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var attributesByCik = byMember.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.Select(row => row.Attribute).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        // ---- source 3: the durable raw-evidence manifest ----------------------------------------
        var durableCiks = DurableCompanyFactsSubjects();

        _output.WriteLine($"target database: {database}");
        _output.WriteLine($"durable raw CompanyFacts objects: {durableCiks.Count} distinct subjects");

        // ---- classification ----------------------------------------------------------------------
        var states = new List<MemberState>();

        foreach (var member in members.OrderBy(m => m.Cik, StringComparer.Ordinal))
        {
            var observations = byMember.TryGetValue(member.Cik, out var found) ? found : [];

            var annualRevenuePeriods = observations
                .Where(row => string.Equals(row.Attribute, FinancialFigures.Revenue, StringComparison.Ordinal))
                .Select(row => row.Period)
                .Distinct()
                .Count();

            var distinctAttributes = observations
                .Select(row => row.Attribute)
                .Distinct(StringComparer.Ordinal)
                .Count();

            var hasDurableRaw = durableCiks.Contains(member.Cik);

            // The buckets, in a fixed order, so every member lands in exactly one.
            //
            // A member with financial observations is already covered whatever else is true of it:
            // the evidence the features read is present, and refetching would add nothing.
            // Otherwise, held bytes come before a network request - the whole point of the local
            // reuse pass. A CIK is the only prerequisite CompanyFacts has, so a member without one
            // is the only case that cannot be targeted; ticker readiness is irrelevant here, and
            // treating it as a blocker would be the selection bias this stage exists to remove.
            var bucket = observations.Count > 0
                ? "AlreadyCovered"
                : hasDurableRaw
                    ? "RecoverableFromExistingDurableRaw"
                    : IsTargetableCik(member.Cik)
                        ? "RequiresProviderAcquisition"
                        : "ProviderPrerequisiteUnavailable";

            states.Add(new MemberState(
                member.Cik,
                member.Ready,
                observations.Count,
                distinctAttributes,
                annualRevenuePeriods,
                hasDurableRaw,
                bucket));
        }

        // ---- the accounting must close ------------------------------------------------------------
        var buckets = states
            .GroupBy(state => state.Bucket, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        foreach (var name in new[]
        {
            "AlreadyCovered", "RecoverableFromExistingDurableRaw", "RequiresProviderAcquisition",
            "ProviderPrerequisiteUnavailable", "OtherExplicitlyRefused",
        })
        {
            buckets.TryAdd(name, 0);
            _output.WriteLine($"  {name} = {buckets[name]}");
        }

        Assert.Equal(400, buckets.Values.Sum());
        Assert.Equal(400, states.Select(state => state.Cik).Distinct(StringComparer.Ordinal).Count());

        // ---- the coverage concepts §3 asks for, measured over the sealed 400 -----------------------
        var covered = states.Where(state => state.FinancialObservations > 0).ToList();

        var coverage = new SortedDictionary<string, int>(StringComparer.Ordinal)
        {
            ["HasAdmissibleFinancialEvidence"] = covered.Count,
            ["HasUsableFinancialPeriods"] = covered.Count(state => state.DistinctAnnualRevenuePeriods > 0),
        };

        foreach (var attribute in FundamentalAttributes)
        {
            coverage[$"Has[{attribute}]"] = states.Count(state =>
                attributesByCik.TryGetValue(state.Cik, out var held) && held.Contains(attribute));
        }

        // The two bundles INT-1B's fundamental features actually need, as distinct concepts: a
        // margin needs an income statement, a liquidity ratio needs a balance sheet, and a member
        // that supports one and not the other is covered for one family and not the other.
        coverage["CanComputeIncomeStatementBundle"] = states.Count(state =>
            Holds(attributesByCik, state.Cik, FinancialFigures.Revenue)
            && Holds(attributesByCik, state.Cik, FinancialFigures.NetIncome));

        coverage["CanComputeBalanceSheetBundle"] = states.Count(state =>
            Holds(attributesByCik, state.Cik, FinancialFigures.CurrentAssets)
            && Holds(attributesByCik, state.Cik, FinancialFigures.CurrentLiabilities));

        coverage["FundamentalFeatureEligible"] = states.Count(state =>
            state.DistinctAnnualRevenuePeriods > 0);

        foreach (var entry in coverage)
        {
            _output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  {entry.Key} = {entry.Value}/400 SealedUniverseMembers " +
                $"({(entry.Value == 0 ? 0m : 100m * entry.Value / 400):N1}%)"));
        }

        var destination = Environment.GetEnvironmentVariable(OutputVariable);

        if (!string.IsNullOrWhiteSpace(destination))
        {
            await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(
                new
                {
                    Database = database,
                    SealedUniverseMembers = 400,
                    Buckets = buckets.OrderBy(b => b.Key, StringComparer.Ordinal)
                        .ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal),
                    Coverage = coverage,
                    DurableRawCompanyFactsSubjects = durableCiks.Count,
                    Members = states,
                },
                Format));

            _output.WriteLine($"written: {destination}");
        }
    }

    /// <summary>Whether this member holds at least one observation of an exact attribute.</summary>
    private static bool Holds(
        Dictionary<string, HashSet<string>> attributesByCik,
        string cik,
        string attribute) =>
        attributesByCik.TryGetValue(cik, out var held) && held.Contains(attribute);

    /// <summary>
    /// A CompanyFacts request needs a CIK and nothing else.
    /// </summary>
    /// <remarks>
    /// Not a ticker, not an exchange, not vendor readiness. That is why this stage can offer every
    /// sealed member the same acquisition opportunity even though only 355 of them are
    /// vendor-acquisition-ready.
    /// </remarks>
    private static bool IsTargetableCik(string cik) =>
        cik.Length == 10 && cik.All(char.IsAsciiDigit) && cik.TrimStart('0').Length > 0;

    /// <summary>Every subject the durable manifest holds SEC CompanyFacts bytes for.</summary>
    private static HashSet<string> DurableCompanyFactsSubjects()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            RawArchiveRoot.Anchor(), "declarations", "raw-evidence-manifest.json")));

        return manifest.RootElement
            .GetProperty("Objects")
            .EnumerateArray()
            .Where(o => o.GetProperty("Source").GetString() == "sec-edgar"
                && o.GetProperty("PayloadType").GetString() == "FinancialStatements")
            .Select(o => o.GetProperty("Subject").GetString() ?? string.Empty)
            .Where(subject => subject.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }
}
