using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Research;
using AI.Investment.Domain.Research.Features;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The INT-1B feature catalogue, end to end, against a real database, read-only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The point of this canary is the denominator, not the number.</strong> The sealed
/// universe has 400 members and the platform holds annual revenue for 37 of them, so every
/// fundamental feature here computes for a few dozen subjects. That is the honest result and the
/// canary is written so it cannot be presented as anything else: the universe is the sealed
/// manifest's 400 whatever the read returned, every subject gets a verdict, and both coverage
/// ratios are published side by side.
/// </para>
/// <para>
/// <strong>Read-only, and structurally so.</strong> The session is pinned to
/// <c>default_transaction_read_only=on</c> and the test asserts the server agrees. Nothing is
/// persisted: the run is a value, compared and written to a receipt, which is the INT-1B
/// persistence decision rather than an omission.
/// </para>
/// <para>
/// <strong>Three cutoffs, one definition.</strong> The same catalogue is run at an early, a middle
/// and the canonical INT-1A cutoff. The catalogue digest must be identical at all three - the
/// question did not change - while the input and result digests must differ, because what was
/// knowable did.
/// </para>
/// </remarks>
public sealed class Int1bFeatureCanaryTests
{
    internal const string GateVariable = "AIINV_FEATURE_CANARY_INT1B";

    internal const string ConnectionStringVariable = "AIINV_FEATURE_CANARY_INT1B_DB";

    internal const string ReceiptVariable = "AIINV_FEATURE_CANARY_INT1B_RECEIPT";

