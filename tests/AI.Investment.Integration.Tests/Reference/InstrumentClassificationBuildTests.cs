using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Ingestion;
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
/// INSTRUMENT-CLASS-FOUNDATION F1 offline builder + disposable rehearsal (gated: AIINV_ICF_BUILD=1, run by
/// scripts/run-isolated-suite.ps1). Offline only: it reads tracked declarations and the held, digest-addressed evidence
/// store; every object is re-hashed before use. It writes declarations/reference/instrument-classification-1.json and the
/// @2 snapshot, then imports @1 and @2 into the run's disposable database and checks the wall. No network, no Paper, no
/// Production.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed partial class InstrumentClassificationBuildTests(PostgresFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("AIINV_ICF_BUILD") == "1";

    public Task InitializeAsync() => Enabled ? fixture.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Enabled ? fixture.ResetAsync() : Task.CompletedTask;

    private sealed record Doc(string Cik, string Accession, string Sha256, DateOnly FilingDate, DateTime? AcceptedAtUtc, string Origin);

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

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
    public async Task Build_the_classification_declaration_and_rehearse_the_import()
    {
        Skip.IfNot(Enabled, "Gated: AIINV_ICF_BUILD=1 under scripts/run-isolated-suite.ps1.");
        var repo = Repo();
        var root = Environment.GetEnvironmentVariable("AIINV_EVIDENCE_ROOT") is { Length: > 0 } r ? r : @"C:\AIInvestmentEvidence";
        var snapshotPath = Environment.GetEnvironmentVariable("AIINV_ICF_SNAPSHOT")!;
        var outDir = Environment.GetEnvironmentVariable("AIINV_ICF_OUT")!;
        Directory.CreateDirectory(outDir);

        var v1 = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(snapshotPath));
        Assert.Null(SecurityMasterImporter.Validate(v1));
        Assert.Equal(55, v1.Securities.Count);
        var cutoff = v1.AsOfUtc;
        var companyCik = v1.Companies.Where(c => c.Cik is not null).ToDictionary(c => c.CompanyId, c => Cik10(c.Cik!));
        var ciks = companyCik.Values.ToHashSet(StringComparer.Ordinal);

        // 1. Acceptance instants: the annual manifest, then the held SEC submissions documents (re-hashed).
        var accepted = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var docs = new Dictionary<string, Doc>(StringComparer.Ordinal);
        int annualFor55 = 0, dom4References = 0, dom4Distinct = 0, dom4AlreadyAnnual = 0, dom4Repeated = 0;
        var dom4Seen = new HashSet<string>(StringComparer.Ordinal);
        using (var annual = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "shar-data-1a-business-evidence-acquisition.json"))))
        {
            foreach (var line in annual.RootElement.GetProperty("Documents").EnumerateArray().Select(x => x.GetString()!))
            {
                var f = line.Split('|');
                var at = DateTime.Parse(f[3], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                accepted[f[1]] = at;
                if (ciks.Contains(Cik10(f[0]))) { annualFor55++; docs.TryAdd(f[4], new Doc(Cik10(f[0]), f[1], f[4], EasternDate(at), at, "annual:" + f[2])); }
            }
        }

        int profilesRead = 0, profilesBad = 0, instantDisagreements = 0;
        var disagreements = new SortedDictionary<string, (DateTime Manifest, DateTime Submissions, string SubmissionsSha)>(StringComparer.Ordinal);
        using (var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "raw-evidence-manifest.json"))))
        {
            foreach (var o in manifest.RootElement.GetProperty("Objects").EnumerateArray().Where(o => o.TryGetProperty("PayloadKind", out var k) && k.GetString() == "CompanyProfile"))
            {
                var sha = o.GetProperty("Sha256").GetString()!;
                var path = ObjectPath(root, sha);
                if (!File.Exists(path)) { continue; }
                var bytes = await File.ReadAllBytesAsync(path);
                if (Hex(bytes) != sha) { profilesBad++; continue; }
                profilesRead++;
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
                            // Two held sources disagreeing on an instant: the sealed rule (PublishedAtUtc = acceptanceDateTime) cannot
                            // pick one, so the accession is treated as UNTIMED (it may refuse, never decide). Both values are recorded.
                            if (accepted.TryGetValue(acc[i], out var held) && held != t) { instantDisagreements++; disagreements[acc[i]] = (held, t, sha); }
                            else { accepted.TryAdd(acc[i], t); }
                        }
                    }
                }
                catch (JsonException) { profilesBad++; }
            }
        }

        foreach (var k in docs.Keys.ToList())
        {
            var at = accepted[docs[k].Accession];
            docs[k] = disagreements.TryGetValue(docs[k].Accession, out var dis)
                ? docs[k] with { AcceptedAtUtc = null, FilingDate = EasternDate(dis.Manifest < dis.Submissions ? dis.Manifest : dis.Submissions) }
                : docs[k] with { AcceptedAtUtc = at, FilingDate = EasternDate(at) };
        }

        // 2. DOM-4 cover-page documents (filing date from the held pointer; acceptance from the maps above, else date-only).
        foreach (var name in new[] { "security-identity-evidence-dom4a.json", "security-identity-evidence-dom4b.json", "security-identity-evidence-dom4f.json" })
        {
            using var d = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", name)));
            foreach (var (cik, e) in EvidenceDocuments(d.RootElement, null))
            {
                var ck = Cik10(cik);
                if (!ciks.Contains(ck)) { continue; }
                var accession = e.GetProperty("Accession").GetString()!;
                var sha = e.GetProperty("SourceDocumentSha256").GetString()!;
                dom4References++;
                if (!dom4Seen.Add(sha)) { dom4Repeated++; } else { dom4Distinct++; if (docs.ContainsKey(sha)) { dom4AlreadyAnnual++; } }
                docs.TryAdd(sha, new Doc(ck, accession, sha, DateOnly.ParseExact(e.GetProperty("FilingDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    accepted.TryGetValue(accession, out var t) && !disagreements.ContainsKey(accession) ? t : null, "dom4:" + name));
            }
        }

        // 3. Extract 12(b) facts from every held, re-hashed document.
        var facts = new List<(string Cik, IcfTitleFact Fact)>();
        var conflicted = new List<(string Cik, IcfDocumentRefusal Doc)>();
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
            if (reading.Conflicted) { conflicted.Add((doc.Cik, new IcfDocumentRefusal(doc.AcceptedAtUtc, doc.FilingDate, doc.Accession, doc.Sha256))); }
            var perSymbol = reading.Claims.GroupBy(c => c.TradingSymbol, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            facts.AddRange(reading.Claims.Select(c => (doc.Cik, new IcfTitleFact(c.TradingSymbol, c.SecurityTitle, doc.AcceptedAtUtc, doc.FilingDate, doc.Accession, doc.Sha256, verified, perSymbol[c.TradingSymbol]))));
        }

        // 4. Issuer statements (C8), each verified: re-hash and exact phrase.
        var statements = new Dictionary<string, List<IcfIssuerStatement>>(StringComparer.Ordinal);
        using (var st = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "reference", "icf-issuer-statements-1.json"))))
        {
            foreach (var s in st.RootElement.GetProperty("Statements").EnumerateArray())
            {
                var sha = s.GetProperty("Sha256").GetString()!;
                var bytes = File.Exists(ObjectPath(root, sha)) ? await File.ReadAllBytesAsync(ObjectPath(root, sha)) : [];
                var text = Spaces().Replace(Tags().Replace(System.Net.WebUtility.HtmlDecode(Encoding.UTF8.GetString(Inflate(bytes))), " "), " ");
                var ok = bytes.Length > 0 && Hex(bytes) == sha && text.Contains(s.GetProperty("ExactPhrase").GetString()!, StringComparison.Ordinal);
                output.WriteLine($"issuer statement {s.GetProperty("Cik").GetString()} {s.GetProperty("Status").GetString()}: verified={ok}");
                statements.TryAdd(Cik10(s.GetProperty("Cik").GetString()!), []);
                statements[Cik10(s.GetProperty("Cik").GetString()!)].Add(new IcfIssuerStatement(Enum.Parse<IssuerStatus>(s.GetProperty("Status").GetString()!), DateTime.Parse(s.GetProperty("AcceptedAtUtc").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal), sha, ok));
            }
        }

        // 5. Decide all 55.
        var decisions = v1.Securities.Select(s =>
        {
            var cik = companyCik.GetValueOrDefault(s.CompanyId);
            var ids = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker && i.SourceId == "sec-edgar")
                .Select(i => new IcfBoundIdentifier(i.Value, i.ValidFrom, i.ValidTo, RouteApproved: true)).ToList();
            var own = cik is null ? [] : facts.Where(f => f.Cik == cik).Select(f => f.Fact).ToList();
            return InstrumentClassificationEngine.Decide(new IcfInput(s.SecurityId, ids, own, cik is null ? [] : statements.GetValueOrDefault(cik) ?? [], false, cutoff,
                cik is null ? [] : conflicted.Where(x => x.Cik == cik).Select(x => x.Doc).ToList()));
        }).OrderBy(d => d.SecurityId).ToList();

        var digest = InstrumentClassificationEngine.DeclarationDigest(cutoff, decisions);
        var label = v1.Securities.ToDictionary(s => s.SecurityId, s => s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker).OrderByDescending(i => i.ValidFrom).Select(i => i.Value).FirstOrDefault()
            ?? s.Identifiers.Select(i => i.Value).FirstOrDefault() ?? "-");
        var json = JsonSerializer.Serialize(new
        {
            Schema = InstrumentClassificationEngine.Schema,
            RuleSet = IcfTitleGrammar.RuleSetId,
            Stage = "SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION",
            SourceSnapshotContentDigest = v1.ContentDigest,
            DeclarationCutoffUtc = cutoff.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture),
            DeclarationDigest = digest,
            Decisions = "D-ICF-1..8, D-ICF-7A Option B (issuer status gate); date-only facts never decide (ratified D-ICF-4)",
            Inputs = new { AnnualDocumentsFor55 = annualFor55, Dom4DocumentReferences = dom4References, Dom4RepeatedReferences = dom4Repeated, Dom4DistinctDocuments = dom4Distinct, Dom4AlsoInAnnual = dom4AlreadyAnnual, DocumentsConsidered = docs.Count, DocumentsRead = read, DocumentsMissing = missing, DocumentsDigestMismatch = mismatched, FactsExtracted = facts.Count, FactsWithAcceptanceInstant = facts.Count(f => f.Fact.AcceptedAtUtc is not null), ConflictedDocuments = conflicted.Count, SubmissionsProfilesRead = profilesRead, AcceptanceInstantDisagreementsRefusedAsUntimed = instantDisagreements,
                AcceptanceInstantDisagreements = disagreements.Select(x => new { Accession = x.Key, AnnualManifestUtc = x.Value.Manifest.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), ManifestSource = "declarations/shar-data-1a-business-evidence-acquisition.json", SubmissionsAcceptanceDateTime = x.Value.Submissions.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), SubmissionsObjectSha256 = x.Value.SubmissionsSha }), SubmissionsProfilesRejected = profilesBad },
            Totals = decisions.GroupBy(d => d.PersistedClass + "|" + d.Reason).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            Records = decisions.Select(d => new
            {
                SecurityId = d.SecurityId.ToString("D"), Label = label[d.SecurityId], d.StructureCandidate, ClassLetter = d.ClassLetter?.ToString(), d.ParValue, IssuerStatus = d.IssuerStatus.ToString(),
                PersistedClass = d.PersistedClass.ToString(), d.Reason, d.TitleFormattingDrift, d.DecidingAccession, d.DecidingEvidenceSha256,
                DecidingAcceptedAtUtc = d.DecidingAcceptedAtUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), d.AdmissibleFacts, d.InIntervalFacts, CanonicalLine = d.CanonicalLine(),
            }),
        }, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        var declarationPath = Path.Combine(repo, "declarations", "reference", "instrument-classification-1.json");
        await File.WriteAllTextAsync(declarationPath, json);

        // The classified snapshot is a NEW export at a later as-of (decision-close §6.2 ordering: declaration cut-off <= as-of).
        // Production is unchanged (census 322e9554 re-verified this stage), so the rehearsal re-dates the held content.
        var v1Next = SecurityMasterSnapshot.Create(cutoff.AddHours(1).AddMinutes(1), cutoff.AddHours(1), v1.Source, v1.Companies, v1.Securities);
        var v2 = ClassificationOverlay.Apply(v1Next, decisions, cutoff);
        Assert.Null(ClassificationOverlay.Verify(v2, decisions, cutoff));
        await File.WriteAllTextAsync(Path.Combine(outDir, "security-master-snapshot-icf2.json"), v2.ToJson());
        foreach (var g in decisions.GroupBy(d => d.PersistedClass + " " + d.Reason).OrderBy(g => g.Key, StringComparer.Ordinal)) { output.WriteLine($"{g.Count(),3}  {g.Key}"); }
        output.WriteLine($"docs={docs.Count} read={read} missing={missing} mismatched={mismatched} facts={facts.Count} timed={facts.Count(f => f.Fact.AcceptedAtUtc is not null)} profiles={profilesRead}/{profilesBad} declaration={digest} v2={v2.ContentDigest}");

        // 6. Determinism: the same inputs in reverse order give the same declaration digest.
        Assert.Equal(digest, InstrumentClassificationEngine.DeclarationDigest(cutoff, Enumerable.Reverse(decisions).ToList()));
        Assert.Equal(55, decisions.Count);

        // 7. Disposable rehearsal on the run's own database: @1 then @2 bound to @1, idempotent replay, wall.
        Skip.IfNot(fixture.Available, fixture.UnavailableReason);
        await using var c = new NpgsqlConnection(fixture.ConnectionString);
        await c.OpenAsync();
        Assert.Equal(SecurityMasterImportOutcome.Imported, (await SecurityMasterImporter.ImportAsync(c, v1, cutoff.AddMinutes(10))).Outcome);
        var r2 = await SecurityMasterImporter.ImportBoundAsync(c, v2, cutoff.AddHours(1).AddMinutes(10), v1.ContentDigest);
        Assert.Equal(SecurityMasterImportOutcome.Imported, r2.Outcome);
        Assert.Equal(decisions.Count(d => d.PersistedClass == InstrumentClass.CommonEquity), r2.VersionsAppended);
        Assert.Equal(SecurityMasterImportOutcome.AlreadyImported, (await SecurityMasterImporter.ImportBoundAsync(c, v2, cutoff.AddHours(1).AddMinutes(20), v1.ContentDigest)).Outcome);
        Assert.Equal("SnapshotAsOfEqualsLatestImport", (await SecurityMasterImporter.ImportAsync(c, v1Next, cutoff.AddHours(1).AddMinutes(30))).Reason);
        Assert.Equal("SnapshotOlderThanLatestImport", (await SecurityMasterImporter.ImportAsync(c, SecurityMasterSnapshot.Create(cutoff, cutoff.AddMinutes(30), v1.Source, v1.Companies, v1.Securities), cutoff.AddHours(1).AddMinutes(30))).Reason);

        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options, new ScopedWriteAuthorization());
        var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(), new ConfigurationBuilder().Build());
        int executable = 0, classifiedBefore = 0, classifiedAfter = 0;
        foreach (var s in v1.Securities)
        {
            var after = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(s.SecurityId), KillSwitchState.Disengaged, cutoff.AddHours(2)));
            var before = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(s.SecurityId), KillSwitchState.Disengaged, cutoff.AddHours(1).AddMinutes(5)));
            executable += after.Decision == RealSecurityEligibilityDecision.Eligible ? 1 : 0;
            classifiedAfter += after.Gates.Single(g => g.Gate == RealSecurityGate.InstrumentEligibility).Reason == "ListingStatusUnknown" ? 1 : 0;
            classifiedBefore += before.Gates.Single(g => g.Gate == RealSecurityGate.InstrumentEligibility).Reason == "ListingStatusUnknown" ? 1 : 0;
            Assert.NotEqual(RealSecurityGateStatus.Pass, after.Gates.Single(g => g.Gate == RealSecurityGate.IssuerStatus).Status);
        }

        output.WriteLine($"rehearsal: wall {v1.Securities.Count} checked, {executable} executable; structure recorded after={classifiedAfter} before-ingestion={classifiedBefore}");
        Assert.Equal(0, executable);
        Assert.Equal(0, classifiedBefore); // point-in-time: before the @2 import was known, no class is visible
        Assert.Equal(decisions.Count(d => d.PersistedClass == InstrumentClass.CommonEquity), classifiedAfter);
    }
}
