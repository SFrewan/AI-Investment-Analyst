using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Research;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Compliance;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// What the sealed AAOIFI methodology could actually decide today, measured rule by rule.
/// </summary>
/// <remarks>
/// <para>
/// <strong>SHAR-1A measured readiness against a union of concepts; this measures it against a
/// ruling.</strong> That is the difference sealing a source makes. The concept list here is not
/// chosen: it is read off
/// <c>declarations/shariah-methodology-aaoifi-ss21.json</c>, which is verified against the
/// content digests of the official AAOIFI PDFs before a single figure is computed. If a clause is
/// retranscribed, this census changes with it.
/// </para>
/// <para>
/// <strong>It still produces no religious determination.</strong> A methodology now exists, so the
/// honest report is no longer "there is no ruling to apply" but "here is the ruling, and here is
/// precisely why it cannot be applied to anything yet". The census reports data blocks and
/// interpretation blocks separately, because acquiring data would clear one and only a scholar can
/// clear the other.
/// </para>
/// <para>
/// <strong>Nothing here is hard-coded to zero.</strong> Every count is computed from the evidence
/// base and then asserted, so the day evidence arrives that would make a rule decidable, this
/// fails loudly rather than letting a stale zero be inherited by a stage that acts on it.
/// </para>
/// <para>
/// Read-only, set-based, nothing persisted, gated off by default.
/// </para>
/// </remarks>
public sealed class Shar1bAaoifiApplicabilityCanaryTests
{
    internal const string GateVariable = "AIINV_SHARIAH_APPLICABILITY_SHAR1B";

    internal const string ConnectionStringVariable = "AIINV_SHARIAH_APPLICABILITY_SHAR1B_DB";

    internal const string ReceiptVariable = "AIINV_SHARIAH_APPLICABILITY_SHAR1B_RECEIPT";

    /// <summary>Where the copyrighted official sources are kept, outside the repository.</summary>
    internal const string DurableStoreVariable = "AIINV_SHARIAH_SOURCE_STORE";

    private const string DefaultStore = @"C:\AIInvestmentEvidence\shariah\aaoifi";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The INT-1C/1D canonical cutoff, so this reads against the same instant.</summary>
    private static readonly DateTime CanonicalCutoff = new(2024, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    /// <summary>
    /// The CompanyFacts attributes that could stand behind each concept AAOIFI's clauses name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>A mapping proposal, not a mapping</strong>, exactly as in SHAR-1A. Whether
    /// <c>financials.revenue</c> is what clause 3/4/4 means by "the total income of the
    /// corporation" is an accounting-mapping question the declaration records as REVIEW-5 and
    /// does not answer. What this table supports is the prior question: if the clause asked for
    /// this concept, is there anything here to build it from?
    /// </para>
    /// <para>
    /// Two concepts have no candidate at all, and the empty set is the finding.
    /// <c>NonPermissibleIncome</c> has no accounting tag that isolates it - clause 3/4/4 itself
    /// anticipates this. <c>MarketCapitalisation</c> cannot be reconstructed because no
    /// share-count evidence exists, and price alone is not capitalisation.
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
    /// INT-1A measured <c>sec-edgar company.*</c> as <c>CollapsedToRetrievalInstant</c>. The rule
    /// is applied here rather than its answer asserted, so the census computes its zero.
    /// </remarks>
    private static bool IsHistoricallyAdmissible(string attribute) =>
        !attribute.StartsWith("company.", StringComparison.Ordinal);

    private readonly ITestOutputHelper _output;

    public Shar1bAaoifiApplicabilityCanaryTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Aaoifi_applicability_is_measured_rule_by_rule_over_the_sealed_universe()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-1B applicability canary is off. Set {GateVariable}=1 and "
            + $"{ConnectionStringVariable} to a read-only connection to run it.");

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;

        Assert.Contains("default_transaction_read_only=on", connectionString, StringComparison.OrdinalIgnoreCase);

        // ---- the methodology, from the declaration, verified against the real documents --------
        //
        // Deliberately before any database work. A census that measured against rules whose
        // source could not be produced would be measuring against nothing.
        var methodology = SealFromStore();