    /// <summary>The INT-1A canonical cutoff, so the two stages can be read against each other.</summary>
    private static readonly DateTime CanonicalCutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime EarlyCutoff = new(2022, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime MiddleCutoff = new(2023, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public Int1bFeatureCanaryTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// The admissibility rulings, as DOM-6A and INT-1A measured them against production.
    /// </summary>
    /// <remarks>
    /// Deliberately the same set the INT-1A canary uses, reached through that class rather than
    /// copied, so the two stages cannot come to disagree about which families may answer a
    /// historical question.
    /// </remarks>
    internal static EvidenceAdmissibility Admissibility() => ResearchCoverageCanaryTests.Admissibility();

    [SkippableFact]
    public async Task The_feature_canary_is_deterministic_and_reports_every_denominator()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1B feature canary is off. Set {GateVariable}=1 and {ConnectionStringVariable} "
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

        _output.WriteLine($"INT-1B feature canary target: {database} (read-only session confirmed)");

        // ---- the universes, from the sealed manifest ------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var windows = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        // Three populations, three names, and they are not the same number.
        //
        //   SealedUniverseMembers  - everyone the manifest names, at any time in the window: 400.
        //   UniverseAtCutoff       - those whose membership span covers the cutoff. Smaller, and
        //                            different at each cutoff, because members cease.
        //   EligibleForFeature     - those with the evidence a definition requires.
        //
        // The run's denominator is the second. Using the first would report a member who had
        // already ceased as a coverage failure, which is a statement about the calendar rather than
        // about the evidence; the first is still published beside it, because it is the figure the
        // sealed manifest is quoted by.
        var sealedMembers = members.Select(member => member.Cik).ToList();

        var securities = members
            .Where(member => member.Ready && member.Symbol is not null)
            .Select(member => member.Symbol!)
            .ToList();

        _output.WriteLine(
            $"sealed manifest: {sealedMembers.Count} members, {securities.Count} ready securities");

        // ---- how much evidence lies outside the universe ---------------------------------------
        //
        // Measured separately, and reported, because the reads below are universe-scoped for size.
        // Without it a reader would conclude the evidence base was as small as the overlap.
        var stopwatch = Stopwatch.StartNew();
        var queries = 0;

        var companySubjectsWithFinancials = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company" && o.Attribute.StartsWith("financials."))
            .Select(o => o.Subject.Identifier)
            .Distinct()
            .CountAsync();

        queries++;

        _output.WriteLine(
            $"company subjects with any financial evidence anywhere in the database: "
            + $"{companySubjectsWithFinancials}");

        // ---- the three company runs ---------------------------------------------------------------
        var runs = new List<CanaryRun>();

        foreach (var cutoff in new[] { EarlyCutoff, MiddleCutoff, CanonicalCutoff })
        {
            var universe = MembersAt(windows, cutoff);
            var candidates = await CompanyCandidatesAsync(context, universe, cutoff);

            queries++;

            var snapshot = Snapshot(cutoff, windows, candidates);

            var run = new FeatureEngine(ResearchFeatureCatalogue.Company).Run(
                new FeatureRunRequest(
                    KnowledgeCutoff.At(cutoff),
                    "sample400-2021-2026",
                    FeatureSubjectScope.Company,
                    universe),
                snapshot);

            runs.Add(new CanaryRun(cutoff, run, candidates.Count, snapshot.Count, sealedMembers.Count));

            Report(cutoff, run, candidates.Count, snapshot.Count, sealedMembers.Count);
        }

        var canonical = runs.Single(entry => entry.Cutoff == CanonicalCutoff).Run;

        // ---- determinism: the same question, asked again over the same evidence -----------------
        var canonicalUniverse = MembersAt(windows, CanonicalCutoff);
        var repeatCandidates = await CompanyCandidatesAsync(context, canonicalUniverse, CanonicalCutoff);

        queries++;

        var repeat = new FeatureEngine(ResearchFeatureCatalogue.Company.Reverse()).Run(
            new FeatureRunRequest(
                KnowledgeCutoff.At(CanonicalCutoff),
                "sample400-2021-2026",
                FeatureSubjectScope.Company,
                Enumerable.Reverse(canonicalUniverse).ToList()),
            Snapshot(CanonicalCutoff, windows, Enumerable.Reverse(repeatCandidates)));

        Assert.True(
            canonical.ReproducedBy(repeat),
            "a second run of the same question over the same evidence must reproduce it exactly");

        // ---- the security run, at the canonical cutoff only ---------------------------------------
        var closeCandidates = await SecurityCandidatesAsync(context, securities, CanonicalCutoff);

        queries++;

        var closeSnapshot = Snapshot(CanonicalCutoff, [], closeCandidates);

        var securityRun = new FeatureEngine(ResearchFeatureCatalogue.Security).Run(
            new FeatureRunRequest(
                KnowledgeCutoff.At(CanonicalCutoff),
                "sample400-2021-2026-ready",
                FeatureSubjectScope.Security,
                securities),
            closeSnapshot);

        Report(CanonicalCutoff, securityRun, closeCandidates.Count, closeSnapshot.Count, securities.Count);

        stopwatch.Stop();

        // ---- what must hold -----------------------------------------------------------------------
        AssertNoLeakage(runs);
        AssertDenominators(canonical, canonicalUniverse.Count, sealedMembers.Count);
        AssertCorporateActionRefusal(securityRun, securities.Count);

        var signals = ResearchSignalPrimitives.All
            .SelectMany(primitive => SignalPrimitiveEvaluator.Evaluate(primitive, canonical))
            .ToList();

        Assert.Equal(ResearchSignalPrimitives.All.Count * canonicalUniverse.Count, signals.Count);
        Assert.DoesNotContain(signals, signal => signal.Verdict == SignalVerdict.Unjudged);

        WriteReceipt(
            database, runs, securityRun, signals, companySubjectsWithFinancials, queries, stopwatch.Elapsed);
    }

    // ---- the reads ------------------------------------------------------------------------------------

    /// <summary>
    /// Every financial and profile observation for the sealed universe, in one set-based query.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One query for the whole universe rather than one per member: four hundred round trips to
    /// answer a single projection stops being merely slow at research scale.
    /// </para>
    /// <para>
    /// <c>company.sic</c> is fetched deliberately even though no feature reads it. It is the family
    /// INT-1A measured as historically inadmissible, and including it means the canary demonstrates
    /// the refusal firing against real rows rather than asserting that it would.
    /// </para>
    /// <para>
    /// Publication is bounded at the cutoff in the query as well as in the selector. The selector
    /// is the authority and is asserted below; this is a size bound, and applying it on
    /// <c>PublishedAtUtc</c> rather than on the period is the same rule, so it cannot exclude
    /// anything the selector would have admitted.
    /// </para>
    /// </remarks>
    private static async Task<List<ResearchCandidate>> CompanyCandidatesAsync(
        AppDbContext context,
        IReadOnlyCollection<string> universe,
        DateTime cutoff)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && universe.Contains(o.Subject.Identifier)
                && o.Provenance.PublishedAtUtc <= cutoff
                && (o.Attribute.StartsWith("financials.") || o.Attribute == "company.sic"))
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

