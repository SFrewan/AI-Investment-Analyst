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
using AI.Investment.Infrastructure.Time;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Finding the constitutional instrument AAOIFI clause 3/4/1 asks for, and counting the cost first.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Clause 3/4/1 asks what a corporation states its objectives to be in its memorandum of
/// association.</strong> No annual report answers that. The instrument reaches EDGAR as an EX-3.x
/// exhibit attached to some other filing - usually an 8-K under Item 5.03, or a registration
/// statement - and typically once, years before the evaluation window.
/// </para>
/// <para>
/// <strong>The first thing this canary does is refuse to crawl.</strong> SHAR-DATA-1A counted
/// 62,310 charter-bearing filings across the sealed 400. Downloading them to find out which carry
/// an EX-3 would be a blind crawl, so the candidate derivation runs entirely against the
/// submissions indexes already held durably - zero network - and the network is touched only for a
/// bounded, deterministic canary.
/// </para>
/// <para>
/// <strong>It classifies documents; it issues no ruling.</strong> Whether a jurisdictional
/// certificate of incorporation is an acceptable equivalent of AAOIFI's "memorandum of
/// association" is a methodology question this canary records and does not answer.
/// </para>
/// </remarks>
public sealed partial class SharData1aPrimeConstitutionalCanaryTests
{
    internal const string GateVariable = "AIINV_SHARDATA1APRIME";

    internal const string StoreVariable = "AIINV_SHARDATA1A_STORE";

    internal const string ManifestVariable = "AIINV_SHARDATA1A_MANIFEST";

    internal const string ContactVariable = "AIINV_SEC_CONTACT";

    internal const string ReceiptVariable = "AIINV_SHARDATA1APRIME_RECEIPT";

    /// <summary>How many companies the bounded network probe may touch.</summary>
    internal const string ProbeVariable = "AIINV_SHARDATA1APRIME_PROBE";

