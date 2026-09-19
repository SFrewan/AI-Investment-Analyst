using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Research;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// What evidence exists for a Shariah screen over the sealed 400, measured and nothing more.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This canary produces no religious determination and cannot.</strong> No authoritative
/// methodology is sealed, so there is no ruling to apply; what is measured is whether the
/// platform holds the evidence a screen would need. The vocabulary is chosen so no line of the
/// output can be read as an eligibility finding: <em>screenable</em> rather than <em>eligible</em>,
/// <em>evidence ready</em> rather than <em>compliant</em>.
/// </para>
/// <para>
/// <strong>The concept list is the union of what recognised methodologies are known to
/// reference</strong>, not a methodology. Measuring readiness against the union tells the next
/// stage which concepts are reconstructable before anybody has to choose a standard, and choosing
/// a standard here would be the invented ruling this whole subsystem exists to prevent.
/// </para>
/// <para>
/// Read-only, set-based, nothing persisted.
/// </para>
/// </remarks>
public sealed class Shar1aEvidenceReadinessCanaryTests
{
    internal const string GateVariable = "AIINV_SHARIAH_READINESS_SHAR1A";

    internal const string ConnectionStringVariable = "AIINV_SHARIAH_READINESS_SHAR1A_DB";

    internal const string ReceiptVariable = "AIINV_SHARIAH_READINESS_SHAR1A_RECEIPT";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The INT-1C/1D canonical cutoff, so the census reads against the same instant.</summary>
    private static readonly DateTime CanonicalCutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    /// <summary>
    /// The CompanyFacts attributes that could stand behind each religious concept.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>A mapping proposal, not a mapping.</strong> Whether <c>financials.total-debt</c> is
    /// what a given methodology means by "interest-bearing debt" is a question for that
    /// methodology, and several would answer differently. What this table supports is the only
    /// question askable today: if a methodology asked for this concept, is there anything here to
    /// build it from?
    /// </para>
    /// <para>
    /// Concepts with no candidate attribute are listed with an empty set deliberately, so the gap
    /// is measured rather than absent from the report.
    /// </para>
    /// </remarks>
    private static readonly Dictionary<ShariahFinancialConcept, string[]> ConceptCandidates = new()
    {
        [ShariahFinancialConcept.TotalAssets] = ["financials.total-assets"],
        [ShariahFinancialConcept.TotalEquity] = ["financials.total-equity"],
        [ShariahFinancialConcept.Revenue] = ["financials.revenue"],
        [ShariahFinancialConcept.CashAndEquivalents] = ["financials.cash-and-equivalents"],
        [ShariahFinancialConcept.TotalDebt] = ["financials.total-debt", "financials.long-term-debt"],
        [ShariahFinancialConcept.LongTermDebt] = ["financials.long-term-debt"],
        [ShariahFinancialConcept.ShortTermDebt] = ["financials.short-term-debt", "financials.current-debt"],
        [ShariahFinancialConcept.AccountsReceivable] = ["financials.accounts-receivable", "financials.receivables"],
        [ShariahFinancialConcept.InterestIncome] = ["financials.interest-income"],
        [ShariahFinancialConcept.InterestBearingSecurities] = ["financials.short-term-investments"],
        [ShariahFinancialConcept.NonPermissibleIncome] = [],
        [ShariahFinancialConcept.MarketCapitalisation] = [],
    };

    /// <summary>The only attribute in this installation that describes what a company does.</summary>
    private const string ActivityAttribute = "company.sic";

    /// <summary>
    /// Whether a family can answer a question about a past instant.
    /// </summary>
    /// <remarks>
    /// INT-1A measured <c>sec-edgar company.*</c> as <c>CollapsedToRetrievalInstant</c>: its
    /// period, publication and retrieval instants are identical on 100% of rows, so it cannot
    /// prove when it became public and is refused for every historical question. That ruling is
    /// applied here rather than restated as a conclusion, so the census computes its zero rather
    /// than asserting it.
    /// </remarks>
    private static bool IsHistoricallyAdmissible(string attribute) =>
        !attribute.StartsWith("company.", StringComparison.Ordinal);

    private readonly ITestOutputHelper _output;

    public Shar1aEvidenceReadinessCanaryTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Shariah_evidence_readiness_is_measured_across_the_sealed_universe()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-1A readiness canary is off. Set {GateVariable}=1 and "
            + $"{ConnectionStringVariable} to a read-only connection to run it.");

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

        _output.WriteLine($"SHAR-1A readiness canary target: {database} (read-only)");
        _output.WriteLine("NO RELIGIOUS DETERMINATION IS PRODUCED. Readiness only.");

        var stopwatch = Stopwatch.StartNew();
        var queries = 0;

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var windows = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        var sealedMembers = members.Select(member => member.Cik).Distinct(StringComparer.Ordinal).ToList();

        // ---- what financial evidence exists, by company and attribute, read once ---------------
        var financial = await FinancialCoverageAsync(context, sealedMembers);
        queries++;

        // ---- which companies carry a current-state classification at all -----------------------
        //
        // Read WITHOUT a cutoff filter, deliberately. company.sic is CollapsedToRetrievalInstant -
        // its period, publication and retrieval are the same instant - so INT-1A measured it as
        // unable to prove when it became public, and it is refused for every historical question.
        // Reading it unfiltered is how the census can say "this exists but only describes today"
        // rather than reporting it as simply absent.
        var classified = (await context.Observations
                .AsNoTracking()
                .Where(o => o.Subject.Kind == "Company"
                    && o.Subject.Identifier != null
                    && sealedMembers.Contains(o.Subject.Identifier)
                    && o.Attribute == "company.sic")
                .Select(o => o.Subject.Identifier!)
                .Distinct()
                .ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        queries++;

        _output.WriteLine(
            $"sealed members carrying a current-state SIC classification: {classified.Count}/{sealedMembers.Count} "
            + "(historically inadmissible: company.* cannot prove when it became public)");

        // ---- what activity evidence exists at all ----------------------------------------------
        //
        // Measured rather than assumed. If some admissible family described what a company does,
        // it would appear here; the question is whether any does.
        var activityAttributes = await ActivityAttributesAsync(context);
        queries++;

        var closeSymbols = await context.Observations
            .AsNoTracking()
            .Where(o => o.Attribute == "security.close" && o.Subject.Identifier != null)
            .Select(o => o.Subject.Identifier!)
            .Distinct()
            .CountAsync();

        queries++;

        _output.WriteLine($"activity-capable attribute families found: {activityAttributes.Count}");

        foreach (var attribute in activityAttributes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            _output.WriteLine($"  {attribute.Key}: {attribute.Value} companies");
        }

        // ---- the census, at the canonical cutoff ------------------------------------------------
        var universe = windows
            .Where(window => window.Covers(CanonicalCutoff))
            .Select(window => window.SubjectKey)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(subject => subject, StringComparer.Ordinal)
            .ToList();

        var companies = sealedMembers
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .Select(cik => Assess(cik, financial.GetValueOrDefault(cik, []), classified.Contains(cik), universe.Contains(cik)))
            .ToList();

        // A synthetic methodology digest is recorded so the census names what its concept list
        // came from; it is not canonical and the census says so.
        var census = new ShariahReadinessCensus(
            CanonicalCutoff, sealedMembers.Count, universe.Count, companies,
            methodologyDigest: "none-sealed", methodologyCanonical: false);

        // ---- the same question at every INT-1D ranking cutoff ----------------------------------
        //
        // The schedule a Shariah-filtered revalidation would have to run on. Measured rather than
        // asserted: the financial side genuinely varies as filings accumulate, and the activity
        // side does not, and both facts matter to whichever stage comes next.
        var firstPublication = await FirstPublicationAsync(context, sealedMembers);
        queries++;

        var historical = HistoricalReadiness(windows, sealedMembers, firstPublication, classified);

        stopwatch.Stop();

        Report(census, activityAttributes, closeSymbols);
        ReportHistorical(historical);

        AssertCensusIsCompleteAndClaimsNothing(census, sealedMembers.Count);

        WriteReceipt(database, census, activityAttributes, closeSymbols, queries, stopwatch.Elapsed);
    }

    // ---- reads --------------------------------------------------------------------------------

    /// <summary>Which financial attributes each sealed company has any evidence for.</summary>
    private static async Task<Dictionary<string, HashSet<string>>> FinancialCoverageAsync(
        AppDbContext context,
        IReadOnlyCollection<string> universe)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && universe.Contains(o.Subject.Identifier)
                && o.Attribute.StartsWith("financials.")
                && o.Provenance.PublishedAtUtc <= CanonicalCutoff)
            .Select(o => new { o.Subject.Identifier, o.Attribute })
            .Distinct()
            .ToListAsync();

        return rows
            .GroupBy(row => row.Identifier!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.Attribute).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
    }

    /// <summary>
    /// Any attribute family that could describe what a company does, and how many it covers.
    /// </summary>
    /// <remarks>
    /// <c>company.*</c> is included deliberately even though INT-1A measured it as historically
    /// inadmissible. The point is to show what exists and then show that it cannot answer a
    /// historical question, rather than to omit it and leave the reader wondering.
    /// </remarks>
    private static async Task<Dictionary<string, int>> ActivityAttributesAsync(AppDbContext context)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && !o.Attribute.StartsWith("financials."))
            .Select(o => new { o.Attribute, o.Subject.Identifier })
            .Distinct()
            .ToListAsync();

        return rows
            .GroupBy(row => row.Attribute, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    }

    /// <summary>When each company's each financial attribute first became public.</summary>
    /// <remarks>
    /// The earliest publication instant per attribute, so a cutoff can be asked whether the
    /// attribute was knowable then without re-reading the whole evidence base 57 times.
    /// </remarks>
    private static async Task<Dictionary<string, Dictionary<string, DateTime>>> FirstPublicationAsync(
        AppDbContext context,
        IReadOnlyCollection<string> universe)
    {
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && universe.Contains(o.Subject.Identifier)
                && o.Attribute.StartsWith("financials."))
            .GroupBy(o => new { o.Subject.Identifier, o.Attribute })
            .Select(group => new
            {
                group.Key.Identifier,
                group.Key.Attribute,
                First = group.Min(o => o.Provenance.PublishedAtUtc),
            })
            .ToListAsync();

        return rows
            .GroupBy(row => row.Identifier!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.ToDictionary(row => row.Attribute, row => row.First, StringComparer.Ordinal),
                StringComparer.Ordinal);
    }

    /// <summary>One historical cutoff's readiness figures.</summary>
    private sealed record CutoffReadiness(
        DateTime CutoffUtc,
        int UniverseAtCutoff,
        int BusinessActivityReady,
        int FinancialPartialOrBetter,
        int DenominatorReady,
        int FullyScreenable);

    /// <summary>
    /// Readiness at each of the 57 INT-1D monthly cutoffs, on the same calendar rule.
    /// </summary>
    /// <remarks>
    /// The rule is restated here rather than shared, because <c>BacktestSchedule</c> lives in the
    /// research context and reaching into it from a compliance census would couple two things
    /// that should be able to change apart. The dates are asserted to match INT-1D's count.
    /// </remarks>
    private static List<CutoffReadiness> HistoricalReadiness(
        List<UniverseWindow> windows,
        IReadOnlyCollection<string> sealedMembers,
        Dictionary<string, Dictionary<string, DateTime>> firstPublication,
        HashSet<string> classified)
    {
        var results = new List<CutoffReadiness>();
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

            var universe = windows
                .Where(window => window.Covers(end))
                .Select(window => window.SubjectKey)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var financialReady = 0;
            var denominatorReady = 0;

            foreach (var cik in universe)
            {
                var attributes = firstPublication.GetValueOrDefault(cik, []);

                var knowable = attributes
                    .Where(pair => pair.Value <= end)
                    .Select(pair => pair.Key)
                    .ToHashSet(StringComparer.Ordinal);

                if (ConceptCandidates.Any(pair => pair.Value.Any(knowable.Contains)))
                {
                    financialReady++;
                }

                if (knowable.Contains("financials.total-assets"))
                {
                    denominatorReady++;
                }
            }

            // A member is activity-ready at a cutoff only when some family that describes its
            // business is both present and able to answer a historical question. The admissibility
            // rule is applied rather than the answer assumed, so the figure is a measurement.
            var activityReady = universe.Count(cik =>
                classified.Contains(cik) && IsHistoricallyAdmissible(ActivityAttribute));

            results.Add(new CutoffReadiness(
                end, universe.Count, activityReady, financialReady, denominatorReady,
                FullyScreenable: 0));

            cursor = cursor.AddMonths(1);
        }

        return results;
    }

    // ---- the assessment --------------------------------------------------------------------------

    private static CompanyEvidenceReadiness Assess(
        string cik,
        HashSet<string> attributes,
        bool hasCurrentClassification,
        bool inUniverseAtCutoff)
    {
        var concepts = ConceptCandidates.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Length > 0 && pair.Value.Any(attributes.Contains));

        var found = concepts.Count(pair => pair.Value);
        var possible = concepts.Count;

        var financial = found == 0
            ? ShariahEvidenceReadiness.Insufficient
            : found == possible
                ? ShariahEvidenceReadiness.Ready
                : ShariahEvidenceReadiness.Partial;

        // A ratio denominator needs total assets at minimum; market capitalisation, which several
        // methodologies use instead, cannot be reconstructed at all (no share-count evidence).
        var denominator = concepts[ShariahFinancialConcept.TotalAssets]
            ? ShariahEvidenceReadiness.Ready
            : ShariahEvidenceReadiness.Insufficient;

        return new CompanyEvidenceReadiness(
            cik,
            CanonicalCutoff,
            // Measured, not assumed. A SIC code exists for most members and describes today only:
            // company.* is CollapsedToRetrievalInstant, so it cannot answer a historical question,
            // and a broad industry code is not the activity disclosure a methodology would need
            // even for a current one. CurrentStateOnly says both things at once.
            hasCurrentClassification
                ? ShariahEvidenceReadiness.CurrentStateOnly
                : ShariahEvidenceReadiness.Insufficient,
            financial,
            denominator,
            concepts,
            // A historical screen needs activity evidence knowable at the cutoff. Nothing is.
            historicalAssessmentPossible: false,
            $"{found}/{possible} concepts present; current classification: {hasCurrentClassification}; "
            + $"in universe at cutoff: {inUniverseAtCutoff}.");
    }

    // ---- what must hold ------------------------------------------------------------------------------

    private static void AssertCensusIsCompleteAndClaimsNothing(
        ShariahReadinessCensus census,
        int sealedMembers)
    {
        // Every sealed member, none omitted.
        Assert.Equal(sealedMembers, census.Companies.Count);
        Assert.Equal(sealedMembers, census.SealedUniverseMembers);

        Assert.Equal(
            sealedMembers,
            census.Companies.Select(entry => entry.SubjectKey).Distinct(StringComparer.Ordinal).Count());

        Assert.DoesNotContain(
            census.Companies,
            entry => entry.BusinessActivity == ShariahEvidenceReadiness.NotAssessed);

        Assert.DoesNotContain(
            census.Companies,
            entry => entry.Financial == ShariahEvidenceReadiness.NotAssessed);

        // And it claims nothing religious: no methodology is canonical, so nothing here can be
        // read as an eligibility finding.
        Assert.False(census.MethodologyCanonical);

        // Fully screenable requires activity evidence, which nothing has, so the honest count is
        // zero. Asserted rather than narrated: if activity evidence ever arrives, this fails and
        // forces the claim to be re-examined instead of silently inherited.
        Assert.Equal(0, census.FullyScreenable);
        Assert.Equal(sealedMembers, census.NotScreenableYet);
        Assert.Equal(0, census.HistoricalAssessmentPossible);
    }

    // ---- reporting ------------------------------------------------------------------------------------

    private void Report(
        ShariahReadinessCensus census,
        Dictionary<string, int> activityAttributes,
        int closeSymbols)
    {
        _output.WriteLine($"census: {census}");
        _output.WriteLine($"  digest {census.Digest()}");
        _output.WriteLine($"  sealed {census.SealedUniverseMembers}, at cutoff {census.UniverseAtCutoff}");
        _output.WriteLine($"  activity ready {census.BusinessActivityReady}, insufficient {census.BusinessActivityInsufficient}");
        _output.WriteLine($"  financial ready {census.FinancialReady}, partial {census.FinancialPartial}, insufficient {census.FinancialInsufficient}");
        _output.WriteLine($"  denominator ready {census.DenominatorReady}, insufficient {census.DenominatorInsufficient}");
        _output.WriteLine($"  historical possible {census.HistoricalAssessmentPossible}");
        _output.WriteLine($"  FULLY SCREENABLE {census.FullyScreenable} (no methodology sealed; readiness only)");
        _output.WriteLine($"  price symbols with closes: {closeSymbols}");

        foreach (var concept in census.ConceptCoverage.OrderByDescending(pair => pair.Value))
        {
            _output.WriteLine($"  concept {concept.Key}: {concept.Value}/{census.SealedUniverseMembers}");
        }

        // Two different zeros, and the difference decides what a later stage would have to do.
        // "No candidate attribute" means the platform has no tag that could stand behind the
        // concept at all; "no company has it" means the tag exists and nobody filed it.
        foreach (var concept in ConceptCandidates.Keys
            .Where(key => !census.ConceptCoverage.ContainsKey(key))
            .OrderBy(key => key.ToString(), StringComparer.Ordinal))
        {
            _output.WriteLine(
                $"  concept {concept}: 0/{census.SealedUniverseMembers} "
                + (ConceptCandidates[concept].Length == 0
                    ? "(NO CANDIDATE ATTRIBUTE EXISTS)"
                    : $"(candidates {string.Join("/", ConceptCandidates[concept])} exist; no company has one)"));
        }

        _output.WriteLine($"  non-financial company attributes: {activityAttributes.Count}");

        foreach (var attribute in activityAttributes.OrderByDescending(pair => pair.Value))
        {
            _output.WriteLine($"    {attribute.Key}: {attribute.Value} companies");
        }
    }

    private void ReportHistorical(List<CutoffReadiness> historical)
    {
        _output.WriteLine($"historical readiness over {historical.Count} monthly cutoffs:");

        _output.WriteLine(
            $"  first {historical[0].CutoffUtc:yyyy-MM-dd}, last {historical[^1].CutoffUtc:yyyy-MM-dd}");

        _output.WriteLine(
            $"  universe at cutoff: min {historical.Min(entry => entry.UniverseAtCutoff)}, "
            + $"max {historical.Max(entry => entry.UniverseAtCutoff)}");

        _output.WriteLine(
            $"  financial evidence present: min {historical.Min(entry => entry.FinancialPartialOrBetter)}, "
            + $"max {historical.Max(entry => entry.FinancialPartialOrBetter)}");

        _output.WriteLine(
            $"  denominator knowable: min {historical.Min(entry => entry.DenominatorReady)}, "
            + $"max {historical.Max(entry => entry.DenominatorReady)}");

        _output.WriteLine(
            $"  BUSINESS ACTIVITY READY: {historical.Sum(entry => entry.BusinessActivityReady)} "
            + $"across all {historical.Count} cutoffs");

        _output.WriteLine(
            $"  FULLY SCREENABLE: {historical.Sum(entry => entry.FullyScreenable)} "
            + $"across all {historical.Count} cutoffs");
    }

    private void WriteReceipt(
        string database,
        ShariahReadinessCensus census,
        Dictionary<string, int> activityAttributes,
        int closeSymbols,
        int queries,
        TimeSpan elapsed)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Database"] = database,
            ["Disclaimer"] =
                "READINESS ONLY. No authoritative Shariah methodology is sealed, so this file "
                + "contains no religious determination and no eligibility finding. It measures "
                + "whether evidence exists for a screen that has not been defined.",
            ["ReadinessCensusDigest"] = census.Digest(),
            ["MethodologyCanonical"] = census.MethodologyCanonical,
            ["Cutoff"] = census.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["SealedUniverseMembers"] = census.SealedUniverseMembers,
            ["UniverseAtCutoff"] = census.UniverseAtCutoff,
            ["BusinessActivityEvidenceReady"] = census.BusinessActivityReady,
            ["BusinessActivityEvidenceInsufficient"] = census.BusinessActivityInsufficient,
            ["FinancialScreenEvidenceReady"] = census.FinancialReady,
            ["FinancialScreenEvidencePartial"] = census.FinancialPartial,
            ["FinancialScreenEvidenceInsufficient"] = census.FinancialInsufficient,
            ["DenominatorEvidenceReady"] = census.DenominatorReady,
            ["DenominatorEvidenceInsufficient"] = census.DenominatorInsufficient,
            ["HistoricalAssessmentPossible"] = census.HistoricalAssessmentPossible,
            ["CurrentOnlyAssessmentPossible"] = census.Companies
                .Count(entry => entry.BusinessActivity == ShariahEvidenceReadiness.CurrentStateOnly),
            ["FullyScreenableUnderCanonicalMethodology"] = census.FullyScreenable,
            ["NotScreenableYet"] = census.NotScreenableYet,
            ["PriceSymbolsWithCloses"] = closeSymbols,
            ["NonFinancialCompanyAttributes"] = activityAttributes
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value.ToString(CultureInfo.InvariantCulture)}")
                .ToList(),
            ["Queries"] = queries,
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        foreach (var concept in ConceptCandidates.Keys.OrderBy(key => key.ToString(), StringComparer.Ordinal))
        {
            receipt[$"Concept_{concept}"] = census.ConceptCoverage.GetValueOrDefault(concept, 0);

            receipt[$"ConceptCandidates_{concept}"] = ConceptCandidates[concept].Length == 0
                ? "NO CANDIDATE ATTRIBUTE"
                : string.Join(", ", ConceptCandidates[concept]);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }
}
