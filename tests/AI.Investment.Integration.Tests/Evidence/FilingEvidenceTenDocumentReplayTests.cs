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
/// The ten acquired filing documents, read back from the archive and parsed twice. Read only.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Gated, because the evidence lives in the archive rather than the repository.</strong> Six of
/// the ten payloads are in the durable archive root and four are in the API test assembly's build output,
/// where F6l found them. Set <c>AIINV_F6W_REPLAY=1</c> to run. When the gate is open a missing or altered
/// payload fails the replay rather than skipping it: an evidence replay that quietly found nothing would be
/// the hollow result the gate exists to prevent.
/// </para>
/// <para>
/// <strong>Nothing is written to the archive.</strong> Bytes are read with <see cref="File.ReadAllBytes"/>
/// and hashed before and after parsing. No store, no sidecar, no database, no provider, no network. The
/// only file written is the replay report under <c>artifacts/verify</c>.
/// </para>
/// </remarks>
public sealed class FilingEvidenceTenDocumentReplayTests
{
    private const string GateVariable = "AIINV_F6W_REPLAY";

    private const string DurableRoot = "src/AI.Investment.Api/archive";
    private const string TestOutputRoot = "tests/AI.Investment.Api.Tests/bin/Release/net8.0/archive";
    private const string PointerFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/sec-8k-pointers-six-members.json";
    private const string BreachFixture = "tests/AI.Investment.Application.UnitTests/Evidence/Data/gate6-breaches-six-members.json";
    private const string Report = "artifacts/verify/f6w-ten-document-replay.md";

    /// <summary>The ten documents: CIK, accession, primary document, payload SHA-256, archive root.</summary>
    private static readonly (string Label, string Cik, string Accession, string Document, string Sha256, string Root)[] Documents =
    [
        ("QUMU", "0000892482", "0000892482-22-000086", "qumu-20221027.htm", "e916545f88e8315903c49015cb8ce146b7a8da201b56cddeb694666c7e3b7824", TestOutputRoot),
        ("QUMU", "0000892482", "0001493152-22-035853", "form8-k.htm", "4e010fd3dd27162a2a7d679899e85008fccef54c7d443debf2cca5f78dccb18c", TestOutputRoot),
        ("QUMU", "0000892482", "0001493152-23-002750", "form8-k.htm", "875f7bb9a6cbb4f3204d9e11100e00441733ad9ba3e66b388aafe31545c41c73", TestOutputRoot),
        ("QUMU", "0000892482", "0001493152-23-002992", "form8-k.htm", "dc39320e53d68ee4c9968720156f635f4838dc089037df05881e3e9b66896c1b", DurableRoot),
        ("QUMU", "0000892482", "0001493152-23-003970", "form8-k.htm", "e8985c3515938260038266ae18df6b657a5cca900ef0093a1c10faca32584776", TestOutputRoot),
        ("SHPW", "0001784851", "0001628280-24-013627", "shpw-20240328.htm", "ff9f56bc8604a785c817d8e4abfeb89d3ed4518ae7522091b1d9e3b238ffa2cc", DurableRoot),
        ("SHPW", "0001784851", "0001628280-24-020860", "shpw-20240507.htm", "c8f0028da1d3ea0bc06fedd0ae829fa9eb34377d42702cbd32f5a93aaaaa9332", DurableRoot),
        ("SHPW", "0001784851", "0001628280-24-025193", "shpw-20240522.htm", "afe07b7db5335b7cbc691c4a1c2294d84d5b0d75f4ac280d360a1a70d1a26142", DurableRoot),
        ("SHPW", "0001784851", "0001628280-24-028284", "shpw-20240610.htm", "1051784da2810aee8f667ba5e27131c2628addbaef8e35aac4966d0bec0d7774", DurableRoot),
        ("SHPW", "0001784851", "0001628280-24-030980", "shpw-20240702.htm", "ecec377cb0715c9a4654c895159256d7f3972526267b4910858be90a5067e80e", DurableRoot),
    ];

    [SkippableFact]
    public void The_ten_documents_parse_reproducibly_from_unchanged_bytes_and_link_without_resolving()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The ten-document replay is off. Set {GateVariable}=1 to run it. It reads only.");