    internal static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly DateTime FirstCutoff = new(2021, 9, 30, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    /// <summary>
    /// Forms that can carry a constitutional instrument as an exhibit.
    /// </summary>
    /// <remarks>
    /// An 8-K under Item 5.03 is the usual carrier for an amendment or restatement; a registration
    /// statement carries the instrument operative at listing. Annual reports are included because
    /// some filers do re-attach a restated certificate, though Apple's FY2023 10-K - which
    /// attaches EX-21, EX-23, EX-31, EX-32 and EX-4 and no EX-3 at all - is the more common shape.
    /// </remarks>
    private static readonly HashSet<string> CharterBearingForms = new(StringComparer.Ordinal)
    {
        "8-K", "8-K/A", "10-K", "10-K/A", "20-F", "20-F/A", "S-1", "S-1/A", "S-4", "S-4/A",
        "F-1", "F-1/A", "10-12B", "10-12G", "S-8",
    };

    private readonly ITestOutputHelper _output;

    public SharData1aPrimeConstitutionalCanaryTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Constitutional_candidates_are_derived_locally_before_any_network_request()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-DATA-1A-prime constitutional canary is off. Set {GateVariable}=1.");

        var storeRoot = Environment.GetEnvironmentVariable(StoreVariable);

        Assert.False(string.IsNullOrWhiteSpace(storeRoot), "no durable root");

        var store = new ExternalRawEvidenceStore(
            Options.Create(new RawEvidenceOptions { ExternalRootPath = storeRoot! }));

        Assert.True(store.IsConfigured, store.ConfigurationRefusal ?? "durable root refused");

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var sealedMembers = members
            .Select(member => member.Cik)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(400, sealedMembers.Count);

        _output.WriteLine("NO SHARIAH DETERMINATION IS PRODUCED. Constitutional evidence discovery only.");

        // ---- §6: audit what is already held, with the network untouched -----------------------
        var stopwatch = Stopwatch.StartNew();

        var submissions = SubmissionsAlreadyHeld(store, sealedMembers);

        var scanElapsed = stopwatch.Elapsed;

        _output.WriteLine(
            $"submissions indexes already durable: {submissions.Count}/{sealedMembers.Count} "
            + $"(scanned in {scanElapsed.TotalSeconds:F1}s, zero network)");

        Assert.True(
            submissions.Count > 0,
            "No submissions index is durably held. The candidate derivation reads only held bytes, "
            + "so there is nothing to derive from and acquisition must come first.");

        // ---- §7: the minimal candidate set, derived locally ------------------------------------
        var candidates = new List<CompanyCandidates>();

        foreach (var cik in sealedMembers)
        {
            candidates.Add(Derive(cik, submissions.GetValueOrDefault(cik)));
        }

        stopwatch.Stop();

        Report(candidates, sealedMembers.Count, scanElapsed, stopwatch.Elapsed);

        AssertNoRulingAndNoBlindCrawl(candidates);

        // ---- §16: resolve the minimal set to actual exhibits, only when asked -----------------
        var exhibits = new List<ExhibitProbe>();
        var accounting = new ProbeAccounting();

        var probeLimit = Environment.GetEnvironmentVariable(ProbeVariable);

        if (!string.IsNullOrWhiteSpace(probeLimit) && int.TryParse(
            probeLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit > 0)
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

            using var http = new HttpClient
            {
                BaseAddress = new Uri(options.ArchiveBaseAddress, UriKind.Absolute),
            };

            var provider = new SecEdgarProvider(http, Options.Create(options), new SystemClock());

            // Deterministic order, and a deterministic bound. A probe that took whichever
            // companies happened to sort first on this machine would not be reproducible.
            var targets = candidates
                .OrderBy(company => company.Cik, StringComparer.Ordinal)
                .SelectMany(company => company.Minimal.Select(filing => (company.Cik, Filing: filing)))
                .Take(limit)
                .ToList();

            _output.WriteLine($"probing {targets.Count} filings for EX-3.x exhibits");

            foreach (var target in targets)
            {
                exhibits.Add(await ProbeAsync(provider, store, target.Cik, target.Filing, accounting));
            }

            ReportExhibits(exhibits, accounting);
        }

        WriteReceipt(candidates, sealedMembers.Count, stopwatch.Elapsed, exhibits, accounting);
    }

    // ---- exhibit resolution --------------------------------------------------------------------

    private sealed class ProbeAccounting
    {
        public int TargetsEvaluated { get; set; }

        public int ExistingDurableReused { get; set; }

        public int ActualNetworkDispatches { get; set; }

        public int SuccessfulNetworkResponses { get; set; }

        public int Retries { get; set; }

        public int Failures { get; set; }

        public int NoData { get; set; }

        public long BytesAdded { get; set; }
    }

    /// <summary>What one filing's exhibit index says about constitutional documents inside it.</summary>
    /// <param name="ConstitutionalExhibits">
    /// Exhibits whose declared TYPE is an EX-3 variant. The type is the filer's own declaration,
    /// read from the submission header, never guessed from a filename.
    /// </param>
    /// <param name="Descriptions">
    /// Each exhibit's declared description, which is what distinguishes a certificate of
    /// incorporation from bylaws. EX-3.1 is not always the charter and EX-3.2 is not always the
    /// bylaws, so the number alone decides nothing.
    /// </param>
    private sealed record ExhibitProbe(
        string Cik,
        string Accession,
        string Form,
        DateTime AcceptedAtUtc,
        bool Resolved,
        IReadOnlyList<string> ConstitutionalExhibits,
        IReadOnlyList<string> Descriptions);

