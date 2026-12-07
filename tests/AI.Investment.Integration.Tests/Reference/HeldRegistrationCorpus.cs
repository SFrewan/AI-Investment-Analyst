using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Normalization;
using Xunit;

namespace AI.Investment.Integration.Tests.Reference;

internal sealed record HeldDocument(string Cik, string Accession, string Sha256, DateOnly FilingDate, DateTime? AcceptedAtUtc);

internal sealed record HeldObservation(string Cik, string Symbol, string? Exchange, DateTime? AcceptedAtUtc, DateOnly FilingDate, string Accession, string Sha256, bool Verified);

/// <summary>
/// The held 12(b) registration corpus of the 55 securities, shared by the listing assessments. Offline: tracked
/// declarations and the digest-addressed store, every object re-hashed. Its counts must equal the classification
/// declaration's recorded Inputs, so the corpus is measured, not assumed.
/// </summary>
internal sealed record HeldRegistrationCorpus(
    Dictionary<string, HeldDocument> Docs, List<HeldObservation> Observations, List<(string Cik, string Accession)> ConflictedDocs, HashSet<string> Disagreements,
    Dictionary<string, DateTime> Accepted, int Read, int Missing, int Mismatched)
{
    public static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AI-Investment-Analyst.sln"))) { d = d.Parent; }
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    public static string Cik10(string cik) => long.Parse(cik, CultureInfo.InvariantCulture).ToString("D10", CultureInfo.InvariantCulture);

    public static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    public static string ObjectPath(string root, string sha) => Path.Combine(root, "sha256", sha[..2], sha[2..4], sha + ".raw");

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

    public static async Task<HeldRegistrationCorpus> LoadAsync(string repo, string root, HashSet<string> ciks, DateTime cutoff, JsonElement inputs)
    {
        // 1-2. The same document corpus and acceptance-instant rule as InstrumentClassificationBuildTests; its counts must
        //      reproduce the declaration's recorded Inputs, so the corpus is measured, not assumed.
        var accepted = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var docs = new Dictionary<string, HeldDocument>(StringComparer.Ordinal);
        var disagreements = new HashSet<string>(StringComparer.Ordinal);
        using (var annual = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repo, "declarations", "shar-data-1a-business-evidence-acquisition.json"))))
        {
            foreach (var line in annual.RootElement.GetProperty("Documents").EnumerateArray().Select(x => x.GetString()!))
            {
                var f = line.Split('|');
                var at = DateTime.Parse(f[3], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                accepted[f[1]] = at;
                if (ciks.Contains(Cik10(f[0]))) { docs.TryAdd(f[4], new HeldDocument(Cik10(f[0]), f[1], f[4], EasternDate(at), at)); }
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
                docs.TryAdd(sha, new HeldDocument(ck, accession, sha, DateOnly.ParseExact(e.GetProperty("FilingDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    accepted.TryGetValue(accession, out var t) && !disagreements.Contains(accession) ? t : null));
            }
        }

        // 3. Read every held document: each 12(b) row's symbol and exchange name, as printed or tagged.
        var observations = new List<HeldObservation>();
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
            observations.AddRange(reading.Claims.Select(c => new HeldObservation(doc.Cik, c.TradingSymbol, c.Exchange, doc.AcceptedAtUtc, doc.FilingDate, doc.Accession, doc.Sha256, verified)));
        }

        Assert.Equal(inputs.GetProperty("DocumentsConsidered").GetInt32(), docs.Count);
        Assert.Equal(inputs.GetProperty("DocumentsRead").GetInt32(), read);
        Assert.Equal(0, missing);
        Assert.Equal(0, mismatched);
        Assert.Equal(inputs.GetProperty("FactsExtracted").GetInt32(), observations.Count);
        Assert.Equal(inputs.GetProperty("FactsWithAcceptanceInstant").GetInt32(), observations.Count(o => o.AcceptedAtUtc is not null));
        Assert.Equal(inputs.GetProperty("ConflictedDocuments").GetInt32(), conflictedDocs.Count);

        return new(docs, observations, conflictedDocs, disagreements, accepted, read, missing, mismatched);
    }
}
