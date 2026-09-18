using System.Globalization;
using System.Text;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// What evidence a database actually holds, per source and per attribute, read-only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>INT-1B §7 requires the feature catalogue to be derived from the evidence rather than
/// from a wish list.</strong> A catalogue chosen from a textbook computes nothing here: the platform
/// stores fifteen financial line items with very different coverage, and which of them exist for how
/// many subjects decides which features can honestly be offered at all. So this runs first, and its
/// output is the input to the catalogue decision.
/// </para>
/// <para>
/// It is a diagnostic, not a gate. It asserts only what would make its own numbers meaningless - a
/// read-only session, and a non-empty result - and otherwise reports. Asserting particular counts
/// would make an ordinary evidence backfill look like a regression.
/// </para>
/// </remarks>
public sealed class Int1bEvidenceInventoryTests
{
    internal const string GateVariable = "AIINV_FEATURE_INVENTORY_INT1B";

    internal const string ConnectionStringVariable = "AIINV_FEATURE_INVENTORY_INT1B_DB";

    /// <summary>Where the inventory is written, so the catalogue decision can cite it.</summary>
    internal const string ReportVariable = "AIINV_FEATURE_INVENTORY_INT1B_REPORT";

    /// <summary>One row of the inventory: a source, an attribute, and how much of it there is.</summary>
    private sealed record InventoryRow(
        string SourceId,
        string Attribute,
        string SubjectKind,
        string ValueKind,
        long Rows,
        long Subjects,
        long Periods,
        DateTime EarliestPeriod,
        DateTime LatestPeriod,
        DateTime EarliestPublication,
        DateTime LatestPublication);

    private readonly ITestOutputHelper _output;

    public Int1bEvidenceInventoryTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task The_evidence_inventory_is_readable_and_reported()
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

        var database = await context.Database
            .SqlQueryRaw<string>("select current_database() as \"Value\"").SingleAsync();

        var rows = await ReadInventoryAsync(context);

        Assert.NotEmpty(rows);

        var report = Render(database, rows);

        foreach (var line in report.Split('\n'))
        {
            _output.WriteLine(line.TrimEnd('\r'));
        }

        var destination = Environment.GetEnvironmentVariable(ReportVariable);

        if (!string.IsNullOrWhiteSpace(destination))
        {
            await File.WriteAllTextAsync(destination, report);
            _output.WriteLine($"written: {destination}");
        }
    }

    /// <summary>The whole inventory in one statement.</summary>
    /// <remarks>
    /// Read through the raw connection rather than through LINQ. The projection wants three
    /// <c>count(distinct ...)</c> aggregates beside a four-column grouping, and the translation of
    /// that shape is neither obvious nor stable - the LINQ form emitted <c>count(distinct *)</c>
    /// here. It is a single statement either way; this is the statement actually sent.
    /// </remarks>
    private static async Task<List<InventoryRow>> ReadInventoryAsync(AppDbContext context)
    {
        const string Inventory = """
            select source_id,
                   attribute,
                   subject_kind,
                   value_kind,
                   count(*)                           as rows_held,
                   count(distinct subject_identifier) as subjects,
                   count(distinct as_of_utc)          as periods,
                   min(as_of_utc)                     as earliest_period,
                   max(as_of_utc)                     as latest_period,
                   min(published_at_utc)              as earliest_publication,
                   max(published_at_utc)              as latest_publication
            from observations
            group by source_id, attribute, subject_kind, value_kind
            order by source_id, rows_held desc, attribute
            """;

        var rows = new List<InventoryRow>();
        var connection = context.Database.GetDbConnection();

        await context.Database.OpenConnectionAsync();

        try
        {
            await using var command = connection.CreateCommand();

            command.CommandText = Inventory;

            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                rows.Add(new InventoryRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetDateTime(7),
                    reader.GetDateTime(8),
                    reader.GetDateTime(9),
                    reader.GetDateTime(10)));
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }

        return rows;
    }

    private static string Render(string database, List<InventoryRow> rows)
    {
        var report = new StringBuilder();

        report.Append(CultureInfo.InvariantCulture, $"# INT-1B evidence inventory - {database}\n\n");
        report.Append("| source | attribute | subject/value | rows | subjects | periods | period range | publication range |\n");
        report.Append("| --- | --- | --- | ---: | ---: | ---: | --- | --- |\n");

        foreach (var row in rows)
        {
            report.Append(string.Create(
                CultureInfo.InvariantCulture,
                $"| `{row.SourceId}` | `{row.Attribute}` | {row.SubjectKind}/{row.ValueKind} | {row.Rows} | "
                + $"{row.Subjects} | {row.Periods} | {row.EarliestPeriod:yyyy-MM-dd}..{row.LatestPeriod:yyyy-MM-dd} | "
                + $"{row.EarliestPublication:yyyy-MM-dd}..{row.LatestPublication:yyyy-MM-dd} |\n"));
        }

        return report.ToString();
    }
}