        var root = RawArchiveRoot.Anchor();
        var filings = HeldFilings(root);
        var breaches = HeldBreaches(root);
        var now = new DateTime(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);
        var companies = new[]
        {
            Company.Create(CompanyId.New(), "Qumu Corp", now, cik: Cik.Create("0000892482")),
            Company.Create(CompanyId.New(), "Shapeways Holdings, Inc.", now, cik: Cik.Create("0001784851")),
        };

        var report = new StringBuilder();
        report.AppendLine("# F6w — ten-document replay");
        report.AppendLine();
        report.AppendLine(Inv($"Parser `{SecFilingDocumentEvidenceParser.ParserId}` · contract `{GateSixResolutionContract.Digest}` · read only, no network, no database, no archive write."));
        report.AppendLine();
        report.AppendLine("| # | Member | Accession | Bytes | SHA-256 verified before/after | Parse 1 = Parse 2 | Fact-set digest | Cover CIK = subject | Classes | Items (index) | Items (headings) |");
        report.AppendLine("|---|---|---|---:|---|---|---|---|---|---|---|");

        var parsed = new List<(string Label, FilingDocumentEvidence Evidence)>();
        var index = 0;

        foreach (var document in Documents)
        {
            index++;
            var path = Path.Combine(root, document.Root, document.Sha256[..2], document.Sha256[2..4], document.Sha256 + ".bin");

            Assert.True(File.Exists(path), $"Payload {document.Sha256} is not at {path}. The gate is open, so a missing payload fails.");

            var before = File.ReadAllBytes(path);
            Assert.Equal(document.Sha256, Hex(before));

            var filing = filings[document.Accession];
            var expected = ContentHash.Create(document.Sha256);

            var first = SecFilingDocumentEvidenceParser.Parse(filing, expected, before);
            var second = SecFilingDocumentEvidenceParser.Parse(filing, expected, File.ReadAllBytes(path));

            Assert.True(first.IsParsed, $"{document.Accession} refused: {first.Refusal}");
            Assert.Equal(first.Evidence!.FactSetDigest, second.Evidence!.FactSetDigest);
            Assert.Equal(first.Evidence.Facts, second.Evidence.Facts);
            Assert.Equal(document.Sha256, first.Evidence.DocumentHash.Value);

            var after = File.ReadAllBytes(path);
            Assert.Equal(document.Sha256, Hex(after));

            var evidence = first.Evidence;
            parsed.Add((document.Label, evidence));

            report.AppendLine(Inv(
                $"| {index} | {document.Label} | `{document.Accession}` | {before.Length} | yes / yes | yes | `{evidence.FactSetDigest.Value}` | {(evidence.Cover.CentralIndexKey == document.Cik ? "yes" : "NO")} | {evidence.RegisteredClasses.Count} | {string.Join(", ", filing.Items)} | {string.Join(", ", evidence.Items.Select(i => i.Code))} |"));
        }

        // ---------- what the documents state, pinned against F6q and F6s ----------

        FilingDocumentEvidence Doc(string accession) => parsed.Single(p => p.Evidence.Key.AccessionNumber == accession).Evidence;
        ItemEvidence Item(string accession, string code) => Doc(accession).Items.Single(i => i.Code == code);

        Assert.All(parsed, p => Assert.Equal(p.Evidence.Key.Cik, p.Evidence.Cover.CentralIndexKey));
        Assert.All(parsed, p => Assert.Equal(p.Evidence.Filing.ReportDate, p.Evidence.Cover.DocumentPeriodEndDate));
        Assert.All(parsed.Where(p => p.Label == "QUMU"), p => Assert.Single(p.Evidence.RegisteredClasses));
        Assert.All(parsed.Where(p => p.Label == "SHPW"), p => Assert.Equal(["SHPW", "SHPWW"], p.Evidence.RegisteredClasses.Select(c => c.TradingSymbol)));
        Assert.All(parsed, p => Assert.All(p.Evidence.Filing.Items.Where(code => code != "9.01"), code => Assert.Contains(code, p.Evidence.Items.Select(i => i.Code))));

