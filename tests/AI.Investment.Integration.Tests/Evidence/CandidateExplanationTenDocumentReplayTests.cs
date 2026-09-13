using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Integration.Tests.Evidence;

/// <summary>
/// F8.3: the ten acquired filing documents and the 23 characterised breaches, classified under the F8.2
/// candidate-explanation contract. Read only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Gated.</strong> Set <c>AIINV_F83_REPLAY=1</c>. Every payload is read from the durable archive root, hashed
/// before and after, and a missing or altered payload fails. No database, no store, no provider, no network - this class
/// is not in the shared PostgreSQL collection. The only file written is its own report under <c>artifacts/verify</c>.
/// </para>
/// <para>
/// <strong>What it pins.</strong> SHPW's 2024-07-02 Item 1.03 is a candidate explanation, for both classifications,
/// against its 2024-07-02 → 07-03 breach and no other; QUMU has none; no other member has a document; and the answer does
/// not change with order, repetition or company binding beyond the binding itself.
/// </para>
/// </remarks>
public sealed class CandidateExplanationTenDocumentReplayTests
{
    private const string GateVariable = "AIINV_F83_REPLAY";

    private const string DurableRoot = "src/AI.Investment.Api/archive";
    private const string PointerFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/sec-8k-pointers-six-members.json";
    private const string BreachFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/gate6-breaches-six-members.json";
    private const string Report = "artifacts/verify/f8.3-candidate-explanation-replay.md";

    private const string Qumu = "0000892482";
    private const string Shpw = "0001784851";
    private const string Chapter7 = "0001628280-24-030980";

    private static readonly (string Label, string Accession, string Sha256)[] Documents =
    [
        ("QUMU", "0000892482-22-000086", "e916545f88e8315903c49015cb8ce146b7a8da201b56cddeb694666c7e3b7824"),
        ("QUMU", "0001493152-22-035853", "4e010fd3dd27162a2a7d679899e85008fccef54c7d443debf2cca5f78dccb18c"),
        ("QUMU", "0001493152-23-002750", "875f7bb9a6cbb4f3204d9e11100e00441733ad9ba3e66b388aafe31545c41c73"),
        ("QUMU", "0001493152-23-002992", "dc39320e53d68ee4c9968720156f635f4838dc089037df05881e3e9b66896c1b"),
        ("QUMU", "0001493152-23-003970", "e8985c3515938260038266ae18df6b657a5cca900ef0093a1c10faca32584776"),
        ("SHPW", "0001628280-24-013627", "ff9f56bc8604a785c817d8e4abfeb89d3ed4518ae7522091b1d9e3b238ffa2cc"),
        ("SHPW", "0001628280-24-020860", "c8f0028da1d3ea0bc06fedd0ae829fa9eb34377d42702cbd32f5a93aaaaa9332"),
        ("SHPW", "0001628280-24-025193", "afe07b7db5335b7cbc691c4a1c2294d84d5b0d75f4ac280d360a1a70d1a26142"),
        ("SHPW", "0001628280-24-028284", "1051784da2810aee8f667ba5e27131c2628addbaef8e35aac4966d0bec0d7774"),
        ("SHPW", Chapter7, "ecec377cb0715c9a4654c895159256d7f3972526267b4910858be90a5067e80e"),
    ];

    [SkippableFact]
    public void The_ten_documents_yield_one_candidate_explanation_pair_for_the_shpw_bankruptcy_breach_and_none_for_qumu()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The candidate-explanation replay is off. Set {GateVariable}=1 to run it. It reads only.");

        var root = RawArchiveRoot.Anchor();
        var filings = HeldFilings(root);
        var breaches = HeldBreaches(root);
        var now = new DateTime(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);
        var companies = new[]
        {
            Company.Create(CompanyId.New(), "Qumu Corp", now, cik: Cik.Create(Qumu)),
            Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", now, cik: Cik.Create(Shpw)),
        };

        var parsed = new List<FilingDocumentEvidence>();

        foreach (var document in Documents)
        {
            var path = Path.Combine(root, DurableRoot, document.Sha256[..2], document.Sha256[2..4], document.Sha256 + ".bin");

            Assert.True(File.Exists(path), $"Payload {document.Sha256} is not at {path}. The gate is open, so a missing payload fails.");

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(document.Sha256, Hex(bytes));

            var result = SecFilingDocumentEvidenceParser.Parse(filings[document.Accession], ContentHash.Create(document.Sha256), bytes);

            Assert.True(result.IsParsed, $"{document.Accession} refused: {result.Refusal}");
            Assert.Equal(document.Sha256, Hex(File.ReadAllBytes(path)));

            parsed.Add(result.Evidence!);
        }