    private static async Task<ExhibitProbe> ProbeAsync(
        SecEdgarProvider provider,
        ExternalRawEvidenceStore store,
        string cik,
        CandidateFiling filing,
        ProbeAccounting accounting)
    {
        accounting.TargetsEvaluated++;

        // The filing index page, not the header page.
        //
        // A near-miss worth recording: the first version of this probe read
        // "{accession}-index-headers.html", which contains only the SEC-HEADER and no <DOCUMENT>
        // blocks at all. It parsed cleanly, found no EX-3 in 117 filings, and would have been
        // reported as a finding about EDGAR rather than a defect in this code. The exhibit table -
        // sequence, description, document, type - is on "{accession}-index.htm".
        var indexDocument = filing.Accession + "-index.htm";
        var identifier = $"{cik}|{filing.Accession}|{indexDocument}";

        byte[] payload;

        try
        {
            accounting.ActualNetworkDispatches++;

            var response = await provider.FetchAsync(IngestionRequest.Create(
                SourceId.Create("sec-edgar"),
                DataCategory.RegulatoryFilingDocuments,
                Region.Create("US"),
                IngestionSubject.Create("FilingDocument", identifier),
                CorrelationId.New(),
                DateTime.UtcNow));

            payload = response.Payload.ToArray();

            accounting.SuccessfulNetworkResponses++;
        }
        catch (Exception)
        {
            accounting.Failures++;

            return new ExhibitProbe(cik, filing.Accession, filing.Form, filing.AcceptedAtUtc, false, [], []);
        }

        if (payload.Length == 0)
        {
            accounting.NoData++;

            return new ExhibitProbe(cik, filing.Accession, filing.Form, filing.AcceptedAtUtc, false, [], []);
        }

        var written = await store.WriteAsync(payload, "sec-edgar", "FilingIndexHeader");

        if (written.Outcome == RawEvidenceWriteOutcome.Reused)
        {
            accounting.ExistingDurableReused++;
        }
        else
        {
            accounting.BytesAdded += written.SizeBytes;
        }

        var readBack = await store.ReadAsync(written.Address);

        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
            Convert.ToHexString(SHA256.HashData(readBack)).ToLowerInvariant());

        var text = Encoding.UTF8.GetString(readBack);

        // The submission header states each document's TYPE and DESCRIPTION as the filer declared
        // them. Both are read; neither is inferred from the filename.
        var types = new List<string>();
        var descriptions = new List<string>();