        var chapter7 = Item("0001628280-24-030980", "1.03");
        Assert.Equal(new DateOnly(2024, 7, 2), chapter7.EventDate);
        Assert.Contains(chapter7.Statements, s => s.Classification == StatementClassification.CessationOfOperations);
        Assert.Contains(chapter7.Statements, s => s.Classification == StatementClassification.BankruptcyPetition);

        var delinquency = Item("0001628280-24-025193", "3.01");
        Assert.Equal(new DateOnly(2024, 5, 22), delinquency.EventDate);
        Assert.Contains(delinquency.Statements, s => s.Classification == StatementClassification.ListingDelinquencyNotice);
        Assert.Contains(delinquency.Statements, s => s.Classification == StatementClassification.NoImmediateEffectOnListing);

        var form25 = Item("0001493152-23-003970", "3.01");
        Assert.Contains(form25.Statements, s => s.Classification == StatementClassification.ListingRemovalInitiated);
        Assert.Contains(form25.EffectiveDates, e => e.Date == new DateOnly(2023, 2, 8) && e.Qualifier == EffectiveDateQualifier.AfterCloseOfTrading);

        var bidPrice = Item("0001493152-23-002750", "3.01");
        Assert.Contains(bidPrice.Statements, s => s.Classification == StatementClassification.ListingDelinquencyNotice);
        Assert.Null(bidPrice.EventDate);

        var merger = Item("0001493152-22-035853", "1.01");
        Assert.Null(merger.EventDate);
        Assert.Contains(new DateOnly(2022, 12, 17), merger.StatedDates);

        // ---------- every parsed statement stays evidence ----------

        foreach (var (_, evidence) in parsed)
        {
            foreach (var statement in evidence.Items.SelectMany(i => i.Statements))
            {
                Assert.False(ListingEventCandidateRule.Validate(new ListingEventCandidate(
                    AI.Investment.Domain.Securities.SecurityId.New(),
                    AI.Investment.Domain.Securities.VenueId.Create("XNAS"),
                    AI.Investment.Domain.Securities.ListingStatus.Removed,
                    new DateOnly(2023, 2, 8),
                    ListingEventCandidateRule.BasisOf(statement.Classification),
                    AI.Investment.Domain.Sources.SourceAuthority.Primary,
                    evidence.DocumentHash)).IsAccepted);
            }
        }

        // ---------- breach links: correspondence, never resolution ----------

        report.AppendLine();
        report.AppendLine("## Breach evidence links (QUMU and SHPW breaches × their documents)");
        report.AppendLine();
        report.AppendLine("| Breach | Document | Item | Company | Temporal | Dates used | State |");
        report.AppendLine("|---|---|---|---|---|---|---|");

        var links = new List<BreachEvidenceLink>();

        foreach (var (breachLabel, breach) in breaches.Where(b => b.Label is "QUMU" or "SHPW"))
        {
            foreach (var (label, evidence) in parsed.Where(p => p.Label == breachLabel))
            {
                foreach (var link in BreachEvidenceLinker.Evidence(breach, evidence, CompanyCikLinkage.Link(evidence, companies)))
                {
                    links.Add(link);

                    if (link.State == BreachEvidenceState.TemporallyLinked)
                    {
                        report.AppendLine(Inv(
                            $"| {label} {Date(breach.Interval.From)}→{Date(breach.Interval.To)} | `{evidence.Key.AccessionNumber}` | {link.ItemCode} | {(link.CompanyLink!.IsResolved ? "bound" : link.CompanyLink.Failure.ToString())} | {link.Temporal.Correspondence} | {string.Join(", ", link.Temporal.DatesUsed.Select(d => d.Role + " " + Date(d.Date)))} | **{link.State}** |"));
                    }
                }
            }
        }

        var linked = links.Where(l => l.State == BreachEvidenceState.TemporallyLinked).ToList();

        Assert.Contains(linked, l => l.Document.AccessionNumber == "0001628280-24-030980" && l.ItemCode == "1.03");
        Assert.Contains(linked, l => l.Document.AccessionNumber == "0001493152-22-035853" && l.ItemCode == "5.03");
        Assert.DoesNotContain(linked, l => l.Document.AccessionNumber == "0001493152-22-035853" && l.ItemCode == "1.01");
        Assert.All(links, l => Assert.True(l.State <= BreachEvidenceState.TemporallyLinked));

