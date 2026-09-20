using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Common;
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
/// The whole business-evidence picture, replayed from sealed bytes with the network shut.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Both halves of AAOIFI clause 3/2 and clause 3/4/1 in one place, because readiness is a
/// conjunction.</strong> The operational half comes from annual-report business sections, the
/// constitutional half from incorporation instruments, and the only figure that can move M7 needs
/// both. Computing them in separate runs would make the conjunction an arithmetic step nobody
/// checked.
/// </para>
/// <para>
/// <strong>Two views, kept apart deliberately.</strong> §25 requires evidence completeness
/// reported independently of the equivalence review, and strict executable readiness with the
/// review applied. REVIEW-7 is open, so the strict view is zero by construction, and saying so
/// plainly is the point: a single blended number would hide which of the two is the blocker.
/// </para>
/// <para>
/// <strong>Nothing here is a religious ruling</strong>, and nothing here is written to a database.
/// </para>
/// </remarks>
public sealed class SharData1aDoublePrimeReadinessTests
{
    internal const string GateVariable = "AIINV_SHARDATA1ADP_REPLAY";

    internal const string StoreVariable = "AIINV_SHARDATA1A_STORE";

    /// <summary>The annual-report acquisition manifest sealed by SHAR-DATA-1A.</summary>
    internal const string OperationalManifestVariable = "AIINV_SHARDATA1A_MANIFEST";

    /// <summary>The constitutional content manifest sealed by this stage's canary.</summary>
    internal const string ConstitutionalManifestVariable = "AIINV_SHARDATA1ADP_MANIFEST";

    internal const string ReceiptVariable = "AIINV_SHARDATA1ADP_REPLAY_RECEIPT";

    /// <summary>Where the final staged business-evidence manifest is written.</summary>
    internal const string StagedManifestVariable = "AIINV_SHARDATA1ADP_STAGED";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions ReceiptFormat = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public SharData1aDoublePrimeReadinessTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Business_evidence_replays_deterministically_and_readiness_is_measured_on_both_halves()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The SHAR-DATA-1A″ readiness replay is off. Set {GateVariable}=1.");

        var storeRoot = Environment.GetEnvironmentVariable(StoreVariable);
        var operationalPath = Environment.GetEnvironmentVariable(OperationalManifestVariable);
        var constitutionalPath = Environment.GetEnvironmentVariable(ConstitutionalManifestVariable);

        Assert.False(string.IsNullOrWhiteSpace(storeRoot), "no durable root");
        Assert.False(string.IsNullOrWhiteSpace(operationalPath), "no operational manifest");
        Assert.False(string.IsNullOrWhiteSpace(constitutionalPath), "no constitutional manifest");

        var store = new ExternalRawEvidenceStore(
            Options.Create(new RawEvidenceOptions { ExternalRootPath = storeRoot! }));

        Assert.True(store.IsConfigured, store.ConfigurationRefusal ?? "durable root refused");

        _output.WriteLine("NO SHARIAH DETERMINATION IS PRODUCED. Evidence normalisation and readiness only.");
        _output.WriteLine($"parser {BusinessDisclosureSectionExtractor.ParserId}");
        _output.WriteLine($"classifier {ConstitutionalDocumentClassifier.ClassifierId}");
        _output.WriteLine($"purpose extractor {CorporatePurposeExtractor.ExtractorId}");

        var operational = ReadOperationalManifest(operationalPath!);
        var constitutional = ReadConstitutionalManifest(constitutionalPath!);

        Assert.NotEmpty(operational);
        Assert.NotEmpty(constitutional);

        _output.WriteLine(
            $"replaying {operational.Count} annual reports and {constitutional.Count} constitutional "
            + "documents with no network");

        var stopwatch = Stopwatch.StartNew();

        // ---- §21: normalize, then normalize again, then normalize backwards --------------------
        var operationalFirst = await NormaliseOperationalAsync(store, operational);
        var operationalElapsed = stopwatch.Elapsed;

        var constitutionalFirst = await NormaliseConstitutionalAsync(store, constitutional);
        var constitutionalElapsed = stopwatch.Elapsed - operationalElapsed;

        var constitutionalSecond = await NormaliseConstitutionalAsync(store, constitutional);

        var constitutionalReversed = await NormaliseConstitutionalAsync(
            store,
            constitutional.OrderByDescending(entry => entry.ContentDigest, StringComparer.Ordinal).ToList());

        Assert.Equal(constitutionalFirst.Digest, constitutionalSecond.Digest);
        Assert.Equal(constitutionalFirst.Digest, constitutionalReversed.Digest);

        // The operational corpus is six gigabytes; three passes over it costs hours and proves
        // nothing the deterministic slice does not.
        const int VerificationSlice = 400;

        var slice = operational
            .OrderBy(entry => entry.ContentDigest, StringComparer.Ordinal)
            .Take(VerificationSlice)
            .ToList();

        var sliceFirst = await NormaliseOperationalAsync(store, slice);
        var sliceSecond = await NormaliseOperationalAsync(store, slice);

        var sliceReversed = await NormaliseOperationalAsync(
            store, slice.OrderByDescending(entry => entry.ContentDigest, StringComparer.Ordinal).ToList());

        Assert.Equal(sliceFirst.Digest, sliceSecond.Digest);
        Assert.Equal(sliceFirst.Digest, sliceReversed.Digest);

        // ---- §22: the four digest layers, and what each must depend on --------------------------
        var operationalRaw = OperationalRawDigest(operational);
        var constitutionalRaw = ConstitutionalRawDigest(constitutional);

        _output.WriteLine("digest layering:");
        _output.WriteLine($"  OperationalRawDigest                     {operationalRaw}");
        _output.WriteLine($"  OperationalNormalizedEvidenceDigest      {operationalFirst.Digest}");
        _output.WriteLine($"  ConstitutionalRawManifestDigest          {constitutionalRaw}");
        _output.WriteLine($"  ConstitutionalNormalizedEvidenceDigest   {constitutionalFirst.Digest}");
        _output.WriteLine($"    constitutional replay second           {constitutionalSecond.Digest}");
        _output.WriteLine($"    constitutional replay reversed         {constitutionalReversed.Digest}");
        _output.WriteLine($"    operational slice first                {sliceFirst.Digest}");
        _output.WriteLine($"    operational slice second               {sliceSecond.Digest}");
        _output.WriteLine($"    operational slice reversed             {sliceReversed.Digest}");

        // ---- §17 and §19: the foreign extraction census ------------------------------------------
        var foreign = ForeignCensus(operationalFirst);

        ReportForeign(foreign);

        ReportForeignRefusals(operationalFirst);

        // ---- §14, §15, §23-§27: readiness ---------------------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var sealedMembers = members
            .Select(member => member.Cik)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(cik => cik, StringComparer.Ordinal)
            .ToList();

