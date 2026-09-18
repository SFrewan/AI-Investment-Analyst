using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Research;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// INT-1A's vertical slice: a real point-in-time coverage question, answered from real evidence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Deliberately not an investment question.</strong> It asks how much of the sealed universe
/// had a revenue figure that was legitimately knowable at a stated instant - coverage and
/// availability, nothing that resembles a view. No return, no ranking, no score: the adjustment
/// semantics those would need have not been authorised, and a number produced without them would be
/// trusted anyway.
/// </para>
/// <para>
/// <strong>Two families on purpose.</strong> <c>financials.revenue</c> is admissible - its
/// publication instant is independently established, with a median lag of over a year behind the
/// period it describes. <c>company.sic</c> is not: DOM-6A measured all three of its timestamps
/// collapsing to one instant for every row, so it records when this system looked rather than when
/// the world could have known. Including a refused family in the canary is the point; a coverage
/// number that only ever saw admissible evidence would not demonstrate the refusal working.
/// </para>
/// <para>
/// <strong>Read-only, and structurally so.</strong> The session is pinned to
/// <c>default_transaction_read_only=on</c> and the test asserts the server agrees. Nothing is
/// persisted: the run is a value, returned and compared, which is the INT-1A persistence decision
/// rather than an omission.
/// </para>
/// </remarks>
public sealed class ResearchCoverageCanaryTests
{
    /// <summary>Set to <c>1</c> to run the canary.</summary>
    internal const string GateVariable = "AIINV_RESEARCH_CANARY_INT1A";

    /// <summary>The read-only connection the canary reads from.</summary>
    internal const string ConnectionStringVariable = "AIINV_RESEARCH_CANARY_INT1A_DB";

    /// <summary>Where the run's digests are written, so another environment can be compared to it.</summary>
    internal const string ReceiptVariable = "AIINV_RESEARCH_CANARY_INT1A_RECEIPT";

    /// <summary>The cutoff the canary stands at. Mid-2024: well inside the evidence window.</summary>
    private static readonly DateTime CutoffInstant = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public ResearchCoverageCanaryTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// The admissibility rulings, as DOM-6A and INT-1A measured them against production.
    /// </summary>
    /// <remarks>
    /// Written down rather than inferred at query time. The basis of each ruling is recorded so a
    /// later reader can re-measure it instead of taking it on trust, and an unlisted family is
    /// refused by the selector rather than assumed admissible.
    /// </remarks>
    internal static EvidenceAdmissibility Admissibility() => EvidenceAdmissibility.Of(
    [
        new EvidenceFamilyRuling(
            "sec-edgar",
            "financials.",
            PublicationSemantics.IndependentlyEstablished,
            "649,597 rows measured in production: zero with period, publication and retrieval equal; "
            + "median publication lag 60-419 days behind the period, across 3,245 distinct instants."),

        new EvidenceFamilyRuling(
            "sec-edgar",
            "filing.",
            PublicationSemantics.IndependentlyEstablished,
            "19,183 rows measured: zero with all three equal; median lag 2.49 days."),

        new EvidenceFamilyRuling(
            "eodhd-eod",
            "security.close",
            PublicationSemantics.IndependentlyEstablished,
            "405,898 rows measured: 100% with publication strictly between period and retrieval; "
            + "median lag 0.17 days, which is a daily close becoming public hours after the bar."),

        new EvidenceFamilyRuling(
            "sec-edgar",
            "company.",
            PublicationSemantics.CollapsedToRetrievalInstant,
            "6,439 rows measured: 100% have period, publication and retrieval identical. The SEC "
            + "submissions profile is a current-state snapshot with no publication concept, so the "
            + "timestamp records when this system looked, not when the fact became knowable."),
    ]);

