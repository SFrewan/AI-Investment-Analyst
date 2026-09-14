using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Coverage;

namespace AI.Investment.Api.Tests;

/// <summary>One sealed-universe member as Gate 6 measures it.</summary>
/// <param name="Cik">The member's CIK, the identity the manifest is keyed by.</param>
/// <param name="Ready">Whether the identity table marks it acquisition-ready.</param>
/// <param name="Symbol">The vendor symbol it was acquired under, when ready.</param>
/// <param name="SecurityKind">The identity table's security kind, when stated.</param>
/// <param name="SpanFrom">The later of the window start and its first cohort cut.</param>
/// <param name="SpanTo">The earlier of the window end and its last cohort cut.</param>
internal sealed record GateSixMember(
    string Cik,
    bool Ready,
    string? Symbol,
    string? SecurityKind,
    DateOnly SpanFrom,
    DateOnly SpanTo);

/// <summary>
/// The Gate 6 member list, built from the identity table and the sealed manifest - the one construction the sealed
/// post-batch review uses, in one place.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Moved, not rewritten.</strong> This is the body of <c>PostBatchReviewTests.MembersAsync</c>, which produced
/// the sealed 24 / 130 record. The review now delegates here, and the Fault[2]-faithful evaluation reads the same
/// list, so the two can never judge different members. Reading files only: no store, no provider.
/// </para>
/// </remarks>
internal static class GateSixMembership
{
    public static async Task<List<GateSixMember>> LoadAsync(DateTime windowStart, DateTime windowEnd)
    {
        using var identity = JsonDocument.Parse(await File.ReadAllTextAsync(
            Universe.RepositoryPath("artifacts", "universe", "identity-sample400.json")));

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(
            Universe.RepositoryPath("declarations", "universe-sample400-2021-2026.json")));

        var windowFrom = DateOnly.FromDateTime(windowStart);
        var windowTo = DateOnly.FromDateTime(windowEnd);

        var finalCut = manifest.RootElement
            .GetProperty("CohortCutDates")
            .EnumerateArray()
            .Select(c => c.GetString() ?? string.Empty)
            .OrderBy(c => c, StringComparer.Ordinal)
            .Last();

        var cohorts = manifest.RootElement
            .GetProperty("Members")
            .EnumerateArray()
            .ToDictionary(
                m => m.GetProperty("Cik").GetString() ?? string.Empty,
                m => m.GetProperty("Cohorts").EnumerateArray()
                    .Select(c => c.GetString() ?? string.Empty)
                    .OrderBy(c => c, StringComparer.Ordinal)
                    .ToList(),
                StringComparer.Ordinal);

        return identity.RootElement
            .GetProperty("Members")
            .EnumerateArray()
            .Select(m =>
            {
                var cik = m.GetProperty("Cik").GetString() ?? string.Empty;
                List<string> list = cohorts.TryGetValue(cik, out var c) ? c : [];

                var (spanFrom, spanTo) = MembershipSpan.Derive(
                    [.. list.Select(d => DateOnly.Parse(d, CultureInfo.InvariantCulture))],
                    DateOnly.Parse(finalCut, CultureInfo.InvariantCulture),
                    windowFrom,
                    windowTo);

                var ticker = m.TryGetProperty("Ticker", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;

                var isReady = m.TryGetProperty("Ready", out var r) && r.ValueKind == JsonValueKind.True;

                return new GateSixMember(
                    cik,
                    isReady,
                    isReady && ticker is not null ? AcquisitionPlanning.SymbolFor(ticker) : null,
                    m.TryGetProperty("SecurityKind", out var k) && k.ValueKind == JsonValueKind.String
                        ? k.GetString()
                        : null,
                    spanFrom,
                    spanTo);
            })
            .ToList();
    }
}
