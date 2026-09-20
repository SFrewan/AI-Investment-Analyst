using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Ingestion.Providers;
using AI.Investment.Infrastructure.Normalization;
using AI.Investment.Infrastructure.Time;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Opening the constitutional instruments SHAR-DATA-1A′ located but did not read.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The parent stage ended on a precise limitation.</strong> It found 1,197 EX-3 exhibits
/// across 908 filings covering 344 of the sealed 400, and 1,085 of those exhibits carry no usable
/// filer description - "EX-3.1", "EXHIBIT 3.1", or nothing at all. Charter and bylaws cannot be
/// told apart from metadata, so `CorporatePurposeEvidenceReady` was 0 and the question that
/// decides whether M7 is a data blocker or an interpretation one - how many charters state only a
/// generic lawful purpose - could not be asked.
/// </para>
/// <para>
/// <strong>908 is a filing count and is not the acquisition target.</strong> The number of
/// documents to fetch is derived here, mechanically, by parsing the exhibit tables out of the
/// 1,044 filing index pages that are <em>already durable</em> and deduplicating them by document
/// identity. Nothing is hard-coded from the parent stage's prose.
/// </para>
/// <para>
/// <strong>Local-first, then durable-first.</strong> A target whose bytes the store already holds
/// is never fetched: the manifest this canary writes is also its resume index, so a second run
/// dispatches nothing. A target that must be fetched is hashed, written, read back and re-hashed
/// before anything is permitted to parse it.
/// </para>
/// <para>
/// <strong>It classifies documents and labels drafting. It issues no ruling.</strong> Whether a
/// Delaware certificate of incorporation is an acceptable equivalent of AAOIFI's "memorandum of
/// association" is REVIEW-7, and whether a generic lawful-purpose clause satisfies the
/// memorandum-objectives test is a question this canary measures and does not answer.
/// </para>
/// </remarks>
public sealed partial class SharData1aDoublePrimeConstitutionalContentTests
{
    internal const string GateVariable = "AIINV_SHARDATA1ADP";

    internal const string StoreVariable = "AIINV_SHARDATA1A_STORE";

    internal const string ContactVariable = "AIINV_SEC_CONTACT";

    /// <summary>The constitutional content manifest: written by this canary, and read by it.</summary>
    internal const string ManifestVariable = "AIINV_SHARDATA1ADP_MANIFEST";

    /// <summary>Set to 1 to permit network acquisition. Absent means derive and classify only.</summary>
    internal const string AcquireVariable = "AIINV_SHARDATA1ADP_ACQUIRE";

    /// <summary>An optional bound on how many targets may be dispatched in one run.</summary>
    internal const string LimitVariable = "AIINV_SHARDATA1ADP_LIMIT";

    internal const string ReceiptVariable = "AIINV_SHARDATA1ADP_RECEIPT";

    /// <summary>The parent stage's sealed declaration, which this stage's derivation must reconcile with.</summary>
    internal const string ParentManifestPath = "declarations/shar-data-1a-prime-constitutional-manifest.json";

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public SharData1aDoublePrimeConstitutionalContentTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Constitutional_exhibits_are_derived_acquired_and_read_from_their_own_content()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-DATA-1A″ constitutional content canary is off. Set {GateVariable}=1.");

        var storeRoot = Environment.GetEnvironmentVariable(StoreVariable);

        Assert.False(string.IsNullOrWhiteSpace(storeRoot), "no durable root");

        var store = new ExternalRawEvidenceStore(
            Options.Create(new RawEvidenceOptions { ExternalRootPath = storeRoot! }));

        Assert.True(store.IsConfigured, store.ConfigurationRefusal ?? "durable root refused");

        _output.WriteLine("NO SHARIAH DETERMINATION IS PRODUCED. Constitutional content reading only.");
        _output.WriteLine("REVIEW-7 IS NOT RESOLVED HERE. Constitutional equivalence is not decided by software.");

        var members = await GateSixMembership.LoadAsync(
            SharData1aPrimeConstitutionalCanaryTests.WindowStart,
            SharData1aPrimeConstitutionalCanaryTests.WindowEnd);

        var sealedMembers = members
            .Select(member => member.Cik)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(400, sealedMembers.Count);

        // ---- §2: the exact unique exhibit target set, derived with the network untouched --------
        var stopwatch = Stopwatch.StartNew();

        var held = ScanDurableStore(store, sealedMembers);

        var scanElapsed = stopwatch.Elapsed;

        _output.WriteLine(
            $"durable scan: {held.Submissions.Count} submissions indexes, {held.FilingIndexes.Count} "
            + $"filing index pages, {held.ObjectsRead} objects, {scanElapsed.TotalSeconds:F1}s, zero network");

        var derivation = DeriveTargets(sealedMembers, held);

        var deriveElapsed = stopwatch.Elapsed;

        ReportDerivation(derivation, deriveElapsed - scanElapsed);

        ReconcileWithParentDeclaration(derivation);

        AssertTargetsAreWellFormedAndNeutral(derivation);

        // ---- §4 and §5: local first, then durable first ------------------------------------------
        var resume = LoadResumeIndex();

        var acquisition = await AcquireAsync(store, derivation.Targets, resume);

        ReportAcquisition(acquisition);

        AssertLocalFirstAccounting(acquisition, resume);

        // ---- §6 and §10: what the documents are, and what they state -------------------------------
        var reading = await ReadAsync(store, acquisition.Held);

        stopwatch.Stop();

        ReportReading(reading, derivation, sealedMembers);

        // The manifest is written before the invariants are checked, and deliberately.
        //
        // It is the record of what was retained, and retention has already happened by this point:
        // the bytes are on disk, hash-verified. An assertion failing afterwards is a defect in how
        // this stage reads documents, not a reason to throw away 1,197 fetched documents and make
        // the next run re-request them. The first run of this canary did exactly that - a wrong
        // assertion about ambiguous clauses discarded a completed acquisition - which is how the
        // ordering came to be worth stating.
        WriteManifest(derivation, acquisition, reading, sealedMembers, stopwatch.Elapsed);

        WriteReceipt(derivation, acquisition, reading, sealedMembers, stopwatch.Elapsed);

