using System.Globalization;
using System.Text;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// How much of the sealed 400-member universe each evidence attribute actually covers.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is the denominator question INT-1B §5 is built around.</strong> The inventory says
/// <c>financials.revenue</c> exists for 397 distinct subjects; the INT-1A canary found revenue for
/// 37 of the 400 sealed universe members. Both can be true - the evidence base is wider than the
/// universe - but which one is true decides whether a feature computed for a few dozen members is a
/// data gap or a join defect, and nothing about the two numbers on their own says which.
/// </para>
/// <para>
/// So this measures the intersection directly, per attribute, against the sealed manifest's own
/// CIKs. Read-only, one statement, and it reports rather than asserts a particular figure: the
/// count is a property of the evidence base, not of the code.
/// </para>
/// </remarks>
public sealed class Int1bUniverseEvidenceOverlapTests
{
    internal const string GateVariable = "AIINV_FEATURE_INVENTORY_INT1B";

    internal const string ConnectionStringVariable = "AIINV_FEATURE_INVENTORY_INT1B_DB";

    internal const string ReportVariable = "AIINV_FEATURE_OVERLAP_INT1B_REPORT";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;

    public Int1bUniverseEvidenceOverlapTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task The_universe_overlap_per_attribute_is_measured_and_reported()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1B evidence inventory is off. Set {GateVariable}=1 and {ConnectionStringVariable}.");

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;

        Assert.Contains("default_transaction_read_only=on", connectionString, StringComparison.OrdinalIgnoreCase);

        await using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
            new ScopedWriteAuthorization());

        Assert.Equal(
            "on",
            await context.Database.SqlQueryRaw<string>(
                "select current_setting('transaction_read_only') as \"Value\"").SingleAsync());

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);
        var universe = members.Select(m => m.Cik).ToHashSet(StringComparer.Ordinal);

        _output.WriteLine($"sealed universe members: {universe.Count}");
        _output.WriteLine($"first five CIKs: {string.Join(", ", universe.Take(5))}");

        // Subject identifier and attribute for every Company observation, one statement.
        var pairs = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company")
            .Select(o => new { o.Subject.Identifier, o.Attribute })
            .Distinct()
            .ToListAsync();

        var observedSubjects = pairs
            .Select(p => p.Identifier)
            .Where(identifier => identifier is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        _output.WriteLine($"distinct Company subject identifiers: {observedSubjects.Count}");
        _output.WriteLine($"first five identifiers: {string.Join(", ", observedSubjects.Take(5))}");

        var securitySubjects = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Security")
            .Select(o => o.Subject.Identifier)
            .Distinct()
            .ToListAsync();

        _output.WriteLine($"distinct Security subject identifiers: {securitySubjects.Count}");
        _output.WriteLine($"first ten: {string.Join(", ", securitySubjects.Order(StringComparer.Ordinal).Take(10))}");

        var inUniverse = observedSubjects.Count(identifier => universe.Contains(identifier!));

        _output.WriteLine($"identifiers that are sealed universe CIKs: {inUniverse}");

        var report = new StringBuilder();

        report.Append(CultureInfo.InvariantCulture,
            $"# INT-1B universe / evidence overlap\n\nSealed universe members: {universe.Count}. "
            + $"Distinct Company subject identifiers in evidence: {observedSubjects.Count}, of which "
            + $"{inUniverse} are sealed universe CIKs.\n\n");

        report.Append("| attribute | subjects with evidence | of which in the sealed universe | universe coverage |\n");
        report.Append("| --- | ---: | ---: | ---: |\n");

        foreach (var group in pairs
            .GroupBy(p => p.Attribute, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var subjects = group.Select(p => p.Identifier).Distinct(StringComparer.Ordinal).ToList();
            var overlap = subjects.Count(identifier => identifier is not null && universe.Contains(identifier));

            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"| `{group.Key}` | {subjects.Count} | {overlap} | {overlap}/{universe.Count} "
                + $"({(universe.Count == 0 ? 0m : 100m * overlap / universe.Count):N1}%) |\n");

            report.Append(line);
            _output.WriteLine(line.TrimEnd('\n'));
        }

        var destination = Environment.GetEnvironmentVariable(ReportVariable);

        if (!string.IsNullOrWhiteSpace(destination))
        {
            await File.WriteAllTextAsync(destination, report.ToString());
            _output.WriteLine($"written: {destination}");
        }

        Assert.NotEmpty(pairs);
    }
}
