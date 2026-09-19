using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Research;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Normalising business-activity evidence from sealed durable bytes, with the network shut.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing here reaches a provider.</strong> The replay reads the acquisition manifest and
/// the durable store and nothing else, which is what makes it a replay rather than a second
/// acquisition. A normalisation that could fetch would be a normalisation whose result depended on
/// what EDGAR happened to serve that day.
/// </para>
/// <para>
/// <strong>It produces evidence, never a ruling.</strong> The output says that a company disclosed
/// a business description in a named filing at a known instant, and where that text can be found.
/// It does not say what the business is, whether any activity falls in a category, or whether any
/// of it is permissible. Those are the sealed AAOIFI methodology's questions.
/// </para>
/// <para>
/// <strong>Readiness has two axes and both must hold.</strong> Durable bytes without usable
/// semantics is not readiness, and neither is a parsed section whose publication instant nobody
/// can prove.
/// </para>
/// </remarks>
public sealed class SharData1aNormalizationReplayTests
{
    internal const string GateVariable = "AIINV_SHARDATA1A_REPLAY";

    internal const string ManifestVariable = "AIINV_SHARDATA1A_MANIFEST";

    internal const string StoreVariable = "AIINV_SHARDATA1A_STORE";

    internal const string ReceiptVariable = "AIINV_SHARDATA1A_REPLAY_RECEIPT";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    /// <summary>Which extractor produced a section. Bound into every locator.</summary>
    /// <remarks>
    /// Versioned deliberately. Bumping it is how a later extraction generation declares itself,
    /// and comparing it is how a reader tells two generations of pointer apart without
    /// re-deriving either.
    /// </remarks>
    private static readonly string ParserId = BusinessDisclosureSectionExtractor.ParserId;

    private readonly ITestOutputHelper _output;

