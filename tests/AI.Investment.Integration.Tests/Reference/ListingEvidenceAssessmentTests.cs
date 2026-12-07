using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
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
/// LISTING-FOUNDATION-OFFLINE-1 §6: the offline listing-evidence assessment of all 55 Security Master securities (gated:
/// AIINV_LISTING_ASSESS=1, run under scripts/run-isolated-suite.ps1). Offline only: it reads tracked declarations and the
/// held, digest-addressed evidence store, re-hashing every object, and imports the held @1/@2 snapshots into the run's own
/// disposable database for the wall. It writes the assessment to AIINV_LISTING_OUT only - never to declarations/, because
/// it is NOT an approved listing-status declaration. No network, no Paper, no Production.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class ListingEvidenceAssessmentTests(PostgresFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    private const string SnapshotV1Digest = "a4363de16c6c0177ff63fdacc3f50f80d6ab4bf89826ab253719576d5d690c02";
    private const string ClassificationDigest = "90e9a5c812a201b11f1f270c3a31025e7afb5aa4d234e06ce5edebc9fa06e417";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("AIINV_LISTING_ASSESS") == "1";

    public Task InitializeAsync() => Enabled ? fixture.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Enabled ? fixture.ResetAsync() : Task.CompletedTask;

    private sealed record Doc(string Cik, string Accession, string Sha256, DateOnly FilingDate, DateTime? AcceptedAtUtc);

    private sealed record Observation(string Cik, string Symbol, string? Exchange, DateTime? AcceptedAtUtc, DateOnly FilingDate, string Accession, string Sha256, bool Verified);

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AI-Investment-Analyst.sln"))) { d = d.Parent; }
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static string Cik10(string cik) => long.Parse(cik, CultureInfo.InvariantCulture).ToString("D10", CultureInfo.InvariantCulture);

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static string ObjectPath(string root, string sha) => Path.Combine(root, "sha256", sha[..2], sha[2..4], sha + ".raw");

    private static byte[] Inflate(byte[] b)
    {
        if (b.Length > 2 && b[0] == 0x1f && b[1] == 0x8b)
        {
            using var gz = new GZipStream(new MemoryStream(b), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            return ms.ToArray();
        }

        return b;
    }

    private static DateOnly EasternDate(DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")));

    private static IEnumerable<(string Cik, JsonElement Doc)> EvidenceDocuments(JsonElement e, string? cik)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("Cik", out var c) && c.ValueKind == JsonValueKind.String) { cik = c.GetString(); }
            if (cik is not null && e.TryGetProperty("SourceDocumentSha256", out _) && e.TryGetProperty("Accession", out _) && e.TryGetProperty("FilingDate", out _)) { yield return (cik, e); }
            foreach (var p in e.EnumerateObject()) { foreach (var x in EvidenceDocuments(p.Value, cik)) { yield return x; } }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var i in e.EnumerateArray()) { foreach (var x in EvidenceDocuments(i, cik)) { yield return x; } }
        }
    }

    [SkippableFact]
    public async Task Assess_the_held_listing_evidence_for_all_55_and_keep_the_wall()
    {
        Skip.IfNot(Enabled, "Gated: AIINV_LISTING_ASSESS=1 under scripts/run-isolated-suite.ps1.");
        var repo = Repo();
        var root = Environment.GetEnvironmentVariable("AIINV_EVIDENCE_ROOT") is { Length: > 0 } r ? r : @"C:\AIInvestmentEvidence";
        var outDir = Environment.GetEnvironmentVariable("AIINV_LISTING_OUT")!;
        Directory.CreateDirectory(outDir);

        // 0. The held snapshots and the classification declaration, digest-checked.
        var v1 = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("AIINV_LISTING_SNAPSHOT")!));
        Assert.Equal(SnapshotV1Digest, v1.ContentDigest);
        Assert.Null(SecurityMasterImporter.Validate(v1));
        Assert.Equal(55, v1.Securities.Count);
        var v2 = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("AIINV_LISTING_SNAPSHOT2")!));
        Assert.Equal(ClassificationDigest, v2.ClassificationDeclarationDigest);
        using var declaration = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "instrument-classification-1.json")));
        Assert.Equal(ClassificationDigest, declaration.RootElement.GetProperty("DeclarationDigest").GetString());
        var inputs = declaration.RootElement.GetProperty("Inputs");
        var structure = declaration.RootElement.GetProperty("Records").EnumerateArray()
            .ToDictionary(x => Guid.Parse(x.GetProperty("SecurityId").GetString()!), x => (Label: x.GetProperty("Label").GetString()!, Class: x.GetProperty("PersistedClass").GetString()!, Reason: x.GetProperty("Reason").GetString()!));

        var cutoff = v1.AsOfUtc;
        var companyCik = v1.Companies.Where(c => c.Cik is not null).ToDictionary(c => c.CompanyId, c => Cik10(c.Cik!));
        var ciks = companyCik.Values.ToHashSet(StringComparer.Ordinal);

        // 1-2. The same document corpus and acceptance-instant rule as InstrumentClassificationBuildTests; its counts must
        //      reproduce the declaration's recorded Inputs, so the corpus is measured, not assumed.
        var accepted = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var docs = new Dictionary<string, Doc>(StringComparer.Ordinal);
        var disagreements = new HashSet<string>(StringComparer.Ordinal);
        using (var annual = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "shar-data-1a-business-evidence-acquisition.json"))))
        {
            foreach (var line in annual.RootElement.GetProperty("Documents").EnumerateArray().Select(x => x.GetString()!))
            {
                var f = line.Split('|');
                var at = DateTime.Parse(f[3], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                accepted[f[1]] = at;
                if (ciks.Contains(Cik10(f[0]))) { docs.TryAdd(f[4], new Doc(Cik10(f[0]), f[1], f[4], EasternDate(at), at)); }
            }
        }

        var manifestDisagreeLower = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        using (var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "raw-evidence-manifest.json"))))
        {
            foreach (var o in manifest.RootElement.GetProperty("Objects").EnumerateArray().Where(o => o.TryGetProperty("PayloadKind", out var k) && k.GetString() == "CompanyProfile"))
            {
                var sha = o.GetProperty("Sha256").GetString()!;
                var path = ObjectPath(root, sha);
                if (!File.Exists(path)) { continue; }
                var bytes = await File.ReadAllBytesAsync(path);
                if (Hex(bytes) != sha) { continue; }
                try
                {
                    using var j = JsonDocument.Parse(Inflate(bytes));
                    if (!j.RootElement.TryGetProperty("filings", out var filings) || !filings.TryGetProperty("recent", out var recent)) { continue; }
                    var acc = recent.GetProperty("accessionNumber").EnumerateArray().Select(x => x.GetString()!).ToList();
                    var at = recent.GetProperty("acceptanceDateTime").EnumerateArray().Select(x => x.GetString()!).ToList();
                    for (var i = 0; i < acc.Count && i < at.Count; i++)
                    {
                        if (DateTime.TryParse(at[i], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                        {
                            if (accepted.TryGetValue(acc[i], out var held) && held != t) { disagreements.Add(acc[i]); manifestDisagreeLower[acc[i]] = held < t ? held : t; }
                            else { accepted.TryAdd(acc[i], t); }
                        }
                    }
                }
                catch (JsonException)
                {
                    // A profile that does not parse contributes no instants (as in the classification builder).
                }
            }
        }

        foreach (var k in docs.Keys.ToList())
        {
            var acc = docs[k].Accession;
            docs[k] = disagreements.Contains(acc)
                ? docs[k] with { AcceptedAtUtc = null, FilingDate = EasternDate(manifestDisagreeLower[acc]) }
                : docs[k] with { AcceptedAtUtc = accepted[acc], FilingDate = EasternDate(accepted[acc]) };
        }

        foreach (var name in new[] { "security-identity-evidence-dom4a.json", "security-identity-evidence-dom4b.json", "security-identity-evidence-dom4f.json" })
        {
            using var d = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", name)));
            foreach (var (cik, e) in EvidenceDocuments(d.RootElement, null))
            {
                var ck = Cik10(cik);
                if (!ciks.Contains(ck)) { continue; }
                var accession = e.GetProperty("Accession").GetString()!;
                var sha = e.GetProperty("SourceDocumentSha256").GetString()!;
                docs.TryAdd(sha, new Doc(ck, accession, sha, DateOnly.ParseExact(e.GetProperty("FilingDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    accepted.TryGetValue(accession, out var t) && !disagreements.Contains(accession) ? t : null));
            }
        }

        // 3. Read every held document: each 12(b) row's symbol and exchange name, as printed or tagged.
        var observations = new List<Observation>();
        var conflictedDocs = new List<(string Cik, string Accession)>();
        int missing = 0, mismatched = 0, read = 0;
        foreach (var doc in docs.Values.OrderBy(d => d.Sha256, StringComparer.Ordinal))
        {
            var path = ObjectPath(root, doc.Sha256);
            if (!File.Exists(path)) { missing++; continue; }
            var bytes = await File.ReadAllBytesAsync(path);
            var verified = Hex(bytes) == doc.Sha256;
            if (!verified) { mismatched++; }
            read++;
            var reading = SecCoverPageInstrumentReader.Read(bytes, ContentHash.Compute(bytes), doc.Cik, doc.FilingDate, doc.Accession, "primary", cutoff);
            if (reading.Conflicted) { conflictedDocs.Add((doc.Cik, doc.Accession)); }
            observations.AddRange(reading.Claims.Select(c => new Observation(doc.Cik, c.TradingSymbol, c.Exchange, doc.AcceptedAtUtc, doc.FilingDate, doc.Accession, doc.Sha256, verified)));
        }

        Assert.Equal(inputs.GetProperty("DocumentsConsidered").GetInt32(), docs.Count);
        Assert.Equal(inputs.GetProperty("DocumentsRead").GetInt32(), read);
        Assert.Equal(0, missing);
        Assert.Equal(0, mismatched);
        Assert.Equal(inputs.GetProperty("FactsExtracted").GetInt32(), observations.Count);
        Assert.Equal(inputs.GetProperty("FactsWithAcceptanceInstant").GetInt32(), observations.Count(o => o.AcceptedAtUtc is not null));
        Assert.Equal(inputs.GetProperty("ConflictedDocuments").GetInt32(), conflictedDocs.Count);

        // 4. Per security: the issuer-stated venue observations bound to it, and the projection under the SHIPPING policy
        //    (no approved listing source, no sealed venue mapping, so no venue registry).
        var secEdgar = SourceId.Create("sec-edgar");
        var asOf = DateOnly.FromDateTime(cutoff);
        var rows = new List<Dictionary<string, object?>>();
        var projections = new Dictionary<Guid, ListingStatusProjection>();
        var evidenceBySecurity = new Dictionary<Guid, List<ListingEvidence>>();
        foreach (var s in v1.Securities.OrderBy(x => x.SecurityId))
        {
            var cik = companyCik.GetValueOrDefault(s.CompanyId);
            var tickers = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar").ToList();
            var issuer = cik is null ? [] : observations.Where(o => o.Cik == cik).ToList();
            var symbolMatched = issuer.Where(o => tickers.Any(t => string.Equals(t.Value, o.Symbol, StringComparison.Ordinal))).ToList();
            SnapshotIdentifier? Binding(Observation o) =>
                tickers.Where(t => string.Equals(t.Value, o.Symbol, StringComparison.Ordinal))
                    .OrderByDescending(t => t.ValidFrom <= o.FilingDate && (t.ValidTo is null || o.FilingDate <= t.ValidTo)).ThenBy(t => t.ValidFrom).FirstOrDefault();
            bool InInterval(Observation o) => tickers.Any(t => string.Equals(t.Value, o.Symbol, StringComparison.Ordinal) && t.ValidFrom <= o.FilingDate && (t.ValidTo is null || o.FilingDate <= t.ValidTo));
            var bound = symbolMatched.Where(InInterval).ToList();
            var admissibleBound = bound.Where(o => o.AcceptedAtUtc is { } a && a <= cutoff).ToList();

            var evidence = symbolMatched.Select(o =>
            {
                var b = Binding(o)!;
                return new ListingEvidence(new SecurityId(s.SecurityId), null, o.Exchange, ListingEvidenceKind.RegistrationObservation, ListingStatus.Unknown, o.Accession, o.Sha256, o.Verified,
                    secEdgar, SourceAuthority.Primary, o.AcceptedAtUtc, IngestedAtUtc: null, EffectiveDate: null, ListingStatusProjector.EvidenceContract,
                    ListingIdentityBasis.PersistedIdentifierInterval, b.ValidFrom, b.ValidTo, "Section 12(b) registration row");
            }).ToList();
            var projection = ListingStatusProjector.Project(new SecurityId(s.SecurityId), asOf, cutoff, evidence, ListingSourcePolicy.None, []);
            projections[s.SecurityId] = projection;
            evidenceBySecurity[s.SecurityId] = evidence;

            var names = bound.Where(o => !string.IsNullOrWhiteSpace(o.Exchange)).GroupBy(o => o.Exchange!.Trim(), StringComparer.Ordinal)
                .OrderBy(g => g.Min(o => o.FilingDate)).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new
                {
                    SourceVenueName = g.Key,
                    Observations = g.Count(),
                    Timed = g.Count(o => o.AcceptedAtUtc is not null),
                    FirstFilingDate = g.Min(o => o.FilingDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    LastFilingDate = g.Max(o => o.FilingDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    LastAccession = g.OrderBy(o => o.FilingDate).ThenBy(o => o.Accession, StringComparer.Ordinal).Last().Accession,
                }).ToList();
            // The same symbol on rows OUTSIDE every identifier interval of this security: not bound (the symbol may have meant
            // another instrument then), reported so a venue-name or venue change there is visible and not silently used.
            var outside = symbolMatched.Where(o => !InInterval(o) && !string.IsNullOrWhiteSpace(o.Exchange)).GroupBy(o => o.Exchange!.Trim(), StringComparer.Ordinal)
                .OrderBy(g => g.Min(o => o.FilingDate)).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new
                {
                    SourceVenueName = g.Key,
                    Observations = g.Count(),
                    Timed = g.Count(o => o.AcceptedAtUtc is not null),
                    FirstFilingDate = g.Min(o => o.FilingDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    LastFilingDate = g.Max(o => o.FilingDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    LastAccession = g.OrderBy(o => o.FilingDate).ThenBy(o => o.Accession, StringComparer.Ordinal).Last().Accession,
                    Disposition = ListingStatusProjector.IdentityIntervalMismatch,
                }).ToList();
            var label = structure.TryGetValue(s.SecurityId, out var st) ? st.Label : "-";
            var conflicts = cik is null ? 0 : conflictedDocs.Count(c => c.Cik == cik);
            rows.Add(new Dictionary<string, object?>
            {
                ["SecurityId"] = s.SecurityId.ToString("D"),
                ["Label"] = label,
                ["InstrumentStructure"] = st.Class + "|" + st.Reason,
                ["ApprovedRouteIdentifiers"] = tickers.Count,
                ["IdentifierIntervals"] = tickers.Select(t => t.Value + " " + t.ValidFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".." + (t.ValidTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "open")).ToList(),
                ["IssuerRegistrationRows"] = issuer.Count,
                ["SymbolMatchedObservations"] = symbolMatched.Count,
                ["VenueObservationAvailable"] = bound.Any(o => !string.IsNullOrWhiteSpace(o.Exchange)),
                ["IdentitySufficientlyBound"] = bound.Count > 0,
                ["BoundObservations"] = bound.Count,
                ["BoundObservationsTimedBeforeCutoff"] = admissibleBound.Count,
                ["BoundObservationsWithoutExchangeName"] = bound.Count(o => string.IsNullOrWhiteSpace(o.Exchange)),
                ["DistinctSourceVenueNames"] = names.Count,
                ["SourceVenueNames"] = names,
                ["SymbolMatchedOutsideIdentifierInterval"] = outside.Sum(x => x.Observations),
                ["SourceVenueNamesOutsideIdentifierInterval"] = outside,
                ["VenueIdentityEstablished"] = false,
                ["EffectiveDateEstablished"] = false,
                ["CompleteListingHistoryEstablished"] = false,
                ["CurrentListingStatusEstablished"] = projection.Outcome is ListingProjectionOutcome.Listed or ListingProjectionOutcome.NotListed,
                ["ConflictedCoverPageDocuments"] = conflicts,
                ["MissingEvidence"] = bound.Count == 0,
                ["SourceApprovalRequired"] = true,
                ["Projection"] = projection.Outcome.ToString(),
                ["ProjectionReason"] = projection.Reason,
                ["ProjectionDigest"] = projection.Digest,
            });
        }

        // No listing status can be established from held evidence under the shipping policy.
        Assert.All(projections.Values, d => Assert.Equal(ListingProjectionOutcome.NotEvaluable, d.Outcome));
        Assert.All(projections.Values, d => Assert.Empty(d.Venues));

        // 5. Disposable wall: @1 then @2 (bound to @1), then every security evaluated with and without its projection.
        Skip.IfNot(fixture.Available, fixture.UnavailableReason);
        await using (var c = new NpgsqlConnection(fixture.ConnectionString))
        {
            await c.OpenAsync();
            Assert.Equal(SecurityMasterImportOutcome.Imported, (await SecurityMasterImporter.ImportAsync(c, v1, cutoff.AddMinutes(10))).Outcome);
            Assert.Equal(SecurityMasterImportOutcome.Imported, (await SecurityMasterImporter.ImportBoundAsync(c, v2, v2.AsOfUtc.AddMinutes(10), v1.ContentDigest)).Outcome);
        }

        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options, new ScopedWriteAuthorization());
        var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(), new ConfigurationBuilder().Build());
        int executable = 0, listingPass = 0, structureVisible = 0, unchangedWithout = 0;
        var evaluatedAt = v2.AsOfUtc.AddHours(1);
        foreach (var s in v1.Securities)
        {
            var facts = await source.ReadFactsAsync(new SecurityId(s.SecurityId), KillSwitchState.Disengaged, evaluatedAt);
            Assert.Null(facts.ListingStatus);
            Assert.Null(facts.ListingStatusProjection);

            // Without a projection the gate reads exactly as before this stage (historical @1/@2 compatibility).
            var without = RealSecurityEligibilityEvaluator.Evaluate(facts);
            var gate = without.Gates.Single(g => g.Gate == RealSecurityGate.InstrumentEligibility);
            var expected = facts.InstrumentClassSupported is true ? "ListingStatusUnknown" : facts.InstrumentClassSupported is null ? "InstrumentClassNotRecorded" : "InstrumentClassUnsupported";
            unchangedWithout += gate.Reason == expected ? 1 : 0;
            structureVisible += facts.InstrumentClassSupported is true ? 1 : 0;

            // With the projection as of the evaluation (cut-off = the evaluation instant): still never a pass.
            var d = ListingStatusProjector.Project(new SecurityId(s.SecurityId), DateOnly.FromDateTime(evaluatedAt), evaluatedAt, evidenceBySecurity[s.SecurityId], ListingSourcePolicy.None, []);
            var with = RealSecurityEligibilityEvaluator.Evaluate(facts with { ListingStatusProjection = d });
            listingPass += RealSecurityEligibilityEvaluator.ListingJudgement(facts with { ListingStatusProjection = d }).Status == RealSecurityGateStatus.Pass ? 1 : 0;
            executable += with.Decision == RealSecurityEligibilityDecision.Eligible || without.Decision == RealSecurityEligibilityDecision.Eligible ? 1 : 0;
            Assert.Equal(12, with.Gates.Count);
            Assert.Equal(RealSecurityGateStatus.Fail, with.Gates.Single(g => g.Gate == RealSecurityGate.Shariah).Status);
        }

        var summary = new
        {
            Schema = "listing-evidence-assessment@1",
            Stage = "LISTING-FOUNDATION-OFFLINE-1",
            Status = "OFFLINE ASSESSMENT - NOT AN APPROVED LISTING-STATUS DECLARATION",
            SnapshotV1Digest = v1.ContentDigest,
            SnapshotV2Digest = v2.ContentDigest,
            ClassificationDeclarationDigest = ClassificationDigest,
            KnowledgeCutoffUtc = cutoff.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture),
            ListingSourcePolicy = "None (no owner-approved listing source)",
            VenueRegistry = "empty (no sealed venue mapping)",
            Corpus = new { Documents = docs.Count, Read = read, Missing = missing, DigestMismatch = mismatched, RegistrationRows = observations.Count, TimedRows = observations.Count(o => o.AcceptedAtUtc is not null), ConflictedDocuments = conflictedDocs.Count, AcceptanceInstantDisagreements = disagreements.Count },
            Wall = new { Checked = v1.Securities.Count, Executable = executable, ListingGatePass = listingPass, StructureVisibleAfterV2 = structureVisible, GateUnchangedWithoutProjection = unchangedWithout },
            Totals = new
            {
                VenueObservationAvailable = rows.Count(x => (bool)x["VenueObservationAvailable"]!),
                IdentitySufficientlyBound = rows.Count(x => (bool)x["IdentitySufficientlyBound"]!),
                MoreThanOneSourceVenueName = rows.Count(x => (int)x["DistinctSourceVenueNames"]! > 1),
                WithSymbolMatchedRowsOutsideIdentifierInterval = rows.Count(x => (int)x["SymbolMatchedOutsideIdentifierInterval"]! > 0),
                WithConflictedCoverPages = rows.Count(x => (int)x["ConflictedCoverPageDocuments"]! > 0),
                MissingEvidence = rows.Count(x => (bool)x["MissingEvidence"]!),
                CurrentListingStatusEstablished = rows.Count(x => (bool)x["CurrentListingStatusEstablished"]!),
                ProjectionReasons = rows.GroupBy(x => (string)x["ProjectionReason"]!).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            },
            Records = rows,
        };
        var json = JsonSerializer.Serialize(summary, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        var target = Path.Combine(outDir, "listing-evidence-assessment-1.json");
        await using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
        await using (var writer = new StreamWriter(stream))
        {
            await writer.WriteAsync(json);
        }

        foreach (var x in rows)
        {
            output.WriteLine($"{x["Label"],-6} bound={x["BoundObservations"],3} timed={x["BoundObservationsTimedBeforeCutoff"],3} names={x["DistinctSourceVenueNames"]} conflicted={x["ConflictedCoverPageDocuments"]} -> {x["Projection"]}/{x["ProjectionReason"]}");
        }

        output.WriteLine($"corpus docs={docs.Count} rows={observations.Count} timed={observations.Count(o => o.AcceptedAtUtc is not null)} conflicted={conflictedDocs.Count}; wall {v1.Securities.Count} checked, {executable} executable, listing pass {listingPass}; unchanged-without={unchangedWithout}; structure visible={structureVisible}");
        Assert.Equal(0, executable);
        Assert.Equal(0, listingPass);
        Assert.Equal(v1.Securities.Count, unchangedWithout);
        Assert.Equal(declaration.RootElement.GetProperty("Records").EnumerateArray().Count(x => x.GetProperty("PersistedClass").GetString() == "CommonEquity"), structureVisible);
    }
}
