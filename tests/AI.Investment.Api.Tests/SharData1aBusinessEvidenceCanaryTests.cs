using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Ingestion.Providers;
using AI.Investment.Infrastructure.Time;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// SHAR-DATA-1A: acquiring point-in-time business-activity evidence, and refusing to pretend.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This canary gathers evidence and issues no ruling.</strong> It records what a company
/// states its corporate purposes are and what business it reports conducting, with the exact
/// instant each statement became public. It does not decide whether any of that is permissible;
/// that belongs to the sealed AAOIFI methodology engine, and only once the evidence exists.
/// </para>
/// <para>
/// <strong>The blocker it attacks.</strong> SHAR-1B measured business-activity readiness at 0 of
/// 400, with 399 members carrying only <c>company.sic</c> - a current-state code INT-1A measured as
/// <c>CollapsedToRetrievalInstant</c>, so it cannot prove when it became public and answers no
/// historical question. That is finding M7, and it blocks AAOIFI clauses 3/2 and 3/4/1 at all 57
/// INT-1D cutoffs.
/// </para>
/// <para>
/// <strong>Durable-first, always.</strong> Bytes are acquired, hashed, written to the external
/// durable store, read back and re-hashed before anything is parsed. A document that cannot be
/// retained is not a document this platform has.
/// </para>
/// <para>
/// Gated off by default. No production write, no AI call, no Shariah determination.
/// </para>
/// </remarks>
public sealed class SharData1aBusinessEvidenceCanaryTests
{
    internal const string GateVariable = "AIINV_SHARDATA1A";

    /// <summary>"canary" for the representative set, "all" for the sealed 400.</summary>
    internal const string ScopeVariable = "AIINV_SHARDATA1A_SCOPE";

    internal const string ReceiptVariable = "AIINV_SHARDATA1A_RECEIPT";

    /// <summary>
    /// Where to write the sealed acquisition manifest.
    /// </summary>
    /// <remarks>
    /// The manifest is what makes the normalization replay possible with the network hard
    /// disabled: it maps each filing to the content digest its bytes were stored under, so the
    /// replay can find them without asking EDGAR what the accession contains.
    /// </remarks>
    internal const string ManifestVariable = "AIINV_SHARDATA1A_MANIFEST";

    /// <summary>The external durable root. An unconfigured root is a refusal, never a fallback.</summary>
    internal const string StoreVariable = "AIINV_SHARDATA1A_STORE";

    /// <summary>SEC fair-access requires a declared contact. No contact, no requests.</summary>
    internal const string ContactVariable = "AIINV_SEC_CONTACT";

    /// <summary>Whether to fetch the selected documents, not only the submissions indexes.</summary>
    internal const string DocumentsVariable = "AIINV_SHARDATA1A_DOCUMENTS";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The first INT-1D cutoff. Evidence must be knowable by a cutoff to count at it.</summary>
    private static readonly DateTime FirstCutoff = new(2021, 9, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    /// <summary>
    /// The annual filing forms that carry an issuer's own description of its business.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Closed and deliberately small. 10-K Item 1, 20-F Item 4 and 40-F's incorporated AIF are the
    /// three places a filer states what it does under a signature. A 10-Q has no business
    /// description, an 8-K describes one event, and a registration statement describes a company
    /// that may not yet be the one in the universe.
    /// </para>
    /// <para>
    /// Amendments are included because an amended annual report can restate the business
    /// description, and excluding them would let a superseded description stand.
    /// </para>
    /// </remarks>
    private static readonly HashSet<string> AnnualForms = new(StringComparer.Ordinal)
    {
        "10-K", "10-K/A", "10-KT", "10-KT/A", "20-F", "20-F/A", "40-F", "40-F/A",
    };

    /// <summary>
    /// Forms that can carry a constitutional document as an exhibit.
    /// </summary>
    /// <remarks>
    /// A charter reaches EDGAR as an exhibit rather than as a filing of its own: EX-3.1 on an 8-K
    /// under Item 5.03, or on the annual report. The form is the envelope; the exhibit is the
    /// evidence, and finding it needs the filing's exhibit index rather than its primary document.
    /// </remarks>
    private static readonly HashSet<string> CharterBearingForms = new(StringComparer.Ordinal)
    {
        "8-K", "8-K/A", "10-K", "10-K/A", "20-F", "20-F/A", "S-1", "S-1/A", "DEF 14A",
    };

    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Which digest each filing's document resolved to, read from a previous manifest.
    /// </summary>
    /// <remarks>
    /// Empty on a first run, so a first run acquires everything. Populated afterwards, so a
    /// resumed or repeated run acquires only what is genuinely missing.
    /// </remarks>
    private readonly Dictionary<string, string> _resume = new(StringComparer.Ordinal);

    public SharData1aBusinessEvidenceCanaryTests(ITestOutputHelper output) => _output = output;

    /// <summary>Loads the resume index from a manifest written by an earlier run, if there is one.</summary>
    private void LoadResumeIndex()
    {
        var path = Environment.GetEnvironmentVariable(ManifestVariable);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));