        Assert.True(methodology.IsCanonical);

        _output.WriteLine($"methodology: {methodology}");
        _output.WriteLine($"  digest {methodology.Digest()}");
        _output.WriteLine($"  source {methodology.Source!.ContentDigest}");
        _output.WriteLine("NO RELIGIOUS DETERMINATION IS PRODUCED. Applicability only.");

        await using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
            new ScopedWriteAuthorization());

        Assert.Equal(
            "on",
            await context.Database.SqlQueryRaw<string>(
                "select current_setting('transaction_read_only') as \"Value\"").SingleAsync());

        var database = await context.Database
            .SqlQueryRaw<string>("select current_database() as \"Value\"").SingleAsync();

        _output.WriteLine($"SHAR-1B applicability canary target: {database} (read-only)");

        var stopwatch = Stopwatch.StartNew();
        var queries = 0;

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var windows = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        var sealedMembers = members
            .Select(member => member.Cik)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();

        var firstPublication = await FirstPublicationAsync(context, sealedMembers);
        queries++;

        var classified = (await context.Observations
                .AsNoTracking()
                .Where(o => o.Subject.Kind == "Company"
                    && o.Subject.Identifier != null
                    && sealedMembers.Contains(o.Subject.Identifier)
                    && o.Attribute == ActivityAttribute)
                .Select(o => o.Subject.Identifier!)
                .Distinct()
                .ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        queries++;

        // ---- §6: the sealed 400, rule by rule, at the canonical cutoff -------------------------
        var sealedCensus = CensusOverSealedMembers(
            methodology, sealedMembers, firstPublication, classified, CanonicalCutoff);

        ReportSealedCensus(sealedCensus);

        // ---- §10: exact coverage of every concept the executable ratio rules need --------------
        var conceptCoverage = ConceptCoverage(methodology, sealedMembers, firstPublication, CanonicalCutoff);

        ReportConceptCoverage(conceptCoverage, sealedMembers.Count);

        // ---- §7: every rule, at every one of the 57 INT-1D cutoffs -----------------------------
        var cutoffs = MonthlyCutoffs();

        Assert.Equal(57, cutoffs.Count);

        var historical = cutoffs
            .Select(cutoff => MeasureCutoff(methodology, windows, firstPublication, classified, cutoff))
            .ToList();

        var historicalDigest = HistoricalDigest(methodology, historical);

        stopwatch.Stop();

        ReportHistorical(historical, historicalDigest);

        AssertNothingIsDecidableAndNothingIsClaimed(methodology, sealedCensus, historical);

        WriteReceipt(
            database, methodology, sealedCensus, conceptCoverage, historical, historicalDigest,
            queries, stopwatch.Elapsed);
    }

    // ---- the measurement -------------------------------------------------------------------------

    /// <summary>
    /// How completely one rule's inputs exist across a population.
    /// </summary>
    /// <param name="RuleKey">The rule, by its declared key.</param>
    /// <param name="Clause">The AAOIFI clause it was transcribed from.</param>
    /// <param name="Kind">Whether it is a financial screen or a business-activity rule.</param>
    /// <param name="Executable">Whether the clause is mechanically transcribed at all.</param>
    /// <param name="InputsReady">Members holding every concept the rule needs.</param>
    /// <param name="InputsPartial">Members holding some but not all of them.</param>
    /// <param name="InputsMissing">Members holding none of them.</param>
    /// <param name="Refused">
    /// Members the rule refuses outright because it is not executable. Either the whole population
    /// or none of it, and kept separate from the input counts because a scholar clears this and
    /// data acquisition does not.
    /// </param>
    /// <param name="Decidable">Inputs ready <em>and</em> executable. The only count that matters.</param>
    /// <param name="BlockingConcepts">Concepts nobody in the population holds.</param>
    private sealed record RuleApplicability(
        string RuleKey,
        string Clause,
        string Kind,
        bool Executable,
        int InputsReady,
        int InputsPartial,
        int InputsMissing,
        int Refused,
        int Decidable,
        IReadOnlyList<string> BlockingConcepts);

    /// <summary>The whole sealed universe, rule by rule, at one instant.</summary>
    private sealed record SealedCensus(
        DateTime CutoffUtc,
        int SealedUniverseMembers,
        int BusinessActivityRuleInputsReady,
        int BusinessActivityRuleInputsPartial,
        int BusinessActivityRuleInputsMissing,
        int AllFinancialRulesReady,
        int CurrentAssessmentDataReady,
        int HistoricalAssessmentDataReady,
        int FullyScreenable,
        int ReviewRequiredBecauseMethodologyInterpretation,
        int NotScreenable,
        IReadOnlyList<RuleApplicability> Rules);

    /// <summary>What the methodology could decide at one historical cutoff.</summary>
    private sealed record CutoffApplicability(
        DateTime CutoffUtc,
        int UniverseAtCutoff,
        int BusinessActivityEvidenceReady,
        int Rule342InputReady,
        int Rule344InputReady,
        int AllExecutableFinancialRulesReady,
        int FullyScreenable,
        int RefusedForBusinessEvidence,
        int RefusedForFinancialEvidence,
        int RefusedForInterpretiveReview);

    private static SealedCensus CensusOverSealedMembers(
        ShariahMethodologyDefinition methodology,
        List<string> sealedMembers,
        Dictionary<string, Dictionary<string, DateTime>> firstPublication,
        HashSet<string> classified,
        DateTime cutoff)
    {
        var knowable = Knowable(sealedMembers, firstPublication, cutoff);

        var rules = new List<RuleApplicability>();

        foreach (var rule in methodology.FinancialRules)
        {
            var concepts = rule.RequiredConcepts;

            var held = sealedMembers
                .Select(cik => concepts.Count(concept => Holds(concept, knowable[cik])))
                .ToList();

            var ready = held.Count(count => count == concepts.Count);
            var missing = held.Count(count => count == 0);

            rules.Add(new RuleApplicability(
                rule.RuleKey,
                rule.Source!.Clause,
                "financial",
                rule.IsExecutable,
                ready,
                held.Count - ready - missing,
                missing,
                rule.IsExecutable ? 0 : sealedMembers.Count,
                rule.IsExecutable ? ready : 0,
                Blocking(concepts, sealedMembers, knowable)));
        }

        // Business activity. Three-way rather than binary, because "we have a SIC code that cannot
        // answer a historical question" is a different state from "we have nothing", and the two
        // lead to different acquisition work.
        var activityReady = sealedMembers.Count(cik =>
            classified.Contains(cik) && IsHistoricallyAdmissible(ActivityAttribute));

        var activityPartial = sealedMembers.Count(cik =>
            classified.Contains(cik) && !IsHistoricallyAdmissible(ActivityAttribute));

        var activityMissing = sealedMembers.Count - activityReady - activityPartial;

        foreach (var rule in methodology.ActivityRules)
        {
            rules.Add(new RuleApplicability(
                rule.RuleKey,
                rule.Source!.Clause,
                "business-activity",
                rule.IsExecutable,
                activityReady,
                activityPartial,
                activityMissing,
                rule.IsExecutable ? 0 : sealedMembers.Count,
                rule.IsExecutable ? activityReady : 0,
                activityReady == 0 ? ["BusinessActivityDisclosure"] : []));
        }

        var required = rules.Where(entry => IsRequired(methodology, entry.RuleKey)).ToList();

        // A company is fully screenable only when every required rule can decide it. Minimum
        // rather than sum: one blocked required rule blocks the company.
        var fullyScreenable = required.Count == 0 ? 0 : required.Min(entry => entry.Decidable);

        // Data-complete but refused on interpretation: the count that would be non-zero if the
        // only thing standing in the way were a scholar's answer.
        var dataComplete = required.Count == 0 ? 0 : required.Min(entry => entry.InputsReady);

        var financialRequired = required.Where(entry => entry.Kind == "financial").ToList();

        return new SealedCensus(
            cutoff,
            sealedMembers.Count,
            activityReady,
            activityPartial,
            activityMissing,
            financialRequired.Count == 0 ? 0 : financialRequired.Min(entry => entry.InputsReady),
            dataComplete,
            // A historical assessment additionally needs activity evidence knowable at the cutoff.
            Math.Min(dataComplete, activityReady),
            fullyScreenable,
            dataComplete - fullyScreenable,
            sealedMembers.Count - dataComplete,
            rules.OrderBy(entry => entry.RuleKey, StringComparer.Ordinal).ToList());
    }

    private static CutoffApplicability MeasureCutoff(
        ShariahMethodologyDefinition methodology,
        List<UniverseWindow> windows,
        Dictionary<string, Dictionary<string, DateTime>> firstPublication,
        HashSet<string> classified,
        DateTime cutoff)
    {
        var universe = windows
            .Where(window => window.Covers(cutoff))
            .Select(window => window.SubjectKey)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(subject => subject, StringComparer.Ordinal)
            .ToList();

        var knowable = Knowable(universe, firstPublication, cutoff);

        var activityReady = universe.Count(cik =>
            classified.Contains(cik) && IsHistoricallyAdmissible(ActivityAttribute));

        var executableFinancial = methodology.FinancialRules
            .Where(rule => rule.IsExecutable && rule.Required)
            .ToList();

        var readyPerRule = executableFinancial.ToDictionary(
            rule => rule.Source!.Clause,
            rule => universe.Count(cik => rule.RequiredConcepts.All(concept => Holds(concept, knowable[cik]))),
            StringComparer.Ordinal);

        var allExecutableFinancialReady = executableFinancial.Count == 0
            ? 0
            : universe.Count(cik => executableFinancial.All(rule =>
                rule.RequiredConcepts.All(concept => Holds(concept, knowable[cik]))));

        var fullyScreenable = Math.Min(allExecutableFinancialReady, activityReady);

        // A member refused for interpretation is one that would otherwise have been decidable:
        // its executable rules are all satisfied and a non-executable required rule blocks it.
        var nonExecutableRequired = methodology.FinancialRules.Any(rule => !rule.IsExecutable && rule.Required)
            || methodology.ActivityRules.Any(rule => !rule.IsExecutable && rule.Required);

        return new CutoffApplicability(
            cutoff,
            universe.Count,
            activityReady,
            readyPerRule.GetValueOrDefault("3/4/2", 0),
            readyPerRule.GetValueOrDefault("3/4/4", 0),
            allExecutableFinancialReady,
            nonExecutableRequired ? 0 : fullyScreenable,
            universe.Count - activityReady,
            universe.Count - allExecutableFinancialReady,
            nonExecutableRequired ? fullyScreenable : 0);
    }

    private static Dictionary<string, HashSet<string>> Knowable(
        List<string> population,
        Dictionary<string, Dictionary<string, DateTime>> firstPublication,
        DateTime cutoff) =>
        population.ToDictionary(
            cik => cik,
            cik => firstPublication.GetValueOrDefault(cik, [])
                .Where(pair => pair.Value <= cutoff)
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

    private static List<string> Blocking(
        IReadOnlyList<ShariahFinancialConcept> concepts,
        List<string> population,
        Dictionary<string, HashSet<string>> knowable) =>
        concepts
            .Where(concept => !population.Any(cik => Holds(concept, knowable[cik])))
            .Select(concept => concept.ToString())
            .OrderBy(concept => concept, StringComparer.Ordinal)
            .ToList();

    /// <summary>Coverage of every concept the methodology's own rules name, and no others.</summary>
    /// <remarks>
    /// Scoped to the methodology deliberately. SHAR-1A measured the union of what recognised
    /// methodologies reference, which was right when no standard had been chosen; carrying
    /// concepts SS(21) does not need into an acquisition plan would be work chosen by the platform
    /// rather than by the standard.
    /// </remarks>
    private static SortedDictionary<string, int> ConceptCoverage(
        ShariahMethodologyDefinition methodology,
        List<string> sealedMembers,
        Dictionary<string, Dictionary<string, DateTime>> firstPublication,
        DateTime cutoff)
    {
        var knowable = Knowable(sealedMembers, firstPublication, cutoff);

        var required = methodology.FinancialRules
            .SelectMany(rule => rule.RequiredConcepts)
            .Distinct()
            .OrderBy(concept => concept.ToString(), StringComparer.Ordinal);

        var coverage = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var concept in required)
        {
            coverage[concept.ToString()] = sealedMembers.Count(cik => Holds(concept, knowable[cik]));
        }

        return coverage;
    }

    private static bool IsRequired(ShariahMethodologyDefinition methodology, string ruleKey) =>
        methodology.FinancialRules.Any(rule =>
            string.Equals(rule.RuleKey, ruleKey, StringComparison.Ordinal) && rule.Required)
        || methodology.ActivityRules.Any(rule =>
            string.Equals(rule.RuleKey, ruleKey, StringComparison.Ordinal) && rule.Required);

    private static bool Holds(ShariahFinancialConcept concept, HashSet<string> attributes) =>
        ConceptCandidates.TryGetValue(concept, out var candidates)
        && candidates.Length > 0
        && candidates.Any(attributes.Contains);

    /// <summary>The 57 month-end cutoffs, on INT-1D's calendar rule.</summary>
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

    /// <summary>
    /// The semantic identity of the 57-cutoff readiness result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Binds the methodology it was measured against and every cutoff's figures, and binds no run
    /// id, timestamp, machine or database - so two runs on two machines against the same evidence
    /// base produce the same digest, which is the only reason it is worth recording.
    /// </para>
    /// <para>
    /// Hashed here rather than through the domain's <c>SemanticDigest</c>, which is internal to
    /// the Domain assembly. Widening a production type's visibility so a canary could reach it
    /// would be changing shipped code to suit a measurement, and this is a SHAR-1B-CLOSE
    /// reporting artifact rather than a domain identity. The canonical form is the same shape -
    /// schema, line count, then LF-joined lines with no trailing newline.
    /// </para>
    /// </remarks>
    private static string HistoricalDigest(
        ShariahMethodologyDefinition methodology,
        List<CutoffApplicability> historical)
    {
        var lines = new List<string>
        {
            "methodology=" + methodology.Digest(),
            "cutoffs=" + historical.Count.ToString(CultureInfo.InvariantCulture),
        };

        foreach (var entry in historical)
        {
            lines.Add(string.Join(
                "|",
                entry.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                entry.UniverseAtCutoff.ToString(CultureInfo.InvariantCulture),
                entry.BusinessActivityEvidenceReady.ToString(CultureInfo.InvariantCulture),
                entry.Rule342InputReady.ToString(CultureInfo.InvariantCulture),
                entry.Rule344InputReady.ToString(CultureInfo.InvariantCulture),
                entry.AllExecutableFinancialRulesReady.ToString(CultureInfo.InvariantCulture),
                entry.FullyScreenable.ToString(CultureInfo.InvariantCulture),
                entry.RefusedForBusinessEvidence.ToString(CultureInfo.InvariantCulture),
                entry.RefusedForFinancialEvidence.ToString(CultureInfo.InvariantCulture),
                entry.RefusedForInterpretiveReview.ToString(CultureInfo.InvariantCulture)));
        }

        var canonical = string.Join(
            "\n",
            ["shar1b-historical-applicability@1", lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        return Convert.ToHexString(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    // ---- reads -----------------------------------------------------------------------------------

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

    /// <summary>Reads the declaration and seals it against the documents on disk.</summary>
    private static ShariahMethodologyDefinition SealFromStore()
    {
        var root = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        var declaration = ShariahMethodologyDeclaration.Parse(File.ReadAllText(
            Path.Combine(
                root,
                ShariahMethodologyDeclaration.RelativePath.Replace('/', Path.DirectorySeparatorChar))));

        var store = Environment.GetEnvironmentVariable(DurableStoreVariable) ?? DefaultStore;

        var files = declaration.RequiredSources
            .Select(source =>
            {
                var bytes = File.ReadAllBytes(Path.Combine(store, source.Sha256 + ".pdf"));

                return new SealedSourceFile(
                    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.LongLength);
            })
            .ToList();

        return declaration.Seal(files);
    }

    // ---- what must hold ----------------------------------------------------------------------------

    /// <summary>
    /// Nothing is decidable, and the census says nothing religious.
    /// </summary>
    /// <remarks>
    /// Asserted rather than narrated, and computed rather than hard-coded. If evidence ever
    /// arrives that would make a rule decidable, this fails and forces the claim to be
    /// re-examined instead of a stale zero being inherited into a stage that acts on it.
    /// </remarks>
    private static void AssertNothingIsDecidableAndNothingIsClaimed(
        ShariahMethodologyDefinition methodology,
        SealedCensus sealedCensus,
        List<CutoffApplicability> historical)
    {
        Assert.Equal(6, sealedCensus.Rules.Count);

        Assert.Equal(0, sealedCensus.FullyScreenable);
        Assert.Equal(0, sealedCensus.CurrentAssessmentDataReady);
        Assert.Equal(0, sealedCensus.HistoricalAssessmentDataReady);
        Assert.Equal(0, sealedCensus.BusinessActivityRuleInputsReady);
        Assert.Equal(sealedCensus.SealedUniverseMembers, sealedCensus.NotScreenable);
        Assert.All(sealedCensus.Rules, rule => Assert.Equal(0, rule.Decidable));

        Assert.Equal(0, historical.Sum(entry => entry.FullyScreenable));
        Assert.Equal(0, historical.Sum(entry => entry.BusinessActivityEvidenceReady));
        Assert.Equal(0, historical.Sum(entry => entry.AllExecutableFinancialRulesReady));

        // Two of the six are blocked by the text rather than by the data, and no amount of
        // acquisition clears them. Named, so the distinction survives into the next stage.
        Assert.Equal<string>(
            ["3/19", "3/4/3"],
            sealedCensus.Rules.Where(rule => !rule.Executable)
                .Select(rule => rule.Clause)
                .OrderBy(clause => clause, StringComparer.Ordinal)
                .ToList());

        // And market capitalisation is the block that reaches furthest: clause 3/4/2 is
        // mechanically transcribed and would run today if the concept were reconstructable.
        var debt = sealedCensus.Rules.Single(rule =>
            string.Equals(rule.Clause, "3/4/2", StringComparison.Ordinal));

        Assert.True(debt.Executable);
        Assert.Contains("MarketCapitalisation", debt.BlockingConcepts);
        Assert.Equal(0, debt.InputsReady);

        // Every sealed member is accounted for exactly once by each rule's three input states.
        Assert.All(sealedCensus.Rules, rule => Assert.Equal(
            sealedCensus.SealedUniverseMembers,
            rule.InputsReady + rule.InputsPartial + rule.InputsMissing));

        Assert.True(methodology.IsCanonical);
    }

    // ---- reporting -----------------------------------------------------------------------------------

    private void ReportSealedCensus(SealedCensus census)
    {
        _output.WriteLine(
            $"AAOIFI SS(21) readiness over the sealed {census.SealedUniverseMembers} "
            + $"at {census.CutoffUtc:yyyy-MM-dd}:");

        foreach (var rule in census.Rules)
        {
            _output.WriteLine(
                $"  {rule.Clause,-6} {rule.RuleKey} [{rule.Kind}]");

            _output.WriteLine(
                $"    {(rule.Executable ? "executable" : "NEEDS REVIEW")}"
                + $", ready {rule.InputsReady}, partial {rule.InputsPartial}, missing {rule.InputsMissing}"
                + $", refused {rule.Refused}, DECIDABLE {rule.Decidable}"
                + (rule.BlockingConcepts.Count == 0
                    ? string.Empty
                    : $", blocked on {string.Join("/", rule.BlockingConcepts)}"));
        }

        _output.WriteLine($"  business-activity inputs ready     {census.BusinessActivityRuleInputsReady}");
        _output.WriteLine($"  business-activity inputs partial   {census.BusinessActivityRuleInputsPartial}");
        _output.WriteLine($"  business-activity inputs missing   {census.BusinessActivityRuleInputsMissing}");
        _output.WriteLine($"  all financial rules ready          {census.AllFinancialRulesReady}");
        _output.WriteLine($"  current assessment data ready      {census.CurrentAssessmentDataReady}");
        _output.WriteLine($"  historical assessment data ready   {census.HistoricalAssessmentDataReady}");
        _output.WriteLine($"  FULLY SCREENABLE                   {census.FullyScreenable}");
        _output.WriteLine($"  review-required (interpretation)   {census.ReviewRequiredBecauseMethodologyInterpretation}");
        _output.WriteLine($"  NOT SCREENABLE                     {census.NotScreenable}");
    }

    private void ReportConceptCoverage(SortedDictionary<string, int> coverage, int sealedMembers)
    {
        _output.WriteLine($"concepts required by AAOIFI SS(21) only, over {sealedMembers} sealed members:");

        foreach (var concept in coverage)
        {
            _output.WriteLine($"  {concept.Key,-28} {concept.Value}/{sealedMembers}");
        }
    }

    private void ReportHistorical(List<CutoffApplicability> historical, string digest)
    {
        _output.WriteLine($"applicability over {historical.Count} monthly cutoffs:");
        _output.WriteLine($"  HistoricalAaoifiReadinessDigest {digest}");

        _output.WriteLine(
            $"  first {historical[0].CutoffUtc:yyyy-MM-dd}, last {historical[^1].CutoffUtc:yyyy-MM-dd}");

        _output.WriteLine(
            $"  universe at cutoff: min {historical.Min(entry => entry.UniverseAtCutoff)}, "
            + $"max {historical.Max(entry => entry.UniverseAtCutoff)}");

        _output.WriteLine(
            $"  rule 3/4/2 inputs ready: min {historical.Min(entry => entry.Rule342InputReady)}, "
            + $"max {historical.Max(entry => entry.Rule342InputReady)}");

        _output.WriteLine(
            $"  rule 3/4/4 inputs ready: min {historical.Min(entry => entry.Rule344InputReady)}, "
            + $"max {historical.Max(entry => entry.Rule344InputReady)}");

        _output.WriteLine(
            $"  BUSINESS ACTIVITY READY: {historical.Sum(entry => entry.BusinessActivityEvidenceReady)} "
            + $"across all {historical.Count} cutoffs");

        _output.WriteLine(
            $"  FULLY SCREENABLE: {historical.Sum(entry => entry.FullyScreenable)} "
            + $"across all {historical.Count} cutoffs");

        _output.WriteLine(
            $"  refused for business evidence: {historical.Sum(entry => entry.RefusedForBusinessEvidence)} "
            + "cutoff-member pairs");

        _output.WriteLine(
            $"  refused for financial evidence: {historical.Sum(entry => entry.RefusedForFinancialEvidence)} "
            + "cutoff-member pairs");

        foreach (var entry in historical)
        {
            _output.WriteLine(
                $"    {entry.CutoffUtc:yyyy-MM-dd} universe {entry.UniverseAtCutoff,3}"
                + $" activity {entry.BusinessActivityEvidenceReady,3}"
                + $" r342 {entry.Rule342InputReady,3}"
                + $" r344 {entry.Rule344InputReady,3}"
                + $" allfin {entry.AllExecutableFinancialRulesReady,3}"
                + $" screenable {entry.FullyScreenable,3}");
        }
    }

    private void WriteReceipt(
        string database,
        ShariahMethodologyDefinition methodology,
        SealedCensus census,
        SortedDictionary<string, int> conceptCoverage,
        List<CutoffApplicability> historical,
        string historicalDigest,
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
                "APPLICABILITY ONLY. This file contains no religious determination and no "
                + "eligibility finding. It measures whether the sealed AAOIFI methodology could "
                + "decide anything about any company, and the answer is that it could not.",
            ["MethodologyKey"] = methodology.Key,
            ["MethodologyVersion"] = methodology.Version.ToString(),
            ["MethodologyDigest"] = methodology.Digest(),
            ["MethodologyCanonical"] = methodology.IsCanonical,
            ["PrimarySourceDigest"] = methodology.Source!.ContentDigest,
            ["DependencyDigests"] = methodology.Dependencies
                .Select(dependency => dependency.ContentDigest).ToList(),
            ["TranslationAgreement"] = "UNVERIFIED - the Arabic edition has no extractable text layer",
            ["Cutoff"] = census.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["SealedUniverseMembers"] = census.SealedUniverseMembers,
            ["BusinessActivityRuleInputsReady"] = census.BusinessActivityRuleInputsReady,
            ["BusinessActivityRuleInputsPartial"] = census.BusinessActivityRuleInputsPartial,
            ["BusinessActivityRuleInputsMissing"] = census.BusinessActivityRuleInputsMissing,
            ["AllFinancialRulesReady"] = census.AllFinancialRulesReady,
            ["CurrentAssessmentDataReady"] = census.CurrentAssessmentDataReady,
            ["HistoricalAssessmentDataReady"] = census.HistoricalAssessmentDataReady,
            ["FullyScreenable"] = census.FullyScreenable,
            ["ReviewRequiredBecauseMethodologyInterpretation"] =
                census.ReviewRequiredBecauseMethodologyInterpretation,
            ["NotScreenable"] = census.NotScreenable,
            ["Cutoffs"] = historical.Count,
            ["HistoricalAaoifiReadinessDigest"] = historicalDigest,
            ["HistoricalFullyScreenableTotal"] = historical.Sum(entry => entry.FullyScreenable),
            ["HistoricalActivityReadyTotal"] = historical.Sum(entry => entry.BusinessActivityEvidenceReady),
            ["HistoricalRefusedForBusinessEvidencePairs"] =
                historical.Sum(entry => entry.RefusedForBusinessEvidence),
            ["HistoricalRefusedForFinancialEvidencePairs"] =
                historical.Sum(entry => entry.RefusedForFinancialEvidence),
            ["HistoricalUniverseMin"] = historical.Min(entry => entry.UniverseAtCutoff),
            ["HistoricalUniverseMax"] = historical.Max(entry => entry.UniverseAtCutoff),
            ["Queries"] = queries,
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        foreach (var concept in conceptCoverage)
        {
            receipt[$"Concept_{concept.Key}"] = concept.Value;
        }

        foreach (var rule in census.Rules)
        {
            receipt[$"Rule_{rule.Clause.Replace('/', '_')}"] = string.Join(
                "; ",
                $"key={rule.RuleKey}",
                $"kind={rule.Kind}",
                $"executable={rule.Executable}",
                $"inputsReady={rule.InputsReady.ToString(CultureInfo.InvariantCulture)}",
                $"inputsPartial={rule.InputsPartial.ToString(CultureInfo.InvariantCulture)}",
                $"inputsMissing={rule.InputsMissing.ToString(CultureInfo.InvariantCulture)}",
                $"refused={rule.Refused.ToString(CultureInfo.InvariantCulture)}",
                $"decidable={rule.Decidable.ToString(CultureInfo.InvariantCulture)}",
                $"blockedOn={(rule.BlockingConcepts.Count == 0 ? "none" : string.Join("/", rule.BlockingConcepts))}");
        }

        foreach (var entry in historical)
        {
            receipt[$"Cutoff_{entry.CutoffUtc:yyyy_MM_dd}"] = string.Join(
                "; ",
                $"universe={entry.UniverseAtCutoff.ToString(CultureInfo.InvariantCulture)}",
                $"activityReady={entry.BusinessActivityEvidenceReady.ToString(CultureInfo.InvariantCulture)}",
                $"rule342Ready={entry.Rule342InputReady.ToString(CultureInfo.InvariantCulture)}",
                $"rule344Ready={entry.Rule344InputReady.ToString(CultureInfo.InvariantCulture)}",
                $"allExecutableFinancialReady={entry.AllExecutableFinancialRulesReady.ToString(CultureInfo.InvariantCulture)}",
                $"fullyScreenable={entry.FullyScreenable.ToString(CultureInfo.InvariantCulture)}",
                $"refusedBusiness={entry.RefusedForBusinessEvidence.ToString(CultureInfo.InvariantCulture)}",
                $"refusedFinancial={entry.RefusedForFinancialEvidence.ToString(CultureInfo.InvariantCulture)}",
                $"refusedInterpretive={entry.RefusedForInterpretiveReview.ToString(CultureInfo.InvariantCulture)}");
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }
}
