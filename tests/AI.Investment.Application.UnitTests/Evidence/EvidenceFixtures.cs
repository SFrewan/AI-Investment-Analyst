using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;
using Xunit;

namespace AI.Investment.Application.UnitTests.Evidence;

/// <summary>
/// The two F6w fixtures, read from the repository: held 8-K-family pointers and the 23 breaches.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Archived data, copied verbatim, and only that.</strong> The pointer rows were extracted from
/// the six archived EDGAR submissions payloads (each verified against its SHA-256 before extraction);
/// the breaches are the characterisation's 23 refused session pairs. Neither file is evidence or a
/// declaration: they exist so selection tests run on the repository's real rows without reading build
/// output. The gated replay in the integration tests re-derives the pointer rows from the archive and
/// holds this file to them.
/// </para>
/// </remarks>
internal static class EvidenceFixtures
{
    public const string PointerFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/sec-8k-pointers-six-members.json";
    public const string BreachFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/gate6-breaches-six-members.json";

    public const string Qumu = "0000892482";
    public const string Lgiq = "0001335112";
    public const string Onem = "0001404123";
    public const string Ngm = "0001426332";
    public const string Sdc = "0001775625";
    public const string Shpw = "0001784851";

    private static readonly Lazy<IReadOnlyList<PointerRow>> Rows = new(LoadRows);
    private static readonly Lazy<IReadOnlyList<(string Label, string Class, BreachReference Breach)>> BreachRows = new(LoadBreaches);

    public static IReadOnlyList<PointerRow> PointerRows => Rows.Value;

    public static IReadOnlyList<(string Label, string Class, BreachReference Breach)> BreachEntries => BreachRows.Value;

    /// <summary>Every row the sealed eligibility rule accepts, parsed.</summary>
    public static IReadOnlyList<FilingPointer> EligiblePointers() =>
        PointerRows.Select(r => r.Parse()).Where(p => p.IsEligible).Select(p => p.Filing!).ToList();

    public static IEnumerable<BreachReference> BreachesOf(string cik) =>
        BreachEntries.Where(b => string.Equals(b.Breach.Cik, cik, StringComparison.Ordinal)).Select(b => b.Breach);

    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        Assert.True(directory is not null, $"No repository root was found above {AppContext.BaseDirectory}.");

        return directory!.FullName;
    }

    private static List<PointerRow> LoadRows()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), PointerFixture)));

        return document.RootElement.GetProperty("Pointers").EnumerateArray()
            .Select(p => new PointerRow(
                p.GetProperty("Cik").GetString()!,
                p.GetProperty("AccessionNumber").GetString()!,
                p.GetProperty("Form").GetString()!,
                p.GetProperty("FilingDate").GetString()!,
                p.GetProperty("ReportDate").GetString()!,
                p.GetProperty("AcceptanceDateTime").GetString()!,
                p.GetProperty("Items").GetString()!,
                p.GetProperty("PrimaryDocument").GetString()!))
            .ToList();
    }

    private static List<(string Label, string Class, BreachReference Breach)> LoadBreaches()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), BreachFixture)));

        return document.RootElement.GetProperty("Breaches").EnumerateArray()
            .Select(b => (
                b.GetProperty("Label").GetString()!,
                b.GetProperty("Class").GetString()!,
                new BreachReference(
                    b.GetProperty("Cik").GetString()!,
                    b.GetProperty("SeriesKey").GetString()!,
                    ContentHash.Create(b.GetProperty("SeriesPayloadSha256").GetString()!),
                    DateOnly.Parse(b.GetProperty("From").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                    DateOnly.Parse(b.GetProperty("To").GetString()!, System.Globalization.CultureInfo.InvariantCulture))))
            .ToList();
    }
}

/// <summary>One pointer row exactly as the archived index stated it.</summary>
internal sealed record PointerRow(
    string Cik,
    string AccessionNumber,
    string Form,
    string FilingDate,
    string ReportDate,
    string AcceptanceDateTime,
    string Items,
    string PrimaryDocument)
{
    public FilingPointerParse Parse() =>
        FilingPointer.Parse(Cik, AccessionNumber, PrimaryDocument, Form, FilingDate, ReportDate, AcceptanceDateTime, Items);
}