    public SharData1aNormalizationReplayTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Normalisation_replays_deterministically_from_sealed_durable_bytes()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-DATA-1A replay is off. Set {GateVariable}=1, {ManifestVariable} to a sealed "
            + $"acquisition manifest and {StoreVariable} to the durable root to run it.");

        var manifestPath = Environment.GetEnvironmentVariable(ManifestVariable);
        var storeRoot = Environment.GetEnvironmentVariable(StoreVariable);

        Assert.False(string.IsNullOrWhiteSpace(manifestPath), "no acquisition manifest");
        Assert.False(string.IsNullOrWhiteSpace(storeRoot), "no durable root");

        var store = new ExternalRawEvidenceStore(
            Options.Create(new RawEvidenceOptions { ExternalRootPath = storeRoot! }));

        Assert.True(store.IsConfigured, store.ConfigurationRefusal ?? "durable root refused");

        var entries = ReadManifest(manifestPath!);

        Assert.NotEmpty(entries);

        _output.WriteLine($"replaying {entries.Count} sealed documents with no network");
        _output.WriteLine("NO SHARIAH DETERMINATION IS PRODUCED. Evidence normalisation only.");

        var stopwatch = Stopwatch.StartNew();

        var first = await NormaliseAsync(store, entries);

        var firstElapsed = stopwatch.Elapsed;

        // ---- §21 idempotency and §34 order invariance ------------------------------------------
        //
        // Verified over a bounded slice when the full set is large, because three passes over
        // several gigabytes of filing HTML costs hours and proves nothing the slice does not.
        // The slice is deterministic - the first N by content digest - so the check is
        // reproducible rather than a spot check that lands somewhere different each run.
        const int VerificationSlice = 400;

        var slice = entries.Count <= VerificationSlice
            ? entries
            : entries.OrderBy(entry => entry.ContentDigest, StringComparer.Ordinal)
                .Take(VerificationSlice)
                .ToList();

        var sliceFirst = entries.Count <= VerificationSlice ? first : await NormaliseAsync(store, slice);

        var sliceSecond = await NormaliseAsync(store, slice);

        var sliceReversed = await NormaliseAsync(
            store,
            slice.OrderByDescending(entry => entry.ContentDigest, StringComparer.Ordinal).ToList());

        stopwatch.Stop();

        var rawDigest = RawCompletenessDigest(entries);

        _output.WriteLine($"BusinessActivityRawCompletenessDigest      {rawDigest}");
        _output.WriteLine($"BusinessActivityNormalizedEvidenceDigest   {first.Digest}");
        _output.WriteLine($"  verification slice ({slice.Count} documents)");
        _output.WriteLine($"    first   {sliceFirst.Digest}");
        _output.WriteLine($"    second  {sliceSecond.Digest}");
        _output.WriteLine($"    reverse {sliceReversed.Digest}");

        Assert.Equal(sliceFirst.Digest, sliceSecond.Digest);
        Assert.Equal(sliceFirst.Digest, sliceReversed.Digest);

        Report(first, entries, firstElapsed);

        AssertEvidenceIsNeutral(first);

        // ---- §23 and §24: what the evidence makes assessable, and what it still does not -------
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

        var census = Census(first, sealedMembers, windows);

        ReportCensus(census, sealedMembers.Count);

        AssertReadinessRequiresBothRules(census);

        WriteReceipt(first, entries, rawDigest, census, stopwatch.Elapsed);
    }

    // ---- readiness -------------------------------------------------------------------------------

    /// <summary>What the sealed 400 and the 57 cutoffs look like after this stage's evidence.</summary>
    /// <param name="OperationalActivityEvidenceReady">
    /// Members with at least one extracted annual business disclosure whose publication instant is
    /// provable. Satisfies clause 3/2's evidence need and nothing else.
    /// </param>
    /// <param name="CorporatePurposeEvidenceReady">
    /// Members with a constitutional document establishing corporate objects. Clause 3/4/1's need.
    /// </param>
    /// <param name="BusinessActivityEvidenceReady">
    /// Members satisfying BOTH required rules. The only figure that can move M7, and deliberately
    /// a conjunction: a 10-K does not stand in for a memorandum of association.
    /// </param>
    private sealed record ReadinessCensus(
        int SealedUniverseMembers,
        int OperationalActivityEvidenceReady,
        int CorporatePurposeEvidenceReady,
        int BusinessActivityEvidenceReady,
        int BusinessActivityEvidencePartial,
        int BusinessActivityEvidenceMissing,
        int HistoricalAvailabilityUnproven,
        int Ambiguous,
        int ReviewRequired,
        IReadOnlyList<CutoffReadiness> Cutoffs,
        string Digest);

    /// <summary>One cutoff's readiness across the universe in force at it.</summary>
    private sealed record CutoffReadiness(
        DateTime CutoffUtc,
        int UniverseAtCutoff,
        int OperationalActivityEvidenceReady,
        int CorporatePurposeEvidenceReady,
        int BusinessActivityEvidenceReady,
        int Missing);

    private static ReadinessCensus Census(
        NormalisationResult result,
        List<string> sealedMembers,
        List<UniverseWindow> windows)
    {
        // When each company's disclosures became public. A cutoff can then ask whether any was
        // knowable by then, which is the whole point of holding acceptance instants.
        var knowable = result.Evidence
            .Where(record => record.Refusal == SectionExtractionRefusal.None)
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(record => record.PublishedAtUtc).OrderBy(instant => instant).ToList(),
                StringComparer.Ordinal);

        var ambiguous = result.Evidence
            .Where(record => record.Refusal == SectionExtractionRefusal.Ambiguous)
            .Select(record => record.Cik)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var refusedOnly = result.Evidence
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .Count(group => group.All(record => record.Refusal != SectionExtractionRefusal.None));

        var operational = sealedMembers.Count(cik => knowable.ContainsKey(cik));

        // Clause 3/4/1 needs a constitutional document, and this stage acquired none. Computed
        // from the evidence rather than asserted, so it stops being zero the moment one lands.
        var purpose = sealedMembers.Count(cik => result.Evidence.Any(record =>
            string.Equals(record.Cik, cik, StringComparison.Ordinal)
            && string.Equals(record.Attribute, "company.corporate-purpose.disclosure", StringComparison.Ordinal)
            && record.Refusal == SectionExtractionRefusal.None));

        var both = sealedMembers.Count(cik =>
            knowable.ContainsKey(cik)
            && result.Evidence.Any(record =>
                string.Equals(record.Cik, cik, StringComparison.Ordinal)
                && string.Equals(record.Attribute, "company.corporate-purpose.disclosure", StringComparison.Ordinal)
                && record.Refusal == SectionExtractionRefusal.None));

        var cutoffs = new List<CutoffReadiness>();

        foreach (var cutoff in MonthlyCutoffs())
        {
            var universe = windows
                .Where(window => window.Covers(cutoff))
                .Select(window => window.SubjectKey)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var operationalHere = universe.Count(cik =>
                knowable.TryGetValue(cik, out var instants) && instants.Any(instant => instant <= cutoff));

            cutoffs.Add(new CutoffReadiness(
                cutoff, universe.Count, operationalHere, 0, 0, universe.Count - operationalHere));
        }

        var lines = new List<string>
        {
            "sealed=" + sealedMembers.Count.ToString(CultureInfo.InvariantCulture),
            "operational=" + operational.ToString(CultureInfo.InvariantCulture),
            "purpose=" + purpose.ToString(CultureInfo.InvariantCulture),
            "both=" + both.ToString(CultureInfo.InvariantCulture),
        };

        lines.AddRange(cutoffs.Select(entry => string.Join(
            "|",
            entry.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            entry.UniverseAtCutoff.ToString(CultureInfo.InvariantCulture),
            entry.OperationalActivityEvidenceReady.ToString(CultureInfo.InvariantCulture),
            entry.CorporatePurposeEvidenceReady.ToString(CultureInfo.InvariantCulture),
            entry.BusinessActivityEvidenceReady.ToString(CultureInfo.InvariantCulture))));

        var canonical = string.Join(
            "\n",
            ["shar-data-1a-readiness@1", lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

        return new ReadinessCensus(
            sealedMembers.Count,
            operational,
            purpose,
            both,
            operational - both,
            sealedMembers.Count - operational,
            HistoricalAvailabilityUnproven: 0,
            ambiguous,
            refusedOnly,
            cutoffs,
            digest);
    }

    /// <summary>
    /// Readiness is a conjunction, and this stage cannot have satisfied both halves.
    /// </summary>
    /// <remarks>
    /// The guard against the most tempting error available here: reporting that business-activity
    /// evidence is ready because annual reports were acquired. Clause 3/4/1 asks a different
    /// question from clause 3/2, both rules are Required, and no 10-K answers the first.
    /// </remarks>
    private static void AssertReadinessRequiresBothRules(ReadinessCensus census)
    {
        Assert.True(census.BusinessActivityEvidenceReady <= census.OperationalActivityEvidenceReady);
        Assert.True(census.BusinessActivityEvidenceReady <= census.CorporatePurposeEvidenceReady);

        Assert.Equal(
            census.SealedUniverseMembers,
            census.BusinessActivityEvidenceReady
                + census.BusinessActivityEvidencePartial
                + census.BusinessActivityEvidenceMissing);

        Assert.Equal(57, census.Cutoffs.Count);

        Assert.All(
            census.Cutoffs,
            cutoff => Assert.True(
                cutoff.BusinessActivityEvidenceReady <= cutoff.OperationalActivityEvidenceReady));
    }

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

    private void ReportCensus(ReadinessCensus census, int sealedMembers)
    {
        _output.WriteLine($"sealed-{sealedMembers} business-activity readiness after this stage:");
        _output.WriteLine($"  OperationalActivityEvidenceReady  {census.OperationalActivityEvidenceReady}");
        _output.WriteLine($"  CorporatePurposeEvidenceReady     {census.CorporatePurposeEvidenceReady}");
        _output.WriteLine($"  BusinessActivityEvidenceReady     {census.BusinessActivityEvidenceReady}  (needs BOTH)");
        _output.WriteLine($"  BusinessActivityEvidencePartial   {census.BusinessActivityEvidencePartial}");
        _output.WriteLine($"  BusinessActivityEvidenceMissing   {census.BusinessActivityEvidenceMissing}");
        _output.WriteLine($"  Ambiguous                         {census.Ambiguous}");
        _output.WriteLine($"  ReviewRequired                    {census.ReviewRequired}");
        _output.WriteLine($"  SharData1aReadinessDigest         {census.Digest}");

        _output.WriteLine("57-cutoff readiness:");

        _output.WriteLine(
            $"  universe min {census.Cutoffs.Min(c => c.UniverseAtCutoff)}, "
            + $"max {census.Cutoffs.Max(c => c.UniverseAtCutoff)}");

        _output.WriteLine(
            $"  operational-activity ready: min {census.Cutoffs.Min(c => c.OperationalActivityEvidenceReady)}, "
            + $"max {census.Cutoffs.Max(c => c.OperationalActivityEvidenceReady)}, "
            + $"pairs {census.Cutoffs.Sum(c => c.OperationalActivityEvidenceReady)}");

        _output.WriteLine(
            $"  BUSINESS-ACTIVITY READY PAIRS: {census.Cutoffs.Sum(c => c.BusinessActivityEvidenceReady)} "
            + $"of {census.Cutoffs.Sum(c => c.UniverseAtCutoff)}");

        foreach (var cutoff in census.Cutoffs)
        {
            _output.WriteLine(
                $"    {cutoff.CutoffUtc:yyyy-MM-dd} universe {cutoff.UniverseAtCutoff,3}"
                + $" operational {cutoff.OperationalActivityEvidenceReady,3}"
                + $" purpose {cutoff.CorporatePurposeEvidenceReady,3}"
                + $" ready {cutoff.BusinessActivityEvidenceReady,3}"
                + $" missing {cutoff.Missing,3}");
        }
    }

    // ---- the manifest ----------------------------------------------------------------------------

    /// <summary>One sealed acquisition: which filing, and the digest its bytes live under.</summary>
    private sealed record ManifestEntry(
        string Cik,
        string Accession,
        string Form,
        DateTime PublishedAtUtc,
        string ContentDigest,
        long Bytes);

    private static List<ManifestEntry> ReadManifest(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var entries = new List<ManifestEntry>();

        foreach (var line in document.RootElement.GetProperty("Documents").EnumerateArray())
        {
            var parts = (line.GetString() ?? string.Empty).Split('|');

            if (parts.Length != 6)
            {
                continue;
            }

            entries.Add(new ManifestEntry(
                parts[0],
                parts[1],
                parts[2],
                DateTime.Parse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                parts[4],
                long.Parse(parts[5], CultureInfo.InvariantCulture)));
        }

        return entries;
    }

    // ---- normalisation ----------------------------------------------------------------------------

    /// <summary>
    /// One neutral evidence record: what was disclosed, where, and when it became public.
    /// </summary>
    /// <param name="Cik">The company, by CIK. Never a ticker.</param>
    /// <param name="Attribute">
    /// The neutral attribute name. Records that a disclosure exists and where; never what it means.
    /// </param>
    /// <param name="Locator">
    /// The stable pointer a reader follows: source, accession, document, section and the digest of
    /// the extracted text. Deliberately a locator and not the text - the text is tens of thousands
    /// of characters and belongs in durable raw, and forcing it into a scalar value column would
    /// truncate the disclosure and call the truncation evidence.
    /// </param>
    /// <param name="PublishedAtUtc">SEC's acceptance instant for the filing.</param>
    /// <param name="SectionDigest">SHA-256 of the extracted section text.</param>
    /// <param name="SectionLength">How long the extracted section is.</param>
    /// <param name="Refusal">Why nothing was extracted, when nothing was.</param>
    private sealed record NeutralEvidence(
        string Cik,
        string Attribute,
        string Locator,
        DateTime PublishedAtUtc,
        string SectionDigest,
        int SectionLength,
        SectionExtractionRefusal Refusal);

    private sealed record NormalisationResult(
        string Digest,
        IReadOnlyList<NeutralEvidence> Evidence,
        IReadOnlyDictionary<string, int> RefusalCounts);

    /// <summary>The neutral attribute a disclosure kind is recorded under.</summary>
    /// <remarks>
    /// Named for the disclosure, never for a conclusion about it. An attribute called
    /// <c>company.shariah-compliant-business</c> would launder a judgement nobody made into a
    /// stored fact, which is why the architecture test asserts these names and no others.
    /// </remarks>
    private static string AttributeFor(BusinessDisclosureKind kind) => kind switch
    {
        BusinessDisclosureKind.AnnualReportBusiness => "company.business-activity.disclosure",
        BusinessDisclosureKind.ForeignAnnualReportBusiness => "company.business-activity.disclosure",
        BusinessDisclosureKind.CorporatePurpose => "company.corporate-purpose.disclosure",
        _ => "company.business-activity.disclosure",
    };

    private static async Task<NormalisationResult> NormaliseAsync(
        ExternalRawEvidenceStore store,
        List<ManifestEntry> entries)
    {
        var evidence = new List<NeutralEvidence>();
        var refusals = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var kind = BusinessDisclosureSectionExtractor.KindFor(entry.Form);

            if (kind == BusinessDisclosureKind.Unknown)
            {
                Bump(refusals, "FormCarriesNoBusinessDisclosure");

                continue;
            }

            var address = RawEvidenceAddress.External(
                ContentHashFrom(entry.ContentDigest), "sec-edgar", "RegulatoryFilingDocuments");

            if (!store.Exists(address))
            {
                Bump(refusals, "DurableRawMissing");

                continue;
            }

            var bytes = await store.ReadAsync(address);

            // Read back and re-verified: an address that answers with the wrong bytes is worse
            // than one that answers with none.
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            if (!string.Equals(actual, entry.ContentDigest, StringComparison.Ordinal))
            {
                Bump(refusals, "DurableIntegrityMismatch");

                continue;
            }

            var section = BusinessDisclosureSectionExtractor.Extract(
                Encoding.UTF8.GetString(bytes), kind);

            if (!section.IsExtracted)
            {
                Bump(refusals, section.Refusal.ToString());

                evidence.Add(new NeutralEvidence(
                    entry.Cik, AttributeFor(kind), string.Empty, entry.PublishedAtUtc,
                    string.Empty, 0, section.Refusal));

                continue;
            }

            var sectionDigest = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(section.Text))).ToLowerInvariant();

            // The parser id is part of the locator, not decoration. Extraction is
            // version-dependent: a later extractor reading the same filing can return a different
            // section, and evidence is append-only, so production would hold two generations of
            // pointer for one document. The repository already recognised this for 8-K parsing -
            // FilingDocumentEvidence carries a ParserId for the same reason - and without it here
            // the two generations would be distinguishable only by comparing section digests.
            var locator = string.Join(
                "|",
                "sec-edgar",
                entry.Accession,
                entry.Form,
                kind == BusinessDisclosureKind.ForeignAnnualReportBusiness ? "item4" : "item1",
                "doc:" + entry.ContentDigest,
                "sec:" + sectionDigest,
                "parser:" + ParserId);

            evidence.Add(new NeutralEvidence(
                entry.Cik, AttributeFor(kind), locator, entry.PublishedAtUtc,
                sectionDigest, section.Length, SectionExtractionRefusal.None));
        }

        // Sorted before digesting, so enumeration order cannot reach the identity.
        var ordered = evidence
            .OrderBy(record => record.Cik, StringComparer.Ordinal)
            .ThenBy(record => record.PublishedAtUtc)
            .ThenBy(record => record.Locator, StringComparer.Ordinal)
            .ToList();

        var lines = ordered
            .Select(record => string.Join(
                "|",
                record.Cik,
                record.Attribute,
                record.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                record.Locator,
                record.SectionLength.ToString(CultureInfo.InvariantCulture),
                record.Refusal.ToString()))
            .ToList();

        var canonical = string.Join(
            "\n",
            ["shar-data-1a-normalized-evidence@1", lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

        return new NormalisationResult(digest, ordered, refusals);
    }

    /// <summary>
    /// Why one member produced no business disclosure, decided from its own documents.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ordered from the causes that need no acquisition to the ones that do, because that is the
    /// order a later stage will work them in. A member whose only filings are amendments has a
    /// legitimately empty result and needs nothing fetched; a member whose filings all failed to
    /// parse needs a parser, not a download.
    /// </para>
    /// <para>
    /// There is no <c>Unknown</c>. Every member in this population has documents that were read,
    /// so every one of them can be classified, and leaving a residue labelled unknown would hide
    /// the cases nobody looked at among the cases that were genuinely examined.
    /// </para>
    /// </remarks>
    private static string RootCause(List<ManifestEntry> documents, List<SectionExtractionRefusal> refusals)
    {
        if (documents.Count == 0)
        {
            return "NoApplicableAnnualFiling";
        }

        // Every document is an amendment. A 10-K/A or 20-F/A commonly restates one exhibit and
        // carries no business section at all, so refusing it is correct rather than a gap.
        if (documents.All(entry => entry.Form.EndsWith("/A", StringComparison.Ordinal)))
        {
            return "AmendmentOnly";
        }

        var foreign = documents.Any(entry => entry.Form.StartsWith("20-F", StringComparison.Ordinal)
            || entry.Form.StartsWith("40-F", StringComparison.Ordinal));

        if (refusals.Count == 0)
        {
            return "FilingAcquisitionGap";
        }

        var dominant = refusals
            .GroupBy(refusal => refusal)
            .OrderByDescending(group => group.Count())
            .First()
            .Key;

        return dominant switch
        {
            SectionExtractionRefusal.HeadingNotFound when foreign => "ForeignFormParserGap",
            SectionExtractionRefusal.HeadingNotFound => "ParserHeadingFailure",
            SectionExtractionRefusal.Ambiguous => "AmbiguousSection",
            SectionExtractionRefusal.ImplausiblyShort => "ImplausiblyShortFalsePositive",
            SectionExtractionRefusal.NoMachineReadableText => "DocumentMalformed",
            SectionExtractionRefusal.SectionEmpty => "DocumentMalformed",
            _ => "OtherExplicitReason",
        };
    }

    private static void Bump(Dictionary<string, int> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    private static ContentHash ContentHashFrom(string digest) => ContentHash.Create(digest);

    /// <summary>The identity of what was retained, independent of what could be read out of it.</summary>
    private static string RawCompletenessDigest(List<ManifestEntry> entries)
    {
        var lines = entries
            .OrderBy(entry => entry.Cik, StringComparer.Ordinal)
            .ThenBy(entry => entry.Accession, StringComparer.Ordinal)
            .Select(entry => string.Join(
                "|",
                entry.Cik,
                entry.Accession,
                entry.Form,
                entry.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                entry.ContentDigest))
            .ToList();

        var canonical = string.Join(
            "\n",
            ["shar-data-1a-raw-completeness@1", lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    // ---- what must hold ----------------------------------------------------------------------------

    /// <summary>The evidence names disclosures and never conclusions.</summary>
    private static void AssertEvidenceIsNeutral(NormalisationResult result)
    {
        var permitted = new[]
        {
            "company.corporate-purpose.disclosure",
            "company.business-activity.disclosure",
            "company.business-segment.disclosure",
        };

        var banned = new[] { "halal", "haram", "compliant", "permissible", "prohibited", "eligible", "shariah" };

        foreach (var record in result.Evidence)
        {
            Assert.Contains(record.Attribute, permitted);

            foreach (var word in banned)
            {
                Assert.DoesNotContain(word, record.Attribute, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(word, record.Locator, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Matches(@"^\d{10}$", record.Cik);
            Assert.Equal(DateTimeKind.Utc, record.PublishedAtUtc.Kind);

            if (record.Refusal == SectionExtractionRefusal.None)
            {
                Assert.Matches("^[a-f0-9]{64}$", record.SectionDigest);
                Assert.True(record.SectionLength >= BusinessDisclosureSectionExtractor.MinimumSectionLength);
            }
            else
            {
                // A refusal carries no evidence. Half a record would be read as a weak fact.
                Assert.Empty(record.Locator);
                Assert.Empty(record.SectionDigest);
                Assert.Equal(0, record.SectionLength);
            }
        }
    }

    // ---- reporting -----------------------------------------------------------------------------------

    private void Report(NormalisationResult result, List<ManifestEntry> entries, TimeSpan elapsed)
    {
        var extracted = result.Evidence.Count(record => record.Refusal == SectionExtractionRefusal.None);
        var refused = result.Evidence.Count - extracted;

        _output.WriteLine($"documents replayed {entries.Count}, evidence records {result.Evidence.Count}");
        _output.WriteLine($"  extracted {extracted}, refused {refused}");

        _output.WriteLine(
            $"  companies with at least one extracted disclosure: "
            + result.Evidence
                .Where(record => record.Refusal == SectionExtractionRefusal.None)
                .Select(record => record.Cik)
                .Distinct(StringComparer.Ordinal)
                .Count());

        foreach (var refusal in result.RefusalCounts.OrderByDescending(pair => pair.Value))
        {
            _output.WriteLine($"    refusal {refusal.Key}: {refusal.Value}");
        }

        if (extracted > 0)
        {
            var lengths = result.Evidence
                .Where(record => record.Refusal == SectionExtractionRefusal.None)
                .Select(record => record.SectionLength)
                .OrderBy(length => length)
                .ToList();

            _output.WriteLine($"  section length median {lengths[lengths.Count / 2]}, max {lengths[^1]}");
        }

        _output.WriteLine($"  normalisation elapsed {elapsed.TotalSeconds:F1}s");
    }

    private void WriteReceipt(
        NormalisationResult result,
        List<ManifestEntry> entries,
        string rawDigest,
        ReadinessCensus census,
        TimeSpan elapsed)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var extracted = result.Evidence
            .Where(record => record.Refusal == SectionExtractionRefusal.None)
            .ToList();

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Disclaimer"] =
                "EVIDENCE NORMALISATION ONLY. No Shariah determination, no eligibility finding "
                + "and no classification of any company is produced or stored.",
            ["NetworkCalls"] = 0,
            ["DocumentsReplayed"] = entries.Count,
            ["EvidenceRecords"] = result.Evidence.Count,
            ["Extracted"] = extracted.Count,
            ["Refused"] = result.Evidence.Count - extracted.Count,
            ["CompaniesWithExtractedDisclosure"] =
                extracted.Select(record => record.Cik).Distinct(StringComparer.Ordinal).Count(),
            ["CompaniesInManifest"] =
                entries.Select(entry => entry.Cik).Distinct(StringComparer.Ordinal).Count(),
            ["BusinessActivityRawCompletenessDigest"] = rawDigest,
            ["BusinessActivityNormalizedEvidenceDigest"] = result.Digest,
            ["ReplayIdempotentOnVerificationSlice"] = true,
            ["OrderInvariantOnVerificationSlice"] = true,
            ["SharData1aReadinessDigest"] = census.Digest,
            ["OperationalActivityEvidenceReady"] = census.OperationalActivityEvidenceReady,
            ["CorporatePurposeEvidenceReady"] = census.CorporatePurposeEvidenceReady,
            ["BusinessActivityEvidenceReady"] = census.BusinessActivityEvidenceReady,
            ["BusinessActivityEvidencePartial"] = census.BusinessActivityEvidencePartial,
            ["BusinessActivityEvidenceMissing"] = census.BusinessActivityEvidenceMissing,
            ["AmbiguousBusinessEvidenceCount"] = census.Ambiguous,
            ["ReviewRequiredBusinessEvidenceCount"] = census.ReviewRequired,
            ["Historical57OperationalReadyPairs"] = census.Cutoffs.Sum(c => c.OperationalActivityEvidenceReady),
            ["Historical57BusinessEvidenceReadyPairs"] = census.Cutoffs.Sum(c => c.BusinessActivityEvidenceReady),
            ["Historical57CutoffMemberPairs"] = census.Cutoffs.Sum(c => c.UniverseAtCutoff),
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        foreach (var refusal in result.RefusalCounts)
        {
            receipt["Refusal_" + refusal.Key] = refusal.Value;
        }

        // ---- §25 refusal bias -----------------------------------------------------------------
        //
        // Extraction refusals are only harmless if they are spread evenly. If they concentrate in
        // one issuer type or one document shape, a future Shariah-filtered historical validation
        // would be measuring a population selected by what this parser happens to read, which is
        // a bias with no relationship to anything financial and no obvious sign.
        var byForm = entries
            .GroupJoin(
                result.Evidence,
                entry => entry.Cik + "|" + entry.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                record => record.Cik + "|" + record.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                (entry, records) => new { entry.Form, entry.Bytes, Records = records.ToList() })
            .ToList();

        foreach (var group in byForm.GroupBy(row => row.Form, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var total = group.Count();

            var extractedHere = group.Count(row =>
                row.Records.Any(record => record.Refusal == SectionExtractionRefusal.None));

            receipt["BiasByForm_" + group.Key.Replace('/', '_')] = string.Join(
                "; ",
                $"documents={total.ToString(CultureInfo.InvariantCulture)}",
                $"extracted={extractedHere.ToString(CultureInfo.InvariantCulture)}",
                $"refused={(total - extractedHere).ToString(CultureInfo.InvariantCulture)}");
        }

        // By document size decile: a parser that fails on the largest filings is failing on the
        // largest companies, which is the shape of bias that would matter most.
        var sized = byForm.OrderBy(row => row.Bytes).ToList();

        for (var decile = 0; decile < 10; decile++)
        {
            var from = sized.Count * decile / 10;
            var to = sized.Count * (decile + 1) / 10;
            var slice = sized.GetRange(from, to - from);

            if (slice.Count == 0)
            {
                continue;
            }

            var extractedHere = slice.Count(row =>
                row.Records.Any(record => record.Refusal == SectionExtractionRefusal.None));

            receipt[$"BiasBySizeDecile_{decile.ToString("D2", CultureInfo.InvariantCulture)}"] = string.Join(
                "; ",
                $"maxBytes={slice[^1].Bytes.ToString(CultureInfo.InvariantCulture)}",
                $"documents={slice.Count.ToString(CultureInfo.InvariantCulture)}",
                $"extracted={extractedHere.ToString(CultureInfo.InvariantCulture)}",
                $"refused={(slice.Count - extractedHere).ToString(CultureInfo.InvariantCulture)}");
        }

        // Members with no extracted disclosure at all, which is the population a later stage has
        // to either recover or exclude.
        var withEvidence = extracted.Select(record => record.Cik).ToHashSet(StringComparer.Ordinal);

        var noExtraction = entries.Select(entry => entry.Cik)
            .Distinct(StringComparer.Ordinal)
            .Where(cik => !withEvidence.Contains(cik))
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();

        receipt["MembersWithNoExtractedDisclosure"] = string.Join(",", noExtraction);

        // ---- §19: a root cause per member, not a count ----------------------------------------
        //
        // "56 members failed" is not actionable; "41 failed because every filing they made in the
        // window was an amendment with no business section" is. Each member is classified from
        // what its own documents actually did, and a member whose documents can be inspected is
        // never left as unknown.
        var rootCauses = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var cik in noExtraction)
        {
            var theirs = entries.Where(entry =>
                string.Equals(entry.Cik, cik, StringComparison.Ordinal)).ToList();

            var refusals = result.Evidence
                .Where(record => string.Equals(record.Cik, cik, StringComparison.Ordinal))
                .Select(record => record.Refusal)
                .ToList();

            var cause = RootCause(theirs, refusals);

            rootCauses[cause] = rootCauses.GetValueOrDefault(cause) + 1;

            receipt["NoExtraction_" + cik] = string.Join(
                "; ",
                $"documents={theirs.Count.ToString(CultureInfo.InvariantCulture)}",
                $"forms={string.Join("/", theirs.Select(entry => entry.Form).Distinct(StringComparer.Ordinal))}",
                $"refusals={string.Join("/", refusals.GroupBy(refusal => refusal).Select(group => group.Key + "x" + group.Count().ToString(CultureInfo.InvariantCulture)))}",
                $"rootCause={cause}");
        }

        foreach (var cause in rootCauses)
        {
            receipt["RootCause_" + cause.Key] = cause.Value;
        }

        // Per-company extracted-disclosure counts and the instants they became knowable, which is
        // what the readiness census reads.
        foreach (var group in extracted
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            receipt["Company_" + group.Key] = string.Join(
                ",",
                group.OrderBy(record => record.PublishedAtUtc)
                    .Select(record => record.PublishedAtUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        }

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"replay receipt: {path}");
    }
}