        Assert.Equal(23, breaches.Count);

        // ---------- bound by exact CIK ----------

        var bound = parsed.Select(e => (e, CompanyCikLinkage.Link(e, companies))).ToList();
        var set = CandidateExplanationClassifier.Classify(breaches.Select(b => b.Breach), bound);

        Assert.Empty(set.ConflictingDocuments);
        Assert.Equal((1 + 15) * 5 * 2, set.Classifications.Count);
        Assert.All(set.Classifications, c => Assert.True(c.CompanyLink.IsResolved));

        var candidates = set.Classifications.Where(c => c.IsCandidateExplanation).ToList();
        var shpwBankruptcyBreach = breaches.Single(b => b.Label == "SHPW" && b.Breach.Interval.From == new DateOnly(2024, 7, 2)).Breach;

        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, c =>
        {
            Assert.Equal(shpwBankruptcyBreach.Id, c.BreachId);
            Assert.Equal(Chapter7, c.Document.AccessionNumber);
            Assert.Equal("1.03", c.ItemCode);
            Assert.Equal([(TemporalDateRole.EventDate, new DateOnly(2024, 7, 2))], c.Temporal!.DatesUsed);
        });
        Assert.Equal(
            [StatementClassification.CessationOfOperations, StatementClassification.BankruptcyPetition],
            candidates.Select(c => c.Classification));

        var qumuBreaches = breaches.Where(b => b.Label == "QUMU").Select(b => b.Breach.Id).ToHashSet();
        var ofQumu = set.Classifications.Where(c => qumuBreaches.Contains(c.BreachId)).ToList();

        Assert.Equal(10, ofQumu.Count);
        Assert.All(ofQumu, c => Assert.Equal(CandidateExplanationStatus.NoAdmissibleStatement, c.Status));

        var otherMembers = breaches.Where(b => b.Label is not ("QUMU" or "SHPW")).Select(b => b.Breach.Id).ToHashSet();
        Assert.Equal(7, otherMembers.Count);
        Assert.DoesNotContain(set.Classifications, c => otherMembers.Contains(c.BreachId));

        // The same Item 1.03 against every other SHPW breach is evidence only: outside the interval.
        Assert.All(
            set.Classifications.Where(c => c.Document.AccessionNumber == Chapter7 && c.BreachId != shpwBankruptcyBreach.Id),
            c => Assert.Equal(CandidateExplanationStatus.OutsideInterval, c.Status));

        // Every candidate sits on an S4 correspondence of the same item; S4 is necessary and not sufficient (QUMU 5.03).
        var chapter7 = parsed.Single(e => e.Key.AccessionNumber == Chapter7);
        var s4 = BreachEvidenceLinker.Evidence(shpwBankruptcyBreach, chapter7, CompanyCikLinkage.Link(chapter7, companies));
        Assert.Equal(BreachEvidenceState.TemporallyLinked, s4.Single(l => l.ItemCode == "1.03").State);

        var merger = parsed.Single(e => e.Key.AccessionNumber == "0001493152-22-035853");
        var qumuBreach = breaches.Single(b => b.Label == "QUMU").Breach;
        Assert.Contains(
            BreachEvidenceLinker.Evidence(qumuBreach, merger, CompanyCikLinkage.Link(merger, companies)),
            l => l.ItemCode == "5.03" && l.State == BreachEvidenceState.TemporallyLinked);

        // ---------- order, repetition ----------

        var reversed = CandidateExplanationClassifier.Classify(
            breaches.Select(b => b.Breach).Reverse().Concat(breaches.Select(b => b.Breach)),
            bound.AsEnumerable().Reverse().Concat(bound));

        Assert.Equal(Canonical(set), Canonical(reversed));

        // ---------- no company held ----------

        var unbound = CandidateExplanationClassifier.Classify(
            breaches.Select(b => b.Breach),
            parsed.Select(e => (e, CompanyCikLinkage.Link(e, Array.Empty<Company>()))));

        Assert.Equal(set.Classifications.Count, unbound.Classifications.Count);
        Assert.All(unbound.Classifications, c => Assert.Equal(CandidateExplanationStatus.CompanyNotBound, c.Status));

        // ---------- report ----------

        var report = new StringBuilder();
        report.AppendLine("# F8.3 — candidate-explanation replay");
        report.AppendLine();
        report.AppendLine(Inv($"Rule `{CandidateExplanationClassifier.RuleId}@{CandidateExplanationClassifier.RuleVersion}` · vocabulary `{CandidateExplanationClassifier.VocabularyId}` · decision `{CandidateExplanationClassifier.DecisionDigest}` · parser `{SecFilingDocumentEvidenceParser.ParserId}` · archive `{DurableRoot}` read only · no database, no network."));
        report.AppendLine();
        report.AppendLine(Inv($"Documents 10 (hashes verified before and after) · breaches 23 · classifications {set.Classifications.Count} · conflicting documents {set.ConflictingDocuments.Count} · candidate explanations **{candidates.Count}** · no-company pass: candidates {unbound.Classifications.Count(c => c.IsCandidateExplanation)}."));
        report.AppendLine();
        report.AppendLine("## Status by member and classification (companies bound by exact CIK)");
        report.AppendLine();
        report.AppendLine("| Member | Classification | Status | Count |");
        report.AppendLine("|---|---|---|---:|");

        foreach (var row in set.Classifications
            .GroupBy(c => (Member: c.Document.Cik == Qumu ? "QUMU" : "SHPW", c.Classification, c.Status))
            .OrderBy(g => g.Key.Member, StringComparer.Ordinal).ThenBy(g => g.Key.Classification).ThenBy(g => g.Key.Status))
        {
            report.AppendLine(Inv($"| {row.Key.Member} | {row.Key.Classification} | {row.Key.Status} | {row.Count()} |"));
        }

        report.AppendLine();
        report.AppendLine("Members with no acquired document (no classification): LGIQ 3, NGM 1, ONEM 1, SDC 2 breaches.");
        report.AppendLine();
        report.AppendLine("## Candidate explanations");
        report.AppendLine();

        foreach (var candidate in candidates)
        {
            report.AppendLine("```");
            report.AppendLine(candidate.CanonicalOutput);
            report.AppendLine("```");
            report.AppendLine();
        }

        report.AppendLine("## Item 1.03 against every SHPW breach");
        report.AppendLine();
        report.AppendLine("| Breach | Classification | Status | Dates used |");
        report.AppendLine("|---|---|---|---|");

        foreach (var c in set.Classifications.Where(c => c.Document.AccessionNumber == Chapter7))
        {
            var breach = breaches.Single(b => b.Breach.Id == c.BreachId).Breach;
            report.AppendLine(Inv($"| {Date(breach.Interval.From)} → {Date(breach.Interval.To)} | {c.Classification} | {c.Status} | {string.Join(", ", c.Temporal?.DatesUsed.Select(d => d.Role + " " + Date(d.Date)) ?? [])} |"));
        }

        report.AppendLine();
        report.AppendLine("A candidate explanation is interpretation metadata: not a breach state, not S5a/S5b/S6, not a cause, and it changes no Gate-6 input or result.");

        Directory.CreateDirectory(Path.Combine(root, "artifacts", "verify"));
        File.WriteAllText(Path.Combine(root, Report), report.ToString());
    }

    private static string Canonical(CandidateExplanationSet set) =>
        string.Join("\n---\n", set.Classifications.Select(c => c.CanonicalOutput))
        + "\nconflicts=" + string.Join(',', set.ConflictingDocuments.Select(d => d.Identifier));

    private static Dictionary<string, FilingPointer> HeldFilings(string root)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, PointerFixture)));

        return fixture.RootElement.GetProperty("Pointers").EnumerateArray()
            .Select(p => FilingPointer.Parse(
                p.GetProperty("Cik").GetString(),
                p.GetProperty("AccessionNumber").GetString(),
                p.GetProperty("PrimaryDocument").GetString(),
                p.GetProperty("Form").GetString(),
                p.GetProperty("FilingDate").GetString(),
                p.GetProperty("ReportDate").GetString(),
                p.GetProperty("AcceptanceDateTime").GetString(),
                p.GetProperty("Items").GetString()))
            .Where(p => p.IsEligible)
            .ToDictionary(p => p.Filing!.Key.AccessionNumber, p => p.Filing!, StringComparer.Ordinal);
    }

    private static List<(string Label, BreachReference Breach)> HeldBreaches(string root)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, BreachFixture)));

        return fixture.RootElement.GetProperty("Breaches").EnumerateArray()
            .Select(b => (
                b.GetProperty("Label").GetString()!,
                new BreachReference(
                    b.GetProperty("Cik").GetString()!,
                    b.GetProperty("SeriesKey").GetString()!,
                    ContentHash.Create(b.GetProperty("SeriesPayloadSha256").GetString()!),
                    DateOnly.Parse(b.GetProperty("From").GetString()!, CultureInfo.InvariantCulture),
                    DateOnly.Parse(b.GetProperty("To").GetString()!, CultureInfo.InvariantCulture))))
            .ToList();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