        return rows.Select(row => Candidate(
            row.SourceId.Value, row.Identifier!, row.Attribute, row.SourceRecordId,
            row.AsOfUtc, row.PublishedAtUtc, row.Canonical)).ToList();
    }

    /// <summary>Every close knowable at the cutoff for the sealed ready securities, in one query.</summary>
    private static async Task<List<ResearchCandidate>> SecurityCandidatesAsync(
        AppDbContext context,
        IReadOnlyCollection<string> universe,
        DateTime cutoff)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Security"
                && o.Subject.Identifier != null
                && universe.Contains(o.Subject.Identifier)
                && o.Provenance.PublishedAtUtc <= cutoff
                && o.Attribute == "security.close")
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

        return rows.Select(row => Candidate(
            row.SourceId.Value, row.Identifier!, row.Attribute, row.SourceRecordId,
            row.AsOfUtc, row.PublishedAtUtc, row.Canonical)).ToList();
    }

    /// <summary>
    /// The portable identity of one datum: source, subject, attribute, period, source record.
    /// </summary>
    /// <remarks>
    /// No observation id and no surrogate. Two databases holding the same evidence produce the same
    /// identity for it, which is what makes the cross-environment comparison mean anything.
    /// </remarks>
    private static ResearchCandidate Candidate(
        string sourceId,
        string subject,
        string attribute,
        string? sourceRecordId,
        DateTime period,
        DateTime published,
        string value)
    {
        var periodText = period.ToString("O", CultureInfo.InvariantCulture);
        var record = sourceRecordId ?? "(none)";

        return new ResearchCandidate(
            SemanticIdentity: $"{sourceId}|{subject}|{attribute}|{periodText}|{record}",
            LogicalFactKey: $"{subject}|{attribute}|{periodText}",
            SubjectKey: subject,
            SourceId: sourceId,
            Attribute: attribute,
            PeriodUtc: period,
            PublishedAtUtc: published,
            ValueCanonical: value);
    }

    private static ResearchInputSnapshot Snapshot(
        DateTime cutoff,
        IReadOnlyList<UniverseWindow> windows,
        IEnumerable<ResearchCandidate> candidates)
    {
        var horizon = KnowledgeCutoff.At(cutoff);

        return ResearchInputSnapshot.From(
            horizon, PointInTimeSelector.Select(horizon, Admissibility(), windows, candidates));
    }

    /// <summary>The sealed members whose membership span covers this instant.</summary>
    private static List<string> MembersAt(IReadOnlyList<UniverseWindow> windows, DateTime cutoff) => windows
        .Where(window => window.Covers(cutoff))
        .Select(window => window.SubjectKey)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(subject => subject, StringComparer.Ordinal)
        .ToList();

    /// <summary>One canary run and the three populations it must be read against.</summary>
    private sealed record CanaryRun(
        DateTime Cutoff, FeatureRun Run, int Candidates, int Admitted, int SealedMembers);

    // ---- what must hold ---------------------------------------------------------------------------------

    /// <summary>
    /// Nothing a later cutoff could see reached an earlier one, and the question never changed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The catalogue digest is identical at all three cutoffs because the definitions do not depend
    /// on the cutoff; the input and result digests differ because the evidence does. A build where
    /// the result digest were also constant would be one whose features were not reading anything.
    /// </para>
    /// <para>
    /// <strong>Coverage is not required to grow, and here it does not.</strong> More time means
    /// more filings, so the admitted evidence count rises at every step - but the number of
    /// subjects a feature computes for falls, because members cease and leave the universe. Both
    /// movements are legitimate and they point in opposite directions, so the counts are reported
    /// rather than asserted to be monotonic.
    /// </para>
    /// <para>
    /// What is asserted is the invariant that cannot have exceptions: no included datum was
    /// published after the cutoff that admitted it.
    /// </para>
    /// </remarks>
    private void AssertNoLeakage(List<CanaryRun> runs)
    {
        var catalogues = runs.Select(entry => entry.Run.CatalogueDigest).Distinct(StringComparer.Ordinal);

        Assert.Single(catalogues);

        Assert.Equal(
            runs.Count,
            runs.Select(entry => entry.Run.InputDigest).Distinct(StringComparer.Ordinal).Count());

        Assert.Equal(
            runs.Count,
            runs.Select(entry => entry.Run.ResultDigest()).Distinct(StringComparer.Ordinal).Count());

        foreach (var entry in runs)
        {
            Assert.All(
                entry.Run.AllResults.Where(result => result.IsComputed),
                result => Assert.True(
                    result.EvidenceAvailableAtUtc <= entry.Cutoff,
                    $"{result.FeatureKey}[{result.SubjectKey}] rests on evidence published "
                    + $"{result.EvidenceAvailableAtUtc:O}, after the cutoff {entry.Cutoff:O}"));
        }

        // Admitted evidence rises with the cutoff, because time only adds filings. This one really
        // is monotonic and is asserted.
        var admitted = runs.Select(entry => entry.Admitted).ToList();

        Assert.Equal(admitted.OrderBy(count => count).ToList(), admitted);

        // Computed subject counts are reported rather than asserted: they move the other way as
        // members cease, and that is a fact about the universe rather than about the features.
        foreach (var feature in ResearchFeatureCatalogue.Company)
        {
            var counts = runs.Select(entry => entry.Run.Outcomes
                .Single(outcome => outcome.Definition.Key.Value == feature.Definition.Key.Value)
                .Coverage.Computed);

            _output.WriteLine($"  computed by cutoff, {feature.Definition.Key}: {string.Join(" -> ", counts)}");
        }

        foreach (var entry in runs)
        {
            _output.WriteLine(
                $"  universe at {entry.Cutoff:yyyy-MM-dd}: {entry.Run.Request.Universe.Count} of "
                + $"{entry.SealedMembers} sealed members; admitted evidence {entry.Admitted}");
        }
    }

    /// <summary>
    /// Every coverage figure names its base, and the three bases are three different numbers.
    /// </summary>
    private void AssertDenominators(FeatureRun run, int universeAtCutoff, int sealedMembers)
    {
        Assert.True(
            universeAtCutoff < sealedMembers,
            "the sealed manifest names members who had already ceased by this cutoff; if that stops "
            + "being true the two denominators have merged and this canary is proving less than it says");

        foreach (var outcome in run.Outcomes)
        {
            var coverage = outcome.Coverage;

            Assert.Equal(universeAtCutoff, coverage.UniverseAtCutoff);
            Assert.Equal(universeAtCutoff, outcome.Results.Count);
            Assert.Equal(universeAtCutoff, coverage.ByStatus.Values.Sum());
            Assert.Equal(0, coverage.ByStatus[FeatureStatus.Unjudged]);

            // Nobody is refused for being outside the universe, because the universe is now exactly
            // the members who were in it. The category still exists and is still reported at zero.
            Assert.Equal(0, coverage.ByStatus[FeatureStatus.OutsideUniverseAtCutoff]);

            Assert.Equal("UniverseAtCutoff", coverage.OfUniverse.DenominatorName);
            Assert.Equal("EligibleForFeature", coverage.OfEligible.DenominatorName);

            _output.WriteLine(
                $"  {coverage}, "
                + $"{CoverageRatio.Of(coverage.Computed, sealedMembers, "SealedUniverseMembers")}");
        }

        // The stage's own example: revenue is computable for a small minority, and that must be
        // what the report says rather than a coverage of the eligible subset.
        var revenue = run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.RevenueLatest.Value)
            .Coverage;

        Assert.True(revenue.Computed > 0, "the canary must compute revenue for someone");
        Assert.True(
            revenue.Computed < revenue.UniverseAtCutoff,
            "the sparse-coverage finding is the point of this canary; full coverage would mean the "
            + "universe or the evidence base had changed and the report needs rewriting");

        Assert.True(revenue.OfUniverse.Percent < revenue.OfEligible.Percent);
    }

    /// <summary>The split-sensitive feature refused for every subject, and computed for none.</summary>
    private void AssertCorporateActionRefusal(FeatureRun run, int universeSize)
    {
        var probe = run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.PriceChangeOneYear.Value);

        Assert.Equal(CorporateActionsDependency.Required, probe.Definition.CorporateActions);
        Assert.Equal(0, probe.Coverage.Computed);
        Assert.Equal(0, probe.Coverage.EligibleForFeature);
        Assert.Equal(universeSize, probe.Coverage.ByStatus[FeatureStatus.CorporateActionCoverageRequired]);

        _output.WriteLine($"  corporate-action refusal: {probe.Coverage}");

        // And the two split-insensitive market features did compute for someone, so the refusal is
        // about the dependency rather than about the evidence being absent.
        var sessions = run.Outcomes
            .Single(outcome => outcome.Definition.Key.Value == ResearchFeatureKeys.SessionsObserved.Value)
            .Coverage;

        Assert.True(sessions.Computed > 0, "the safe market features must compute for someone");
    }

    // ---- reporting -----------------------------------------------------------------------------------------

    private void Report(DateTime cutoff, FeatureRun run, int candidates, int admitted, int sealedMembers)
    {
        _output.WriteLine($"--- {run.Request.Scope} at {cutoff:yyyy-MM-dd}");
        _output.WriteLine(
            $"  candidates={candidates} admitted={admitted} "
            + $"universeAtCutoff={run.Request.Universe.Count} sealedMembers={sealedMembers}");
        _output.WriteLine($"  CatalogueDigest = {run.CatalogueDigest}");
        _output.WriteLine($"  InputDigest     = {run.InputDigest}");
        _output.WriteLine($"  ResultDigest    = {run.ResultDigest()}");
    }

    private void WriteReceipt(
        string database,
        List<CanaryRun> runs,
        FeatureRun securityRun,
        List<SignalPrimitiveResult> signals,
        int companySubjectsWithFinancials,
        int queries,
        TimeSpan elapsed)
    {
        var destination = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Database"] = database,
            ["CatalogueDigest"] = runs[0].Run.CatalogueDigest,
            ["SecurityCatalogueDigest"] = securityRun.CatalogueDigest,
            ["EvidenceSubjectsWithFinancialsAnywhere"] = companySubjectsWithFinancials,
            ["Queries"] = queries,
            ["ElapsedSeconds"] = Math.Round(elapsed.TotalSeconds, 2),
            ["FeatureEvaluations"] = runs.Sum(entry => entry.Run.AllResults.Count())
                + securityRun.AllResults.Count(),
            ["SignalEvaluations"] = signals.Count,
        };

        foreach (var entry in runs)
        {
            var key = entry.Cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            receipt[$"Company_{key}_InputDigest"] = entry.Run.InputDigest;
            receipt[$"Company_{key}_ResultDigest"] = entry.Run.ResultDigest();
            receipt[$"Company_{key}_Candidates"] = entry.Candidates;
            receipt[$"Company_{key}_Admitted"] = entry.Admitted;
            receipt[$"Company_{key}_UniverseAtCutoff"] = entry.Run.Request.Universe.Count;
            receipt[$"Company_{key}_SealedUniverseMembers"] = entry.SealedMembers;

            foreach (var outcome in entry.Run.Outcomes)
            {
                var name = outcome.Definition.Key.Value;
                var coverage = outcome.Coverage;

                receipt[$"Company_{key}_{name}_Computed"] = coverage.Computed;
                receipt[$"Company_{key}_{name}_Eligible"] = coverage.EligibleForFeature;
                receipt[$"Company_{key}_{name}_OfUniverseAtCutoff"] = coverage.OfUniverse.ToString();
                receipt[$"Company_{key}_{name}_OfEligible"] = coverage.OfEligible.ToString();

                receipt[$"Company_{key}_{name}_OfSealedMembers"] =
                    CoverageRatio.Of(coverage.Computed, entry.SealedMembers, "SealedUniverseMembers").ToString();

                foreach (var status in coverage.ByStatus.Where(status => status.Value > 0))
                {
                    receipt[$"Company_{key}_{name}_{status.Key}"] = status.Value;
                }
            }
        }

        receipt["Security_InputDigest"] = securityRun.InputDigest;
        receipt["Security_ResultDigest"] = securityRun.ResultDigest();
        receipt["Security_Universe"] = securityRun.Request.Universe.Count;

        foreach (var outcome in securityRun.Outcomes)
        {
            var name = outcome.Definition.Key.Value;

            receipt[$"Security_{name}_Computed"] = outcome.Coverage.Computed;
            receipt[$"Security_{name}_OfUniverse"] = outcome.Coverage.OfUniverse.ToString();

            foreach (var entry in outcome.Coverage.ByStatus.Where(status => status.Value > 0))
            {
                receipt[$"Security_{name}_{entry.Key}"] = entry.Value;
            }
        }

        foreach (var group in signals.GroupBy(signal => signal.SignalKey, StringComparer.Ordinal))
        {
            foreach (var verdict in Enum.GetValues<SignalVerdict>())
            {
                receipt[$"Signal_{group.Key}_{verdict}"] = group.Count(signal => signal.Verdict == verdict);
            }
        }

        File.WriteAllText(destination, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {destination}");
    }
}
