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
/// precisely why it cannot be applied to anything yet". Every rule is blocked on evidence this
/// installation does not hold, and two of the six are additionally blocked on clauses whose
/// English text does not settle what they ask. The census reports both kinds of block separately,
/// because acquiring data would clear one and only a scholar can clear the other.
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
    /// Three concepts have no candidate at all, and the empty set is the finding.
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

        var sealedMembers = members.Select(member => member.Cik).Distinct(StringComparer.Ordinal).ToList();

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

        // ---- §28: every rule, at the canonical cutoff ------------------------------------------
        var atCanonical = Measure(methodology, windows, sealedMembers, firstPublication, classified, CanonicalCutoff);

        ReportCutoff(atCanonical, sealedMembers.Count);

        // ---- §29: every rule, at every one of the 57 INT-1D cutoffs ----------------------------
        var cutoffs = MonthlyCutoffs();

        Assert.Equal(57, cutoffs.Count);

        var historical = cutoffs
            .Select(cutoff => Measure(methodology, windows, sealedMembers, firstPublication, classified, cutoff))
            .ToList();

        stopwatch.Stop();

        ReportHistorical(historical);

        AssertNothingIsDecidableAndNothingIsClaimed(methodology, atCanonical, historical);

        WriteReceipt(database, methodology, atCanonical, historical, queries, stopwatch.Elapsed);
    }

    // ---- the measurement -------------------------------------------------------------------------

    /// <summary>What one rule could decide at one cutoff.</summary>
    /// <param name="RuleKey">The rule, by its declared key.</param>
    /// <param name="Clause">The AAOIFI clause it was transcribed from.</param>
    /// <param name="Executable">Whether the clause is mechanically transcribed at all.</param>
    /// <param name="EvidenceComplete">
    /// How many members of the universe hold every concept the rule needs, knowable at the cutoff.
    /// </param>
    /// <param name="Decidable">
    /// How many the rule could actually decide: evidence complete <em>and</em> executable. The two
    /// are tracked apart because acquiring data fixes the first and only a scholar fixes the second.
    /// </param>
    /// <param name="BlockingConcepts">Which concepts nobody in the universe holds.</param>
    private sealed record RuleApplicability(
        string RuleKey,
        string Clause,
        bool Executable,
        int EvidenceComplete,
        int Decidable,
        IReadOnlyList<string> BlockingConcepts);

    /// <summary>What the whole methodology could decide at one cutoff.</summary>
    private sealed record CutoffApplicability(
        DateTime CutoffUtc,
        int UniverseAtCutoff,
        int ActivityEvidenceReady,
        int DecidableUnderEveryRequiredRule,
        IReadOnlyList<RuleApplicability> Rules);

    private static CutoffApplicability Measure(
        ShariahMethodologyDefinition methodology,
        List<UniverseWindow> windows,
        IReadOnlyCollection<string> sealedMembers,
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

        var knowable = universe.ToDictionary(
            cik => cik,
            cik => firstPublication.GetValueOrDefault(cik, [])
                .Where(pair => pair.Value <= cutoff)
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        var rules = new List<RuleApplicability>();

        foreach (var rule in methodology.FinancialRules)
        {
            var concepts = rule.RequiredConcepts;

            var complete = universe.Count(cik => concepts.All(concept => Holds(concept, knowable[cik])));

            var blocking = concepts
                .Where(concept => !universe.Any(cik => Holds(concept, knowable[cik])))
                .Select(concept => concept.ToString())
                .OrderBy(concept => concept, StringComparer.Ordinal)
                .ToList();

            rules.Add(new RuleApplicability(
                rule.RuleKey, rule.Source!.Clause, rule.IsExecutable,
                complete, rule.IsExecutable ? complete : 0, blocking));
        }

        // The activity rules need evidence of what a company does, knowable at the cutoff. The
        // only attribute that describes activity at all is historically inadmissible, so the
        // count is computed from that rule rather than asserted.
        var activityReady = universe.Count(cik =>
            classified.Contains(cik) && IsHistoricallyAdmissible(ActivityAttribute));

        foreach (var rule in methodology.ActivityRules)
        {
            rules.Add(new RuleApplicability(
                rule.RuleKey, rule.Source!.Clause, rule.IsExecutable,
                activityReady, rule.IsExecutable ? activityReady : 0,
                activityReady == 0 ? ["BusinessActivityDisclosure"] : []));
        }

        // A company is decidable under the methodology only when every required rule can decide
        // it. Minimum rather than sum: one blocked required rule blocks the company.
        var required = rules
            .Where(entry => IsRequired(methodology, entry.RuleKey))
            .ToList();

        return new CutoffApplicability(
            cutoff,
            universe.Count,
            activityReady,
            required.Count == 0 ? 0 : required.Min(entry => entry.Decidable),
            rules.OrderBy(entry => entry.RuleKey, StringComparer.Ordinal).ToList());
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
    /// Asserted rather than narrated. If evidence ever arrives that would make a rule decidable,
    /// this fails and forces the claim to be re-examined instead of a stale zero being inherited
    /// into a stage that acts on it.
    /// </remarks>
    private static void AssertNothingIsDecidableAndNothingIsClaimed(
        ShariahMethodologyDefinition methodology,
        CutoffApplicability canonical,
        List<CutoffApplicability> historical)
    {
        Assert.Equal(6, canonical.Rules.Count);

        Assert.Equal(0, canonical.DecidableUnderEveryRequiredRule);
        Assert.Equal(0, canonical.ActivityEvidenceReady);
        Assert.All(canonical.Rules, rule => Assert.Equal(0, rule.Decidable));

        Assert.Equal(0, historical.Sum(entry => entry.DecidableUnderEveryRequiredRule));
        Assert.Equal(0, historical.Sum(entry => entry.ActivityEvidenceReady));
        Assert.Equal(0, historical.Sum(entry => entry.Rules.Sum(rule => rule.Decidable)));

        // Two of the six are blocked by the text rather than by the data, and no amount of
        // acquisition clears them. Named, so the distinction survives into the next stage.
        Assert.Equal<string>(
            ["3/19", "3/4/3"],
            canonical.Rules.Where(rule => !rule.Executable)
                .Select(rule => rule.Clause)
                .OrderBy(clause => clause, StringComparer.Ordinal)
                .ToList());

        // And market capitalisation is the block that reaches furthest: clause 3/4/2 is
        // mechanically transcribed and would run today if the concept were reconstructable.
        var debt = canonical.Rules.Single(rule =>
            string.Equals(rule.Clause, "3/4/2", StringComparison.Ordinal));

        Assert.True(debt.Executable);
        Assert.Contains("MarketCapitalisation", debt.BlockingConcepts);
        Assert.Equal(0, debt.EvidenceComplete);

        Assert.True(methodology.IsCanonical);
    }

    // ---- reporting -----------------------------------------------------------------------------------

    private void ReportCutoff(CutoffApplicability cutoff, int sealedMembers)
    {
        _output.WriteLine(
            $"AAOIFI SS(21) applicability at {cutoff.CutoffUtc:yyyy-MM-dd}: "
            + $"universe {cutoff.UniverseAtCutoff}/{sealedMembers}");

        foreach (var rule in cutoff.Rules)
        {
            _output.WriteLine(
                $"  {rule.Clause,-6} {rule.RuleKey}: "
                + (rule.Executable ? "executable" : "NEEDS REVIEW")
                + $", evidence complete {rule.EvidenceComplete}, DECIDABLE {rule.Decidable}"
                + (rule.BlockingConcepts.Count == 0
                    ? string.Empty
                    : $", blocked on {string.Join("/", rule.BlockingConcepts)}"));
        }

        _output.WriteLine(
            $"  DECIDABLE UNDER EVERY REQUIRED RULE: {cutoff.DecidableUnderEveryRequiredRule}");
    }

    private void ReportHistorical(List<CutoffApplicability> historical)
    {
        _output.WriteLine($"applicability over {historical.Count} monthly cutoffs:");

        _output.WriteLine(
            $"  first {historical[0].CutoffUtc:yyyy-MM-dd}, last {historical[^1].CutoffUtc:yyyy-MM-dd}");

        _output.WriteLine(
            $"  universe at cutoff: min {historical.Min(entry => entry.UniverseAtCutoff)}, "
            + $"max {historical.Max(entry => entry.UniverseAtCutoff)}");

        _output.WriteLine(
            $"  ACTIVITY EVIDENCE READY: {historical.Sum(entry => entry.ActivityEvidenceReady)} "
            + $"across all {historical.Count} cutoffs");

        _output.WriteLine(
            $"  DECIDABLE: {historical.Sum(entry => entry.DecidableUnderEveryRequiredRule)} "
            + $"across all {historical.Count} cutoffs");
    }

    private void WriteReceipt(
        string database,
        ShariahMethodologyDefinition methodology,
        CutoffApplicability canonical,
        List<CutoffApplicability> historical,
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
            ["MethodologyDigest"] = methodology.Digest(),
            ["MethodologyCanonical"] = methodology.IsCanonical,
            ["PrimarySourceDigest"] = methodology.Source!.ContentDigest,
            ["DependencyDigests"] = methodology.Dependencies
                .Select(dependency => dependency.ContentDigest).ToList(),
            ["TranslationAgreement"] = "UNVERIFIED - the Arabic edition has no extractable text layer",
            ["Cutoff"] = canonical.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["UniverseAtCutoff"] = canonical.UniverseAtCutoff,
            ["DecidableAtCanonicalCutoff"] = canonical.DecidableUnderEveryRequiredRule,
            ["Cutoffs"] = historical.Count,
            ["DecidableAcrossAllCutoffs"] = historical.Sum(entry => entry.DecidableUnderEveryRequiredRule),
            ["ActivityEvidenceReadyAcrossAllCutoffs"] = historical.Sum(entry => entry.ActivityEvidenceReady),
            ["Queries"] = queries,
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        foreach (var rule in canonical.Rules)
        {
            receipt[$"Rule_{rule.Clause.Replace('/', '_')}"] = string.Join(
                "; ",
                $"key={rule.RuleKey}",
                $"executable={rule.Executable}",
                $"evidenceComplete={rule.EvidenceComplete.ToString(CultureInfo.InvariantCulture)}",
                $"decidable={rule.Decidable.ToString(CultureInfo.InvariantCulture)}",
                $"blockedOn={(rule.BlockingConcepts.Count == 0 ? "none" : string.Join("/", rule.BlockingConcepts))}");
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }
}