    /// <summary>The canary's question, identical in every environment.</summary>
    internal static ResearchDefinition Definition() => new(
        "int1a-coverage-canary",
        "1",
        KnowledgeCutoff.At(CutoffInstant),
        "sample400-2021-2026",
        "point-in-time@1",
        "coverage@1",
        Admissibility(),
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attributes"] = "company.sic,financials.revenue",
            ["subject-kind"] = "Company",
        });

    /// <summary>The canary, end to end, twice, with the digests required to agree.</summary>
    [SkippableFact]
    public async Task The_coverage_canary_is_deterministic_and_refuses_what_it_cannot_prove()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1A research canary is off. Set {GateVariable}=1 and {ConnectionStringVariable} "
            + "to a read-only connection to run it.");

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

        _output.WriteLine($"INT-1A canary target: {database} (read-only session confirmed)");

        // ---- the universe, as at the cutoff ------------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var universe = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        _output.WriteLine($"universe members: {universe.Count}, "
            + $"in-universe at cutoff: {universe.Count(w => w.Covers(CutoffInstant))}");

        // ---- the candidates, read in one set-based query ------------------------------------
        var started = DateTime.UtcNow;
        var candidates = await CandidatesAsync(context);
        var readElapsed = DateTime.UtcNow - started;

        _output.WriteLine($"candidates read: {candidates.Count} in {readElapsed.TotalSeconds:N1}s");

        // ---- the run, twice, with everything incidental deliberately different ---------------
        var first = ResearchRun.Execute(
            Definition(), universe, candidates,
            Guid.NewGuid(), new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc));

        var second = ResearchRun.Execute(
            Definition(), universe, Enumerable.Reverse(candidates),
            Guid.NewGuid(), DateTime.UtcNow);

        Assert.NotEqual(first.RunId, second.RunId);
        Assert.NotEqual(first.ExecutedAtUtc, second.ExecutedAtUtc);
        Assert.True(first.ReproducedBy(second), "two runs of one definition must reproduce each other");

        // ---- what it found -------------------------------------------------------------------
        var result = first.Result;

        _output.WriteLine($"DefinitionDigest = {first.DefinitionDigest}");
        _output.WriteLine($"InputDigest      = {first.InputDigest}");
        _output.WriteLine($"ResultDigest     = {first.ResultDigest}");
        _output.WriteLine($"candidates={result.CandidatesConsidered} included={result.Included} "
            + $"subjects={result.SubjectsConsidered} withEvidence={result.SubjectsWithIncludedEvidence}");

        foreach (var entry in result.ByDecision.OrderBy(e => e.Key.ToString(), StringComparer.Ordinal))
        {
            _output.WriteLine($"  {entry.Key} = {entry.Value}");
        }

        // Every candidate is accounted for, and nothing is dropped.
        Assert.Equal(result.CandidatesConsidered, result.ByDecision.Values.Sum());
        Assert.Equal(candidates.Count, result.CandidatesConsidered);

        // The refused family really was refused: every company.* candidate, and only those.
        var unprovable = first.Selections
            .Where(s => s.Decision == PointInTimeDecision.ExcludedNoHistoricalAvailabilityProof)
            .ToList();

        Assert.All(unprovable, s => Assert.StartsWith("company.", s.Candidate.Attribute, StringComparison.Ordinal));
        Assert.NotEmpty(unprovable);

        // Nothing included was published after the cutoff. The invariant the whole stage exists for.
        Assert.All(
            first.Selections.Where(s => s.IsIncluded),
            s => Assert.True(s.Candidate.PublishedAtUtc <= CutoffInstant,
                $"{s.Candidate.SemanticIdentity} was published after the cutoff"));

        Assert.True(result.LatestKnowableAtCutoffUtc <= CutoffInstant);

        // Something was included, or the canary proves nothing about inclusion.
        Assert.True(result.Included > 0, "the canary must include some evidence");
        Assert.True(result.ByDecision[PointInTimeDecision.ExcludedAfterCutoff] > 0,
            "the canary must exclude some evidence as published after the cutoff");

        WriteReceipt(database, first, result, candidates.Count, readElapsed);
    }

    /// <summary>
    /// Reads the candidate evidence in one set-based query.
    /// </summary>
    /// <remarks>
    /// One query for the whole universe rather than one per member. A per-subject loop over 400
    /// members would be 400 round trips to answer a question that is a single projection, and at the
    /// size research universes reach that shape stops being merely slow.
    /// </remarks>
    private static async Task<List<ResearchCandidate>> CandidatesAsync(AppDbContext context)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && (o.Attribute == "financials.revenue" || o.Attribute == "company.sic"))
            .Select(o => new
            {
                o.Subject.Identifier,
                o.Attribute,
                o.Value.Canonical,
                o.Provenance.SourceId,
                o.Provenance.SourceRecordId,
                o.Provenance.AsOfUtc,
                o.Provenance.PublishedAtUtc,
            })
            .ToListAsync();

        return rows
            .Select(row =>
            {
                var period = row.AsOfUtc.ToString("O", CultureInfo.InvariantCulture);
                var record = row.SourceRecordId ?? "(none)";

                return new ResearchCandidate(
                    // The portable identity: source, subject, attribute, period, source record.
                    // No observation id, no surrogate, nothing this database assigned.
                    SemanticIdentity: $"{row.SourceId.Value}|{row.Identifier}|{row.Attribute}|{period}|{record}",

                    // The fact, independent of which version of it this is.
                    LogicalFactKey: $"{row.Identifier}|{row.Attribute}|{period}",

                    SubjectKey: row.Identifier ?? "(none)",
                    SourceId: row.SourceId.Value,
                    Attribute: row.Attribute,
                    PeriodUtc: row.AsOfUtc,
                    PublishedAtUtc: row.PublishedAtUtc,
                    ValueCanonical: row.Canonical);
            })
            .ToList();
    }

    private static void WriteReceipt(
        string database,
        ResearchRun run,
        ResearchCoverageResult result,
        int candidateCount,
        TimeSpan readElapsed)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Database"] = database,
            ["DefinitionDigest"] = run.DefinitionDigest,
            ["InputDigest"] = run.InputDigest,
            ["ResultDigest"] = run.ResultDigest,
            ["CandidatesConsidered"] = result.CandidatesConsidered,
            ["Included"] = result.Included,
            ["SubjectsConsidered"] = result.SubjectsConsidered,
            ["SubjectsWithIncludedEvidence"] = result.SubjectsWithIncludedEvidence,
            ["LatestKnowable"] = result.LatestKnowableAtCutoffUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "(none)",
            ["ManifestCount"] = run.Inputs.Count,
            ["ReadSeconds"] = Math.Round(readElapsed.TotalSeconds, 2),
        };

        foreach (var entry in result.ByDecision)
        {
            receipt["Decision_" + entry.Key] = entry.Value;
        }

        File.WriteAllText(
            path,
            JsonSerializer.Serialize(
                receipt.OrderBy(e => e.Key, StringComparer.Ordinal)
                    .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal),
                ReceiptFormat));
    }
}