        if (!document.RootElement.TryGetProperty("Documents", out var lines))
        {
            return;
        }

        foreach (var line in lines.EnumerateArray())
        {
            var parts = (line.GetString() ?? string.Empty).Split('|');

            if (parts.Length == 6)
            {
                // Keyed by cik|accession, because the primary document name is what the index is
                // being asked to supply and cannot also be part of the question.
                _resume[parts[0] + "|" + parts[1]] = parts[4];
            }
        }

        _output.WriteLine($"resume index: {_resume.Count} documents already retained");
    }

    [SkippableFact]
    public async Task Business_activity_evidence_targets_are_derived_from_authoritative_submissions()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-DATA-1A canary is off. Set {GateVariable}=1, {StoreVariable} to a durable "
            + $"root and {ContactVariable} to a declared SEC contact to run it.");

        var contact = Environment.GetEnvironmentVariable(ContactVariable);

        Assert.False(
            string.IsNullOrWhiteSpace(contact),
            "SEC fair access requires a declared contact. Acquisition is refused without one, "
            + "before any request is dispatched.");

        var storeRoot = Environment.GetEnvironmentVariable(StoreVariable);

        Assert.False(
            string.IsNullOrWhiteSpace(storeRoot),
            "An unconfigured durable root is a refusal, never a fallback to build output. Bytes "
            + "that cannot be retained should not be fetched.");

        var store = new ExternalRawEvidenceStore(
            Options.Create(new RawEvidenceOptions { ExternalRootPath = storeRoot! }));

        Assert.True(store.IsConfigured, store.ConfigurationRefusal ?? "durable root refused");

        LoadResumeIndex();

        // ---- the population -------------------------------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var sealedMembers = members
            .Select(member => member.Cik)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(400, sealedMembers.Count);

        var scope = Environment.GetEnvironmentVariable(ScopeVariable) ?? "canary";

        var targets = string.Equals(scope, "all", StringComparison.Ordinal)
            ? sealedMembers
            : CanarySelection(sealedMembers);

        _output.WriteLine($"SHAR-DATA-1A scope '{scope}': {targets.Count} of {sealedMembers.Count} members");
        _output.WriteLine("NO SHARIAH DETERMINATION IS PRODUCED. Evidence acquisition only.");

        // ---- the provider, exactly the repository's own -----------------------------------------
        var options = new SecEdgarOptions
        {
            Enabled = true,
            ApplicationName = "AI-Investment-Analyst",
            ContactEmail = contact!,
        };

        using var http = new HttpClient { BaseAddress = new Uri(options.BaseAddress, UriKind.Absolute) };

        var provider = new SecEdgarProvider(http, Options.Create(options), new SystemClock());

        var stopwatch = Stopwatch.StartNew();
        var accounting = new Accounting();
        var perCompany = new List<CompanyEvidenceTargets>();

        foreach (var cik in targets)
        {
            perCompany.Add(await SubmissionsAsync(provider, store, cik, accounting));
        }

        // ---- documents, only when explicitly asked for --------------------------------------
        //
        // Separate from the submissions pass because the two have different costs by three orders
        // of magnitude, and because the target count has to be derivable without committing to
        // the download it implies.
        var documents = new List<AcquiredDocument>();

        if (string.Equals(Environment.GetEnvironmentVariable(DocumentsVariable), "1", StringComparison.Ordinal))
        {
            foreach (var company in perCompany)
            {
                foreach (var filing in company.RequiredDocuments)
                {
                    documents.Add(await DocumentAsync(provider, store, company.Cik, filing, accounting));
                }
            }
        }

        stopwatch.Stop();

        Report(perCompany, accounting, stopwatch.Elapsed, sealedMembers.Count);

        if (documents.Count > 0)
        {
            ReportDocuments(documents);
            AssertDocumentsAreDurableAndAttributed(documents);
            WriteManifest(documents, scope);
        }

        AssertEvidenceIsNeutralAndPointInTime(perCompany);

        WriteReceipt(perCompany, accounting, stopwatch.Elapsed, scope, sealedMembers.Count);
    }

    // ---- acquisition -----------------------------------------------------------------------------

    /// <summary>Running totals a report can quote without recounting.</summary>
    private sealed class Accounting
    {
        public int ProviderRequests { get; set; }

        public int Retries { get; set; }

        public int Failures { get; set; }

        public int NoData { get; set; }

        public int RawDocumentsAdded { get; set; }

        public int ExistingRawReused { get; set; }

        public long RawBytesAdded { get; set; }

        public int IdentityRefused { get; set; }
    }

    /// <summary>One annual filing that states what the issuer does.</summary>
    /// <param name="Form">The form type, exactly as EDGAR reports it.</param>
    /// <param name="Accession">The accession number, the filing's identity.</param>
    /// <param name="PrimaryDocument">The primary document's filename inside the filing.</param>
    /// <param name="AcceptedAtUtc">
    /// SEC's own acceptance instant. The only admissible publication time: a filing date is a date,
    /// a retrieval time is about us, and neither proves when the document became public.
    /// </param>
    /// <param name="PeriodOfReport">The period the filing describes, when EDGAR states one.</param>
    private sealed record AnnualFiling(
        string Form,
        string Accession,
        string PrimaryDocument,
        DateTime AcceptedAtUtc,
        DateOnly? PeriodOfReport);

    /// <summary>What one company's submissions index proves about its business-evidence targets.</summary>
    private sealed record CompanyEvidenceTargets(
        string Cik,
        string SubmissionsDigest,
        long SubmissionsBytes,
        bool IdentityConfirmed,
        int TotalFilings,
        IReadOnlyList<AnnualFiling> AnnualFilings,
        int CharterBearingFilings,
        int AnnualFilingsKnowableByFirstCutoff,
        IReadOnlyList<AnnualFiling> RequiredDocuments,
        int CutoffsWithNoKnowableFiling,
        bool SubmissionsTableAtCap,
        string Classification);

    /// <summary>
    /// The filings actually needed: the latest knowable at each of the 57 cutoffs, deduplicated.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Far smaller than "every annual filing the issuer has ever made", and that difference is the
    /// whole acquisition budget. A company with 22 annual filings going back to the 1990s needs
    /// only the handful that were the current description during 2021-2026.
    /// </para>
    /// <para>
    /// <strong>Latest knowable, never latest.</strong> At a 2021 cutoff the answer is the annual
    /// report filed before that cutoff, not the one filed in 2024. Taking the latest would
    /// back-project a later description into earlier months, which is the look-ahead this whole
    /// subsystem exists to refuse.
    /// </para>
    /// </remarks>
    private static (List<AnnualFiling> Required, int CutoffsUncovered) RequiredForWindow(
        List<AnnualFiling> filings)
    {
        var required = new Dictionary<string, AnnualFiling>(StringComparer.Ordinal);
        var uncovered = 0;

        foreach (var cutoff in MonthlyCutoffs())
        {
            var latest = filings
                .Where(filing => filing.AcceptedAtUtc <= cutoff)
                .OrderByDescending(filing => filing.AcceptedAtUtc)
                .ThenBy(filing => filing.Accession, StringComparer.Ordinal)
                .FirstOrDefault();

            if (latest is null)
            {
                uncovered++;

                continue;
            }

            required[latest.Accession] = latest;
        }

        return (
            required.Values.OrderBy(filing => filing.AcceptedAtUtc).ToList(),
            uncovered);
    }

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

    private async Task<CompanyEvidenceTargets> SubmissionsAsync(
        SecEdgarProvider provider,
        ExternalRawEvidenceStore store,
        string cik,
        Accounting accounting)
    {
        var request = IngestionRequest.Create(
            SourceId.Create("sec-edgar"),
            DataCategory.RegulatoryFilings,
            Region.Create("US"),
            IngestionSubject.Create("Company", cik),
            CorrelationId.New(),
            DateTime.UtcNow);

        byte[] payload;

        try
        {
            accounting.ProviderRequests++;

            var response = await provider.FetchAsync(request);

            payload = response.Payload.ToArray();
        }
        catch (Exception error)
        {
            accounting.Failures++;

            _output.WriteLine($"  {cik}: acquisition FAILED - {error.GetType().Name}: {error.Message}");

            return new CompanyEvidenceTargets(
                cik, string.Empty, 0, false, 0, [], 0, 0, [], MonthlyCutoffs().Count, false, "RequiresAuthoritativeAcquisition");
        }

        if (payload.Length == 0)
        {
            accounting.NoData++;

            return new CompanyEvidenceTargets(
                cik, string.Empty, 0, false, 0, [], 0, 0, [], MonthlyCutoffs().Count, false, "NoData");
        }

        // ---- durable FIRST, then read back, then hash again, then parse ------------------------
        var written = await store.WriteAsync(payload, "sec-edgar", "RegulatoryFilings");

        if (written.Outcome == RawEvidenceWriteOutcome.Reused)
        {
            accounting.ExistingRawReused++;
        }
        else
        {
            accounting.RawDocumentsAdded++;
            accounting.RawBytesAdded += written.SizeBytes;
        }

        var readBack = await store.ReadAsync(written.Address);

        var digest = Convert.ToHexString(SHA256.HashData(readBack)).ToLowerInvariant();

        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
            digest);

        // Only now may anything be parsed.
        return Parse(cik, digest, readBack, accounting);
    }

    /// <summary>
    /// Reads the submissions index into evidence targets, refusing an identity mismatch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The CIK inside the document must be the CIK requested. A submissions index answered for a
    /// different company would otherwise bind one issuer's filings to another's evidence, and no
    /// later check would catch it - which is exactly the shape of defect that makes a screening
    /// result confidently wrong.
    /// </para>
    /// <para>
    /// No ticker is read and none is used. Symbols change hands; CIKs do not.
    /// </para>
    /// </remarks>
    private CompanyEvidenceTargets Parse(string cik, string digest, byte[] payload, Accounting accounting)
    {
        using var document = JsonDocument.Parse(payload);

        var root = document.RootElement;

        var statedCik = root.TryGetProperty("cik", out var cikElement)
            ? Normalise(cikElement.ValueKind == JsonValueKind.Number
                ? cikElement.GetInt64().ToString(CultureInfo.InvariantCulture)
                : cikElement.GetString())
            : null;

        if (!string.Equals(statedCik, cik, StringComparison.Ordinal))
        {
            accounting.IdentityRefused++;

            _output.WriteLine($"  {cik}: IDENTITY REFUSED - the document states '{statedCik}'");

            return new CompanyEvidenceTargets(
                cik, digest, payload.LongLength, false, 0, [], 0, 0, [], MonthlyCutoffs().Count, false, "IdentityBlocked");
        }

        var annual = new List<AnnualFiling>();
        var charterBearing = 0;
        var total = 0;

        foreach (var table in Tables(root))
        {
            var forms = Column(table, "form");
            var accessions = Column(table, "accessionNumber");
            var primaries = Column(table, "primaryDocument");
            var accepted = Column(table, "acceptanceDateTime");
            var periods = Column(table, "reportDate");

            var rows = forms.Count;

            total += rows;

            for (var i = 0; i < rows; i++)
            {
                var form = forms[i];

                if (CharterBearingForms.Contains(form))
                {
                    charterBearing++;
                }

                if (!AnnualForms.Contains(form))
                {
                    continue;
                }

                // No acceptance instant, no historical admissibility. A date is not an instant and
                // a retrieval time is about us; neither is invented here.
                if (i >= accepted.Count
                    || !DateTime.TryParse(
                        accepted[i], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out var acceptedAt))
                {
                    continue;
                }

                annual.Add(new AnnualFiling(
                    form,
                    i < accessions.Count ? accessions[i] : string.Empty,
                    i < primaries.Count ? primaries[i] : string.Empty,
                    DateTime.SpecifyKind(acceptedAt, DateTimeKind.Utc),
                    i < periods.Count && DateOnly.TryParseExact(
                        periods[i], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var period)
                        ? period
                        : null));
            }
        }

        // Only filings inside or before the target window matter. An older annual report is kept
        // when it is the latest one knowable at the first cutoff, because that is the description
        // that was current then - back-projecting a later 10-K would date a 2024 disclosure to 2021.
        var relevant = annual
            .Where(filing => filing.AcceptedAtUtc <= WindowEnd)
            .OrderBy(filing => filing.AcceptedAtUtc)
            .ToList();

        var knowableByFirstCutoff = relevant.Count(filing => filing.AcceptedAtUtc <= FirstCutoff);

        var (required, uncovered) = RequiredForWindow(relevant);

        // EDGAR's "recent" table holds at most 1000 filings; older ones live in shards this run
        // does not read. Recorded rather than ignored: for a capped filer the pre-window anchor
        // could be outside the table, and a coverage figure that did not say so would be a claim
        // about filings nobody looked for.
        var atCap = total >= 1000;

        var classification = relevant.Count == 0
            ? "NoAuthoritativeAnnualFilingExists"
            : uncovered == MonthlyCutoffs().Count
                ? "RequiresAuthoritativeAcquisition"
                : "RelevantRawAvailableButNotNormalized";

        return new CompanyEvidenceTargets(
            cik, digest, payload.LongLength, true, total, relevant, charterBearing,
            knowableByFirstCutoff, required, uncovered, atCap, classification);
    }

    /// <summary>
    /// One acquired annual-report document, durably stored and bound to its filing.
    /// </summary>
    /// <param name="Cik">The company, by the identity EDGAR keys on.</param>
    /// <param name="Accession">The filing this document belongs to.</param>
    /// <param name="Form">The form type, as EDGAR reports it.</param>
    /// <param name="Document">The primary document's filename inside the filing.</param>
    /// <param name="PublishedAtUtc">SEC's acceptance instant. Never a retrieval time.</param>
    /// <param name="ContentDigest">SHA-256 of the bytes, verified after read-back.</param>
    /// <param name="Bytes">How large the document is.</param>
    /// <param name="Reused">Whether the durable store already held these exact bytes.</param>
    private sealed record AcquiredDocument(
        string Cik,
        string Accession,
        string Form,
        string Document,
        DateTime PublishedAtUtc,
        string ContentDigest,
        long Bytes,
        bool Reused);

    /// <summary>
    /// Acquires one annual report, durable-first.
    /// </summary>
    /// <remarks>
    /// The order is the invariant: acquire, hash, durable write, read back, hash again, and only
    /// then may anything parse it. A document that parsed before it was retained would be a fact
    /// the platform could state and never show.
    /// </remarks>
    private async Task<AcquiredDocument> DocumentAsync(
        SecEdgarProvider provider,
        ExternalRawEvidenceStore store,
        string cik,
        AnnualFiling filing,
        Accounting accounting)
    {
        var identifier = $"{cik}|{filing.Accession}|{filing.PrimaryDocument}";

        // ---- local first: a document already retained is never fetched again -------------------
        //
        // The durable store is content-addressed, so it cannot be asked "do you have this
        // accession" - only "do you have these bytes", which needs the bytes. The resume index
        // closes that gap by remembering which digest an accession resolved to, and it is the
        // difference between a resumable acquisition and one that re-downloads six gigabytes to
        // discover it already had them.
        if (_resume.TryGetValue(cik + "|" + filing.Accession, out var known))
        {
            var knownAddress = RawEvidenceAddress.External(
                ContentHash.Create(known), "sec-edgar", "RegulatoryFilingDocuments");

            if (store.Exists(knownAddress))
            {
                var retained = await store.ReadAsync(knownAddress);

                var retainedDigest = Convert.ToHexString(SHA256.HashData(retained)).ToLowerInvariant();

                // Verified before reuse. An index entry that no longer matches its bytes is a
                // stale index, and a stale index is worse than none.
                if (string.Equals(retainedDigest, known, StringComparison.Ordinal))
                {
                    accounting.ExistingRawReused++;

                    return new AcquiredDocument(
                        cik, filing.Accession, filing.Form, filing.PrimaryDocument,
                        filing.AcceptedAtUtc, retainedDigest, retained.LongLength, Reused: true);
                }
            }
        }

        var request = IngestionRequest.Create(
            SourceId.Create("sec-edgar"),
            DataCategory.RegulatoryFilingDocuments,
            Region.Create("US"),
            IngestionSubject.Create("FilingDocument", identifier),
            CorrelationId.New(),
            DateTime.UtcNow);

        byte[] payload;

        try
        {
            accounting.ProviderRequests++;

            var response = await provider.FetchAsync(request);

            payload = response.Payload.ToArray();
        }
        catch (Exception error)
        {
            accounting.Failures++;

            _output.WriteLine($"  {identifier}: FAILED - {error.GetType().Name}");

            return new AcquiredDocument(
                cik, filing.Accession, filing.Form, filing.PrimaryDocument,
                filing.AcceptedAtUtc, string.Empty, 0, false);
        }

        if (payload.Length == 0)
        {
            accounting.NoData++;

            return new AcquiredDocument(
                cik, filing.Accession, filing.Form, filing.PrimaryDocument,
                filing.AcceptedAtUtc, string.Empty, 0, false);
        }

        var written = await store.WriteAsync(payload, "sec-edgar", "RegulatoryFilingDocuments");

        var reused = written.Outcome == RawEvidenceWriteOutcome.Reused;

        if (reused)
        {
            accounting.ExistingRawReused++;
        }
        else
        {
            accounting.RawDocumentsAdded++;
            accounting.RawBytesAdded += written.SizeBytes;
        }

        var readBack = await store.ReadAsync(written.Address);

        var digest = Convert.ToHexString(SHA256.HashData(readBack)).ToLowerInvariant();

        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), digest);

        return new AcquiredDocument(
            cik, filing.Accession, filing.Form, filing.PrimaryDocument,
            filing.AcceptedAtUtc, digest, readBack.LongLength, reused);
    }

    /// <summary>Every acquired document is retained, hash-verified and honestly timed.</summary>
    private static void AssertDocumentsAreDurableAndAttributed(List<AcquiredDocument> documents)
    {
        var acquired = documents.Where(document => document.Bytes > 0).ToList();

        Assert.NotEmpty(acquired);

        var now = DateTime.UtcNow;

        foreach (var document in acquired)
        {
            Assert.Matches("^[a-f0-9]{64}$", document.ContentDigest);
            Assert.Matches(@"^\d{10}$", document.Cik);
            Assert.Matches(@"^\d{10}-\d{2}-\d{6}$", document.Accession);

            // The publication instant is SEC's, and it is strictly in the past.
            Assert.Equal(DateTimeKind.Utc, document.PublishedAtUtc.Kind);
            Assert.True(document.PublishedAtUtc < now);
        }
    }

    private void ReportDocuments(List<AcquiredDocument> documents)
    {
        var acquired = documents.Where(document => document.Bytes > 0).ToList();
        var failed = documents.Count - acquired.Count;

        _output.WriteLine($"annual-report documents: {acquired.Count} acquired, {failed} failed/no-data");

        if (acquired.Count == 0)
        {
            return;
        }

        var bytes = acquired.Sum(document => document.Bytes);
        var sorted = acquired.Select(document => document.Bytes).OrderBy(size => size).ToList();

        _output.WriteLine($"  total bytes {bytes}, mean {bytes / acquired.Count}, median {sorted[sorted.Count / 2]}");
        _output.WriteLine($"  largest {sorted[^1]}, smallest {sorted[0]}");
        _output.WriteLine($"  reused from durable {acquired.Count(document => document.Reused)}");

        foreach (var group in acquired.GroupBy(document => document.Form, StringComparer.Ordinal))
        {
            _output.WriteLine($"    {group.Key}: {group.Count()}");
        }
    }

    /// <summary>
    /// Seals what was acquired, so normalization can replay from durable bytes with no network.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Semantic content only: company, filing, form, publication instant, content digest and
    /// size. No machine path, no username, no retrieval time, no connection detail. A manifest
    /// carrying a local path would be a manifest that only reproduces on one machine.
    /// </para>
    /// <para>
    /// Ordered by CIK then accession so two runs over the same acquisitions produce the same
    /// file, which is what lets the manifest itself be digested and compared.
    /// </para>
    /// </remarks>
    private void WriteManifest(List<AcquiredDocument> documents, string scope)
    {
        var path = Environment.GetEnvironmentVariable(ManifestVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var acquired = documents
            .Where(document => document.Bytes > 0)
            .OrderBy(document => document.Cik, StringComparer.Ordinal)
            .ThenBy(document => document.Accession, StringComparer.Ordinal)
            .ToList();

        var lines = acquired
            .Select(document => string.Join(
                "|",
                document.Cik,
                document.Accession,
                document.Form,
                document.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                document.ContentDigest,
                document.Bytes.ToString(CultureInfo.InvariantCulture)))
            .ToList();

        var canonical = string.Join(
            "\n",
            ["shar-data-1a-acquisition@1", lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

        var manifest = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Schema"] = "shar-data-1a-acquisition@1",
            ["Stage"] = "SHAR-DATA-1A",
            ["Scope"] = scope,
            ["Disclaimer"] =
                "ACQUISITION RECORD ONLY. Lists which authoritative documents were retained and "
                + "under which content digest. Contains no religious determination and no "
                + "classification of any company.",
            ["DocumentCount"] = acquired.Count,
            ["TotalBytes"] = acquired.Sum(document => document.Bytes),
            ["AcquisitionManifestDigest"] = digest,
            ["DigestRule"] =
                "SHA-256 over the literal schema, the document count, then one line per document "
                + "as cik|accession|form|acceptanceInstant|contentDigest|bytes, ordered by CIK "
                + "then accession, joined with newlines and no trailing newline. No path, "
                + "machine, user or retrieval time takes part.",
            ["Documents"] = lines,
        };

        File.WriteAllText(path, JsonSerializer.Serialize(manifest, ReceiptFormat));

        _output.WriteLine($"acquisition manifest: {path} digest {digest}");
    }

    /// <summary>The submissions index holds filings in a "recent" table and older shards.</summary>
    private static List<JsonElement> Tables(JsonElement root)
    {
        var tables = new List<JsonElement>();

        if (root.TryGetProperty("filings", out var filings))
        {
            if (filings.TryGetProperty("recent", out var recent))
            {
                tables.Add(recent);
            }
        }

        return tables;
    }

    /// <summary>One parallel column of the submissions table, as strings.</summary>
    private static List<string> Column(JsonElement table, string name)
    {
        var values = new List<string>();

        if (!table.TryGetProperty(name, out var column) || column.ValueKind != JsonValueKind.Array)
        {
            return values;
        }

        foreach (var value in column.EnumerateArray())
        {
            values.Add(value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty);
        }

        return values;
    }

    /// <summary>
    /// A deterministic representative canary.
    /// </summary>
    /// <remarks>
    /// Chosen by position in the sorted sealed universe rather than by name, so the selection is
    /// reproducible and nobody can be accused of picking the companies that were going to work.
    /// Sixteen evenly spaced members span the CIK range, which in practice spans issuer age,
    /// issuer type and filing history depth.
    /// </remarks>
    private static List<string> CanarySelection(List<string> sealedMembers)
    {
        const int Wanted = 16;

        var step = sealedMembers.Count / Wanted;

        return Enumerable.Range(0, Wanted)
            .Select(index => sealedMembers[index * step])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();
    }

    private static string? Normalise(string? cik) =>
        string.IsNullOrWhiteSpace(cik)
            ? null
            : long.TryParse(cik.Trim().TrimStart('C', 'I', 'K'), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value.ToString("D10", CultureInfo.InvariantCulture)
                : null;

    // ---- what must hold ----------------------------------------------------------------------------

    /// <summary>
    /// The evidence stays neutral, and its times stay honest.
    /// </summary>
    /// <remarks>
    /// The two failure modes this stage exists to avoid. A religious conclusion recorded as raw
    /// evidence would launder a judgement nobody made into a fact; a retrieval time recorded as a
    /// publication time would make every historical screen quietly wrong in the permissive
    /// direction.
    /// </remarks>
    private static void AssertEvidenceIsNeutralAndPointInTime(List<CompanyEvidenceTargets> companies)
    {
        Assert.NotEmpty(companies);

        var now = DateTime.UtcNow;

        foreach (var company in companies)
        {
            foreach (var filing in company.AnnualFilings)
            {
                // SEC's acceptance instant, never ours.
                Assert.Equal(DateTimeKind.Utc, filing.AcceptedAtUtc.Kind);
                Assert.True(filing.AcceptedAtUtc < now);
                Assert.True(filing.AcceptedAtUtc > new DateTime(1993, 1, 1, 0, 0, 0, DateTimeKind.Utc));

                // A filing is identified by accession, never by ticker.
                Assert.Matches(@"^\d{10}-\d{2}-\d{6}$", filing.Accession);
            }

            // Identity is the CIK the document itself states.
            if (company.IdentityConfirmed)
            {
                Assert.Matches(@"^\d{10}$", company.Cik);
                Assert.Matches("^[a-f0-9]{64}$", company.SubmissionsDigest);
            }
        }

        // Nothing in this canary names a religious conclusion.
        var banned = new[] { "halal", "haram", "compliant", "permissible", "investable", "eligible" };

        foreach (var company in companies)
        {
            foreach (var word in banned)
            {
                Assert.DoesNotContain(word, company.Classification, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    // ---- reporting --------------------------------------------------------------------------------

    private void Report(
        List<CompanyEvidenceTargets> companies,
        Accounting accounting,
        TimeSpan elapsed,
        int sealedMembers)
    {
        _output.WriteLine($"submissions acquired for {companies.Count} of {sealedMembers} sealed members");

        _output.WriteLine(
            $"  requests {accounting.ProviderRequests}, failures {accounting.Failures}, "
            + $"no-data {accounting.NoData}, identity refused {accounting.IdentityRefused}");

        _output.WriteLine(
            $"  raw added {accounting.RawDocumentsAdded} ({accounting.RawBytesAdded} bytes), "
            + $"reused {accounting.ExistingRawReused}");

        var withAnnual = companies.Count(company => company.AnnualFilings.Count > 0);
        var documents = companies.Sum(company => company.AnnualFilings.Count);
        var knowable = companies.Count(company => company.AnnualFilingsKnowableByFirstCutoff > 0);

        _output.WriteLine($"  members with an authoritative annual filing: {withAnnual}/{companies.Count}");
        _output.WriteLine($"  members with one knowable at the first cutoff: {knowable}/{companies.Count}");
        _output.WriteLine($"  annual filings in total history: {documents}");

        var required = companies.Sum(company => company.RequiredDocuments.Count);
        var uncovered = companies.Sum(company => company.CutoffsWithNoKnowableFiling);
        var capped = companies.Count(company => company.SubmissionsTableAtCap);

        _output.WriteLine($"  NETWORK ACQUISITION TARGETS (latest-knowable per cutoff, deduplicated): {required}");
        _output.WriteLine($"  cutoff-member pairs with no knowable annual filing: {uncovered}");
        _output.WriteLine($"  members whose submissions table is at EDGAR's 1000-row cap: {capped}");
        _output.WriteLine($"  charter-bearing filings seen: {companies.Sum(c => c.CharterBearingFilings)}");

        foreach (var group in companies
            .GroupBy(company => company.Classification, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"    {group.Key}: {group.Count()}");
        }

        _output.WriteLine($"  elapsed {elapsed.TotalSeconds:F1}s");

        foreach (var company in companies)
        {
            var forms = string.Join(
                ",",
                company.AnnualFilings.Select(filing => filing.Form).Distinct(StringComparer.Ordinal));

            _output.WriteLine(
                $"    {company.Cik} filings {company.TotalFilings,4} annual {company.AnnualFilings.Count,2}"
                + $" knowable@first {company.AnnualFilingsKnowableByFirstCutoff,2} [{forms}] {company.Classification}");
        }
    }

    private void WriteReceipt(
        List<CompanyEvidenceTargets> companies,
        Accounting accounting,
        TimeSpan elapsed,
        string scope,
        int sealedMembers)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Disclaimer"] =
                "EVIDENCE ACQUISITION ONLY. No Shariah determination, no eligibility finding and "
                + "no religious classification is produced or stored by this run.",
            ["Scope"] = scope,
            ["SealedUniverseMembers"] = sealedMembers,
            ["MembersProcessed"] = companies.Count,
            ["ProviderRequests"] = accounting.ProviderRequests,
            ["Retries"] = accounting.Retries,
            ["Failures"] = accounting.Failures,
            ["NoData"] = accounting.NoData,
            ["IdentityRefused"] = accounting.IdentityRefused,
            ["RawDocumentsAdded"] = accounting.RawDocumentsAdded,
            ["RawBytesAdded"] = accounting.RawBytesAdded,
            ["ExistingRawReused"] = accounting.ExistingRawReused,
            ["MembersWithAnnualFiling"] = companies.Count(company => company.AnnualFilings.Count > 0),
            ["MembersWithFilingKnowableAtFirstCutoff"] =
                companies.Count(company => company.AnnualFilingsKnowableByFirstCutoff > 0),
            ["AnnualFilingsInTotalHistory"] = companies.Sum(company => company.AnnualFilings.Count),
            ["NetworkAcquisitionTargetCount"] = companies.Sum(company => company.RequiredDocuments.Count),
            ["CutoffMemberPairsWithNoKnowableAnnualFiling"] = companies.Sum(company => company.CutoffsWithNoKnowableFiling),
            ["MembersAtEdgarRecentTableCap"] = companies.Count(company => company.SubmissionsTableAtCap),
            ["CharterBearingFilingsSeen"] = companies.Sum(company => company.CharterBearingFilings),
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        foreach (var group in companies.GroupBy(company => company.Classification, StringComparer.Ordinal))
        {
            receipt["Classification_" + group.Key] = group.Count();
        }

        foreach (var company in companies.OrderBy(company => company.Cik, StringComparer.Ordinal))
        {
            receipt["Company_" + company.Cik] = string.Join(
                "; ",
                $"submissionsDigest={company.SubmissionsDigest}",
                $"identityConfirmed={company.IdentityConfirmed}",
                $"filings={company.TotalFilings.ToString(CultureInfo.InvariantCulture)}",
                $"annual={company.AnnualFilings.Count.ToString(CultureInfo.InvariantCulture)}",
                $"knowableAtFirstCutoff={company.AnnualFilingsKnowableByFirstCutoff.ToString(CultureInfo.InvariantCulture)}",
                $"charterBearing={company.CharterBearingFilings.ToString(CultureInfo.InvariantCulture)}",
                $"required={company.RequiredDocuments.Count.ToString(CultureInfo.InvariantCulture)}",
                $"cutoffsUncovered={company.CutoffsWithNoKnowableFiling.ToString(CultureInfo.InvariantCulture)}",
                $"atCap={company.SubmissionsTableAtCap}",
                $"classification={company.Classification}");
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }
}