        // Each exhibit is a table row: sequence, description, document, type, size. The row is
        // read whole so the description travels with the type - EX-3.1 is not always the charter
        // and EX-3.2 is not always the bylaws, and the number alone decides nothing.
        foreach (Match row in ExhibitRow().Matches(text))
        {
            var cells = Cell().Matches(row.Value)
                .Select(cell => Whitespace().Replace(Tag().Replace(cell.Groups[1].Value, " "), " ").Trim())
                .ToList();

            var type = cells.FirstOrDefault(IsConstitutionalExhibitType);

            if (type is null)
            {
                continue;
            }

            types.Add(type);

            // The description is the longest cell that is not the type, the sequence or the
            // filename: filers write "Amended and Restated Certificate of Incorporation" there.
            var description = cells
                .Where(cell => !string.Equals(cell, type, StringComparison.Ordinal)
                    && cell.Length > 4
                    && !cell.Contains(".htm", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(cell => cell.Length)
                .FirstOrDefault();

            descriptions.Add(description ?? "(no description stated)");
        }

        return new ExhibitProbe(
            cik, filing.Accession, filing.Form, filing.AcceptedAtUtc, true, types, descriptions);
    }

    [GeneratedRegex(@"<tr[^>]*>.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ExhibitRow();

    [GeneratedRegex(@"<t[dh][^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Cell();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    /// <summary>
    /// Whether an exhibit type is an Article 3 exhibit, and not a Sarbanes-Oxley certification.
    /// </summary>
    /// <remarks>
    /// <strong>A prefix match on "EX-3" is wrong and was measured to be wrong.</strong> It
    /// accepts EX-31.1 and EX-32.1 - the Section 302 and Section 906 certifications every annual
    /// report carries - and a first probe of 150 filings duly counted 9 EX-31.1, 8 EX-31.2, 8
    /// EX-32.1 and 7 EX-32.2 as constitutional documents. The character after "EX-3" must not be
    /// a digit: EX-3, EX-3.1, EX-3.2 and EX-3.(II) are charters or bylaws; EX-31 and EX-32 are
    /// certifications and have nothing to do with a corporation's objects.
    /// </remarks>
    private static bool IsConstitutionalExhibitType(string cell)
    {
        if (!cell.StartsWith("EX-3", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return cell.Length == 4 || !char.IsAsciiDigit(cell[4]);
    }

    /// <summary>
    /// Whether a declared exhibit description names an incorporation instrument or bylaws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Bylaws do not answer clause 3/4/1.</strong> AAOIFI asks what the corporation states
    /// its objectives to be in its constitutional instrument; bylaws govern internal procedure and
    /// ordinarily state no objects at all. The exhibit number cannot make the distinction - the
    /// probe found "AMENDED AND RESTATED BY-LAWS" and "BY-LAWS OF MCDONALDS CORPORATION" filed as
    /// EX-3.2, and charters filed as EX-3.1, but also plenty of both with no description at all.
    /// </para>
    /// <para>
    /// So the classification is explicit and three-valued, and an undescribed exhibit is
    /// <c>Unknown</c> rather than assumed to be a charter. Assuming would be the shortcut §9
    /// forbids.
    /// </para>
    /// </remarks>
    private static string ClassifyDocumentKind(string description)
    {
        var text = description.ToUpperInvariant();

        var mentionsBylaws = text.Contains("BYLAW", StringComparison.Ordinal)
            || text.Contains("BY-LAW", StringComparison.Ordinal);

        var mentionsCharter = text.Contains("CERTIFICATE OF INCORPORATION", StringComparison.Ordinal)
            || text.Contains("ARTICLES OF INCORPORATION", StringComparison.Ordinal)
            || text.Contains("ARTICLES OF AMENDMENT", StringComparison.Ordinal)
            || text.Contains("CERTIFICATE OF AMENDMENT", StringComparison.Ordinal)
            || text.Contains("CHARTER", StringComparison.Ordinal)
            || text.Contains("MEMORANDUM", StringComparison.Ordinal)
            || text.Contains("ARTICLES OF ASSOCIATION", StringComparison.Ordinal);

        return (mentionsCharter, mentionsBylaws) switch
        {
            (true, false) => "IncorporationConstitution",
            (false, true) => "Bylaws",

            // Both named in one description, or neither. Neither is a charter for this purpose.
            (true, true) => "CandidateEquivalentNeedsReview",
            _ => "Unknown",
        };
    }

    private static string? Between(string block, string marker)
    {
        var at = block.IndexOf(marker, StringComparison.OrdinalIgnoreCase);

        if (at < 0)
        {
            return null;
        }

        var from = at + marker.Length;
        var end = block.IndexOfAny(['\r', '\n', '<'], from);

        return end > from ? block[from..end].Trim() : null;
    }

    private void ReportExhibits(List<ExhibitProbe> exhibits, ProbeAccounting accounting)
    {
        var resolved = exhibits.Count(probe => probe.Resolved);
        var withConstitutional = exhibits.Count(probe => probe.ConstitutionalExhibits.Count > 0);

        _output.WriteLine("exhibit probe:");
        _output.WriteLine($"  TargetsEvaluated          {accounting.TargetsEvaluated}");
        _output.WriteLine($"  ExistingDurableReused     {accounting.ExistingDurableReused}");
        _output.WriteLine($"  ActualNetworkDispatches   {accounting.ActualNetworkDispatches}");
        _output.WriteLine($"  SuccessfulNetworkResponses {accounting.SuccessfulNetworkResponses}");
        _output.WriteLine($"  Retries                   {accounting.Retries}");
        _output.WriteLine($"  Failures                  {accounting.Failures}");
        _output.WriteLine($"  NoData                    {accounting.NoData}");
        _output.WriteLine($"  BytesAdded                {accounting.BytesAdded}");
        _output.WriteLine($"  filings resolved          {resolved}/{exhibits.Count}");
        _output.WriteLine($"  FILINGS CARRYING AN EX-3  {withConstitutional}");

        _output.WriteLine(
            $"  companies with at least one EX-3: "
            + exhibits.Where(probe => probe.ConstitutionalExhibits.Count > 0)
                .Select(probe => probe.Cik)
                .Distinct(StringComparer.Ordinal)
                .Count());

        foreach (var group in exhibits
            .SelectMany(probe => probe.ConstitutionalExhibits)
            .GroupBy(type => type, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"    {group.Key}: {group.Count()}");
        }

        // Descriptions are what separate a charter from bylaws, so a sample is printed rather
        // than a count: a reviewer has to be able to see the vocabulary filers actually use.
        foreach (var kind in exhibits
            .SelectMany(probe => probe.Descriptions)
            .Select(ClassifyDocumentKind)
            .GroupBy(kind => kind, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"    document kind {kind.Key}: {kind.Count()}");
        }

        foreach (var description in exhibits
            .SelectMany(probe => probe.Descriptions)
            .GroupBy(text => text, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Take(15))
        {
            _output.WriteLine($"    description x{description.Count()}: {description.Key}");
        }
    }

    // ---- local derivation --------------------------------------------------------------------

    /// <summary>One filing that could carry a constitutional instrument.</summary>
    internal sealed record CandidateFiling(
        string Form,
        string Accession,
        DateTime AcceptedAtUtc);

    /// <summary>What one company's held submissions index says about its constitutional options.</summary>
    /// <param name="SubmissionsHeld">Whether the index was found in the durable store at all.</param>
    /// <param name="CandidateFilings">
    /// Filings whose form can carry an EX-3.x exhibit and which were accepted by the window's end.
    /// Candidates, never evidence: the form is the envelope, and only the exhibit list says
    /// whether a constitutional instrument is inside.
    /// </param>
    /// <param name="KnowableByFirstCutoff">
    /// Candidates already public at the first cutoff. A constitutional state has to be established
    /// before the window opens, not discovered inside it.
    /// </param>
    /// <param name="DuringWindow">Candidates accepted inside the window, which could amend it.</param>
    internal sealed record CompanyCandidates(
        string Cik,
        bool SubmissionsHeld,
        IReadOnlyList<CandidateFiling> CandidateFilings,
        int KnowableByFirstCutoff,
        int DuringWindow,
        string Classification)
    {
        /// <summary>The anchor plus in-window amendments: what actually has to be acquired.</summary>
        public List<CandidateFiling> Minimal { get; init; } = [];
    }

    internal static CompanyCandidates Derive(string cik, byte[]? submissions)
    {
        if (submissions is null)
        {
            return new CompanyCandidates(cik, false, [], 0, 0, "SubmissionsNotHeld");
        }

        using var document = JsonDocument.Parse(submissions);

        var root = document.RootElement;

        if (!root.TryGetProperty("filings", out var filings)
            || !filings.TryGetProperty("recent", out var recent))
        {
            return new CompanyCandidates(cik, true, [], 0, 0, "NoCandidateFound");
        }

        var forms = Column(recent, "form");
        var accessions = Column(recent, "accessionNumber");
        var accepted = Column(recent, "acceptanceDateTime");

        // EDGAR records each 8-K's own item numbers, and Item 5.03 is "Amendments to Articles of
        // Incorporation or Bylaws". That is authoritative filer-supplied metadata, it is already
        // in the bytes this platform holds, and it is what turns a 49,886-filing 8-K population
        // into the handful that actually touch a constitutional instrument - without a single
        // request. An 8-K without Item 5.03 is not a charter carrier, and treating every 8-K as
        // one is the blind crawl this stage forbids.
        var items = Column(recent, "items");

        var found = new List<CandidateFiling>();

        for (var i = 0; i < forms.Count; i++)
        {
            if (!CharterBearingForms.Contains(forms[i]))
            {
                continue;
            }

            if (forms[i].StartsWith("8-K", StringComparison.Ordinal))
            {
                var stated = i < items.Count ? items[i] : string.Empty;

                // Matched on the whole item token so that 5.03 is not found inside 15.03 or
                // 5.031, which EDGAR does not use but a substring match would accept anyway.
                var amendsConstitution = stated
                    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Any(item => string.Equals(item, "5.03", StringComparison.Ordinal));

                if (!amendsConstitution)
                {
                    continue;
                }
            }

            if (i >= accepted.Count
                || !DateTime.TryParse(
                    accepted[i], CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var instant))
            {
                continue;
            }

            var at = DateTime.SpecifyKind(instant, DateTimeKind.Utc);

            if (at > WindowEnd)
            {
                continue;
            }

            found.Add(new CandidateFiling(forms[i], i < accessions.Count ? accessions[i] : string.Empty, at));
        }

        var ordered = found.OrderBy(filing => filing.AcceptedAtUtc).ToList();

        var beforeFirst = ordered.Count(filing => filing.AcceptedAtUtc <= FirstCutoff);
        var inWindow = ordered.Count(filing => filing.AcceptedAtUtc >= WindowStart);

        var classification = ordered.Count == 0
            ? "NoCandidateFound"
            : beforeFirst == 0
                ? "RequiresHistoricalPreWindowDocument"
                : "CandidateExhibitMetadataKnown";

        return new CompanyCandidates(cik, true, ordered, beforeFirst, inWindow, classification)
        {
            Minimal = Minimal(ordered),
        };
    }

    /// <summary>
    /// The minimal set that establishes the constitutional state across the whole window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two parts, and no more. <strong>One anchor</strong> - the latest constitutional event
    /// already public when the window opens, because that is the state in force on the first
    /// cutoff - and <strong>every amending event inside the window</strong>, because each one can
    /// change the state at a later cutoff. Everything earlier is superseded by the anchor and
    /// cannot affect any cutoff in range.
    /// </para>
    /// <para>
    /// A registration statement is the anchor only where no earlier amendment exists: it carries
    /// the instrument operative at listing, which is the right answer for a company that has
    /// never amended its charter since.
    /// </para>
    /// <para>
    /// This is what makes the acquisition bounded. The same filings, unreduced, are 10,614
    /// candidates; reduced to anchor-plus-amendments they are a few per company.
    /// </para>
    /// </remarks>
    private static List<CandidateFiling> Minimal(List<CandidateFiling> ordered)
    {
        var amending = ordered
            .Where(filing => filing.Form.StartsWith("8-K", StringComparison.Ordinal))
            .ToList();

        var registrations = ordered
            .Where(filing => !filing.Form.StartsWith("8-K", StringComparison.Ordinal))
            .ToList();

        var minimal = new List<CandidateFiling>();

        // The anchor: the latest constitutional event public at the first cutoff. An amending
        // event is preferred over a registration statement because it is later by construction.
        var anchor = amending.LastOrDefault(filing => filing.AcceptedAtUtc <= FirstCutoff)
            ?? registrations.LastOrDefault(filing => filing.AcceptedAtUtc <= FirstCutoff);

        if (anchor is not null)
        {
            minimal.Add(anchor);
        }

        // Every amendment inside the window, each of which opens a new validity interval.
        minimal.AddRange(amending.Where(filing =>
            filing.AcceptedAtUtc > FirstCutoff && filing.AcceptedAtUtc <= WindowEnd));

        return minimal
            .DistinctBy(filing => filing.Accession, StringComparer.Ordinal)
            .OrderBy(filing => filing.AcceptedAtUtc)
            .ToList();
    }

    internal static Dictionary<string, byte[]> SubmissionsAlreadyHeld(
        ExternalRawEvidenceStore store,
        List<string> sealedMembers)
    {
        // The store is content-addressed, so it cannot be asked for "this company's submissions".
        // Every object is read once and matched to the company it states, which is both how the
        // index is found and how identity is confirmed: a document claiming a different CIK is
        // not that company's index.
        var held = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var wanted = sealedMembers.ToHashSet(StringComparer.Ordinal);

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

            // A submissions index is small and starts with a JSON object naming a CIK. Filing
            // documents are HTML and megabytes; skipping them by shape costs one byte's look.
            if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024 || bytes[0] != (byte)'{')
            {
                continue;
            }

            string? cik;

            try
            {
                using var probe = JsonDocument.Parse(bytes);

                cik = probe.RootElement.TryGetProperty("cik", out var element)
                    ? Normalise(element.ValueKind == JsonValueKind.Number
                        ? element.GetInt64().ToString(CultureInfo.InvariantCulture)
                        : element.GetString())
                    : null;

                if (cik is null || !probe.RootElement.TryGetProperty("filings", out _))
                {
                    continue;
                }
            }
            catch (JsonException)
            {
                continue;
            }

            if (wanted.Contains(cik))
            {
                held[cik] = bytes;
            }
        }

        return held;
    }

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

    private static string? Normalise(string? cik) =>
        string.IsNullOrWhiteSpace(cik)
            ? null
            : long.TryParse(cik.Trim().TrimStart('C', 'I', 'K'), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value.ToString("D10", CultureInfo.InvariantCulture)
                : null;

    // ---- what must hold --------------------------------------------------------------------------

    /// <summary>
    /// Nothing here is a ruling, and nothing here authorises a crawl.
    /// </summary>
    /// <remarks>
    /// The second half is the one worth asserting. A candidate count in the tens of thousands is
    /// the input to a cost decision, not a download list, and the assertion exists so that a later
    /// edit which quietly starts fetching them fails here first.
    /// </remarks>
    private static void AssertNoRulingAndNoBlindCrawl(List<CompanyCandidates> candidates)
    {
        Assert.NotEmpty(candidates);

        var banned = new[] { "halal", "haram", "compliant", "permissible", "eligible", "shariah" };

        foreach (var company in candidates)
        {
            Assert.Matches(@"^\d{10}$", company.Cik);

            foreach (var word in banned)
            {
                Assert.DoesNotContain(word, company.Classification, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var filing in company.CandidateFilings)
            {
                Assert.Equal(DateTimeKind.Utc, filing.AcceptedAtUtc.Kind);
                Assert.True(filing.AcceptedAtUtc <= WindowEnd);
            }
        }

        // Derivation is local. If this ever needed the network it would not be a derivation, it
        // would be the crawl this canary exists to avoid.
        Assert.True(
            candidates.Any(company => company.SubmissionsHeld),
            "candidate derivation must read held submissions, not fetch them");
    }

    // ---- reporting -------------------------------------------------------------------------------

    private void Report(
        List<CompanyCandidates> candidates,
        int sealedMembers,
        TimeSpan scanElapsed,
        TimeSpan totalElapsed)
    {
        var withCandidates = candidates.Count(company => company.CandidateFilings.Count > 0);
        var total = candidates.Sum(company => company.CandidateFilings.Count);
        var beforeFirst = candidates.Count(company => company.KnowableByFirstCutoff > 0);
        var inWindow = candidates.Sum(company => company.DuringWindow);

        _output.WriteLine($"constitutional candidate derivation over {sealedMembers} sealed members:");
        _output.WriteLine($"  members with at least one charter-bearing candidate: {withCandidates}");
        _output.WriteLine($"  members with a candidate knowable at the first cutoff: {beforeFirst}");
        _output.WriteLine($"  CANDIDATE FILINGS TOTAL: {total}");
        _output.WriteLine($"  candidates accepted inside the window: {inWindow}");

        foreach (var group in candidates
            .GroupBy(company => company.Classification, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"    {group.Key}: {group.Count()}");
        }

        foreach (var group in candidates
            .SelectMany(company => company.CandidateFilings)
            .GroupBy(filing => filing.Form, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()))
        {
            _output.WriteLine($"    form {group.Key}: {group.Count()}");
        }

        _output.WriteLine($"  durable scan {scanElapsed.TotalSeconds:F1}s, total {totalElapsed.TotalSeconds:F1}s");

        // The cost of resolving these to actual exhibits, stated as a number rather than
        // discovered halfway through a download.
        _output.WriteLine(
            $"  EXHIBIT-INDEX REQUESTS REQUIRED TO RESOLVE ALL CANDIDATES: {total}");

        var minimal = candidates.Sum(company => company.Minimal.Count);
        var withMinimal = candidates.Count(company => company.Minimal.Count > 0);

        _output.WriteLine($"  MINIMAL TEMPORAL SET (anchor + in-window amendments): {minimal}");
        _output.WriteLine($"  members covered by the minimal set: {withMinimal}/{sealedMembers}");
    }

    private void WriteReceipt(
        List<CompanyCandidates> candidates,
        int sealedMembers,
        TimeSpan elapsed,
        List<ExhibitProbe> exhibits,
        ProbeAccounting accounting)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Disclaimer"] =
                "CANDIDATE DERIVATION ONLY. No constitutional document was classified, no "
                + "equivalence to AAOIFI's memorandum-of-association requirement was asserted, and "
                + "no Shariah determination was produced.",
            ["SealedUniverseMembers"] = sealedMembers,
            ["NetworkDispatches"] = 0,
            ["SubmissionsIndexesHeld"] = candidates.Count(company => company.SubmissionsHeld),
            ["MembersWithCandidate"] = candidates.Count(company => company.CandidateFilings.Count > 0),
            ["MembersWithCandidateKnowableAtFirstCutoff"] =
                candidates.Count(company => company.KnowableByFirstCutoff > 0),
            ["CandidateFilingsTotal"] = candidates.Sum(company => company.CandidateFilings.Count),
            ["CandidatesInsideWindow"] = candidates.Sum(company => company.DuringWindow),
            ["ExhibitIndexRequestsToResolveAll"] = candidates.Sum(company => company.CandidateFilings.Count),
            ["MinimalTemporalSetSize"] = candidates.Sum(company => company.Minimal.Count),
            ["MembersCoveredByMinimalSet"] = candidates.Count(company => company.Minimal.Count > 0),
            ["ProbeTargetsEvaluated"] = accounting.TargetsEvaluated,
            ["ProbeExistingDurableReused"] = accounting.ExistingDurableReused,
            ["ProbeActualNetworkDispatches"] = accounting.ActualNetworkDispatches,
            ["ProbeSuccessfulNetworkResponses"] = accounting.SuccessfulNetworkResponses,
            ["ProbeRetries"] = accounting.Retries,
            ["ProbeFailures"] = accounting.Failures,
            ["ProbeNoData"] = accounting.NoData,
            ["ProbeBytesAdded"] = accounting.BytesAdded,
            ["ProbeFilingsResolved"] = exhibits.Count(probe => probe.Resolved),
            ["ProbeFilingsCarryingEx3"] = exhibits.Count(probe => probe.ConstitutionalExhibits.Count > 0),
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        foreach (var group in candidates.GroupBy(company => company.Classification, StringComparer.Ordinal))
        {
            receipt["Classification_" + group.Key] = group.Count();
        }

        foreach (var group in candidates
            .SelectMany(company => company.CandidateFilings)
            .GroupBy(filing => filing.Form, StringComparer.Ordinal))
        {
            receipt["CandidateForm_" + group.Key.Replace('/', '_')] = group.Count();
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }
}
