using System.Globalization;
using System.Text;
using System.Text.Json;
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

    private static string Root => Environment.GetEnvironmentVariable("AIINV_EVIDENCE_ROOT") is { Length: > 0 } r ? r : @"C:\AIInvestmentEvidence";

    private static string Iso(DateTime? value) => value?.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture) ?? "Unknown";

    private static DateTime Utc(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static string AvailabilityDigest(IReadOnlyCollection<string> lines) =>
        HeldRegistrationCorpus.Hex(Encoding.UTF8.GetBytes(AvailabilitySchema + "\n" + lines.Count.ToString(CultureInfo.InvariantCulture) + "\n" + string.Join('\n', lines)));

    private static async Task<(SecurityMasterSnapshot V1, Dictionary<Guid, string> Ciks, HeldRegistrationCorpus Corpus)> LoadAsync()
    {
        var repo = HeldRegistrationCorpus.Repo();
        var v1 = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("AIINV_LISTING_SNAPSHOT")!));
        Assert.Null(SecurityMasterImporter.Validate(v1));
        Assert.Equal(55, v1.Securities.Count);
        var ciks = v1.Companies.Where(c => c.Cik is not null).ToDictionary(c => c.CompanyId, c => HeldRegistrationCorpus.Cik10(c.Cik!));
        using var declaration = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "instrument-classification-1.json")));
        return (v1, ciks, await HeldRegistrationCorpus.LoadAsync(repo, Root, ciks.Values.ToHashSet(StringComparer.Ordinal), v1.AsOfUtc, declaration.RootElement.GetProperty("Inputs")));
    }

    private static async Task WriteNewAsync(string name, object value)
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