        var windows = members
            .Select(member => new UniverseWindow(
                member.Cik,
                member.SpanFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                member.SpanTo.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)))
            .ToList();

        var readiness = Readiness(operationalFirst, constitutionalFirst, sealedMembers, windows);

        stopwatch.Stop();

        ReportReadiness(readiness, sealedMembers.Count);

        AssertReadinessIsAConjunctionAndStrictNeverExceedsFactual(readiness);

        var census = MemberCensus(operationalFirst, constitutionalFirst, sealedMembers);

        ReportMemberCensus(census);

        var blocker = PrimaryBlocker(readiness, foreign, census);

        _output.WriteLine($"M7PrimaryRemainingBlocker {blocker.Kind}");
        _output.WriteLine($"  {blocker.Because}");

        _output.WriteLine(
            $"elapsed: operational {operationalElapsed.TotalSeconds:F1}s, "
            + $"constitutional {constitutionalElapsed.TotalSeconds:F1}s, total {stopwatch.Elapsed.TotalSeconds:F1}s");

        WriteStagedManifest(
            operational, constitutional, operationalRaw, constitutionalRaw,
            operationalFirst, constitutionalFirst, readiness, foreign, census, blocker);

        WriteReceipt(
            operationalRaw, constitutionalRaw, operationalFirst, constitutionalFirst,
            readiness, foreign, census, blocker, stopwatch.Elapsed);
    }

    // ---- the manifests ------------------------------------------------------------------------------

    /// <summary>One sealed annual report: which filing, and the digest its bytes live under.</summary>
    private sealed record OperationalEntry(
        string Cik, string Accession, string Form, DateTime PublishedAtUtc, string ContentDigest);

    /// <summary>One sealed constitutional exhibit, with what the parent run read out of it.</summary>
    private sealed record ConstitutionalEntry(
        string Cik,
        string Accession,
        string Document,
        string Form,
        DateTime PublishedAtUtc,
        string ExhibitType,
        string ContentDigest,
        string SourceIndexDigest);

    private static List<OperationalEntry> ReadOperationalManifest(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var entries = new List<OperationalEntry>();

        foreach (var line in document.RootElement.GetProperty("Documents").EnumerateArray())
        {
            var parts = (line.GetString() ?? string.Empty).Split('|');

            if (parts.Length != 6)
            {
                continue;
            }

            entries.Add(new OperationalEntry(
                parts[0], parts[1], parts[2], Instant(parts[3]), parts[4]));
        }

        return entries;
    }

    private static List<ConstitutionalEntry> ReadConstitutionalManifest(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var entries = new List<ConstitutionalEntry>();

        foreach (var line in document.RootElement.GetProperty("Documents").EnumerateArray())
        {
            var parts = (line.GetString() ?? string.Empty).Split('|');

            if (parts.Length < 8)
            {
                continue;
            }

            entries.Add(new ConstitutionalEntry(
                parts[0], parts[1], parts[2], parts[3], Instant(parts[4]), parts[5], parts[6], parts[7]));
        }

        return entries;
    }

    private static DateTime Instant(string text) => DateTime
        .Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        .ToUniversalTime();

    // ---- normalisation ------------------------------------------------------------------------------

    /// <summary>One neutral operational record: a disclosure, where it is, and when it became public.</summary>
    private sealed record OperationalEvidence(
        string Cik,
        string Attribute,
        string Locator,
        string Form,
        DateTime PublishedAtUtc,
        int SectionLength,
        SectionExtractionRefusal Refusal,
        string FailureCause,
        string Accession,
        int CandidateHeadings,
        int TightCandidates,
        int BestCandidateLength,
        int RunnerUpCandidateLength);

    private sealed record OperationalResult(
        string Digest,
        IReadOnlyList<OperationalEvidence> Evidence,
        IReadOnlyDictionary<string, int> RefusalCounts);

    private static async Task<OperationalResult> NormaliseOperationalAsync(
        ExternalRawEvidenceStore store, List<OperationalEntry> entries)
    {
        var evidence = new List<OperationalEvidence>();
        var refusals = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var kind = BusinessDisclosureSectionExtractor.KindFor(entry.Form);

            if (kind == BusinessDisclosureKind.Unknown)
            {
                Bump(refusals, "FormCarriesNoBusinessDisclosure");

                continue;
            }

            var bytes = await ReadDurableAsync(store, entry.ContentDigest);

            if (bytes is null)
            {
                Bump(refusals, "DurableRawMissing");

                continue;
            }

            var text = Encoding.UTF8.GetString(bytes);
            var section = BusinessDisclosureSectionExtractor.Extract(text, kind);

            if (!section.IsExtracted)
            {
                Bump(refusals, section.Refusal.ToString());

                evidence.Add(new OperationalEvidence(
                    entry.Cik, "company.business-activity.disclosure", string.Empty, entry.Form,
                    entry.PublishedAtUtc, 0, section.Refusal,
                    ForeignFailureCause(entry.Form, text, section),
                    entry.Accession, section.CandidateHeadings, section.TightCandidates,
                    section.BestCandidateLength, section.RunnerUpCandidateLength));

                continue;
            }

            var sectionDigest = Digest(section.Text);

            var locator = string.Join(
                "|",
                "sec-edgar",
                entry.Accession,
                entry.Form,
                kind == BusinessDisclosureKind.ForeignAnnualReportBusiness ? "item4" : "item1",
                "doc:" + entry.ContentDigest,
                "sec:" + sectionDigest,
                "parser:" + BusinessDisclosureSectionExtractor.ParserId);

            evidence.Add(new OperationalEvidence(
                entry.Cik, "company.business-activity.disclosure", locator, entry.Form,
                entry.PublishedAtUtc, section.Length, SectionExtractionRefusal.None, string.Empty,
                entry.Accession, section.CandidateHeadings, section.TightCandidates,
                section.BestCandidateLength, section.RunnerUpCandidateLength));
        }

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

        return new OperationalResult(
            Canonical("shar-data-1a-normalized-evidence@1", lines), ordered, refusals);
    }

    /// <summary>One neutral constitutional record: what the instrument is, and what it states.</summary>
    private sealed record ConstitutionalEvidence(
        string Cik,
        string Attribute,
        string Locator,
        DateTime PublishedAtUtc,
        ConstitutionalDocumentKind Kind,
        CorporatePurposeSpecificity Specificity,
        string PurposeDigest,
        ConstitutionalTemporalRelationship Relationship,
        ConstitutionalClassificationRefusal Refusal);

    private sealed record ConstitutionalResult(
        string Digest,
        IReadOnlyList<ConstitutionalEvidence> Evidence,
        IReadOnlyDictionary<string, int> KindCounts,
        IReadOnlyDictionary<string, int> SpecificityCounts);

    private static async Task<ConstitutionalResult> NormaliseConstitutionalAsync(
        ExternalRawEvidenceStore store, List<ConstitutionalEntry> entries)
    {
        var evidence = new List<ConstitutionalEvidence>();
        var kinds = new Dictionary<string, int>(StringComparer.Ordinal);
        var specificity = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var bytes = await ReadDurableAsync(store, entry.ContentDigest);

            if (bytes is null)
            {
                Bump(kinds, "DurableRawMissing");

                continue;
            }

            var text = Encoding.UTF8.GetString(bytes);

            // Re-derived from the bytes on every replay rather than read back from the manifest.
            // A manifest that recorded a classification and was then trusted would make the
            // replay a check that JSON round-trips.
            var classification = ConstitutionalDocumentClassifier.Classify(text);
            var purpose = CorporatePurposeExtractor.Extract(text, classification.Kind);

            Bump(kinds, classification.IsClassified
                ? classification.Kind.ToString()
                : classification.Refusal.ToString());

            Bump(specificity, purpose.Specificity.ToString());

            var purposeDigest = purpose.Text.Length == 0 ? string.Empty : Digest(purpose.Text);

            var locator = string.Join(
                "|",
                "sec-edgar",
                entry.Accession,
                entry.Document,
                entry.ExhibitType,
                "doc:" + entry.ContentDigest,
                "idx:" + entry.SourceIndexDigest,
                purposeDigest.Length == 0 ? "purpose:none" : "purpose:" + purposeDigest,
                "classifier:" + ConstitutionalDocumentClassifier.ClassifierId,
                "extractor:" + CorporatePurposeExtractor.ExtractorId);

            evidence.Add(new ConstitutionalEvidence(
                entry.Cik,
                ConstitutionalDocumentKinds.IsIncorporationInstrument(classification.Kind)
                    ? "company.corporate-purpose.disclosure"
                    : "company.constitutional-document.disclosure",
                locator,
                entry.PublishedAtUtc,
                classification.Kind,
                purpose.Specificity,
                purposeDigest,
                RelationshipFor(classification.Kind),
                classification.Refusal));
        }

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
                record.Kind.ToString(),
                record.Specificity.ToString(),
                record.Relationship.ToString()))
            .ToList();

        return new ConstitutionalResult(
            Canonical("shar-data-1a-double-prime-constitutional-normalized@1", lines),
            ordered, kinds, specificity);
    }

    /// <summary>What a document's kind proves about its relationship to a predecessor.</summary>
    private static ConstitutionalTemporalRelationship RelationshipFor(ConstitutionalDocumentKind kind) => kind switch
    {
        ConstitutionalDocumentKind.IncorporationConstitution => ConstitutionalTemporalRelationship.Original,
        ConstitutionalDocumentKind.ForeignMemorandumAndArticles => ConstitutionalTemporalRelationship.Original,
        ConstitutionalDocumentKind.ForeignArticlesOrStatutes => ConstitutionalTemporalRelationship.Original,
        ConstitutionalDocumentKind.RestatedIncorporationConstitution => ConstitutionalTemporalRelationship.Restatement,
        ConstitutionalDocumentKind.AmendmentToIncorporationConstitution => ConstitutionalTemporalRelationship.Amendment,
        _ => ConstitutionalTemporalRelationship.UnknownRelationship,
    };

    private static async Task<byte[]?> ReadDurableAsync(ExternalRawEvidenceStore store, string digest)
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
            return await store.ReadAsync(address);
        }
        catch (Exception exception) when (exception is MissingRawEvidenceException or RawEvidencePersistenceException)
        {
            return null;
        }
    }

    // ---- §17: the foreign extraction census ----------------------------------------------------------

    /// <summary>
    /// Why one foreign annual report produced no business section, from its own structure.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>No catch-all.</strong> §17 forbids an <c>Unknown</c> bucket where inspection can
    /// classify the failure, so every branch below names something the document does or does not
    /// contain, tested in the order the extractor itself would hit them.
    /// </para>
    /// <para>
    /// The distinction that matters most is between a source that has no Item 4 to find - a
    /// legitimate refusal - and one that has an Item 4 this parser cannot bound, which is a
    /// defect. §19 makes the whole foreign-gap verdict turn on that split.
    /// </para>
    /// </remarks>
    private static string ForeignFailureCause(
        string form, string text, BusinessDisclosureSection section)
    {
        if (!form.StartsWith("20-F", StringComparison.Ordinal)
            && !form.StartsWith("40-F", StringComparison.Ordinal))
        {
            return section.Refusal.ToString();
        }

        var plain = BusinessDisclosureSectionExtractor.PlainText(text);

        if (plain.Length == 0)
        {
            return "DocumentStructureMalformed";
        }

        var mentionsItemFour = plain.Contains("Item 4", StringComparison.OrdinalIgnoreCase);
        var mentionsInformationOn = plain.Contains("Information on the", StringComparison.OrdinalIgnoreCase);

        if (!mentionsItemFour && !mentionsInformationOn)
        {
            return form.EndsWith("/A", StringComparison.Ordinal)
                ? "AmendmentDoesNotContainBusinessUpdate"
                : "MissingBusinessSection";
        }

        if (section.CandidateHeadings == 0)
        {
            // Item 4 is in the document and the heading rule did not find it. Which half of the
            // rule failed is the actionable part: the anchor, or the entity noun after it.
            return mentionsInformationOn ? "EntityNounVariant" : "HeadingVariant";
        }

        return section.Refusal switch
        {
            // Ambiguity splits on whether the structural rule had anything to choose. When no
            // candidate is tight, every span found contains a second copy of the heading, which
            // is the contents table swallowing the section. When two or more are tight, the
            // document really does present two comparable Item 4 sections and the boundaries are
            // what failed.
            SectionExtractionRefusal.Ambiguous when section.TightCandidates == 0 => "ContentsTableCollision",
            SectionExtractionRefusal.Ambiguous => "AnchorBoundaryFailure",
            SectionExtractionRefusal.ImplausiblyShort => "AnchorBoundaryFailure",
            SectionExtractionRefusal.SectionEmpty => "AnchorBoundaryFailure",
            SectionExtractionRefusal.NoMachineReadableText => "DocumentStructureMalformed",
            SectionExtractionRefusal.HeadingNotFound => "HeadingVariant",
            _ => "UnsupportedForeignLayout",
        };
    }

    private sealed record FormExtraction(string Form, int Extracted, int Total, Dictionary<string, int> Causes)
    {
        public double Rate => Total == 0 ? 0 : 100.0 * Extracted / Total;
    }

    private sealed record ForeignResult(
        IReadOnlyList<FormExtraction> Forms,
        int ForeignExtracted,
        int ForeignTotal,
        int DomesticExtracted,
        int DomesticTotal,
        Dictionary<string, int> ForeignCauses)
    {
        public double ForeignRate => ForeignTotal == 0 ? 0 : 100.0 * ForeignExtracted / ForeignTotal;

        public double DomesticRate => DomesticTotal == 0 ? 0 : 100.0 * DomesticExtracted / DomesticTotal;

        /// <summary>
        /// Foreign refusals this parser could in principle fix, as opposed to ones the source explains.
        /// </summary>
        /// <remarks>
        /// The figure §19 turns on. A missing Item 4 and an amendment that carries no business
        /// update are facts about the filing; a heading the parser cannot match and a section it
        /// cannot bound are facts about the parser.
        /// </remarks>
        public int ParserAttributableRefusals =>
            ForeignCauses.GetValueOrDefault("HeadingVariant")
            + ForeignCauses.GetValueOrDefault("EntityNounVariant")
            + ForeignCauses.GetValueOrDefault("AnchorBoundaryFailure")
            + ForeignCauses.GetValueOrDefault("ContentsTableCollision")
            + ForeignCauses.GetValueOrDefault("UnsupportedForeignLayout");

        public int SourceAttributableRefusals =>
            ForeignCauses.GetValueOrDefault("MissingBusinessSection")
            + ForeignCauses.GetValueOrDefault("AmendmentDoesNotContainBusinessUpdate")
            + ForeignCauses.GetValueOrDefault("DocumentStructureMalformed");
    }

    private static ForeignResult ForeignCensus(OperationalResult result)
    {
        var forms = new List<FormExtraction>();

        foreach (var group in result.Evidence
            .GroupBy(record => record.Form, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var causes = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var record in group.Where(record => record.Refusal != SectionExtractionRefusal.None))
            {
                Bump(causes, record.FailureCause.Length == 0 ? record.Refusal.ToString() : record.FailureCause);
            }

            forms.Add(new FormExtraction(
                group.Key,
                group.Count(record => record.Refusal == SectionExtractionRefusal.None),
                group.Count(),
                causes));
        }

        var foreignForms = forms
            .Where(form => form.Form.StartsWith("20-F", StringComparison.Ordinal)
                || form.Form.StartsWith("40-F", StringComparison.Ordinal))
            .ToList();

        var domesticForms = forms.Except(foreignForms).ToList();

        var foreignCauses = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var form in foreignForms)
        {
            foreach (var cause in form.Causes)
            {
                foreignCauses[cause.Key] = foreignCauses.GetValueOrDefault(cause.Key) + cause.Value;
            }
        }

        return new ForeignResult(
            forms,
            foreignForms.Sum(form => form.Extracted),
            foreignForms.Sum(form => form.Total),
            domesticForms.Sum(form => form.Extracted),
            domesticForms.Sum(form => form.Total),
            foreignCauses);
    }

    private void ReportForeign(ForeignResult foreign)
    {
        _output.WriteLine("extraction by form (denominators stated, never a bare percentage):");

        foreach (var form in foreign.Forms)
        {
            _output.WriteLine($"  {form.Form,-8} {form.Extracted,5} / {form.Total,-5} = {form.Rate,5:F1}%");

            foreach (var cause in form.Causes.OrderByDescending(entry => entry.Value))
            {
                _output.WriteLine($"      {cause.Key}: {cause.Value}");
            }
        }

        _output.WriteLine(
            $"  FOREIGN  {foreign.ForeignExtracted} / {foreign.ForeignTotal} = {foreign.ForeignRate:F1}%");

        _output.WriteLine(
            $"  DOMESTIC {foreign.DomesticExtracted} / {foreign.DomesticTotal} = {foreign.DomesticRate:F1}%");

        _output.WriteLine($"  gap {foreign.DomesticRate - foreign.ForeignRate:F1} points");
        _output.WriteLine($"  foreign refusals attributable to the parser {foreign.ParserAttributableRefusals}");
        _output.WriteLine($"  foreign refusals explained by the source    {foreign.SourceAttributableRefusals}");
    }

    /// <summary>
    /// Every refused foreign annual report, named, with the numbers that produced the refusal.
    /// </summary>
    /// <remarks>
    /// §17 forbids a catch-all where inspection can classify the failure, and a census of 21
    /// documents is small enough to print in full. Naming each one is also what lets §19's verdict
    /// be checked: a reader can take an accession from this list, open the filing, and see whether
    /// the stated cause is what the document actually does.
    /// </remarks>
    private void ReportForeignRefusals(OperationalResult result)
    {
        var refused = result.Evidence
            .Where(record => record.Refusal != SectionExtractionRefusal.None)
            .Where(record => record.Form.StartsWith("20-F", StringComparison.Ordinal)
                || record.Form.StartsWith("40-F", StringComparison.Ordinal))
            .OrderBy(record => record.Cik, StringComparer.Ordinal)
            .ThenBy(record => record.Accession, StringComparer.Ordinal)
            .ToList();

        _output.WriteLine($"every refused foreign annual report ({refused.Count}):");

        foreach (var record in refused)
        {
            _output.WriteLine(
                $"  {record.Cik} {record.Accession} {record.Form,-6} {record.FailureCause}"
                + $"  refusal={record.Refusal} headings={record.CandidateHeadings}"
                + $" tight={record.TightCandidates} best={record.BestCandidateLength}"
                + $" runnerUp={record.RunnerUpCandidateLength}");
        }
    }

    // ---- readiness ------------------------------------------------------------------------------------

    /// <summary>One cutoff's readiness, on both views.</summary>
    private sealed record CutoffReadiness(
        DateTime CutoffUtc,
        int UniverseAtCutoff,
        int OperationalReady,
        int ConstitutionalStateKnown,
        int CorporatePurposeFactual,
        int BusinessFactualReady,
        int BusinessStrictReady,
        int BlockedByReviewOnly,
        int BlockedByMissingData,
        int BlockedByAmbiguity);

    /// <summary>The sealed-400 and 57-cutoff picture, on both views.</summary>
    private sealed record ReadinessCensus(
        int SealedUniverseMembers,
        int OperationalActivityEvidenceReady,
        int OperationalActivityAmbiguous,
        int OperationalActivityMissing,
        int OperationalActivityReviewRequired,
        int ConstitutionalDocumentLocated,
        int ConstitutionalDocumentContentDurable,
        int IncorporationConstitutionIdentified,
        int BylawsOnly,
        int UnknownDocumentKind,
        int SpecificPurposeEvidencePresent,
        int GenericPurposeOnly,
        int PurposeAbsent,
        int PurposeAmbiguous,
        int ConstitutionalStateHistoricallyProven,
        int ConstitutionalStateReviewRequired,
        int CorporatePurposeEvidenceFactuallyAvailable,
        int CorporatePurposeRuleExecutable,
        int BusinessActivityEvidenceFactual,
        int BusinessActivityEvidenceStrict,
        IReadOnlyList<CutoffReadiness> Cutoffs,
        string Digest);

    private static ReadinessCensus Readiness(
        OperationalResult operational,
        ConstitutionalResult constitutional,
        List<string> sealedMembers,
        List<UniverseWindow> windows)
    {
        var operationalKnowable = operational.Evidence
            .Where(record => record.Refusal == SectionExtractionRefusal.None)
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(record => record.PublishedAtUtc).OrderBy(instant => instant).ToList(),
                StringComparer.Ordinal);

        var byMember = constitutional.Evidence
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        // The intervals a temporal state is read from: one per instrument, opening at SEC's
        // acceptance instant. Only incorporation instruments open one - a bylaw does not change
        // the constitution, whatever its exhibit number.
        var intervals = byMember.ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlyList<ConstitutionalInterval>)entry.Value
                .Where(record => ConstitutionalDocumentKinds.IsIncorporationInstrument(record.Kind))
                .Select(record => new ConstitutionalInterval(
                    record.Cik, record.PublishedAtUtc, record.Locator, record.Relationship))
                .ToList(),
            StringComparer.Ordinal);

        static bool NeedsReview(ConstitutionalInterval interval) => false;

        var located = byMember.Count;

        var durable = byMember.Count(entry => entry.Value.Count > 0);

        var withCharter = byMember.Count(entry => entry.Value
            .Any(record => ConstitutionalDocumentKinds.IsIncorporationInstrument(record.Kind)));

        var bylawsOnly = byMember.Count(entry =>
            entry.Value.Any(record => ConstitutionalDocumentKinds.IsBylawInstrument(record.Kind))
            && !entry.Value.Any(record => ConstitutionalDocumentKinds.IsIncorporationInstrument(record.Kind)));

        var unknownKind = byMember.Count(entry => entry.Value
            .All(record => record.Kind == ConstitutionalDocumentKind.Unknown));

        var specific = byMember.Count(entry => entry.Value.Any(record =>
            record.Specificity is CorporatePurposeSpecificity.SpecificPurposeStatement
                or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose));

        var genericOnly = byMember.Count(entry =>
            entry.Value.Any(record => record.Specificity == CorporatePurposeSpecificity.GenericLawfulPurpose)
            && !entry.Value.Any(record => record.Specificity
                is CorporatePurposeSpecificity.SpecificPurposeStatement
                or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose));

        var purposeAbsent = byMember.Count(entry =>
            entry.Value.Any(record => ConstitutionalDocumentKinds.IsIncorporationInstrument(record.Kind))
            && entry.Value.All(record => record.Specificity is not (
                CorporatePurposeSpecificity.SpecificPurposeStatement
                or CorporatePurposeSpecificity.GenericLawfulPurpose
                or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose
                or CorporatePurposeSpecificity.PurposeClauseAmbiguous)));

        var purposeAmbiguous = byMember.Count(entry => entry.Value
            .Any(record => record.Specificity == CorporatePurposeSpecificity.PurposeClauseAmbiguous)
            && !entry.Value.Any(record => record.Specificity
                is CorporatePurposeSpecificity.SpecificPurposeStatement
                or CorporatePurposeSpecificity.GenericLawfulPurpose
                or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose));

        // Factual availability: an objects clause was extracted from an incorporation instrument
        // AND its drafting could be labelled. It is a fact about paper and says nothing about
        // whether the clause satisfies a rule.
        //
        // A clause whose specificity these rules cannot decide is deliberately NOT counted here.
        // One instrument in this corpus is in that state - an OCR'd state form whose purpose line
        // reads "MANUFACTURING AND WHOLSALE requi red only iJ 8eneJii Corporate on status" - and
        // counting it as available evidence would mean counting a clause nobody can read.
        var purposeFactual = sealedMembers.Count(cik =>
            byMember.TryGetValue(cik, out var records)
            && records.Any(record => Usable(record.Specificity)));

        // Strict executability: the same evidence with the open review items applied. REVIEW-7 is
        // unresolved, so no instrument is established as an acceptable equivalent of the named
        // memorandum of association, and the rule cannot execute for anyone.
        const int PurposeRuleExecutable = 0;

        var operationalReady = sealedMembers.Count(operationalKnowable.ContainsKey);

        var operationalAmbiguous = operational.Evidence
            .Where(record => record.Refusal == SectionExtractionRefusal.Ambiguous)
            .Select(record => record.Cik)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var operationalMissing = sealedMembers.Count - operationalReady;

        var operationalReview = operational.Evidence
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .Count(group => group.All(record => record.Refusal != SectionExtractionRefusal.None));

        var factual = sealedMembers.Count(cik =>
            operationalKnowable.ContainsKey(cik)
            && byMember.TryGetValue(cik, out var records)
            && records.Any(record => Usable(record.Specificity)));

        var proven = 0;
        var review = 0;

        foreach (var cik in sealedMembers)
        {
            if (!intervals.TryGetValue(cik, out var held) || held.Count == 0)
            {
                continue;
            }

            var state = ConstitutionalTemporalState.At(held, WindowEnd, NeedsReview);

            if (state.State == ConstitutionalStateAtCutoff.ConstitutionalStateKnown)
            {
                proven++;
            }
            else if (state.State == ConstitutionalStateAtCutoff.ConstitutionalStateReviewRequired
                || state.State == ConstitutionalStateAtCutoff.ConstitutionalStateAmbiguous)
            {
                review++;
            }
        }

        var purposeInstants = byMember.ToDictionary(
            entry => entry.Key,
            entry => entry.Value
                .Where(record => Usable(record.Specificity))
                .Select(record => record.PublishedAtUtc)
                .OrderBy(instant => instant)
                .ToList(),
            StringComparer.Ordinal);

        var cutoffs = new List<CutoffReadiness>();

        foreach (var cutoff in MonthlyCutoffs())
        {
            var universe = windows
                .Where(window => window.Covers(cutoff))
                .Select(window => window.SubjectKey)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var operationalHere = universe.Count(cik =>
                operationalKnowable.TryGetValue(cik, out var instants)
                && instants.Any(instant => instant <= cutoff));

            var stateKnown = 0;
            var stateAmbiguous = 0;

            foreach (var cik in universe)
            {
                if (!intervals.TryGetValue(cik, out var held) || held.Count == 0)
                {
                    continue;
                }

                var state = ConstitutionalTemporalState.At(held, cutoff, NeedsReview);

                if (state.State == ConstitutionalStateAtCutoff.ConstitutionalStateKnown)
                {
                    stateKnown++;
                }
                else if (state.State == ConstitutionalStateAtCutoff.ConstitutionalStateAmbiguous)
                {
                    stateAmbiguous++;
                }
            }

            var purposeHere = universe.Count(cik =>
                purposeInstants.TryGetValue(cik, out var instants)
                && instants.Any(instant => instant <= cutoff));

            var factualHere = universe.Count(cik =>
                operationalKnowable.TryGetValue(cik, out var operationalInstants)
                && operationalInstants.Any(instant => instant <= cutoff)
                && purposeInstants.TryGetValue(cik, out var purposeAt)
                && purposeAt.Any(instant => instant <= cutoff));

            cutoffs.Add(new CutoffReadiness(
                cutoff,
                universe.Count,
                operationalHere,
                stateKnown,
                purposeHere,
                factualHere,
                // Strict readiness applies the open review items, and REVIEW-7 is open.
                BusinessStrictReady: 0,
                BlockedByReviewOnly: factualHere,
                BlockedByMissingData: universe.Count - factualHere - stateAmbiguous,
                BlockedByAmbiguity: stateAmbiguous));
        }

        var lines = new List<string>
        {
            "sealed=" + sealedMembers.Count.ToString(CultureInfo.InvariantCulture),
            "operational=" + operationalReady.ToString(CultureInfo.InvariantCulture),
            "purposeFactual=" + purposeFactual.ToString(CultureInfo.InvariantCulture),
            "purposeExecutable=" + PurposeRuleExecutable.ToString(CultureInfo.InvariantCulture),
            "factual=" + factual.ToString(CultureInfo.InvariantCulture),
            "strict=0",
        };

        lines.AddRange(cutoffs.Select(entry => string.Join(
            "|",
            entry.CutoffUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            entry.UniverseAtCutoff.ToString(CultureInfo.InvariantCulture),
            entry.OperationalReady.ToString(CultureInfo.InvariantCulture),
            entry.ConstitutionalStateKnown.ToString(CultureInfo.InvariantCulture),
            entry.CorporatePurposeFactual.ToString(CultureInfo.InvariantCulture),
            entry.BusinessFactualReady.ToString(CultureInfo.InvariantCulture),
            entry.BusinessStrictReady.ToString(CultureInfo.InvariantCulture))));

        return new ReadinessCensus(
            sealedMembers.Count,
            operationalReady,
            operationalAmbiguous,
            operationalMissing,
            operationalReview,
            located,
            durable,
            withCharter,
            bylawsOnly,
            unknownKind,
            specific,
            genericOnly,
            purposeAbsent,
            purposeAmbiguous,
            proven,
            review,
            purposeFactual,
            PurposeRuleExecutable,
            factual,
            BusinessActivityEvidenceStrict: 0,
            cutoffs,
            Canonical("shar-data-1a-double-prime-readiness@1", lines));
    }

    /// <summary>Whether a specificity verdict is usable evidence of what an instrument states.</summary>
    /// <remarks>
    /// Absent, ambiguous and unsupported are all real answers about an instrument and none of them
    /// is a statement of objects. Only the three that say something count.
    /// </remarks>
    private static bool Usable(CorporatePurposeSpecificity specificity) => specificity
        is CorporatePurposeSpecificity.SpecificPurposeStatement
        or CorporatePurposeSpecificity.GenericLawfulPurpose
        or CorporatePurposeSpecificity.MixedSpecificAndGenericPurpose;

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
    /// Readiness is a conjunction, and the strict view can never exceed the factual one.
    /// </summary>
    /// <remarks>
    /// The guard against the most tempting error available in this stage: reporting that business
    /// evidence is ready because constitutional documents were finally read. Clause 3/4/1 asks
    /// whether the corporation stated an objective in its memorandum of association; whether a
    /// certificate of incorporation is that instrument is REVIEW-7, and an unresolved review item
    /// cannot be satisfied by acquiring more documents.
    /// </remarks>
    private static void AssertReadinessIsAConjunctionAndStrictNeverExceedsFactual(ReadinessCensus census)
    {
        Assert.True(census.BusinessActivityEvidenceFactual <= census.OperationalActivityEvidenceReady);
        Assert.True(census.BusinessActivityEvidenceFactual <= census.CorporatePurposeEvidenceFactuallyAvailable);
        Assert.True(census.BusinessActivityEvidenceStrict <= census.BusinessActivityEvidenceFactual);
        Assert.True(census.CorporatePurposeRuleExecutable <= census.CorporatePurposeEvidenceFactuallyAvailable);

        Assert.Equal(57, census.Cutoffs.Count);

        Assert.All(census.Cutoffs, cutoff =>
        {
            Assert.True(cutoff.BusinessFactualReady <= cutoff.OperationalReady);
            Assert.True(cutoff.BusinessFactualReady <= cutoff.CorporatePurposeFactual);
            Assert.True(cutoff.BusinessStrictReady <= cutoff.BusinessFactualReady);
            Assert.True(cutoff.OperationalReady <= cutoff.UniverseAtCutoff);
        });
    }

    private void ReportReadiness(ReadinessCensus census, int sealedMembers)
    {
        _output.WriteLine($"sealed-{sealedMembers} constitutional readiness:");
        _output.WriteLine($"  ConstitutionalDocumentLocated             {census.ConstitutionalDocumentLocated}");
        _output.WriteLine($"  ConstitutionalDocumentContentDurable      {census.ConstitutionalDocumentContentDurable}");
        _output.WriteLine($"  IncorporationConstitutionIdentified       {census.IncorporationConstitutionIdentified}");
        _output.WriteLine($"  BylawsOnly                                {census.BylawsOnly}");
        _output.WriteLine($"  UnknownDocumentKind                       {census.UnknownDocumentKind}");
        _output.WriteLine($"  SpecificPurposeEvidencePresent            {census.SpecificPurposeEvidencePresent}");
        _output.WriteLine($"  GenericPurposeOnly                        {census.GenericPurposeOnly}");
        _output.WriteLine($"  PurposeAbsent                             {census.PurposeAbsent}");
        _output.WriteLine($"  PurposeAmbiguous                          {census.PurposeAmbiguous}");
        _output.WriteLine($"  ConstitutionalStateHistoricallyProven     {census.ConstitutionalStateHistoricallyProven}");
        _output.WriteLine($"  ConstitutionalStateReviewRequired         {census.ConstitutionalStateReviewRequired}");

        _output.WriteLine($"sealed-{sealedMembers} operational readiness:");
        _output.WriteLine($"  OperationalActivityEvidenceReady          {census.OperationalActivityEvidenceReady}");
        _output.WriteLine($"  OperationalActivityAmbiguous              {census.OperationalActivityAmbiguous}");
        _output.WriteLine($"  OperationalActivityMissing                {census.OperationalActivityMissing}");
        _output.WriteLine($"  OperationalActivityReviewRequired         {census.OperationalActivityReviewRequired}");

        _output.WriteLine("combined business readiness (TWO VIEWS - NEITHER IS A SHARIAH VERDICT):");
        _output.WriteLine($"  CorporatePurposeEvidenceFactuallyAvailable {census.CorporatePurposeEvidenceFactuallyAvailable}");
        _output.WriteLine($"  CorporatePurposeRuleExecutable             {census.CorporatePurposeRuleExecutable}  (REVIEW-7 open)");
        _output.WriteLine($"  BusinessActivityEvidenceFactual            {census.BusinessActivityEvidenceFactual}");
        _output.WriteLine($"  BusinessActivityEvidenceStrict             {census.BusinessActivityEvidenceStrict}");
        _output.WriteLine($"  BusinessReadinessDigest                    {census.Digest}");

        _output.WriteLine("57-cutoff historical readiness:");
        _output.WriteLine(
            $"  universe pairs {census.Cutoffs.Sum(c => c.UniverseAtCutoff)}"
            + $" (min {census.Cutoffs.Min(c => c.UniverseAtCutoff)}, max {census.Cutoffs.Max(c => c.UniverseAtCutoff)})");
        _output.WriteLine($"  operational-ready pairs          {census.Cutoffs.Sum(c => c.OperationalReady)}");
        _output.WriteLine($"  constitutional-state-known pairs {census.Cutoffs.Sum(c => c.ConstitutionalStateKnown)}");
        _output.WriteLine($"  purpose-evidence pairs           {census.Cutoffs.Sum(c => c.CorporatePurposeFactual)}");
        _output.WriteLine($"  HISTORICAL FACTUAL READY PAIRS   {census.Cutoffs.Sum(c => c.BusinessFactualReady)}");
        _output.WriteLine($"  HISTORICAL STRICT READY PAIRS    {census.Cutoffs.Sum(c => c.BusinessStrictReady)}");
        _output.WriteLine($"  blocked by REVIEW-7 alone        {census.Cutoffs.Sum(c => c.BlockedByReviewOnly)}");
        _output.WriteLine($"  blocked by missing data          {census.Cutoffs.Sum(c => c.BlockedByMissingData)}");
        _output.WriteLine($"  blocked by ambiguity             {census.Cutoffs.Sum(c => c.BlockedByAmbiguity)}");

        foreach (var cutoff in census.Cutoffs)
        {
            _output.WriteLine(
                $"    {cutoff.CutoffUtc:yyyy-MM-dd} universe {cutoff.UniverseAtCutoff,3}"
                + $" operational {cutoff.OperationalReady,3}"
                + $" state {cutoff.ConstitutionalStateKnown,3}"
                + $" purpose {cutoff.CorporatePurposeFactual,3}"
                + $" factual {cutoff.BusinessFactualReady,3}"
                + $" strict {cutoff.BusinessStrictReady,3}");
        }
    }

    // ---- §20: the members that still produce nothing ---------------------------------------------------

    private sealed record MemberOutcome(string Cik, string Outcome, string Detail);

    private sealed record MemberCensusResult(
        IReadOnlyList<MemberOutcome> Unresolved,
        Dictionary<string, int> Outcomes);

    /// <summary>
    /// Every member with no admissible operational evidence, classified from its own documents.
    /// </summary>
    /// <remarks>
    /// §20 requires a final outcome for each, and no blind download: every one of these members
    /// already has documents in the sealed manifest, so the question is what the documents say,
    /// not what else could be fetched.
    /// </remarks>
    private static MemberCensusResult MemberCensus(
        OperationalResult operational, ConstitutionalResult constitutional, List<string> sealedMembers)
    {
        var byMember = operational.Evidence
            .GroupBy(record => record.Cik, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var constitutionalMembers = constitutional.Evidence
            .Select(record => record.Cik)
            .ToHashSet(StringComparer.Ordinal);

        var unresolved = new List<MemberOutcome>();
        var outcomes = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var cik in sealedMembers)
        {
            if (!byMember.TryGetValue(cik, out var records))
            {
                unresolved.Add(new MemberOutcome(cik, "NoApplicableAnnualFiling", "no document in the sealed manifest"));
                Bump(outcomes, "NoApplicableAnnualFiling");

                continue;
            }

            if (records.Any(record => record.Refusal == SectionExtractionRefusal.None))
            {
                Bump(outcomes, "Resolved");

                continue;
            }

            var forms = records.Select(record => record.Form).Distinct(StringComparer.Ordinal).ToList();

            var outcome = forms.All(form => form.EndsWith("/A", StringComparison.Ordinal))
                ? "LegitimateNoDisclosure"
                : records.All(record => record.Refusal == SectionExtractionRefusal.NoMachineReadableText)
                    ? "MalformedUnsupported"
                    : records.Any(record => record.Refusal == SectionExtractionRefusal.Ambiguous)
                        ? "AmbiguousNeedsReview"
                        : "OtherExplicitReason";

            var dominant = records
                .GroupBy(record => record.Refusal)
                .OrderByDescending(group => group.Count())
                .First()
                .Key;

            unresolved.Add(new MemberOutcome(
                cik,
                outcome,
                $"{records.Count} documents, forms {string.Join(",", forms)}, dominant refusal {dominant}"
                + (constitutionalMembers.Contains(cik) ? ", constitutional instrument held" : ", no constitutional instrument held")));

            Bump(outcomes, outcome);
        }

        return new MemberCensusResult(unresolved, outcomes);
    }

    private void ReportMemberCensus(MemberCensusResult census)
    {
        _output.WriteLine($"members with no admissible operational evidence: {census.Unresolved.Count}");

        foreach (var group in census.Outcomes.OrderByDescending(entry => entry.Value))
        {
            _output.WriteLine($"    {group.Key}: {group.Value}");
        }

        foreach (var member in census.Unresolved.OrderBy(member => member.Cik, StringComparer.Ordinal))
        {
            _output.WriteLine($"    {member.Cik} {member.Outcome} - {member.Detail}");
        }
    }

    // ---- §27: data or interpretation -----------------------------------------------------------------

    private sealed record BlockerVerdict(string Kind, string Because);

    /// <summary>
    /// Which blocker is the dominant one, decided from counts rather than from impression.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is the order the blockers bind in. A member with no constitutional instrument at
    /// all cannot be unblocked by a scholar's answer, so data coverage is tested first; a parser
    /// defect is next, because it is the platform's own; and interpretation is last, because it is
    /// what remains when the evidence is present and still cannot be used.
    /// </para>
    /// <para>
    /// <strong>Mixed is a real answer and not a hedge.</strong> It is returned only when two
    /// blockers each account for a comparable share of the members, which is a fact about the
    /// distribution rather than a reluctance to choose.
    /// </para>
    /// </remarks>
    private static BlockerVerdict PrimaryBlocker(
        ReadinessCensus readiness, ForeignResult foreign, MemberCensusResult census)
    {
        var sealedMembers = readiness.SealedUniverseMembers;

        var noEvidence = sealedMembers - readiness.CorporatePurposeEvidenceFactuallyAvailable;
        var interpretation = readiness.CorporatePurposeEvidenceFactuallyAvailable;
        var parser = census.Outcomes.GetValueOrDefault("AmbiguousNeedsReview")
            + census.Outcomes.GetValueOrDefault("OtherExplicitReason");

        var terms = new (string Kind, int Count)[]
        {
            ("DataCoverage", noEvidence),
            ("ParserCoverage", parser),
            ("ConstitutionalEquivalenceInterpretation", interpretation),
        };

        var ordered = terms.OrderByDescending(term => term.Count).ToList();

        var because = string.Join(
            "; ",
            $"members with no factual corporate-purpose evidence {noEvidence}/{sealedMembers}",
            $"members with evidence but blocked by REVIEW-7 {interpretation}/{sealedMembers}",
            $"members unresolved for parser reasons {parser}/{sealedMembers}",
            $"foreign refusals attributable to the parser {foreign.ParserAttributableRefusals}",
            $"generic-purpose-only members {readiness.GenericPurposeOnly}");

        // Two terms within a quarter of each other are two blockers, not one with a runner-up.
        if (ordered[0].Count > 0 && ordered[1].Count * 4 > ordered[0].Count * 3)
        {
            return new BlockerVerdict("Mixed", because);
        }

        return new BlockerVerdict(ordered[0].Count == 0 ? "OtherExplicitReason" : ordered[0].Kind, because);
    }

    // ---- §29: the staged manifest ---------------------------------------------------------------------

    private void WriteStagedManifest(
        List<OperationalEntry> operational,
        List<ConstitutionalEntry> constitutional,
        string operationalRaw,
        string constitutionalRaw,
        OperationalResult operationalResult,
        ConstitutionalResult constitutionalResult,
        ReadinessCensus readiness,
        ForeignResult foreign,
        MemberCensusResult census,
        BlockerVerdict blocker)
    {
        var path = Environment.GetEnvironmentVariable(StagedManifestVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var manifest = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["Schema"] = "staged-business-evidence-manifest@1",
            ["Stage"] = "SHAR-DATA-1A-DOUBLE-PRIME",
            ["Disclaimer"] =
                "STAGED EVIDENCE ONLY. Nothing here is a Shariah determination, an equivalence "
                + "assertion, or a production write. It records which documents were retained, what "
                + "their content says they are, what their objects clauses state, and what remains "
                + "unusable and why.",
            ["ParserId"] = BusinessDisclosureSectionExtractor.ParserId,
            ["ClassifierId"] = ConstitutionalDocumentClassifier.ClassifierId,
            ["PurposeExtractorId"] = CorporatePurposeExtractor.ExtractorId,
            ["OperationalRawDigest"] = operationalRaw,
            ["OperationalNormalizedEvidenceDigest"] = operationalResult.Digest,
            ["ConstitutionalRawManifestDigest"] = constitutionalRaw,
            ["ConstitutionalNormalizedEvidenceDigest"] = constitutionalResult.Digest,
            ["BusinessReadinessDigest"] = readiness.Digest,
            ["OperationalDocuments"] = operational.Count,
            ["ConstitutionalDocuments"] = constitutional.Count,
            ["SealedUniverseMembers"] = readiness.SealedUniverseMembers,
            ["OperationalActivityEvidenceReady"] = readiness.OperationalActivityEvidenceReady,
            ["OperationalActivityAmbiguous"] = readiness.OperationalActivityAmbiguous,
            ["OperationalActivityMissing"] = readiness.OperationalActivityMissing,
            ["OperationalActivityReviewRequired"] = readiness.OperationalActivityReviewRequired,
            ["ConstitutionalDocumentLocated"] = readiness.ConstitutionalDocumentLocated,
            ["ConstitutionalDocumentContentDurable"] = readiness.ConstitutionalDocumentContentDurable,
            ["IncorporationConstitutionIdentified"] = readiness.IncorporationConstitutionIdentified,
            ["BylawsOnly"] = readiness.BylawsOnly,
            ["UnknownDocumentKind"] = readiness.UnknownDocumentKind,
            ["SpecificPurposeEvidencePresent"] = readiness.SpecificPurposeEvidencePresent,
            ["GenericPurposeOnly"] = readiness.GenericPurposeOnly,
            ["PurposeAbsent"] = readiness.PurposeAbsent,
            ["PurposeAmbiguous"] = readiness.PurposeAmbiguous,
            ["ConstitutionalStateHistoricallyProven"] = readiness.ConstitutionalStateHistoricallyProven,
            ["ConstitutionalStateReviewRequired"] = readiness.ConstitutionalStateReviewRequired,
            ["CorporatePurposeEvidenceFactuallyAvailable"] = readiness.CorporatePurposeEvidenceFactuallyAvailable,
            ["CorporatePurposeRuleExecutable"] = readiness.CorporatePurposeRuleExecutable,
            ["BusinessActivityEvidenceFactual"] = readiness.BusinessActivityEvidenceFactual,
            ["BusinessActivityEvidenceStrict"] = readiness.BusinessActivityEvidenceStrict,
            ["HistoricalUniversePairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.UniverseAtCutoff),
            ["HistoricalOperationalReadyPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.OperationalReady),
            ["HistoricalConstitutionalStateKnownPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.ConstitutionalStateKnown),
            ["HistoricalPurposeEvidencePairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.CorporatePurposeFactual),
            ["HistoricalBusinessFactualReadyPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.BusinessFactualReady),
            ["HistoricalBusinessStrictReadyPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.BusinessStrictReady),
            ["HistoricalBlockedByReviewOnlyPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.BlockedByReviewOnly),
            ["HistoricalBlockedByMissingDataPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.BlockedByMissingData),
            ["HistoricalBlockedByAmbiguityPairs"] = readiness.Cutoffs.Sum(cutoff => cutoff.BlockedByAmbiguity),
            ["ForeignExtracted"] = foreign.ForeignExtracted,
            ["ForeignTotal"] = foreign.ForeignTotal,
            ["DomesticExtracted"] = foreign.DomesticExtracted,
            ["DomesticTotal"] = foreign.DomesticTotal,
            ["ForeignRefusalsAttributableToParser"] = foreign.ParserAttributableRefusals,
            ["ForeignRefusalsExplainedBySource"] = foreign.SourceAttributableRefusals,
            ["M7PrimaryRemainingBlocker"] = blocker.Kind,
            ["M7BlockerEvidence"] = blocker.Because,
            ["ConstitutionalEquivalenceResolved"] = false,
            ["Review7Open"] = true,
            ["ProductionIngestionExecuted"] = false,
            ["ProductionIngestionDeferralReason"] =
                "SHAR-DATA-1A-DOUBLE-PRIME §28 defers ingestion unconditionally. The next decision "
                + "may be SHAR-REVIEW-1, and REVIEW-7 or the generic-purpose question may change "
                + "which normalized semantic outputs deserve final persistence.",
        };

        foreach (var group in constitutionalResult.KindCounts)
        {
            manifest["DocumentKind_" + group.Key] = group.Value;
        }

        foreach (var group in constitutionalResult.SpecificityCounts)
        {
            manifest["PurposeSpecificity_" + group.Key] = group.Value;
        }

        foreach (var group in operationalResult.RefusalCounts)
        {
            manifest["OperationalRefusal_" + group.Key] = group.Value;
        }

        foreach (var group in foreign.ForeignCauses)
        {
            manifest["ForeignCause_" + group.Key] = group.Value;
        }

        foreach (var group in census.Outcomes)
        {
            manifest["MemberOutcome_" + group.Key] = group.Value;
        }

        foreach (var form in foreign.Forms)
        {
            manifest["FormExtraction_" + form.Form.Replace('/', '_')] =
                FormattableString.Invariant($"{form.Extracted}/{form.Total}");
        }

        manifest["UnresolvedMembers"] = census.Unresolved
            .OrderBy(member => member.Cik, StringComparer.Ordinal)
            .Select(member => $"{member.Cik}|{member.Outcome}|{member.Detail}")
            .ToList();

        File.WriteAllText(path, JsonSerializer.Serialize(manifest, ReceiptFormat));

        _output.WriteLine($"staged manifest: {path}");
    }

    private void WriteReceipt(
        string operationalRaw,
        string constitutionalRaw,
        OperationalResult operational,
        ConstitutionalResult constitutional,
        ReadinessCensus readiness,
        ForeignResult foreign,
        MemberCensusResult census,
        BlockerVerdict blocker,
        TimeSpan elapsed)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var receipt = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["OperationalRawDigest"] = operationalRaw,
            ["OperationalNormalizedEvidenceDigest"] = operational.Digest,
            ["ConstitutionalRawManifestDigest"] = constitutionalRaw,
            ["ConstitutionalNormalizedEvidenceDigest"] = constitutional.Digest,
            ["BusinessReadinessDigest"] = readiness.Digest,
            ["ForeignExtracted"] = foreign.ForeignExtracted,
            ["ForeignTotal"] = foreign.ForeignTotal,
            ["ParserAttributableForeignRefusals"] = foreign.ParserAttributableRefusals,
            ["M7PrimaryRemainingBlocker"] = blocker.Kind,
            ["UnresolvedMembers"] = census.Unresolved.Count,
            ["ElapsedMs"] = (long)elapsed.TotalMilliseconds,
        };

        File.WriteAllText(path, JsonSerializer.Serialize(receipt, ReceiptFormat));

        _output.WriteLine($"receipt: {path}");
    }

    // ---- digests ---------------------------------------------------------------------------------------

    /// <summary>
    /// The identity of the annual reports retained, independent of any parser.
    /// </summary>
    /// <remarks>
    /// §22 requires this to be unchanged when only parser semantics change, which is why it is
    /// computed over the manifest and never over anything an extractor produced.
    /// </remarks>
    private static string OperationalRawDigest(List<OperationalEntry> entries)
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

        return Canonical("shar-data-1a-raw-completeness@1", lines);
    }

    /// <summary>The identity of the constitutional instruments retained, independent of any reading.</summary>
    private static string ConstitutionalRawDigest(List<ConstitutionalEntry> entries)
    {
        var lines = entries
            .OrderBy(entry => entry.Cik, StringComparer.Ordinal)
            .ThenBy(entry => entry.Accession, StringComparer.Ordinal)
            .ThenBy(entry => entry.Document, StringComparer.Ordinal)
            .Select(entry => string.Join(
                "|",
                entry.Cik,
                entry.Accession,
                entry.Document,
                entry.Form,
                entry.PublishedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                entry.ExhibitType,
                entry.ContentDigest,
                entry.SourceIndexDigest))
            .ToList();

        return Canonical("shar-data-1a-double-prime-constitutional-raw@1", lines);
    }

    private static string Canonical(string schema, List<string> lines)
    {
        var text = string.Join(
            "\n", [schema, lines.Count.ToString(CultureInfo.InvariantCulture), .. lines]);

        return Digest(text);
    }

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static void Bump(Dictionary<string, int> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;
}
