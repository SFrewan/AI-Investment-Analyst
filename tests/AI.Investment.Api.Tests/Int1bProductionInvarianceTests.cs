using System.Text.Json;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Production is still exactly what DOM-6A sealed, measured rather than assumed.
/// </summary>
/// <remarks>
/// <para>
/// <strong>INT-1B forbids every production write, so the claim needs evidence rather than an
/// argument.</strong> The stage adds a feature layer that reads production at three cutoffs and in
/// two scopes; "it only reads" is exactly the sort of statement that is true of the code as
/// written and false of the code as deployed. So the row counts are read back from a cold,
/// read-only session and compared to the sealed baseline declaration, field by field.
/// </para>
/// <para>
/// The baseline file is the authority, not a constant copied into this test. A future stage that
/// legitimately changes production changes that declaration, and this test follows it - which is
/// the difference between an invariance check and a frozen assertion nobody can update honestly.
/// </para>
/// </remarks>
public sealed class Int1bProductionInvarianceTests
{
    internal const string GateVariable = "AIINV_PRODUCTION_INVARIANCE_INT1B";

    internal const string ConnectionStringVariable = "AIINV_PRODUCTION_INVARIANCE_INT1B_DB";

    /// <summary>
    /// The current sealed baseline. Advances when a stage legitimately changes production.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It was <c>production-baseline-dom6a.json</c> until INT-1C′R, which acquired authoritative
    /// CompanyFacts evidence for all 400 sealed members and ingested the 363 that had no figures -
    /// taking observations from 1,081,212 to 1,514,464. That is the one change this test is meant
    /// to follow rather than fail on: DOM-6A is preserved unchanged as the record of what
    /// production was, and the successor records what it is.
    /// </para>
    /// <para>
    /// Repointing is the honest move only because the declaration is sealed and reviewable. The
    /// test still asserts that production matches a figure somebody committed on purpose; what it
    /// never does is take its expectation from the database it is checking.
    /// </para>
    /// </remarks>
    private const string BaselinePath = "declarations/production-baseline-int1c-prime-rerun.json";

    private readonly ITestOutputHelper _output;

    public Int1bProductionInvarianceTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Production_still_matches_the_sealed_dom6a_baseline()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1B production invariance check is off. Set {GateVariable}=1 and "
            + $"{ConnectionStringVariable} to a read-only connection to run it.");

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;

        Assert.Contains("default_transaction_read_only=on", connectionString, StringComparison.OrdinalIgnoreCase);

        using var baseline = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(RawArchiveRoot.Anchor(), BaselinePath)));

        var expected = baseline.RootElement.GetProperty("RowCounts");

        await using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
            new ScopedWriteAuthorization());

        Assert.Equal(
            "on",
            await context.Database.SqlQueryRaw<string>(
                "select current_setting('transaction_read_only') as \"Value\"").SingleAsync());

        var database = await context.Database
            .SqlQueryRaw<string>("select current_database() as \"Value\"").SingleAsync();

        _output.WriteLine($"INT-1B production invariance target: {database} (read-only session confirmed)");

        var measured = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["Companies"] = await context.Companies.AsNoTracking().LongCountAsync(),
            ["Securities"] = await context.Securities.AsNoTracking().LongCountAsync(),
            ["CorporateActions"] = await context.CorporateActions.AsNoTracking().LongCountAsync(),
            ["Determinations"] = await context.Determinations.AsNoTracking().LongCountAsync(),
            ["Observations"] = await context.Observations.AsNoTracking().LongCountAsync(),
        };

        var migrations = (await context.Database.GetAppliedMigrationsAsync()).ToList();

        _output.WriteLine($"migrations applied: {migrations.Count}, last {migrations[^1]}");

        Assert.Equal(baseline.RootElement.GetProperty("Schema_").GetProperty("Migrations").GetInt32(), migrations.Count);

        Assert.Equal(
            baseline.RootElement.GetProperty("Schema_").GetProperty("LastMigrationId").GetString(),
            migrations[^1]);

        foreach (var entry in measured)
        {
            var sealedCount = expected.GetProperty(entry.Key).GetInt64();

            _output.WriteLine($"  {entry.Key}: sealed {sealedCount}, measured {entry.Value}");

            Assert.True(
                sealedCount == entry.Value,
                $"{entry.Key} is {entry.Value}; the DOM-6A baseline sealed {sealedCount}. INT-1B "
                + "forbids every production write, so any difference is a defect in this stage "
                + "rather than a figure to update.");
        }
    }
}
