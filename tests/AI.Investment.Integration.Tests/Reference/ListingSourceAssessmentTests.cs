using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Normalization;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Infrastructure.ReferenceData;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Reference;

/// <summary>
/// LISTING-SOURCE-AND-VENUE-FOUNDATION-1 §6-7, gated and run under scripts/run-isolated-suite.ps1. One test re-hashes the
/// held corpus and records when (AIINV_AVAILABILITY_BUILD=1); the other assesses all 55 securities under the shipping source
/// catalog from that sealed record, so its output is reproducible (AIINV_SOURCE_ASSESS=1). Both write to AIINV_LISTING_OUT
/// only. No network, no Paper, no Production.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class ListingSourceAssessmentTests(PostgresFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    private const string AvailabilitySchema = "evidence-availability@1";
    private const string ShpwCik = "0001784851";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly bool Build = Environment.GetEnvironmentVariable("AIINV_AVAILABILITY_BUILD") == "1";
    private static readonly bool Assess = Environment.GetEnvironmentVariable("AIINV_SOURCE_ASSESS") == "1";
    private static readonly bool TitleRefresh = Environment.GetEnvironmentVariable("AIINV_TITLE_REFRESH") == "1";
    private static readonly bool SecRefresh = Environment.GetEnvironmentVariable("AIINV_SEC_REFRESH") == "1";
    private static readonly bool Refresh = Environment.GetEnvironmentVariable("AIINV_IDENTITY_REFRESH") == "1";

    /// <summary>The five SHPW 8-Ks in the tracked archive: the only filings of the 55 that carry an archive receipt.</summary>
    private static readonly (string Accession, string Sha256, DateOnly FilingDate)[] ShpwFilings =
    [
        ("0001628280-24-013627", "ff9f56bc8604a785c817d8e4abfeb89d3ed4518ae7522091b1d9e3b238ffa2cc", new(2024, 3, 28)),
        ("0001628280-24-020860", "c8f0028da1d3ea0bc06fedd0ae829fa9eb34377d42702cbd32f5a93aaaaa9332", new(2024, 5, 7)),
        ("0001628280-24-025193", "afe07b7db5335b7cbc691c4a1c2294d84d5b0d75f4ac280d360a1a70d1a26142", new(2024, 5, 24)),
        ("0001628280-24-028284", "1051784da2810aee8f667ba5e27131c2628addbaef8e35aac4966d0bec0d7774", new(2024, 6, 14)),
        ("0001628280-24-030980", "ecec377cb0715c9a4654c895159256d7f3972526267b4910858be90a5067e80e", new(2024, 7, 3)),
    ];

    public Task InitializeAsync() => Assess ? fixture.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Assess ? fixture.ResetAsync() : Task.CompletedTask;

    internal static string Root => Environment.GetEnvironmentVariable("AIINV_EVIDENCE_ROOT") is { Length: > 0 } r ? r : @"C:\AIInvestmentEvidence";

    internal static string Iso(DateTime? value) => value?.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture) ?? "Unknown";

    internal static DateTime Utc(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static string AvailabilityDigest(IReadOnlyCollection<string> lines) =>
        HeldRegistrationCorpus.Hex(Encoding.UTF8.GetBytes(AvailabilitySchema + "\n" + lines.Count.ToString(CultureInfo.InvariantCulture) + "\n" + string.Join('\n', lines)));

    internal static async Task<(SecurityMasterSnapshot V1, Dictionary<Guid, string> Ciks, HeldRegistrationCorpus Corpus)> LoadAsync()
    {
        var repo = HeldRegistrationCorpus.Repo();
        var v1 = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("AIINV_LISTING_SNAPSHOT")!));
        Assert.Null(SecurityMasterImporter.Validate(v1));
        Assert.Equal(55, v1.Securities.Count);
        var ciks = v1.Companies.Where(c => c.Cik is not null).ToDictionary(c => c.CompanyId, c => HeldRegistrationCorpus.Cik10(c.Cik!));
        using var declaration = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "instrument-classification-1.json")));
        return (v1, ciks, await HeldRegistrationCorpus.LoadAsync(repo, Root, ciks.Values.ToHashSet(StringComparer.Ordinal), v1.AsOfUtc, declaration.RootElement.GetProperty("Inputs")));
    }

    internal static async Task WriteNewAsync(string name, object value)
    {
        var dir = Environment.GetEnvironmentVariable("AIINV_LISTING_OUT")!;
        Directory.CreateDirectory(dir);
        await using var stream = new FileStream(Path.Combine(dir, name), FileMode.CreateNew, FileAccess.Write);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n"));
    }

    /// <summary>The archive's own receipt beside an object, if it has one.</summary>
    private static async Task<AvailabilityRecord[]> ReceiptAsync(string objectPath, string sha)
    {
        var path = Path.ChangeExtension(objectPath, ".json");
        if (!File.Exists(path)) { return []; }
        using var j = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        return j.RootElement.GetProperty("SourceId").GetString() != "sec-edgar" ? [] :
            [new(AvailabilityRecordKind.ArchiveReceipt, sha, Utc(j.RootElement.GetProperty("RetrievedAtUtc").GetString()!), j.RootElement.GetProperty("ByteLength").GetInt64(), "archive receipt")];
    }

    [SkippableFact]
    public async Task Record_when_the_held_corpus_was_re_verified()
    {
        Skip.IfNot(Build, "Gated: AIINV_AVAILABILITY_BUILD=1 under scripts/run-isolated-suite.ps1.");
        var (_, _, corpus) = await LoadAsync();
        var lines = new List<string>();
        foreach (var sha in corpus.Docs.Keys.Order(StringComparer.Ordinal))
        {
            var bytes = await File.ReadAllBytesAsync(HeldRegistrationCorpus.ObjectPath(Root, sha));
            Assert.Equal(sha, HeldRegistrationCorpus.Hex(bytes));
            lines.Add(sha + "|" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "|" + Iso(DateTime.UtcNow));
        }

        await WriteNewAsync("evidence-availability-1.json", new
        {
            Schema = AvailabilitySchema,
            Stage = "LISTING-SOURCE-AND-VENUE-FOUNDATION-1",
            Meaning = "The instant each held document was re-hashed and matched its digest. Prospective only: it proves availability from that instant on, and is never the original ingestion time, which stays Unknown.",
            DigestRule = "SHA-256, lower-case hex, over UTF-8 of the schema, the record count and the records in order, joined with newlines, no trailing newline.",
            Digest = AvailabilityDigest(lines),
            RecordFormat = "sha256|byteLength|verifiedAvailableAtUtc",
            Records = lines,
        });
        output.WriteLine($"re-verified {lines.Count} documents");
    }

    /// <summary>
    /// OFFICIAL-EVIDENCE-AND-IDENTITY-REFRESH-1 §6-7, from held filings only. A filing after the persisted interval that names
    /// the same instrument (DOM-4F SameInstrument: CIK, symbol, class title) is a POINT fact for its own filing date. Nothing is
    /// joined between points, no persisted interval is changed and nothing reaches today by assumption. Also checks the venue
    /// candidates against the held ISO 10383 register.
    /// </summary>
    [SkippableFact]
    public async Task Refresh_identity_from_held_filings_as_point_facts_and_check_the_venue_register()
    {
        Skip.IfNot(Refresh, "Gated: AIINV_IDENTITY_REFRESH=1 under scripts/run-isolated-suite.ps1.");
        var register = await File.ReadAllBytesAsync(HeldRegistrationCorpus.ObjectPath(Root, VenueAliasCatalog.IsoRegisterSha256));
        Assert.Equal(VenueAliasCatalog.IsoRegisterSha256, HeldRegistrationCorpus.Hex(register));
        var registerLines = Encoding.UTF8.GetString(register).Split('\n');
        Assert.All(VenueAliasCatalog.Candidates, c => Assert.Single(registerLines, l => l.StartsWith(
            $"\"{c.Mic.Value}\",\"{c.OperatingMic.Value}\",\"{(c.Level == MicLevel.Segment ? "SGMT" : "OPRT")}\",\"{c.RegisterName}\",", StringComparison.Ordinal)));

        var repo = HeldRegistrationCorpus.Repo();
        var (v1, ciks, corpus) = await LoadAsync();
        using var sealedRecord = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "evidence-availability-1.json")));
        var available = sealedRecord.RootElement.GetProperty("Records").EnumerateArray().Select(x => x.GetString()!.Split('|')).ToDictionary(f => f[0], f => Utc(f[2]), StringComparer.Ordinal);
        var cutoff = available.Values.Max();
        using var declaration = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "instrument-classification-1.json")));
        var labels = declaration.RootElement.GetProperty("Records").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!), x => x.GetProperty("Label").GetString()!);

        var claims = new List<(HeldDocument Doc, InstrumentEvidenceClaim Claim)>();
        foreach (var doc in corpus.Docs.Values)
        {
            var bytes = await File.ReadAllBytesAsync(HeldRegistrationCorpus.ObjectPath(Root, doc.Sha256));
            claims.AddRange(SecCoverPageInstrumentReader.Read(bytes, ContentHash.Compute(bytes), doc.Cik, doc.FilingDate, doc.Accession, "primary", cutoff).Claims.Select(c => (doc, c)));
        }

        var records = new List<object>();
        int refreshed = 0, points = 0, pointsBound = 0;
        var refusals = new SortedDictionary<string, int>(StringComparer.Ordinal);
        DateOnly latest = default;
        foreach (var s in v1.Securities.OrderBy(x => x.SecurityId))
        {
            var mine = claims.Where(c => c.Doc.Cik == ciks.GetValueOrDefault(s.CompanyId)).ToList();
            var tickers = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar").ToList();
            if (!mine.Any(c => tickers.Any(t => t.Value == c.Claim.TradingSymbol && t.ValidFrom <= c.Doc.FilingDate && c.Doc.FilingDate <= t.ValidTo))) { continue; }

            // Only the security's latest ticker can be refreshed: an earlier one was superseded by a sealed rename.
            var current = tickers.OrderBy(t => t.ValidFrom).Last();
            var anchors = mine.Where(c => c.Claim.TradingSymbol == current.Value && current.ValidFrom <= c.Doc.FilingDate && c.Doc.FilingDate <= current.ValidTo).ToList();
            var facts = mine.Where(c => c.Claim.TradingSymbol == current.Value && c.Doc.FilingDate > current.ValidTo)
                .OrderBy(c => c.Doc.FilingDate).ThenBy(c => c.Doc.Accession, StringComparer.Ordinal).ThenBy(c => c.Claim.SecurityTitle, StringComparer.Ordinal)
                .Select(c => (c.Doc, c.Claim, Disposition:
                    anchors.Count == 0 ? "NoAnchorForCurrentTicker"
                    : anchors.Any(a => !InstrumentEvidenceClaim.SameInstrument(a.Claim, anchors[0].Claim)) ? "AnchorClassAmbiguous"
                    : mine.Any(o => o.Doc.Sha256 == c.Doc.Sha256 && o.Claim.TradingSymbol == current.Value && !InstrumentEvidenceClaim.SameInstrument(o.Claim, c.Claim)) ? "FilingClassAmbiguous"
                    : !InstrumentEvidenceClaim.SameInstrument(anchors[0].Claim, c.Claim) ? "ClassTitleDiffers"
                    : c.Doc.AcceptedAtUtc is null ? "AcceptanceInstantUnresolved"
                    : "PointFactAccepted")).ToList();
            var accepted = facts.Where(f => f.Disposition == "PointFactAccepted").ToList();
            foreach (var f in facts.Where(f => f.Disposition != "PointFactAccepted")) { refusals[f.Disposition] = refusals.GetValueOrDefault(f.Disposition) + 1; }

            // The listing foundation, with each accepted point as its own one-day identity interval.
            var statements = accepted.Select(f => new ListingSourceStatement(new ListingEvidence(new SecurityId(s.SecurityId), null, f.Claim.Exchange, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown,
                f.Doc.Accession, f.Doc.Sha256, true, SourceId.Create("sec-edgar"), SourceAuthority.Primary, f.Doc.AcceptedAtUtc, null, null, ListingStatusProjector.EvidenceContractV2,
                ListingIdentityBasis.PersistedIdentifierInterval, f.Doc.FilingDate, f.Doc.FilingDate, "Section 12(b) registration row", available[f.Doc.Sha256]), ListingStatementNature.PointInTimeObservation)).ToList();
            var evaluation = ListingSourceEvaluator.Evaluate(new SecurityId(s.SecurityId), DateOnly.FromDateTime(cutoff), cutoff, statements, ListingSourceCatalog.Candidates, VenueAliasCatalog.Sealed, []);
            Assert.Equal(ListingProjectionOutcome.NotEvaluable, evaluation.Projection.Outcome);
            Assert.All(evaluation.Statements, a => Assert.Contains(a.Disposition, new[] { ListingStatusProjector.ObservationOnly, ListingStatusProjector.IdentityIntervalMismatch }));

            refreshed += accepted.Count > 0 ? 1 : 0;
            points += accepted.Count;
            pointsBound += evaluation.Statements.Count(a => a.Disposition == ListingStatusProjector.ObservationOnly);
            latest = accepted.Select(f => f.Doc.FilingDate).Append(latest).Max();
            records.Add(new
            {
                SecurityId = s.SecurityId.ToString("D"),
                Label = labels[s.SecurityId],
                Ticker = current.Value,
                PersistedInterval = $"{current.ValidFrom:yyyy-MM-dd}..{current.ValidTo:yyyy-MM-dd}",
                AnchorClassTitle = anchors.Count == 0 ? null : anchors[0].Claim.SecurityTitle,
                LatestVerifiedFact = accepted.Count == 0 ? null : accepted[^1].Doc.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                LatestVerifiedAvailableAtUtc = accepted.Count == 0 ? null : Iso(available[accepted[^1].Doc.Sha256]),
                RemainingGap = "No fact for today; nothing is stated between the dates listed",
                LaterFilings = facts.Select(f => string.Join('|', f.Doc.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), f.Doc.Accession, f.Doc.Sha256, f.Claim.Exchange ?? "-", f.Claim.SecurityTitle, Iso(f.Doc.AcceptedAtUtc), f.Disposition)),
            });
        }

        Assert.Equal(40, records.Count);
        var totals = new { IdentityBound = records.Count, SecuritiesWithLaterFact = refreshed, PointFacts = points, PointFactsBoundByTheListingFoundation = pointsBound, LatestFact = latest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Refusals = refusals };
        await WriteNewAsync("identity-refresh-1.json", new
        {
            Schema = "identity-refresh@1",
            Stage = "OFFICIAL-EVIDENCE-AND-IDENTITY-REFRESH-1",
            Meaning = "Held filings after the persisted interval that name the same instrument. Each proves its own filing date only. No interval is extended or joined, and no Security Master record is changed.",
            Rule = "InstrumentEvidenceClaim.SameInstrument (DOM-4F): CIK, trading symbol and canonical class title. One anchor is a point observation.",
            SnapshotDigest = v1.ContentDigest,
            AvailabilityDigest = sealedRecord.RootElement.GetProperty("Digest").GetString(),
            LaterFilingFormat = "filingDate|accession|sha256|exchangeAsPrinted|classTitle|acceptedAtUtc|disposition",
            Totals = totals,
            Records = records,
        });
        output.WriteLine(JsonSerializer.Serialize(totals, JsonOptions));
    }

    /// <summary>Wording that makes a filing worth reading for issuer status. A mention decides nothing; silence means nothing.</summary>
    private static readonly (string Topic, string[] Phrases)[] IssuerStatusMentions =
    [
        ("Reit", ["elected to qualify as a REIT", "elected to be taxed as a REIT", "taxed as a real estate investment trust", "qualify as a real estate investment trust"]),
        ("InvestmentCompanyOrFund", ["registered as an investment company", "deemed to be an investment company", "deemed an investment company", "closed-end management investment company"]),
        ("BusinessDevelopmentCompany", ["elected to be regulated as a business development company", "regulated as a business development company"]),
        ("Depositary", ["American Depositary Shares", "American Depositary Receipts"]),
        ("OtherStructure", ["blank check company", "special purpose acquisition company", "publicly traded partnership", "bank holding company", "savings and loan holding company"]),
    ];

    /// <summary>
    /// SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §5, §8, §9, from held filings only. Re-assesses exactly the filings
    /// identity-refresh-1 refused for a different class title, keeps its accepted facts as they are, and states coverage for all
    /// 55. Every fact is for its own filing date; no interval is changed, joined or extended.
    /// </summary>
    [SkippableFact]
    public async Task Reassess_filings_refused_for_title_wording_and_state_coverage_for_all_55()
    {
        Skip.IfNot(TitleRefresh, "Gated: AIINV_TITLE_REFRESH=1 under scripts/run-isolated-suite.ps1.");
        var reference = Path.Combine(HeldRegistrationCorpus.Repo(), "declarations", "reference");
        var (v1, ciks, corpus) = await LoadAsync();
        using var sealedRecord = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(reference, "evidence-availability-1.json")));
        var available = sealedRecord.RootElement.GetProperty("Records").EnumerateArray().Select(x => x.GetString()!.Split('|')).ToDictionary(f => f[0], f => Utc(f[2]), StringComparer.Ordinal);
        var cutoff = available.Values.Max();
        var today = DateOnly.FromDateTime(cutoff);
        using var declaration = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(reference, "instrument-classification-1.json")));
        var labels = declaration.RootElement.GetProperty("Records").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!), x => x.GetProperty("Label").GetString()!);
        using var splits = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(reference, "..", "split-candidate-corpus-2021-2026.json")));
        var actions = splits.RootElement.GetProperty("Candidates").EnumerateArray()
            .ToLookup(x => x.GetProperty("VendorSymbol").GetString()!, x => DateOnly.ParseExact(x.GetProperty("EventDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparer.Ordinal);
        using var landing = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(reference, "..", "corporate-action-landing-dom4d.json")));
        var landedByTicker = landing.RootElement.GetProperty("Entries").EnumerateArray()
            .Where(x => x.GetProperty("IdentityResolutionPath").GetString() == "sec-edgar Ticker (issuer-stated interval)" && x.GetProperty("LandingOutcome").GetString() == "Accepted")
            .Select(x => (x.GetProperty("VendorSymbol").GetString()!, DateOnly.ParseExact(x.GetProperty("EffectiveDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture))).ToHashSet();
        using var earlier = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(reference, "identity-refresh-1.json")));
        var earlierRecords = earlier.RootElement.GetProperty("Records").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!));

        var claims = new List<(HeldDocument Doc, InstrumentEvidenceClaim Claim)>();
        var mentions = new List<(string Cik, string Topic, string Phrase, HeldDocument Doc, string Excerpt)>();
        foreach (var doc in corpus.Docs.Values.OrderBy(d => d.Sha256, StringComparer.Ordinal))
        {
            var bytes = await File.ReadAllBytesAsync(HeldRegistrationCorpus.ObjectPath(Root, doc.Sha256));
            Assert.Equal(doc.Sha256, HeldRegistrationCorpus.Hex(bytes));
            claims.AddRange(SecCoverPageInstrumentReader.Read(bytes, ContentHash.Compute(bytes), doc.Cik, doc.FilingDate, doc.Accession, "primary", cutoff).Claims.Select(c => (doc, c)));
            var text = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(Encoding.UTF8.GetString(bytes), "<[^>]+>", " ")), @"\s+", " ");
            foreach (var (topic, phrases) in IssuerStatusMentions)
            {
                foreach (var phrase in phrases)
                {
                    var at = text.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
                    if (at >= 0) { mentions.Add((doc.Cik, topic, phrase, doc, text[Math.Max(0, at - 90)..Math.Min(text.Length, at + phrase.Length + 60)])); }
                }
            }
        }

        static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var reconciled = new List<object>();
        var coverage = new List<object>();
        var results = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int preserved = 0, added = 0, addedBound = 0, withLaterFact = 0, newlyCovered = 0, currentToday = 0;
        foreach (var s in v1.Securities.OrderBy(x => x.SecurityId))
        {
            var mine = claims.Where(c => c.Doc.Cik == ciks.GetValueOrDefault(s.CompanyId)).ToList();
            var tickers = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar").OrderBy(t => t.ValidFrom).ToList();
            var isBound = earlierRecords.TryGetValue(s.SecurityId, out var before);
            var lines = isBound ? before.GetProperty("LaterFilings").EnumerateArray().Select(x => x.GetString()!.Split('|')).ToList() : [];
            var dates = lines.Where(f => f[^1] == "PointFactAccepted").Select(f => DateOnly.ParseExact(f[0], "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
            preserved += dates.Count;
            var hadFact = dates.Count > 0;

            // The split record of the security: its vendor symbols, or the symbol the DOM-4D landing resolved through an issuer-stated ticker interval.
            var vendor = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.VendorSymbol).Select(i => i.Value)
                .Concat(tickers.Where(t => actions[t.Value + ".US"].Any(d => landedByTicker.Contains((t.Value + ".US", d)) && t.ValidFrom <= d && d <= t.ValidTo)).Select(t => t.Value + ".US")).Distinct(StringComparer.Ordinal).ToList();
            var held = vendor.SelectMany(v => actions[v]).Distinct().ToList();

            foreach (var f in lines.Where(f => f[^1] == "ClassTitleDiffers"))
            {
                var current = tickers[^1];
                var (doc, claim) = Assert.Single(mine, c => c.Doc.Sha256 == f[2] && c.Claim.TradingSymbol == current.Value);
                var anchors = mine.Where(c => c.Claim.TradingSymbol == current.Value && current.ValidFrom <= c.Doc.FilingDate && c.Doc.FilingDate <= current.ValidTo)
                    .OrderByDescending(c => c.Doc.FilingDate).ThenBy(c => c.Doc.Accession, StringComparer.Ordinal).ToList();
                Assert.All(anchors, a => Assert.True(InstrumentEvidenceClaim.SameInstrument(a.Claim, anchors[0].Claim)));

                // Every anchor is the same instrument under the persisted interval, so any class member tagged inside it is approved.
                var tried = anchors.Select(a => (Anchor: a, Result: InstrumentTitleIdentityRule.Assess(a.Claim, claim, current.ValidTo!.Value, held.Count == 0 ? null : held))).ToList();
                var (anchor, result) = tried.Any(t => t.Result.Accepted) ? tried.First(t => t.Result.Accepted) : tried[0];
                var accepted = result.Accepted && doc.AcceptedAtUtc is not null;
                var disposition = accepted ? "PointFactAccepted" : result.Accepted ? "AcceptanceInstantUnresolved" : result.Reason;
                results[disposition] = results.GetValueOrDefault(disposition) + 1;

                var listing = "-";
                if (accepted)
                {
                    var statement = new ListingSourceStatement(new ListingEvidence(new SecurityId(s.SecurityId), null, claim.Exchange, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown,
                        doc.Accession, doc.Sha256, true, SourceId.Create("sec-edgar"), SourceAuthority.Primary, doc.AcceptedAtUtc, null, null, ListingStatusProjector.EvidenceContractV2,
                        ListingIdentityBasis.PersistedIdentifierInterval, doc.FilingDate, doc.FilingDate, "Section 12(b) registration row", available[doc.Sha256]), ListingStatementNature.PointInTimeObservation);
                    ListingSourceEvaluation At(DateTime at) => ListingSourceEvaluator.Evaluate(new SecurityId(s.SecurityId), DateOnly.FromDateTime(at), at, [statement], ListingSourceCatalog.Candidates, VenueAliasCatalog.Sealed, []);
                    Assert.Equal(ListingStatusProjector.NotYetAvailable, Assert.Single(At(v1.AsOfUtc).Statements).Disposition);
                    Assert.Equal(ListingProjectionOutcome.NotEvaluable, At(cutoff).Projection.Outcome);
                    listing = Assert.Single(At(cutoff).Statements).Disposition;
                    addedBound += listing == ListingStatusProjector.ObservationOnly ? 1 : 0;
                    added++;
                    dates.Add(doc.FilingDate);
                }

                reconciled.Add(new
                {
                    Label = labels[s.SecurityId],
                    SecurityId = s.SecurityId.ToString("D"),
                    Ticker = current.Value,
                    PreviousRefusal = f[^1],
                    AnchorAccession = anchor.Doc.Accession,
                    AnchorSha256 = anchor.Doc.Sha256,
                    AnchorRawTitle = result.Titles.LeftRaw,
                    AnchorClassMember = anchor.Claim.ClassMember ?? "-",
                    FilingAccession = doc.Accession,
                    EvidenceSha256 = doc.Sha256,
                    FilingRawTitle = result.Titles.RightRaw,
                    FilingClassMember = claim.ClassMember ?? "-",
                    TitleResult = result.Titles.Reason,
                    Normalizations = string.Join(',', result.Titles.Normalizations),
                    CorporateActionsAfterInterval = string.Join(',', held.Where(d => d > current.ValidTo && d <= doc.FilingDate).Order().Select(Day)),
                    VenueAsPrinted = claim.Exchange ?? "-",
                    PublishedAtUtc = Iso(doc.AcceptedAtUtc),
                    KnownHereSinceUtc = Iso(available[doc.Sha256]),
                    Result = disposition,
                    IdentityFactDate = accepted ? Day(doc.FilingDate) : "None",
                    ListingFoundation = listing,
                });
            }

            withLaterFact += dates.Count > 0 ? 1 : 0;
            newlyCovered += dates.Count > 0 && !hadFact ? 1 : 0;
            var coversToday = isBound && tickers.Any(t => t.ValidFrom <= today && (t.ValidTo is null || today <= t.ValidTo));
            currentToday += coversToday || dates.Contains(today) ? 1 : 0;
            coverage.Add(new
            {
                Label = labels[s.SecurityId],
                SecurityId = s.SecurityId.ToString("D"),
                IdentityBound = isBound,
                PersistedInterval = isBound ? before.GetProperty("PersistedInterval").GetString() : "None approved",
                LaterFactDates = string.Join(',', dates.Order().Select(Day)),
                LatestIdentityDate = isBound ? Day(dates.Append(tickers.Max(t => t.ValidTo!.Value)).Max()) : "None",
                IdentityValidAtCutoff = coversToday || dates.Contains(today),
                FilingsPrintingAVenue = mine.Where(c => c.Claim.Exchange is not null).Select(c => c.Doc.Sha256).Distinct().Count(),
                ListingStatus = "Unknown",
                IssuerStatus = "Unknown",
                IssuerStatusMentions = mentions.Where(m => m.Cik == ciks.GetValueOrDefault(s.CompanyId)).GroupBy(m => (m.Topic, m.Phrase)).OrderBy(g => g.Key.Topic, StringComparer.Ordinal).ThenBy(g => g.Key.Phrase, StringComparer.Ordinal)
                    .Select(g => (g.Key, Count: g.Count(), Last: g.OrderBy(m => m.Doc.FilingDate).ThenBy(m => m.Doc.Sha256, StringComparer.Ordinal).Last()))
                    .Select(g => new { g.Key.Topic, g.Key.Phrase, Filings = g.Count, LatestAccession = g.Last.Doc.Accession, LatestSha256 = g.Last.Doc.Sha256, PublishedAtUtc = Iso(g.Last.Doc.AcceptedAtUtc), g.Last.Excerpt }),
            });
        }

        Assert.Equal((55, 29, 51), (coverage.Count, reconciled.Count, preserved));
        var totals = new
        {
            Securities = coverage.Count, IdentityBound = earlierRecords.Count, FilingsReassessed = reconciled.Count, Results = results, PreservedPointFacts = preserved, AddedPointFacts = added,
            AddedFactsBoundByTheListingFoundation = addedBound, SecuritiesWithLaterFact = withLaterFact, SecuritiesNewlyCovered = newlyCovered, IdentityValidAtCutoff = currentToday,
            AuthoritativeListingStatus = 0, VerifiedVenueMappings = VenueAliasCatalog.Sealed.Count,
            IssuerStatusMentionsBySecurity = IssuerStatusMentions.ToDictionary(t => t.Topic, t => v1.Securities.Count(s => mentions.Any(m => m.Topic == t.Topic && m.Cik == ciks.GetValueOrDefault(s.CompanyId)))),
        };
        await WriteNewAsync("identity-refresh-2.json", new
        {
            Schema = "identity-refresh@2",
            Stage = "SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1",
            Meaning = "The filings identity-refresh-1 refused for a different class title, re-assessed under the owner-approved formatting rule. Each accepted fact proves its own filing date only. No interval is extended or joined, and no Security Master record is changed.",
            Rules = InstrumentTitleIdentityRule.RuleId + " over " + IdentityTitleEquivalence.RuleId + " and " + IcfTitleGrammar.RuleSetId,
            CorporateActionRecord = "declarations/split-candidate-corpus-2021-2026.json: splits only. Mergers, exchanges and spin-offs are not in it.",
            IssuerStatusMentionsMeaning = "Exact wording found in a held filing. A mention is a candidate to read, not a status; absence means nothing.",
            SnapshotDigest = v1.ContentDigest,
            CutoffUtc = Iso(cutoff),
            Totals = totals,
            Reconciliation = reconciled,
            Coverage = coverage,
        });
        output.WriteLine(JsonSerializer.Serialize(totals, JsonOptions));
    }

    /// <summary>An 8-K that can report a change to the share itself: an acquisition, changed holder rights, changed control, a charter amendment (some reverse splits state only that), a successor.</summary>
    internal static bool MayChangeInstrument(string form, string items) =>
        form.StartsWith("8-K12", StringComparison.Ordinal)
        || (form.StartsWith("8-K", StringComparison.Ordinal) && items.Split(',').Any(i => i is "2.01" or "3.03" or "5.01" or "5.03"));

    /// <summary>
    /// SEC-TARGETED-ACQUISITION-1 §6-10, over the documents in sec-acquisition-1.json. A new filing is a fact for its own date
    /// only if the owner-approved title rule accepts it and the issuer filed no 8-K since the persisted interval that may have
    /// changed the share. Nobody has an approved rule for reading those, so they refuse. States all 55. No network.
    /// </summary>
    [SkippableFact]
    public async Task Assess_the_acquired_sec_filings_and_state_all_55()
    {
        Skip.IfNot(SecRefresh, "Gated: AIINV_SEC_REFRESH=1 under scripts/run-isolated-suite.ps1.");
        var reference = Path.Combine(HeldRegistrationCorpus.Repo(), "declarations", "reference");
        var (v1, ciks, corpus) = await LoadAsync();
        async Task<JsonElement> Json(params string[] path) { using var d = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine([reference, .. path]))); return d.RootElement.Clone(); }
        static DateOnly Date(string d) => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var acquisition = await Json("sec-acquisition-1.json");
        var documents = acquisition.GetProperty("Documents").EnumerateArray().Select(x => x.GetString()!.Split('|')).ToList();
        var listingEvents = acquisition.GetProperty("ListingEvents").EnumerateArray().Select(x => x.GetString()!.Split('|')).ToList();
        var issuerCandidates = acquisition.GetProperty("IssuerStatusCandidates").EnumerateArray().Select(x => x.GetString()!.Split('|')).ToLookup(f => f[0], StringComparer.Ordinal);
        var before = (await Json("identity-refresh-2.json")).GetProperty("Coverage").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!));
        var structures = (await Json("instrument-classification-1.json")).GetProperty("Records").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!));
        var actions = (await Json("..", "split-candidate-corpus-2021-2026.json")).GetProperty("Candidates").EnumerateArray()
            .ToLookup(x => x.GetProperty("VendorSymbol").GetString()!, x => Date(x.GetProperty("EventDate").GetString()!), StringComparer.Ordinal);
        var landed = (await Json("..", "corporate-action-landing-dom4d.json")).GetProperty("Entries").EnumerateArray()
            .Where(x => x.GetProperty("IdentityResolutionPath").GetString() == "sec-edgar Ticker (issuer-stated interval)" && x.GetProperty("LandingOutcome").GetString() == "Accepted")
            .Select(x => (x.GetProperty("VendorSymbol").GetString()!, Date(x.GetProperty("EffectiveDate").GetString()!))).ToHashSet();

        // Every acquired object re-hashes, is not quarantined and carries its own receipt.
        var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var d in documents)
        {
            var path = HeldRegistrationCorpus.ObjectPath(Root, d[0]);
            bytes[d[0]] = await File.ReadAllBytesAsync(path);
            Assert.Equal(d[0], HeldRegistrationCorpus.Hex(bytes[d[0]]));
            Assert.False(EvidenceQuarantine.Contains(d[0]));
            var receipt = Assert.Single(await ReceiptAsync(path, d[0]));
            Assert.Equal((Utc(d[2]), long.Parse(d[1], CultureInfo.InvariantCulture)), (receipt.AtUtc, receipt.ByteLength));
        }

        Assert.Equal(documents.Count, bytes.Count);
        var cutoff = documents.Max(d => Utc(d[2]));
        var today = DateOnly.FromDateTime(cutoff);

        var anchorsByCik = new List<(HeldDocument Doc, InstrumentEvidenceClaim Claim)>();
        foreach (var doc in corpus.Docs.Values.OrderBy(d => d.Sha256, StringComparer.Ordinal))
        {
            var b = await File.ReadAllBytesAsync(HeldRegistrationCorpus.ObjectPath(Root, doc.Sha256));
            anchorsByCik.AddRange(SecCoverPageInstrumentReader.Read(b, ContentHash.Compute(b), doc.Cik, doc.FilingDate, doc.Accession, "primary", cutoff).Claims.Select(c => (doc, c)));
        }

        var results = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var rows = new List<object>();
        int bound = 0, withNewFact = 0, newFacts = 0, withLaterFact = 0, newlyCovered = 0, validToday = 0, pendingRemovals = 0;
        foreach (var s in v1.Securities.OrderBy(x => x.SecurityId))
        {
            var was = before[s.SecurityId];
            var label = was.GetProperty("Label").GetString()!;
            var isBound = was.GetProperty("IdentityBound").GetBoolean();
            var earlier = was.GetProperty("LaterFactDates").GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Date).ToList();
            var cik = ciks.GetValueOrDefault(s.CompanyId);
            var mine = documents.Where(d => d[4] == cik && d[6] != "index").OrderBy(d => d[7], StringComparer.Ordinal).ThenBy(d => d[5], StringComparer.Ordinal).ToList();
            var filings = new List<object>();
            var dates = new List<DateOnly>();
            var statements = new List<ListingSourceStatement>();
            var changes = new List<string>();
            bound += isBound ? 1 : 0;

            if (isBound)
            {
                var tickers = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar").OrderBy(t => t.ValidFrom).ToList();
                var current = tickers[^1];
                var through = current.ValidTo!.Value;
                var anchors = anchorsByCik.Where(c => c.Doc.Cik == cik && c.Claim.TradingSymbol == current.Value && current.ValidFrom <= c.Doc.FilingDate && c.Doc.FilingDate <= through)
                    .OrderByDescending(c => c.Doc.FilingDate).ThenBy(c => c.Doc.Accession, StringComparer.Ordinal).Select(c => c.Claim).ToList();
                var splits = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.VendorSymbol).Select(i => i.Value)
                    .Concat(tickers.Where(t => actions[t.Value + ".US"].Any(d => landed.Contains((t.Value + ".US", d)) && t.ValidFrom <= d && d <= t.ValidTo)).Select(t => t.Value + ".US"))
                    .Distinct(StringComparer.Ordinal).SelectMany(v => actions[v]).Distinct().ToList();

                // The issuer's own filing index. It must reach back to the interval, or it cannot show that nothing was filed.
                using var index = JsonDocument.Parse(bytes[Assert.Single(documents, d => d[4] == cik && d[6] == "index")[0]]);
                var recent = index.RootElement.GetProperty("filings").GetProperty("recent");
                string[] Column(string name) => recent.GetProperty(name).EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                var (forms, items, filed, reported) = (Column("form"), Column("items"), Column("filingDate"), Column("reportDate"));
                var reaches = Date(filed[^1]) <= through;
                var events = Enumerable.Range(0, forms.Length).Where(i => MayChangeInstrument(forms[i], items[i]) && Date(filed[i]) > through)
                    .Select(i => (From: new[] { filed[i], reported[i] }.Where(x => x.Length > 0).Select(Date).Min(), Text: filed[i] + " " + forms[i] + " " + items[i])).ToList();
                changes.AddRange(events.OrderBy(e => e.From).Select(e => e.Text));

                foreach (var d in mine.Where(d => d[6].TrimEnd('/', 'A') is "8-K" or "10-Q" or "10-K"))
                {
                    var on = Date(d[7]);
                    var reading = SecCoverPageInstrumentReader.Read(bytes[d[0]], ContentHash.Compute(bytes[d[0]]), cik!, on, d[5], "primary", cutoff);
                    var claims = reading.Claims.Where(c => c.TradingSymbol == current.Value).ToList();
                    var tried = claims.Count == 0 ? [] : anchors.Select(a => InstrumentTitleIdentityRule.Assess(a, claims[0], through, splits.Count == 0 ? null : splits)).ToList();
                    var best = tried.FirstOrDefault(t => t.Accepted) ?? tried.FirstOrDefault();
                    var blocking = events.Where(e => e.From <= on).Select(e => e.Text).ToList();
                    var disposition =
                        reading.Conflicted ? "FilingConflicted"
                        : claims.Count == 0 ? "TickerNotStated"
                        : claims.Any(c => !InstrumentEvidenceClaim.SameInstrument(c, claims[0])) ? "FilingClassAmbiguous"
                        : anchors.Count == 0 ? "NoAnchorForCurrentTicker"
                        : anchors.Any(a => !InstrumentEvidenceClaim.SameInstrument(a, anchors[0])) ? "AnchorClassAmbiguous"
                        : !best!.Accepted ? best.Reason
                        : !reaches ? "FilingIndexDoesNotReachInterval"
                        : blocking.Count > 0 ? "PossibleInstrumentChangeUnreviewed"
                        : "PointFactAccepted";
                    results[disposition] = results.GetValueOrDefault(disposition) + 1;
                    if (disposition == "PointFactAccepted")
                    {
                        dates.Add(on);
                        statements.Add(Statement(d, claims[0].Exchange, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown, ListingStatementNature.PointInTimeObservation, on, on));
                    }

                    filings.Add(new
                    {
                        FilingDate = d[7], Form = d[6], Accession = d[5], EvidenceSha256 = d[0], AcceptedAtUtc = Iso(Utc(d[8])), RetrievedAtUtc = d[2], VenueAsPrinted = claims.Count == 0 ? "-" : claims[0].Exchange ?? "-",
                        ClassTitle = claims.Count == 0 ? "-" : claims[0].SecurityTitle, ClassMember = claims.Count == 0 ? "-" : claims[0].ClassMember ?? "-", Disposition = disposition,
                    });
                }

                // A Form 25 for this class enters as pending. The sealed catalog has no verified capability, so it cannot decide.
                foreach (var e in listingEvents.Where(e => e[0] == label && e[3] == "PendingRemoval"))
                {
                    pendingRemovals++;
                    statements.Add(Statement(documents.Single(d => d[0] == e[6]), null, ListingEvidenceKind.VenueStatusStatement, ListingStatus.Removed, ListingStatementNature.PendingEvent, current.ValidFrom, current.ValidTo));
                }
            }

            ListingSourceStatement Statement(string[] d, string? venue, ListingEvidenceKind kind, ListingStatus status, ListingStatementNature nature, DateOnly from, DateOnly? to) =>
                new(new ListingEvidence(new SecurityId(s.SecurityId), null, venue, kind, status, d[5], d[0], true, SourceId.Create("sec-edgar"), SourceAuthority.Primary, Utc(d[8]), Utc(d[2]), null,
                    ListingStatusProjector.EvidenceContractV2, ListingIdentityBasis.PersistedIdentifierInterval, from, to, "SEC filing", Utc(d[2])), nature);
            ListingSourceEvaluation At(DateTime at) => ListingSourceEvaluator.Evaluate(new SecurityId(s.SecurityId), DateOnly.FromDateTime(at), at, statements, ListingSourceCatalog.Candidates, VenueAliasCatalog.Sealed, []);

            // Nothing acquired today is visible to an earlier cut-off, and nothing decides a listing at this one.
            Assert.All(At(v1.AsOfUtc).Statements, a => Assert.Equal(ListingStatusProjector.NotYetIngested, a.Disposition));
            var now = At(cutoff);
            Assert.Equal(ListingProjectionOutcome.NotEvaluable, now.Projection.Outcome);
            Assert.DoesNotContain(now.Statements, a => a.Disposition == ListingStatusProjector.Admitted);

            newFacts += dates.Count;
            withNewFact += dates.Count > 0 ? 1 : 0;
            withLaterFact += dates.Count + earlier.Count > 0 ? 1 : 0;
            newlyCovered += dates.Count > 0 && earlier.Count == 0 ? 1 : 0;
            var latestBefore = was.GetProperty("LatestIdentityDate").GetString()!;
            var valid = dates.Contains(today);
            validToday += valid ? 1 : 0;
            var mineEvents = listingEvents.Where(e => e[0] == label).OrderBy(e => e[2], StringComparer.Ordinal).ToList();
            var structure = structures[s.SecurityId];
            rows.Add(new
            {
                Label = label,
                SecurityId = s.SecurityId.ToString("D"),
                IdentityBound = isBound,
                PersistedInterval = was.GetProperty("PersistedInterval").GetString(),
                LatestIdentityDateBefore = latestBefore,
                LatestIdentityDateAfter = dates.Count == 0 ? latestBefore : Day(dates.Append(Date(latestBefore)).Max()),
                FactOnAssessmentDate = valid,
                IdentityContinuousToToday = false,
                PossibleInstrumentChanges = changes,
                Filings = filings,
                VenueMapping = "None verified",
                ListingEvents = mineEvents.Select(e => string.Join(" | ", e[2], e[1], e[3], e[4], e[7])),
                ListingStatementDispositions = now.Statements.GroupBy(a => a.Disposition).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                AuthoritativeListingStatus = now.Projection.Status.ToString(),
                ListingRefusal = now.Projection.Reason,
                InstrumentStructure = $"{structure.GetProperty("PersistedClass").GetString() ?? "None"} ({structure.GetProperty("Reason").GetString()})",
                IssuerStatus = "Unknown",
                IssuerStatusCandidates = issuerCandidates[label].Select(f => f[1] + ": " + f[4]),
                StillNeeded = isBound
                    ? "Identity continuity to today; a verified venue mapping; an approved effective listing source; an approved issuer-status source"
                    : "An approved identity binding first; then everything the bound securities need",
            });
        }

        Assert.Equal((55, 40), (rows.Count, bound));
        var totals = new
        {
            Securities = rows.Count, IdentityBound = bound, CoverPagesAssessed = results.Values.Sum(), Results = results, NewPointFacts = newFacts, SecuritiesWithNewFact = withNewFact,
            SecuritiesWithLaterFact = withLaterFact, SecuritiesNewlyCovered = newlyCovered, FactOnAssessmentDate = validToday, IdentityContinuousToToday = 0,
            SecuritiesWithListingEvidence = listingEvents.Select(e => e[0]).Distinct(StringComparer.Ordinal).Count(), PendingRemovalsOfTheBoundClass = pendingRemovals, EffectiveListingEvents = 0,
            AuthoritativeListingStatus = 0, VerifiedVenueMappings = VenueAliasCatalog.Sealed.Count, IssuerStatusKnown = 0,
        };
        await WriteNewAsync("identity-refresh-3.json", new
        {
            Schema = "identity-refresh@3",
            Stage = "SEC-TARGETED-ACQUISITION-1",
            Meaning = "SEC filings acquired in this stage, assessed for the 40 bound securities, with a statement for all 55. An accepted fact proves its own filing date only. No interval is extended or joined, and no Security Master record is changed.",
            Rules = InstrumentTitleIdentityRule.RuleId + " over " + IdentityTitleEquivalence.RuleId + "; and no 8-K12, or 8-K with item 2.01, 3.03, 5.01 or 5.03, filed after the persisted interval and reported or filed by the fact date",
            SnapshotDigest = v1.ContentDigest,
            CutoffUtc = Iso(cutoff),
            Totals = totals,
            Records = rows,
        });
        output.WriteLine(JsonSerializer.Serialize(totals, JsonOptions));
    }
    [SkippableFact]
    public async Task Assess_all_55_under_the_source_policy_and_keep_the_wall()
    {
        Skip.IfNot(Assess, "Gated: AIINV_SOURCE_ASSESS=1 under scripts/run-isolated-suite.ps1.");
        Skip.IfNot(fixture.Available, fixture.UnavailableReason);
        var repo = HeldRegistrationCorpus.Repo();
        var (v1, ciks, corpus) = await LoadAsync();
        var v2 = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("AIINV_LISTING_SNAPSHOT2")!));

        // 1. The sealed re-verification record, checked against the bytes held now.
        using var sealedRecord = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "evidence-availability-1.json")));
        var lines = sealedRecord.RootElement.GetProperty("Records").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal(sealedRecord.RootElement.GetProperty("Digest").GetString(), AvailabilityDigest(lines));
        var verifications = lines.Select(l => l.Split('|')).ToDictionary(f => f[0],
            f => new AvailabilityRecord(AvailabilityRecordKind.ReVerification, f[0], Utc(f[2]), long.Parse(f[1], CultureInfo.InvariantCulture), "evidence-availability-1"), StringComparer.Ordinal);
        Assert.Equal(corpus.Docs.Keys.Order(StringComparer.Ordinal), verifications.Keys.Order(StringComparer.Ordinal));
        var prospective = verifications.Values.Max(r => r.AtUtc);

        var availability = new Dictionary<string, EvidenceAvailability>(StringComparer.Ordinal);
        foreach (var doc in corpus.Docs.Values)
        {
            var path = HeldRegistrationCorpus.ObjectPath(Root, doc.Sha256);
            availability[doc.Sha256] = EvidenceAvailabilityRule.Resolve(doc.Sha256, new FileInfo(path).Length, true, doc.AcceptedAtUtc, prospective, [verifications[doc.Sha256], .. await ReceiptAsync(path, doc.Sha256)]);
        }

        // 2. The SHPW filings outside the corpus that do have an archive receipt. Reported apart, so corpus counts stand.
        var shpw = new List<HeldObservation>();
        foreach (var f in ShpwFilings)
        {
            var path = Path.Combine(repo, "src", "AI.Investment.Api", "archive", f.Sha256[..2], f.Sha256[2..4], f.Sha256 + ".bin");
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(f.Sha256, HeldRegistrationCorpus.Hex(bytes));
            DateTime? accepted = corpus.Accepted.TryGetValue(f.Accession, out var at) && !corpus.Disagreements.Contains(f.Accession) ? at : null;
            availability[f.Sha256] = EvidenceAvailabilityRule.Resolve(f.Sha256, bytes.Length, true, accepted, prospective, await ReceiptAsync(path, f.Sha256));
            shpw.AddRange(SecCoverPageInstrumentReader.Read(bytes, ContentHash.Compute(bytes), ShpwCik, f.FilingDate, f.Accession, "primary", prospective).Claims
                .Select(c => new HeldObservation(ShpwCik, c.TradingSymbol, c.Exchange, accepted, f.FilingDate, f.Accession, f.Sha256, true)));
        }

        // 3. Every security under the SHIPPING catalog and the SHIPPING (empty) alias map, at both knowledge times.
        var secEdgar = SourceId.Create("sec-edgar");
        ListingSourceEvaluation Evaluate(Guid id, IEnumerable<ListingSourceStatement> s, DateTime cutoff) =>
            ListingSourceEvaluator.Evaluate(new SecurityId(id), DateOnly.FromDateTime(cutoff), cutoff, s, ListingSourceCatalog.Candidates, VenueAliasCatalog.Sealed, []);

        List<ListingSourceStatement> Statements(SnapshotSecurity s, IEnumerable<HeldObservation> from)
        {
            var tickers = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar").ToList();
            return from.Where(o => o.Cik == ciks.GetValueOrDefault(s.CompanyId)).Select(o =>
            {
                var b = tickers.Where(t => string.Equals(t.Value, o.Symbol, StringComparison.Ordinal))
                    .OrderByDescending(t => t.ValidFrom <= o.FilingDate && (t.ValidTo is null || o.FilingDate <= t.ValidTo)).ThenBy(t => t.ValidFrom).FirstOrDefault();
                return b is null ? null : new ListingSourceStatement(new ListingEvidence(new SecurityId(s.SecurityId), null, o.Exchange, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown,
                    o.Accession, o.Sha256, o.Verified, secEdgar, SourceAuthority.Primary, o.AcceptedAtUtc, availability[o.Sha256].OriginalIngestedUtc, null, ListingStatusProjector.EvidenceContractV2,
                    ListingIdentityBasis.PersistedIdentifierInterval, b.ValidFrom, b.ValidTo, "Section 12(b) registration row", availability[o.Sha256].VerifiedAvailableAtUtc),
                    ListingStatementNature.PointInTimeObservation);
            }).OfType<ListingSourceStatement>().ToList();
        }

        object[] Describe(List<ListingSourceStatement> statements, ListingSourceEvaluation e) => statements
            .OrderBy(s => s.Evidence.CanonicalLine(), StringComparer.Ordinal)
            .Zip(e.Statements, (s, a) =>
            {
                Assert.Equal(s.Evidence.CanonicalLine(), a.EvidenceLine);
                return (object)new
                {
                    Source = "sec-edgar cover page (" + s.Nature + ")",
                    Accession = s.Evidence.SourceDocumentReference,
                    EvidenceSha256 = s.Evidence.EvidenceSha256,
                    VenueObservation = s.Evidence.SourceVenueName,
                    CanonicalVenue = a.VenueId?.Value ?? "Unresolved",
                    EffectiveEventDate = "None",
                    PublishedAtUtc = Iso(s.Evidence.PublishedAtUtc),
                    OriginalIngestedUtc = Iso(s.Evidence.IngestedAtUtc),
                    VerifiedAvailableAtUtc = Iso(s.Evidence.VerifiedAvailableAtUtc),
                    a.Disposition,
                };
            }).ToArray();

        var rows = new List<(string Label, Guid Id, ListingSourceEvaluation Before, ListingSourceEvaluation After, List<ListingSourceStatement> Statements)>();
        using var declaration = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "instrument-classification-1.json")));
        var labels = declaration.RootElement.GetProperty("Records").EnumerateArray().ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!), x => x.GetProperty("Label").GetString()!);
        foreach (var s in v1.Securities.OrderBy(x => x.SecurityId))
        {
            var statements = Statements(s, corpus.Observations);
            rows.Add((labels[s.SecurityId], s.SecurityId, Evaluate(s.SecurityId, statements, v1.AsOfUtc), Evaluate(s.SecurityId, statements, prospective), statements));
        }

        bool Bound((string Label, Guid Id, ListingSourceEvaluation Before, ListingSourceEvaluation After, List<ListingSourceStatement> Statements) r) =>
            r.Statements.Any(s => Interval(s.Evidence, corpus.Docs[s.Evidence.EvidenceSha256!].FilingDate));
        static bool Interval(ListingEvidence e, DateOnly date) => e.IdentityValidFrom <= date && (e.IdentityValidTo is null || date <= e.IdentityValidTo);

        Assert.All(rows, r => Assert.Equal(ListingProjectionOutcome.NotEvaluable, r.Before.Projection.Outcome));
        Assert.All(rows, r => Assert.Equal(ListingProjectionOutcome.NotEvaluable, r.After.Projection.Outcome));
        Assert.All(rows.SelectMany(r => r.Before.Statements), a => Assert.Equal(ListingStatusProjector.NotYetAvailable, a.Disposition));

        var shpwSecurity = v1.Securities.Single(s => labels[s.SecurityId] == "SHPW");
        var shpwStatements = Statements(shpwSecurity, shpw);
        var shpwEvaluation = Evaluate(shpwSecurity.SecurityId, shpwStatements, prospective);
        Assert.Equal(ListingProjectionOutcome.NotEvaluable, shpwEvaluation.Projection.Outcome);

        // 4. The wall, in the run's own disposable database, with the prospective projection supplied.
        await using (var c = new NpgsqlConnection(fixture.ConnectionString))
        {
            await c.OpenAsync();
            Assert.Equal(SecurityMasterImportOutcome.Imported, (await SecurityMasterImporter.ImportAsync(c, v1, v1.AsOfUtc.AddMinutes(10))).Outcome);
            Assert.Equal(SecurityMasterImportOutcome.Imported, (await SecurityMasterImporter.ImportBoundAsync(c, v2, v2.AsOfUtc.AddMinutes(10), v1.ContentDigest)).Outcome);
        }

        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options, new ScopedWriteAuthorization());
        var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(), new ConfigurationBuilder().Build());
        int executable = 0, listingPass = 0, structureVisible = 0;
        foreach (var r in rows)
        {
            var facts = await source.ReadFactsAsync(new SecurityId(r.Id), KillSwitchState.Disengaged, prospective) with { ListingStatusProjection = r.After.Projection };
            Assert.False(facts.RealSecurityPaperEnabled);
            Assert.False(facts.LiveVenueEnabled);
            var breakdown = RealSecurityEligibilityEvaluator.Evaluate(facts);
            Assert.Equal(12, breakdown.Gates.Count);
            Assert.Equal(RealSecurityGateStatus.Fail, breakdown.Gates.Single(g => g.Gate == RealSecurityGate.Shariah).Status);
            executable += breakdown.Decision == RealSecurityEligibilityDecision.Eligible ? 1 : 0;
            listingPass += RealSecurityEligibilityEvaluator.ListingJudgement(facts).Status == RealSecurityGateStatus.Pass ? 1 : 0;
            structureVisible += facts.InstrumentClassSupported is true ? 1 : 0;
        }

        Assert.Equal((0, 0, 34), (executable, listingPass, structureVisible));

        var bound = rows.Where(Bound).ToList();
        var totals = new
        {
            Securities = rows.Count,
            IdentityBound = bound.Count,
            IdentityBoundWithOriginalIngestionProven = bound.Count(r => r.Statements.Any(s => s.Evidence.IngestedAtUtc is not null)),
            IdentityBoundWithProspectiveAvailability = bound.Count(r => r.Statements.All(s => s.Evidence.VerifiedAvailableAtUtc is not null)),
            AuthoritativeListingStatus = rows.Count(r => r.After.Projection.Outcome is ListingProjectionOutcome.Listed or ListingProjectionOutcome.NotListed),
            VerifiedVenueMappings = VenueAliasCatalog.Sealed.Count,
            VerifiedSources = ListingSourceCatalog.Candidates.Count(c => c.CapabilityEvidenceSha256 is not null),
            ReasonsAtSnapshotCutoff = rows.GroupBy(r => r.Before.Projection.Reason).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            ReasonsProspective = rows.GroupBy(r => r.After.Projection.Reason).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            StatementDispositionsProspective = rows.SelectMany(r => r.After.Statements).GroupBy(a => a.Disposition).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            PrintedVenueNames = rows.SelectMany(r => r.Statements).GroupBy(s => s.Evidence.SourceVenueName ?? "(none)").OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
        };
        await WriteNewAsync("listing-source-assessment-1.json", new
        {
            Schema = "listing-source-assessment@1",
            Status = "OFFLINE ASSESSMENT - NOT AN APPROVED LISTING-STATUS DECLARATION",
            SnapshotV1Digest = v1.ContentDigest,
            SnapshotV2Digest = v2.ContentDigest,
            SourcePolicy = ListingSourceCatalog.Version + ":" + ListingSourceCatalog.ComputeDigest(ListingSourceCatalog.Candidates),
            AliasMap = VenueAliasCatalog.Version + ": no sealed mapping",
            AvailabilityDigest = sealedRecord.RootElement.GetProperty("Digest").GetString(),
            SnapshotCutoffUtc = Iso(v1.AsOfUtc),
            ProspectiveCutoffUtc = Iso(prospective),
            Corpus = new { Documents = corpus.Docs.Count, Rows = corpus.Observations.Count, TimedRows = corpus.Observations.Count(o => o.AcceptedAtUtc is not null), ConflictedDocuments = corpus.ConflictedDocs.Count },
            Wall = new { Checked = rows.Count, Executable = executable, ListingGatePass = listingPass, StructureVisible = structureVisible },
            Totals = totals,
            ShpwFilingsWithArchiveReceipt = Describe(shpwStatements, shpwEvaluation),
            Records = rows.Select(r => new
            {
                SecurityId = r.Id.ToString("D"),
                r.Label,
                IdentityBound = Bound(r),
                SourceCompleteness = ListingFeedCompleteness.Unknown.ToString(),
                ContinuityBasis = "None",
                ListingStatus = r.After.Projection.Status.ToString(),
                Result = r.After.Projection.Outcome.ToString(),
                RefusalReason = r.After.Projection.Reason,
                RefusalReasonAtSnapshotCutoff = r.Before.Projection.Reason,
                ProjectionDigest = r.After.Projection.Digest,
                Statements = Describe(r.Statements, r.After),
            }),
        });
        output.WriteLine(JsonSerializer.Serialize(totals, JsonOptions));
        output.WriteLine($"wall {rows.Count} checked, {executable} executable, listing pass {listingPass}, structure visible {structureVisible}; shpw {string.Join(',', shpwEvaluation.Statements.Select(a => a.Disposition))}");
    }
}