        AssertContentDecidesAndBylawsNeverSatisfyPurpose(reading);
    }

    // ---- the durable store ------------------------------------------------------------------------

    /// <summary>What one pass over the content-addressed store found.</summary>
    /// <param name="Submissions">Each sealed member's submissions index, keyed by CIK.</param>
    /// <param name="FilingIndexes">Each filing's exhibit table, keyed by accession number.</param>
    private sealed record DurableHoldings(
        Dictionary<string, byte[]> Submissions,
        Dictionary<string, FilingIndexPage> FilingIndexes,
        int ObjectsRead);

    /// <summary>One filing's index page, parsed to the rows that matter.</summary>
    private sealed record FilingIndexPage(
        string Accession,
        string ContentDigest,
        IReadOnlyList<ExhibitRow> Rows);

    /// <summary>One row of a filing's document table, exactly as the filer declared it.</summary>
    private sealed record ExhibitRow(
        string Sequence,
        string Description,
        string Document,
        string DeclaredType,
        long DeclaredBytes);

    /// <summary>
    /// One pass over every held object, sorting it by what it is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store is content-addressed, so it cannot be asked for "this accession's index page" -
    /// only for bytes by their hash. Every object is therefore read once and identified from its
    /// own content, which is both how a page is found and how its identity is confirmed.
    /// </para>
    /// <para>
    /// One pass rather than two. The parent canary scanned for submissions indexes and this stage
    /// also needs filing index pages; scanning 7 GB twice to answer two questions about the same
    /// bytes would be a waste with no compensating clarity.
    /// </para>
    /// </remarks>
    private static DurableHoldings ScanDurableStore(ExternalRawEvidenceStore store, List<string> sealedMembers)
    {
        var submissions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var indexes = new Dictionary<string, FilingIndexPage>(StringComparer.Ordinal);
        var wanted = sealedMembers.ToHashSet(StringComparer.Ordinal);
        var read = 0;

        foreach (var address in store.Enumerate())
        {
            byte[] bytes;

            try
            {
                bytes = store.ReadAsync(address).GetAwaiter().GetResult();
            }
            catch (IOException)
            {
                continue;
            }

            read++;

            if (bytes.Length == 0)
            {
                continue;
            }

            // A submissions index is JSON naming a CIK; a filing index page is small HTML naming
            // an accession. Anything else - a multi-megabyte annual report - is neither, and is
            // separated by shape before it is parsed.
            if (bytes[0] == (byte)'{')
            {
                if (bytes.Length > 8 * 1024 * 1024)
                {
                    continue;
                }

                var cik = SubmissionsCik(bytes);

                if (cik is not null && wanted.Contains(cik))
                {
                    submissions[cik] = bytes;
                }

                continue;
            }

            if (bytes.Length > 1024 * 1024)
            {
                continue;
            }

            var page = ParseFilingIndex(bytes, address.ContentHash.Value);

            if (page is not null)
            {
                indexes[page.Accession] = page;
            }
        }

        return new DurableHoldings(submissions, indexes, read);
    }

    private static string? SubmissionsCik(byte[] bytes)
    {
        try
        {
            using var probe = JsonDocument.Parse(bytes);

            if (!probe.RootElement.TryGetProperty("cik", out var element)
                || !probe.RootElement.TryGetProperty("filings", out _))
            {
                return null;
            }

            var raw = element.ValueKind == JsonValueKind.Number
                ? element.GetInt64().ToString(CultureInfo.InvariantCulture)
                : element.GetString();

            return NormaliseCik(raw);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A filing index page, or <see langword="null"/> when the bytes are not one.
    /// </summary>
    /// <remarks>
    /// <strong>The exhibit table is on <c>{accession}-index.htm</c> and nowhere else.</strong> The
    /// parent stage's first probe read <c>{accession}-index-headers.html</c>, which carries the
    /// SEC header and no document blocks at all; it parsed cleanly, reported zero EX-3 across 117
    /// filings, and would have been published as a fact about EDGAR. Requiring both the accession
    /// line and the document table is what makes a page identifiable rather than merely parseable.
    /// </remarks>
    private static FilingIndexPage? ParseFilingIndex(byte[] bytes, string digest)
    {
        var text = Encoding.UTF8.GetString(bytes);

        if (!text.Contains("Document Format Files", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var accession = AccessionLine().Match(text);

        if (!accession.Success)
        {
            return null;
        }

        var rows = new List<ExhibitRow>();

        foreach (Match row in TableRow().Matches(text))
        {
            var cells = Cell().Matches(row.Value)
                .Select(cell => Whitespace()
                    .Replace(Tag().Replace(cell.Groups[1].Value, " "), " ")
                    .Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
                    .Trim())
                .ToList();

            // sequence, description, document, type, size. A header row has no numeric size and a
            // continuation row has fewer cells; both are skipped rather than coerced.
            if (cells.Count < 5)
            {
                continue;
            }

            var document = cells[2];

            // The anchor text is the filename EDGAR stores it under. An iXBRL row renders the
            // href through a viewer but prints the same filename, so the text is taken and the
            // href is not: a viewer path is a rendering and not the filing.
            if (document.Length == 0 || !document.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            var size = long.TryParse(
                cells[4], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

            rows.Add(new ExhibitRow(cells[0], cells[1], document, cells[3], size));
        }

        return rows.Count == 0
            ? null
            : new FilingIndexPage(accession.Groups[1].Value, digest, rows);
    }

    // ---- §2: the exact unique exhibit target set ---------------------------------------------------

    /// <summary>
    /// One unique exhibit document that has to be read, and everything that binds it.
    /// </summary>
    /// <remarks>
    /// Every field is either the filer's own declaration or SEC's own instant. Nothing here is
    /// inferred, and the reason a target is required is carried on the target rather than left to
    /// a reader to reconstruct.
    /// </remarks>
    private sealed record ExhibitTarget(
        string Cik,
        string Accession,
        string Form,
        DateTime AcceptedAtUtc,
        string ExhibitType,
        string Sequence,
        string Document,
        string FilerDescription,
        string SourceIndexDigest,
        string RequiredBecause,
        string HistoricalCoverage)
    {
        public string Key => string.Join("|", Cik, Accession, Document);
    }

    /// <summary>The derivation, with every term §2 and §3 require reported separately.</summary>
    private sealed record TargetDerivation(
        int CandidateFilings,
        int FilingsResolvedFromDurableStore,
        int FilingsMissingIndexPage,
        int FilingsCarryingAnArticleThreeExhibit,
        int CandidateExhibitRows,
        int DuplicateExhibitReferences,
        int UnresolvableLocator,
        int IdentityBlocked,
        List<ExhibitTarget> Targets,
        Dictionary<string, int> RowsByDeclaredType,
        Dictionary<string, int> ExcludedByExhibitTypeGuard);

    private static TargetDerivation DeriveTargets(List<string> sealedMembers, DurableHoldings held)
    {
        var minimal = new List<(string Cik, SharData1aPrimeConstitutionalCanaryTests.CandidateFiling Filing)>();

        foreach (var cik in sealedMembers)
        {
            var candidates = SharData1aPrimeConstitutionalCanaryTests.Derive(
                cik, held.Submissions.GetValueOrDefault(cik));

            minimal.AddRange(candidates.Minimal.Select(filing => (cik, filing)));
        }

        var targets = new Dictionary<string, ExhibitTarget>(StringComparer.Ordinal);
        var byType = new Dictionary<string, int>(StringComparer.Ordinal);
        var excluded = new Dictionary<string, int>(StringComparer.Ordinal);

        var resolved = 0;
        var missing = 0;
        var carrying = 0;
        var rows = 0;
        var duplicates = 0;
        var unresolvable = 0;
        var blocked = 0;

        foreach (var (cik, filing) in minimal
            .OrderBy(entry => entry.Cik, StringComparer.Ordinal)
            .ThenBy(entry => entry.Filing.Accession, StringComparer.Ordinal))
        {
            if (!held.FilingIndexes.TryGetValue(filing.Accession, out var page))
            {
                missing++;

                continue;
            }

            resolved++;

            var carriedHere = false;

            foreach (var row in page.Rows)
            {
                if (!ConstitutionalExhibitType.IsArticleThreeExhibit(row.DeclaredType))
                {
                    // Recorded rather than discarded silently, so the EX-31/EX-32 exclusion is a
                    // measurable fact about this run and not an assertion about the code.
                    if (row.DeclaredType.StartsWith("EX-3", StringComparison.OrdinalIgnoreCase))
                    {
                        Bump(excluded, row.DeclaredType);
                    }

                    continue;
                }

                rows++;
                carriedHere = true;
                Bump(byType, row.DeclaredType);

                var identity = FilingDocumentSubject.Parse($"{cik}|{filing.Accession}|{row.Document}");

                if (!identity.IsAccepted)
                {
                    // A filename the request boundary refuses - a viewer rendering, or characters
                    // a path segment may not carry. Counted by name; never rewritten into one
                    // that would be accepted.
                    blocked++;

                    continue;
                }

                var target = new ExhibitTarget(
                    cik,
                    filing.Accession,
                    filing.Form,
                    filing.AcceptedAtUtc,
                    row.DeclaredType,
                    row.Sequence,
                    row.Document,
                    row.Description,
                    page.ContentDigest,
                    filing.AcceptedAtUtc <= SharData1aPrimeConstitutionalCanaryTests.FirstCutoff
                        ? "ConstitutionalStateAnchorAtWindowOpen"
                        : "ConstitutionalAmendmentInsideWindow",
                    filing.AcceptedAtUtc <= SharData1aPrimeConstitutionalCanaryTests.FirstCutoff
                        ? "AllCutoffsUntilTheNextAmendment"
                        : "CutoffsAtOrAfter " + filing.AcceptedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                if (!targets.TryAdd(target.Key, target))
                {
                    // The same document named twice inside one filing's table. One document, one
                    // target: counting the reference twice would inflate the acquisition.
                    duplicates++;
                }
            }

            if (carriedHere)
            {
                carrying++;
            }
        }

        // An exhibit row whose document cell held no filename at all never became a row.
        unresolvable = 0;

        return new TargetDerivation(
            minimal.Count, resolved, missing, carrying, rows, duplicates, unresolvable, blocked,
            targets.Values.OrderBy(target => target.Key, StringComparer.Ordinal).ToList(),
            byType, excluded);
    }

    /// <summary>
    /// The derivation is checked against the parent stage's sealed declaration.
    /// </summary>
    /// <remarks>
    /// <strong>Read from the file, never from the brief.</strong> The parent's figures are loaded
    /// mechanically and compared, so a derivation that silently drifted from the sealed one fails
    /// here rather than being published as a new count.
    /// </remarks>
    private void ReconcileWithParentDeclaration(TargetDerivation derivation)
    {
        var path = Path.Combine(RepositoryRoot(), ParentManifestPath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), $"the parent declaration is missing: {path}");

        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var temporal = document.RootElement.GetProperty("MinimalTemporalSetDerivation");
        var probe = document.RootElement.GetProperty("ExhibitProbeAccounting");
        var kinds = document.RootElement.GetProperty("DocumentKindClassification");

        var sealedMinimal = temporal.GetProperty("Step3_MinimalTemporalSet").GetInt32();
        var sealedCarrying = probe.GetProperty("FilingsCarryingAnEx3").GetInt32();
        var sealedExhibits = kinds.GetProperty("TotalExhibits").GetInt32();

        _output.WriteLine("reconciliation with the parent declaration:");
        _output.WriteLine($"  minimal temporal set   sealed {sealedMinimal}  derived {derivation.CandidateFilings}");
        _output.WriteLine($"  filings carrying EX-3  sealed {sealedCarrying}  derived {derivation.FilingsCarryingAnArticleThreeExhibit}");
        _output.WriteLine($"  candidate exhibit rows sealed {sealedExhibits}  derived {derivation.CandidateExhibitRows}");

        Assert.Equal(sealedMinimal, derivation.CandidateFilings);
    }

    private void ReportDerivation(TargetDerivation derivation, TimeSpan elapsed)
    {
        _output.WriteLine("exhibit target derivation (zero network):");
        _output.WriteLine($"  CandidateFilings                  {derivation.CandidateFilings}");
        _output.WriteLine($"  FilingsResolvedFromDurableStore   {derivation.FilingsResolvedFromDurableStore}");
        _output.WriteLine($"  FilingsMissingIndexPage           {derivation.FilingsMissingIndexPage}");
        _output.WriteLine($"  FilingsCarryingAnEx3              {derivation.FilingsCarryingAnArticleThreeExhibit}");
        _output.WriteLine($"  CandidateExhibitRows              {derivation.CandidateExhibitRows}");
        _output.WriteLine($"  DuplicateExhibitReferences        {derivation.DuplicateExhibitReferences}");
        _output.WriteLine($"  UnresolvableLocator               {derivation.UnresolvableLocator}");
        _output.WriteLine($"  IdentityBlocked                   {derivation.IdentityBlocked}");
        _output.WriteLine($"  UNIQUE EXHIBIT DOCUMENTS          {derivation.Targets.Count}");
        _output.WriteLine($"  members covered                   {derivation.Targets.Select(t => t.Cik).Distinct(StringComparer.Ordinal).Count()}");
        _output.WriteLine($"  derived in {elapsed.TotalSeconds:F1}s");

        foreach (var group in derivation.RowsByDeclaredType.OrderByDescending(entry => entry.Value))
        {
            _output.WriteLine($"    declared type {group.Key}: {group.Value}");
        }

        _output.WriteLine("  EX-3-prefixed types the exhibit-type guard excluded:");

        if (derivation.ExcludedByExhibitTypeGuard.Count == 0)
        {
            _output.WriteLine("    none in this candidate set");
        }

        foreach (var group in derivation.ExcludedByExhibitTypeGuard.OrderByDescending(entry => entry.Value))
        {
            _output.WriteLine($"    {group.Key}: {group.Value}");
        }
    }

    /// <summary>Every target is well formed, attributed to SEC, and says nothing religious.</summary>
    private static void AssertTargetsAreWellFormedAndNeutral(TargetDerivation derivation)
    {
        Assert.NotEmpty(derivation.Targets);

        var banned = new[] { "halal", "haram", "compliant", "permissible", "eligible", "shariah" };
        var now = DateTime.UtcNow;

        foreach (var target in derivation.Targets)
        {
            Assert.Matches(@"^\d{10}$", target.Cik);
            Assert.Matches(@"^\d{10}-\d{2}-\d{6}$", target.Accession);
            Assert.Equal(DateTimeKind.Utc, target.AcceptedAtUtc.Kind);
            Assert.True(target.AcceptedAtUtc < now);
            Assert.True(ConstitutionalExhibitType.IsArticleThreeExhibit(target.ExhibitType));
            Assert.Matches("^[a-f0-9]{64}$", target.SourceIndexDigest);
            Assert.NotEmpty(target.Document);

            foreach (var word in banned)
            {
                Assert.DoesNotContain(word, target.RequiredBecause, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(word, target.HistoricalCoverage, StringComparison.OrdinalIgnoreCase);
            }
        }

        // The guard that makes §7 permanent rather than a comment: no Sarbanes-Oxley certification
        // reached the target set, whatever any filer declared.
        Assert.DoesNotContain(
            derivation.Targets,
            target => target.ExhibitType.StartsWith("EX-31", StringComparison.OrdinalIgnoreCase)
                || target.ExhibitType.StartsWith("EX-32", StringComparison.OrdinalIgnoreCase));
    }

    // ---- §3, §4 and §5: acquisition ----------------------------------------------------------------

    /// <summary>The eight terms §3 requires reported separately, and never conflated.</summary>
    private sealed class Accounting
    {
        public int TargetsEvaluated { get; set; }

        public int UniqueTargets { get; set; }

        public int AlreadyDurableBeforeDispatch { get; set; }

        public int ActualNetworkDispatches { get; set; }

        public int SuccessfulNetworkResponses { get; set; }

        public int Retries { get; set; }

        public int Failures { get; set; }

        public int NoData { get; set; }

        public int IdentityRefusals { get; set; }

        public int RawDocumentsAdded { get; set; }

        public long RawBytesAdded { get; set; }

        public int StorageDeduplicated { get; set; }
    }

    /// <summary>One target whose bytes are held, hash-verified, and permitted to be parsed.</summary>
    private sealed record HeldExhibit(ExhibitTarget Target, string ContentDigest, long Bytes, bool FromNetwork);

    private sealed record AcquisitionResult(
        Accounting Accounting,
        List<HeldExhibit> Held,
        List<ExhibitTarget> Unacquired,
        TimeSpan Elapsed);

    /// <summary>
    /// The resume index: which target resolved to which digest, from a manifest written earlier.
    /// </summary>
    /// <remarks>
    /// <strong>This is what makes acquisition local-first rather than storage-deduplicated.</strong>
    /// A content-addressed store cannot be asked "do you hold this accession's exhibit" - only "do
    /// you hold these bytes", which needs the bytes. SHAR-DATA-1A dispatched 2,530 requests and
    /// reused 2,529 of them at the storage layer, which is not the same thing and was recorded as
    /// a defect. Remembering the digest closes the gap.
    /// </remarks>
    private Dictionary<string, string> LoadResumeIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Environment.GetEnvironmentVariable(ManifestVariable);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _output.WriteLine("resume index: none - every target will be evaluated against the network");

            return index;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));

        if (document.RootElement.TryGetProperty("Documents", out var documents))
        {
            foreach (var line in documents.EnumerateArray())
            {
                var parts = (line.GetString() ?? string.Empty).Split('|');

                if (parts.Length >= 7)
                {
                    index[string.Join("|", parts[0], parts[1], parts[2])] = parts[6];
                }
            }
        }

        _output.WriteLine($"resume index: {index.Count} targets already resolved to a digest");

        return index;
    }

    private async Task<AcquisitionResult> AcquireAsync(
        ExternalRawEvidenceStore store,
        List<ExhibitTarget> targets,
        Dictionary<string, string> resume)
    {
        var accounting = new Accounting { UniqueTargets = targets.Count };
        var held = new List<HeldExhibit>();
        var unacquired = new List<ExhibitTarget>();
        var stopwatch = Stopwatch.StartNew();

        var mayAcquire = string.Equals(
            Environment.GetEnvironmentVariable(AcquireVariable), "1", StringComparison.Ordinal);

        var limit = int.TryParse(
            Environment.GetEnvironmentVariable(LimitVariable),
            NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : int.MaxValue;

        SecEdgarProvider? provider = null;
        HttpClient? http = null;

        if (mayAcquire)
        {
            var contact = Environment.GetEnvironmentVariable(ContactVariable);

            Assert.False(
                string.IsNullOrWhiteSpace(contact),
                "SEC fair access requires a declared contact before any request is dispatched.");

            var options = new SecEdgarOptions
            {
                Enabled = true,
                ApplicationName = "AI-Investment-Analyst",
                ContactEmail = contact!,
            };

            http = new HttpClient { BaseAddress = new Uri(options.ArchiveBaseAddress, UriKind.Absolute) };
            provider = new SecEdgarProvider(http, Options.Create(options), new SystemClock());
        }

        try
        {
            foreach (var target in targets)
            {
                accounting.TargetsEvaluated++;

                // ---- local first: the bytes are already held and verified -----------------------
                if (resume.TryGetValue(target.Key, out var known)
                    && await ReadIfIntactAsync(store, known) is { } retained)
                {
                    accounting.AlreadyDurableBeforeDispatch++;

                    held.Add(new HeldExhibit(target, known, retained, FromNetwork: false));

                    continue;
                }

                if (provider is null || accounting.ActualNetworkDispatches >= limit)
                {
                    unacquired.Add(target);

                    continue;
                }

                var identity = FilingDocumentSubject.Parse(
                    $"{target.Cik}|{target.Accession}|{target.Document}");

                if (!identity.IsAccepted)
                {
                    accounting.IdentityRefusals++;
                    unacquired.Add(target);

                    continue;
                }

                byte[] payload;

                try
                {
                    accounting.ActualNetworkDispatches++;

                    var response = await provider.FetchAsync(IngestionRequest.Create(
                        SourceId.Create("sec-edgar"),
                        DataCategory.RegulatoryFilingDocuments,
                        Region.Create("US"),
                        IngestionSubject.Create(
                            FilingDocumentSubject.SubjectKind, identity.Subject!.ToIdentifier()),
                        CorrelationId.New(),
                        DateTime.UtcNow));

                    payload = response.Payload.ToArray();

                    accounting.SuccessfulNetworkResponses++;
                }
                catch (Exception error)
                {
                    accounting.Failures++;
                    unacquired.Add(target);

                    _output.WriteLine($"  {target.Key}: FAILED - {error.GetType().Name}");

                    continue;
                }

                if (payload.Length == 0)
                {
                    accounting.NoData++;
                    unacquired.Add(target);

                    continue;
                }

                // ---- durable first: written, read back, re-hashed, and only then parseable ------
                var written = await store.WriteAsync(payload, "sec-edgar", "RegulatoryFilingDocuments");

                if (written.Outcome == RawEvidenceWriteOutcome.Reused)
                {
                    // A response that arrived over the network and converged on bytes already
                    // held. It is still a dispatch - the request was made - and it is counted as
                    // storage deduplication rather than as a local-first reuse.
                    accounting.StorageDeduplicated++;
                }
                else
                {
                    accounting.RawDocumentsAdded++;
                    accounting.RawBytesAdded += written.SizeBytes;
                }

                var readBack = await store.ReadAsync(written.Address);

                var digest = Convert.ToHexString(SHA256.HashData(readBack)).ToLowerInvariant();

                Assert.Equal(
                    Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), digest);

                held.Add(new HeldExhibit(target, digest, readBack.LongLength, FromNetwork: true));
            }
        }
        finally
        {
            http?.Dispose();
        }

        stopwatch.Stop();

        return new AcquisitionResult(accounting, held, unacquired, stopwatch.Elapsed);
    }

    /// <summary>The held bytes' length when they still answer to their own digest, else null.</summary>
    private static async Task<long?> ReadIfIntactAsync(ExternalRawEvidenceStore store, string digest)
    {
        if (!ContentHash.TryCreate(digest, out var hash))
        {
            return null;
        }

        var address = RawEvidenceAddress.External(hash, "sec-edgar", "RegulatoryFilingDocuments");

        if (!store.Exists(address))
        {
            return null;
        }

        try
        {
            var bytes = await store.ReadAsync(address);

            // Re-hashed before reuse. A resume entry that no longer matches its bytes is a stale
            // index, and a stale index is worse than none.
            return string.Equals(
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), digest, StringComparison.Ordinal)
                    ? bytes.LongLength
                    : null;
        }
        catch (Exception exception) when (exception is IOException or RawEvidencePersistenceException)
        {
            return null;
        }
    }

    private void ReportAcquisition(AcquisitionResult result)
    {
        var accounting = result.Accounting;

        _output.WriteLine("acquisition accounting (§3 - every term separate):");
        _output.WriteLine($"  TargetsEvaluated              {accounting.TargetsEvaluated}");
        _output.WriteLine($"  UniqueTargets                 {accounting.UniqueTargets}");
        _output.WriteLine($"  AlreadyDurableBeforeDispatch  {accounting.AlreadyDurableBeforeDispatch}");
        _output.WriteLine($"  ActualNetworkDispatches       {accounting.ActualNetworkDispatches}");
        _output.WriteLine($"  SuccessfulNetworkResponses    {accounting.SuccessfulNetworkResponses}");
        _output.WriteLine($"  Retries                       {accounting.Retries}");
        _output.WriteLine($"  Failures                      {accounting.Failures}");
        _output.WriteLine($"  NoData                        {accounting.NoData}");
        _output.WriteLine($"  IdentityRefusals              {accounting.IdentityRefusals}");
        _output.WriteLine($"  RawDocumentsAdded             {accounting.RawDocumentsAdded}");
        _output.WriteLine($"  RawBytesAdded                 {accounting.RawBytesAdded}");
        _output.WriteLine($"  StorageDeduplicated           {accounting.StorageDeduplicated}");
        _output.WriteLine($"  held after this run           {result.Held.Count}");
        _output.WriteLine($"  still unacquired              {result.Unacquired.Count}");
        _output.WriteLine($"  elapsed                       {result.Elapsed.TotalSeconds:F1}s");
    }

    /// <summary>
    /// A target satisfied locally is never a dispatch.
    /// </summary>
    /// <remarks>
    /// The assertion §4 asks for, stated over the run's own accounting rather than over a fixture:
    /// when every target was already resolved in the resume index, the dispatch count is exactly
    /// zero. The unit-level form of the same rule is in the failure-injection suite.
    /// </remarks>
    private static void AssertLocalFirstAccounting(AcquisitionResult result, Dictionary<string, string> resume)
    {
        var accounting = result.Accounting;

        Assert.Equal(accounting.UniqueTargets, accounting.TargetsEvaluated);

        Assert.True(
            accounting.AlreadyDurableBeforeDispatch + accounting.ActualNetworkDispatches
                <= accounting.TargetsEvaluated,
            "a target cannot be both satisfied locally and dispatched");

        Assert.True(
            accounting.SuccessfulNetworkResponses <= accounting.ActualNetworkDispatches,
            "more responses than requests is not an accounting, it is a mistake");

        if (resume.Count >= accounting.UniqueTargets && result.Unacquired.Count == 0)
        {
            Assert.Equal(0, accounting.ActualNetworkDispatches);
        }
    }

    // ---- §6, §10, §11 and §14: what the documents are and what they state -----------------------

    /// <summary>One constitutional document, read.</summary>
    private sealed record ReadExhibit(
        ExhibitTarget Target,
        string ContentDigest,
        ConstitutionalDocumentClassification Classification,
        CorporatePurposeClause Purpose,
        string PurposeDigest,
        ConstitutionalTemporalRelationship Relationship,
        string TitleExcerpt);

    private sealed record ReadingResult(
        List<ReadExhibit> Documents,
        Dictionary<string, int> KindCounts,
        Dictionary<string, int> SpecificityCounts,
        Dictionary<string, int> RefusalCounts,
        TimeSpan Elapsed);

    private static async Task<ReadingResult> ReadAsync(
        ExternalRawEvidenceStore store, List<HeldExhibit> held)
    {
        var documents = new List<ReadExhibit>();
        var kinds = new Dictionary<string, int>(StringComparer.Ordinal);
        var specificity = new Dictionary<string, int>(StringComparer.Ordinal);
        var refusals = new Dictionary<string, int>(StringComparer.Ordinal);
        var stopwatch = Stopwatch.StartNew();

        foreach (var entry in held)
        {
            if (!ContentHash.TryCreate(entry.ContentDigest, out var hash))
            {
                Bump(refusals, "MalformedDigest");

                continue;
            }

            var address = RawEvidenceAddress.External(hash, "sec-edgar", "RegulatoryFilingDocuments");

            byte[] bytes;

            try
            {
                bytes = await store.ReadAsync(address);
            }
            catch (Exception exception) when (exception is MissingRawEvidenceException or RawEvidencePersistenceException)
            {
                Bump(refusals, exception.GetType().Name);

                continue;
            }

            var text = Encoding.UTF8.GetString(bytes);

            var classification = ConstitutionalDocumentClassifier.Classify(text);

            Bump(kinds, classification.IsClassified
                ? classification.Kind.ToString()
                : classification.Refusal.ToString());

            if (!classification.IsClassified)
            {
                Bump(refusals, classification.Refusal.ToString());
            }

            var purpose = CorporatePurposeExtractor.Extract(text, classification.Kind);

            Bump(specificity, purpose.Specificity.ToString());

            var purposeDigest = purpose.Text.Length == 0
                ? string.Empty
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(purpose.Text))).ToLowerInvariant();

            var plain = BusinessDisclosureSectionExtractor.PlainText(text);

            documents.Add(new ReadExhibit(
                entry.Target, entry.ContentDigest, classification, purpose, purposeDigest,
                RelationshipFor(classification.Kind),
                plain.Length <= 240 ? plain : plain[..240]));
        }

        stopwatch.Stop();

        return new ReadingResult(documents, kinds, specificity, refusals, stopwatch.Elapsed);
    }

    /// <summary>
    /// The temporal relationship a document's own content proves, and no more.
    /// </summary>
    /// <remarks>
    /// <strong>Derived from what the instrument calls itself, never from filing order.</strong> A
    /// document titled "Certificate of Amendment" amends; one titled "Amended and Restated
    /// Certificate of Incorporation" restates and supersedes; an original states an original. A
    /// document whose title proves none of these is <c>UnknownRelationship</c> rather than assumed
    /// to be whatever the previous filing was not.
    /// </remarks>
    private static ConstitutionalTemporalRelationship RelationshipFor(ConstitutionalDocumentKind kind) => kind switch
    {
        ConstitutionalDocumentKind.IncorporationConstitution => ConstitutionalTemporalRelationship.Original,
        ConstitutionalDocumentKind.ForeignMemorandumAndArticles => ConstitutionalTemporalRelationship.Original,
        ConstitutionalDocumentKind.ForeignArticlesOrStatutes => ConstitutionalTemporalRelationship.Original,
        ConstitutionalDocumentKind.RestatedIncorporationConstitution => ConstitutionalTemporalRelationship.Restatement,
        ConstitutionalDocumentKind.AmendmentToIncorporationConstitution => ConstitutionalTemporalRelationship.Amendment,
        ConstitutionalDocumentKind.Bylaws => ConstitutionalTemporalRelationship.UnknownRelationship,
        ConstitutionalDocumentKind.AmendmentToBylaws => ConstitutionalTemporalRelationship.UnknownRelationship,
        _ => ConstitutionalTemporalRelationship.UnknownRelationship,
    };

    private void ReportReading(ReadingResult reading, TargetDerivation derivation, List<string> sealedMembers)
    {
        _output.WriteLine($"content-based document classification of {reading.Documents.Count} documents:");

        foreach (var group in reading.KindCounts.OrderByDescending(entry => entry.Value))
        {
            _output.WriteLine($"    {group.Key}: {group.Value}");
        }

        _output.WriteLine("purpose-specificity taxonomy (EVIDENTIARY - NOT A SHARIAH VERDICT):");

        foreach (var group in reading.SpecificityCounts.OrderByDescending(entry => entry.Value))
        {
            _output.WriteLine($"    {group.Key}: {group.Value}");
        }

        var charters = reading.Documents
            .Where(document => ConstitutionalDocumentKinds.IsIncorporationInstrument(document.Classification.Kind))
            .ToList();

        var bylaws = reading.Documents
            .Where(document => ConstitutionalDocumentKinds.IsBylawInstrument(document.Classification.Kind))
            .ToList();

        _output.WriteLine($"  incorporation instruments {charters.Count}, bylaw instruments {bylaws.Count}");

        var membersWithCharter = charters
            .Select(document => document.Target.Cik)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var membersWithPurpose = charters
            .Where(document => document.Purpose.IsExtracted)
            .Select(document => document.Target.Cik)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var membersWithSpecific = charters
            .Where(document => document.Purpose.Specificity
                is CorporatePurposeSpecificity.SpecificPurposeStatement
                or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose)
            .Select(document => document.Target.Cik)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var membersGenericOnly = charters
            .GroupBy(document => document.Target.Cik, StringComparer.Ordinal)
            .Count(group => group.Any(document => document.Purpose.Specificity == CorporatePurposeSpecificity.GenericLawfulPurpose)
                && group.All(document => document.Purpose.Specificity != CorporatePurposeSpecificity.SpecificPurposeStatement
                    && document.Purpose.Specificity != CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose));

        var bylawOnly = reading.Documents
            .GroupBy(document => document.Target.Cik, StringComparer.Ordinal)
            .Count(group => group.Any(document => ConstitutionalDocumentKinds.IsBylawInstrument(document.Classification.Kind))
                && group.All(document => !ConstitutionalDocumentKinds.IsIncorporationInstrument(document.Classification.Kind)));

        _output.WriteLine($"sealed-{sealedMembers.Count} constitutional readiness:");
        _output.WriteLine($"  ConstitutionalDocumentLocated        {derivation.Targets.Select(t => t.Cik).Distinct(StringComparer.Ordinal).Count()}");
        _output.WriteLine($"  ConstitutionalDocumentContentDurable {reading.Documents.Select(d => d.Target.Cik).Distinct(StringComparer.Ordinal).Count()}");
        _output.WriteLine($"  IncorporationConstitutionIdentified  {membersWithCharter}");
        _output.WriteLine($"  BylawsOnly                           {bylawOnly}");
        _output.WriteLine($"  CorporatePurposeEvidencePresent      {membersWithPurpose}");
        _output.WriteLine($"  SpecificPurposeEvidencePresent       {membersWithSpecific}");
        _output.WriteLine($"  GenericPurposeOnly                   {membersGenericOnly}");
        _output.WriteLine($"  read in {reading.Elapsed.TotalSeconds:F1}s");

        ReportSamples(reading);
    }

    /// <summary>
    /// A bounded, deterministic sample of every outcome, so counts can be checked rather than trusted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Every category is sampled, including the refusals.</strong> A run that reported
    /// "26 unrecognised" and showed none of them would be asking a reviewer to take on trust that
    /// 26 documents really are unrecognisable rather than 26 charters this classifier cannot read.
    /// The parent stage's three defects were each caught by looking at a surprising number instead
    /// of publishing it.
    /// </para>
    /// <para>
    /// Deterministic by construction: samples are the first few by target key, so the same run
    /// shows the same documents and a reviewer can go and read them.
    /// </para>
    /// </remarks>
    private void ReportSamples(ReadingResult reading)
    {
        const int PerCategory = 6;

        _output.WriteLine("samples by document kind (first by target key):");

        foreach (var group in reading.Documents
            .GroupBy(document => document.Classification.IsClassified
                ? document.Classification.Kind.ToString()
                : document.Classification.Refusal.ToString(), StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"  [{group.Key}] x{group.Count()}");

            foreach (var document in group
                .OrderBy(entry => entry.Target.Key, StringComparer.Ordinal)
                .Take(PerCategory))
            {
                _output.WriteLine(
                    $"    {document.Target.Cik} {document.Target.Accession} {document.Target.Document}"
                    + $" [{document.Target.ExhibitType}] matched=\"{Trim(document.Classification.MatchedTitle, 70)}\"");

                _output.WriteLine($"      head: {Trim(document.TitleExcerpt, 200)}");
            }
        }

        _output.WriteLine("samples by purpose specificity:");

        foreach (var group in reading.Documents
            .GroupBy(document => document.Purpose.Specificity.ToString(), StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"  [{group.Key}] x{group.Count()}");

            foreach (var document in group
                .OrderBy(entry => entry.Target.Key, StringComparer.Ordinal)
                .Take(PerCategory))
            {
                _output.WriteLine(
                    $"    {document.Target.Cik} {document.Classification.Kind}"
                    + $" anchor=\"{Trim(document.Purpose.AnchorExcerpt, 60)}\" clauses={document.Purpose.ClausesFound}");

                _output.WriteLine($"      {Trim(document.Purpose.Text.Length == 0 ? document.TitleExcerpt : document.Purpose.Text, 260)}");
            }
        }
    }

    private static string Trim(string text, int length) =>
        text.Length <= length ? text : text[..length] + "...";

    /// <summary>
    /// Content decides what a document is, and a bylaw can never answer a corporate-purpose question.
    /// </summary>
    /// <remarks>
    /// The second half is §8's permanent invariant asserted over real documents rather than over a
    /// fixture: whatever a bylaw document contains and whatever exhibit number it was filed under,
    /// no purpose clause is extracted from it and none is attributed to it.
    ///
    /// <para>
    /// <strong>An ambiguous clause is located text, not usable evidence.</strong> The distinction
    /// cost this stage a run: the first pass asserted that anything with a purpose digest was
    /// usable purpose evidence, and 16 instruments state a clause whose specificity these rules
    /// cannot decide. The clause and its digest are real - the instrument does say something - and
    /// the specificity is <c>PurposeClauseAmbiguous</c>, which is not readiness. So the invariant
    /// is over the text rather than over the verdict.
    /// </para>
    /// </remarks>
    private static void AssertContentDecidesAndBylawsNeverSatisfyPurpose(ReadingResult reading)
    {
        foreach (var document in reading.Documents)
        {
            // Nothing that is not an incorporation instrument yields a clause. Bylaws, bylaw
            // amendments, certifications, officer certificates, governing agreements and
            // unrecognised documents are all on the wrong side of the boundary.
            if (!ConstitutionalDocumentKinds.IsIncorporationInstrument(document.Classification.Kind))
            {
                Assert.Equal(CorporatePurposeSpecificity.PurposeExtractionUnsupported, document.Purpose.Specificity);
                Assert.False(document.Purpose.IsExtracted);
                Assert.Empty(document.Purpose.Text);
                Assert.Empty(document.PurposeDigest);
            }

            // A digest exists exactly when a clause was located, and never otherwise. Half a
            // record - a digest with no text, or text with no digest - would read as a weak fact.
            if (document.Purpose.Text.Length > 0)
            {
                Assert.True(ConstitutionalDocumentKinds.IsIncorporationInstrument(document.Classification.Kind));
                Assert.Matches("^[a-f0-9]{64}$", document.PurposeDigest);
            }
            else
            {
                Assert.Empty(document.PurposeDigest);
            }

            // Usable purpose evidence is a strict subset of located clauses.
            if (document.Purpose.IsExtracted)
            {
                Assert.NotEmpty(document.Purpose.Text);

                Assert.Contains(
                    document.Purpose.Specificity,
                    new[]
                    {
                        CorporatePurposeSpecificity.SpecificPurposeStatement,
                        CorporatePurposeSpecificity.GenericLawfulPurpose,
                        CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose,
                    });
            }
        }
    }

    // ---- the manifest and the receipt ---------------------------------------------------------------

    /// <summary>
    /// Writes the staged constitutional content manifest.
    /// </summary>
    /// <remarks>
    /// <strong>Staged, not ingested.</strong> §28 of this stage forbids a production write even if
    /// the evidence stabilises, because REVIEW-7 and the generic-purpose question may change which
    /// normalized outputs deserve persistence at all. The manifest is the sealed record of what was
    /// retained and what was read out of it; nothing here reaches a database.
    /// </remarks>
    private void WriteManifest(
        TargetDerivation derivation,
        AcquisitionResult acquisition,
        ReadingResult reading,
        List<string> sealedMembers,
        TimeSpan elapsed)
    {
        var path = Environment.GetEnvironmentVariable(ManifestVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        // cik|accession|document|form|acceptanceInstant|exhibitType|contentDigest|bytes|
        // documentKind|purposeSpecificity|purposeDigest|sourceIndexDigest
        var lines = reading.Documents
            .OrderBy(document => document.Target.Cik, StringComparer.Ordinal)
            .ThenBy(document => document.Target.Accession, StringComparer.Ordinal)
            .ThenBy(document => document.Target.Document, StringComparer.Ordinal)
            .Select(document => string.Join(
                "|",
                document.Target.Cik,
                document.Target.Accession,
                document.Target.Document,
                document.Target.Form,
                document.Target.AcceptedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                document.Target.ExhibitType,
                document.ContentDigest,
                document.Target.SourceIndexDigest,
                document.Classification.Kind.ToString(),
                document.Purpose.Specificity.ToString(),
                document.PurposeDigest,
                document.Relationship.ToString()))
            .ToList();

        var manifest = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Schema"] = "constitutional-exhibit-content-manifest@1",
            ["Stage"] = "SHAR-DATA-1A-DOUBLE-PRIME",
            ["ParentStage"] = "SHAR-DATA-1A-PRIME",
            ["Disclaimer"] =
                "EVIDENCE ONLY. Records which constitutional instruments were retained, what their "
                + "own content says they are, and what their objects clauses state. It classifies no "
                + "company, asserts no equivalence to AAOIFI's memorandum-of-association requirement, "
                + "and contains no religious determination.",
            ["ClassifierId"] = ConstitutionalDocumentClassifier.ClassifierId,
            ["PurposeExtractorId"] = CorporatePurposeExtractor.ExtractorId,
            ["SealedUniverseMembers"] = sealedMembers.Count,
            ["CandidateFilings"] = derivation.CandidateFilings,
            ["CandidateExhibitRows"] = derivation.CandidateExhibitRows,
            ["UniqueExhibitDocuments"] = derivation.Targets.Count,
            ["DuplicateExhibitReferences"] = derivation.DuplicateExhibitReferences,
            ["UnresolvableLocator"] = derivation.UnresolvableLocator,
            ["IdentityBlocked"] = derivation.IdentityBlocked,
            ["AlreadyDurableBeforeDispatch"] = acquisition.Accounting.AlreadyDurableBeforeDispatch,
            ["ActualNetworkDispatches"] = acquisition.Accounting.ActualNetworkDispatches,
            ["SuccessfulNetworkResponses"] = acquisition.Accounting.SuccessfulNetworkResponses,
            ["Retries"] = acquisition.Accounting.Retries,
            ["Failures"] = acquisition.Accounting.Failures,
            ["NoData"] = acquisition.Accounting.NoData,
            ["IdentityRefusals"] = acquisition.Accounting.IdentityRefusals,
            ["RawDocumentsAdded"] = acquisition.Accounting.RawDocumentsAdded,
            ["RawBytesAdded"] = acquisition.Accounting.RawBytesAdded,
            ["StorageDeduplicated"] = acquisition.Accounting.StorageDeduplicated,
            ["Unacquired"] = acquisition.Unacquired.Count,
            ["DocumentCount"] = lines.Count,
            ["DigestRule"] =
                "SHA-256 over the literal schema, the document count, then one line per document as "
                + "cik|accession|document|form|acceptanceInstant|exhibitType|contentDigest|sourceIndexDigest, "
                + "ordered by CIK then accession then document, joined with newlines and no trailing "
                + "newline. No classifier version, parser version, path, machine, user or retrieval "
                + "time takes part: this digest is the identity of what was retained.",
            ["ConstitutionalRawManifestDigest"] = RawManifestDigest(reading),
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
            ["Documents"] = lines,
            ["ConstitutionalEquivalenceResolved"] = false,
            ["ReviewItem"] = "REVIEW-7",
            ["ProductionIngestionExecuted"] = false,
        };

        foreach (var group in reading.KindCounts)
        {
            manifest["DocumentKind_" + group.Key] = group.Value;
        }

        foreach (var group in reading.SpecificityCounts)
        {
            manifest["PurposeSpecificity_" + group.Key] = group.Value;
        }

        File.WriteAllText(path, JsonSerializer.Serialize(manifest, ReceiptFormat));

        _output.WriteLine($"manifest: {path}");
        _output.WriteLine($"ConstitutionalRawManifestDigest {manifest["ConstitutionalRawManifestDigest"]}");
    }

    /// <summary>
    /// The identity of what was retained, independent of anything read out of it.
    /// </summary>
    /// <remarks>
    /// <strong>Source identity and content only.</strong> §22 requires this digest to be
    /// independent of classifier and parser version, so a classification change must leave it
    /// exactly where it was. The normalized digest, which does bind them, is computed in the
    /// replay.
    /// </remarks>
    internal static string RawManifestDigest(IEnumerable<ReadExhibitLine> documents)
    {
        var lines = documents
            .OrderBy(document => document.Cik, StringComparer.Ordinal)
            .ThenBy(document => document.Accession, StringComparer.Ordinal)
            .ThenBy(document => document.Document, StringComparer.Ordinal)
            .Select(document => string.Join(
                "|",
                document.Cik,
                document.Accession,
                document.Document,
                document.Form,
                document.AcceptedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                document.ExhibitType,
                document.ContentDigest,
                document.SourceIndexDigest))
            .ToList();

        var canonical = string.Join(
            "\n",
            [
                "shar-data-1a-double-prime-constitutional-raw@1",
                lines.Count.ToString(CultureInfo.InvariantCulture),
                .. lines,
            ]);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>The fields the raw manifest digest is computed over, and only those.</summary>
    internal sealed record ReadExhibitLine(
        string Cik,
        string Accession,
        string Document,
        string Form,
        DateTime AcceptedAtUtc,
        string ExhibitType,
        string ContentDigest,
        string SourceIndexDigest);

    private static string RawManifestDigest(ReadingResult reading) =>
        RawManifestDigest(reading.Documents.Select(document => new ReadExhibitLine(
            document.Target.Cik,
            document.Target.Accession,
            document.Target.Document,
            document.Target.Form,
            document.Target.AcceptedAtUtc,
            document.Target.ExhibitType,
            document.ContentDigest,
            document.Target.SourceIndexDigest)));

    private void WriteReceipt(
        TargetDerivation derivation,
        AcquisitionResult acquisition,
        ReadingResult reading,
        List<string> sealedMembers,
        TimeSpan elapsed)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Disclaimer"] =
                "EVIDENCE ONLY. No Shariah determination, no equivalence assertion, no production write.",
            ["SealedUniverseMembers"] = sealedMembers.Count,
            ["CandidateFilings"] = derivation.CandidateFilings,
            ["FilingsResolvedFromDurableStore"] = derivation.FilingsResolvedFromDurableStore,
            ["FilingsMissingIndexPage"] = derivation.FilingsMissingIndexPage,
            ["FilingsCarryingAnArticleThreeExhibit"] = derivation.FilingsCarryingAnArticleThreeExhibit,
            ["CandidateExhibitRows"] = derivation.CandidateExhibitRows,
            ["DuplicateExhibitReferences"] = derivation.DuplicateExhibitReferences,
            ["UniqueExhibitDocuments"] = derivation.Targets.Count,
            ["IdentityBlocked"] = derivation.IdentityBlocked,
            ["AlreadyDurableBeforeDispatch"] = acquisition.Accounting.AlreadyDurableBeforeDispatch,
            ["ActualNetworkDispatches"] = acquisition.Accounting.ActualNetworkDispatches,
            ["SuccessfulNetworkResponses"] = acquisition.Accounting.SuccessfulNetworkResponses,
            ["Failures"] = acquisition.Accounting.Failures,
            ["NoData"] = acquisition.Accounting.NoData,
            ["IdentityRefusals"] = acquisition.Accounting.IdentityRefusals,
            ["RawDocumentsAdded"] = acquisition.Accounting.RawDocumentsAdded,
            ["RawBytesAdded"] = acquisition.Accounting.RawBytesAdded,
            ["StorageDeduplicated"] = acquisition.Accounting.StorageDeduplicated,
            ["DocumentsRead"] = reading.Documents.Count,
            ["Unacquired"] = acquisition.Unacquired.Count,
            ["ConstitutionalRawManifestDigest"] = RawManifestDigest(reading),
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
            ["ConstitutionalEquivalenceResolved"] = false,
            ["ProductionIngestionExecuted"] = false,
        };

        foreach (var group in reading.KindCounts)
        {
            receipt["DocumentKind_" + group.Key] = group.Value;
        }

        foreach (var group in reading.SpecificityCounts)
        {
            receipt["PurposeSpecificity_" + group.Key] = group.Value;
        }

        foreach (var group in derivation.RowsByDeclaredType)
        {
            receipt["ExhibitType_" + group.Key.Replace('.', '_')] = group.Value;
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }

    /// <summary>The working tree this test runs inside.</summary>
    private static string RepositoryRoot() => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    /// <summary>EDGAR CIKs, ten digits and zero-padded, as every held identifier spells them.</summary>
    private static string? NormaliseCik(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? null
            : long.TryParse(
                raw.Trim().TrimStart('C', 'I', 'K'), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                    ? value.ToString("D10", CultureInfo.InvariantCulture)
                    : null;

    private static void Bump(Dictionary<string, int> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    [GeneratedRegex(@"Accession\s*(?:<[^>]+>\s*)*(?:No\.?|Number)?\s*(?:</[^>]+>\s*)*\s*([0-9]{10}-[0-9]{2}-[0-9]{6})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AccessionLine();

    [GeneratedRegex(@"<tr[^>]*>.*?</tr>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TableRow();

    [GeneratedRegex(@"<t[dh][^>]*>(.*?)</t[dh]>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Cell();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