        report.AppendLine();
        report.AppendLine(Inv($"Links computed: **{links.Count}** · temporally linked (S4): **{linked.Count}** · resolved: **0** (no state can express it)."));
        report.AppendLine();
        report.AppendLine("## Per-document items");
        report.AppendLine();

        foreach (var (label, evidence) in parsed)
        {
            report.AppendLine(Inv($"### {label} `{evidence.Key.AccessionNumber}` — report date {Date(evidence.Filing.ReportDate)}, filed {Date(evidence.Filing.FilingDate)}"));
            report.AppendLine();

            foreach (var row in evidence.RegisteredClasses)
            {
                report.AppendLine(Inv($"- 12(b): \"{row.Title}\" · symbol `{row.TradingSymbol}` · {row.ExchangeName} · {row.ClassMember ?? "no class member"}"));
            }

            foreach (var item in evidence.Items)
            {
                report.AppendLine(Inv(
                    $"- Item {item.Code} {item.Category} · event date {Date(item.EventDate)} · stated [{string.Join(", ", item.StatedDates.Select(d => Date(d)))}] · effective [{string.Join(", ", item.EffectiveDates.Select(e => Date(e.Date) + " " + e.Qualifier))}] · statements [{string.Join(", ", item.Statements.Select(s => s.Classification))}]"));
            }

            report.AppendLine();
        }

        Directory.CreateDirectory(Path.Combine(root, "artifacts", "verify"));
        File.WriteAllText(Path.Combine(root, Report), report.ToString());
    }

    [SkippableFact]
    public void The_pointer_fixture_equals_the_rows_read_back_from_the_archived_submissions_payloads()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The fixture parity check is off. Set {GateVariable}=1 to run it. It reads only.");

        var root = RawArchiveRoot.Anchor();

        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, PointerFixture)));

        var expected = fixture.RootElement.GetProperty("Pointers").EnumerateArray().Select(p => p.GetRawText()).ToList();
        var actual = new List<(string Cik, string Accession, string Json)>();

        foreach (var source in fixture.RootElement.GetProperty("Sources").EnumerateArray())
        {
            var sha = source.GetProperty("SubmissionsPayloadSha256").GetString()!;
            var path = Path.Combine(root, TestOutputRoot, sha[..2], sha[2..4], sha + ".bin");
            var bytes = File.ReadAllBytes(path);

            Assert.Equal(sha, Hex(bytes));

            using var payload = JsonDocument.Parse(bytes);
            var cik = payload.RootElement.GetProperty("cik").GetString()!;
            var recent = payload.RootElement.GetProperty("filings").GetProperty("recent");
            string At(string column, int i) => recent.GetProperty(column)[i].GetString()!;

            for (var i = 0; i < recent.GetProperty("accessionNumber").GetArrayLength(); i++)
            {
                if (!At("form", i).StartsWith("8-K", StringComparison.Ordinal))
                {
                    continue;
                }

                var row = new Dictionary<string, string>
                {
                    ["Cik"] = cik,
                    ["AccessionNumber"] = At("accessionNumber", i),
                    ["Form"] = At("form", i),
                    ["FilingDate"] = At("filingDate", i),
                    ["ReportDate"] = At("reportDate", i),
                    ["AcceptanceDateTime"] = At("acceptanceDateTime", i),
                    ["Items"] = At("items", i),
                    ["PrimaryDocument"] = At("primaryDocument", i),
                };

                actual.Add((cik, row["AccessionNumber"], JsonSerializer.Serialize(row)));
            }
        }

        var normalisedExpected = expected.Select(e => JsonSerializer.Serialize(JsonSerializer.Deserialize<Dictionary<string, string>>(e))).ToList();
        var ordered = actual.OrderBy(a => a.Cik, StringComparer.Ordinal).ThenBy(a => a.Accession, StringComparer.Ordinal).Select(a => a.Json).ToList();

        Assert.Equal(normalisedExpected, ordered);
    }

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
