using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AI.Investment.Tools.Dom4fIdentity;

/// <summary>One historical split candidate, joined to the sealed universe and the identity gate.</summary>
internal sealed record Candidate(
    string VendorSymbol,
    DateOnly EventDate,
    bool Resolved,
    bool InSealedUniverse,
    string? MemberCik)
{
    internal string Key => string.Create(CultureInfo.InvariantCulture, $"{VendorSymbol}|{EventDate:yyyy-MM-dd}");
}

/// <summary>One archived filing document this stage may read, named by a held pointer.</summary>
internal sealed record HeldDocument(
    string Cik,
    string Accession,
    string Document,
    string Form,
    DateOnly FilingDate,
    string Sha256,
    string RelativeObjectPath,
    string Stage);

/// <summary>One sealed-universe member whose split candidates the identity gate refused.</summary>
internal sealed record MemberGap(
    string VendorSymbol,
    string VendorTicker,
    string Cik,
    string IssuerName,
    IReadOnlyList<DateOnly> UnresolvedEvents,
    string PriorOutcome,
    string? PriorRefusalDetail,
    string? PriorContinuityOutcome,
    string? IssuerStatedSymbolAtAnchors,
    IReadOnlyList<HeldDocument> HeldDocuments);

/// <summary>
/// The Gate 6-relevant identity gap, derived from the declarations rather than from any report.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two coverage questions, kept apart.</strong> The global corpus is 95 candidates and the
/// sealed-universe subset is whatever the join says it is. Reporting one number for both is how a
/// stage talks itself into believing a cutover is closer than it is, so both are computed here and
/// neither is allowed to stand in for the other.
/// </para>
/// <para>
/// <strong>Membership is by the universe's own symbol rule.</strong> A member's vendor symbol is
/// <c>AcquisitionPlanning.SymbolFor(ticker)</c> - the ticker upper-cased with <c>.US</c> appended
/// unless it already carries a suffix. That rule lives in the test assembly, so it is restated here
/// as the two operations it is, and a test asserts this derivation agrees with
/// <c>GateSixMembership</c> member for member.
/// </para>
/// </remarks>
internal static class Gap
{
    internal const string LandingDeclaration = "declarations/corporate-action-landing-dom4d.json";

    internal const string SplitCorpus = "declarations/split-candidate-corpus-2021-2026.json";

    internal const string UniverseIdentity = "artifacts/universe/identity-sample400.json";

    internal const string Dom4aEvidence = "declarations/security-identity-evidence-dom4a.json";

    internal const string Dom4bEvidence = "declarations/security-identity-evidence-dom4b.json";

    internal const string Dom4cEvidence = "declarations/security-identity-continuity-evidence-dom4c.json";

    internal const string Manifest = "declarations/raw-evidence-manifest.json";

    /// <summary>The suffix the universe's symbol rule appends to a bare ticker.</summary>
    private const string UsSuffix = ".US";

    internal static JsonElement Read(string repository, string relative)
    {
        var path = Path.Combine(repository, relative.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"The declaration {relative} is missing.", path);
        }

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    internal static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    internal static string Text(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The universe's own symbol rule, restated as its two operations.</summary>
    internal static string SymbolFor(string ticker)
    {
        var trimmed = ticker.Trim().ToUpperInvariant();

        return trimmed.Contains('.', StringComparison.Ordinal) ? trimmed : trimmed + UsSuffix;
    }

    /// <summary>The issuer's ticker behind a vendor symbol: the symbol without its market suffix.</summary>
    internal static string TickerOf(string vendorSymbol) =>
        vendorSymbol.EndsWith(UsSuffix, StringComparison.Ordinal)
            ? vendorSymbol[..^UsSuffix.Length]
            : vendorSymbol;

    /// <summary>Every sealed-universe member's vendor symbol, mapped to its CIK.</summary>
    internal static Dictionary<string, string> SealedUniverse(string repository)
    {
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var member in Read(repository, UniverseIdentity).GetProperty("Members").EnumerateArray())
        {
            if (!member.TryGetProperty("Ticker", out var ticker) || ticker.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var value = ticker.GetString();

            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            symbols[SymbolFor(value)] = member.GetProperty("Cik").GetString() ?? string.Empty;
        }

        return symbols;
    }

    /// <summary>All 95 candidates, each joined to the identity gate and to the sealed universe.</summary>
    internal static List<Candidate> Candidates(string repository)
    {
        var landing = Read(repository, LandingDeclaration);
        var sealedUniverse = SealedUniverse(repository);

        var resolved = landing.GetProperty("Entries").EnumerateArray()
            .Select(entry => string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.GetProperty("VendorSymbol").GetString()}|{entry.GetProperty("EffectiveDate").GetString()}"))
            .ToHashSet(StringComparer.Ordinal);

        var candidates = new List<Candidate>();

        foreach (var entry in Read(repository, SplitCorpus).GetProperty("Candidates").EnumerateArray())
        {
            var symbol = entry.GetProperty("VendorSymbol").GetString()!;
            var date = Date(entry.GetProperty("EventDate").GetString()!);
            var key = string.Create(CultureInfo.InvariantCulture, $"{symbol}|{date:yyyy-MM-dd}");

            candidates.Add(new Candidate(
                symbol,
                date,
                resolved.Contains(key),
                sealedUniverse.ContainsKey(symbol),
                sealedUniverse.TryGetValue(symbol, out var cik) ? cik : null));
        }

        return [.. candidates.OrderBy(entry => entry.VendorSymbol, StringComparer.Ordinal).ThenBy(entry => entry.EventDate)];
    }

    /// <summary>Document names, recovered from the manifest by content hash.</summary>
    /// <remarks>
    /// The evidence declarations record an accession and a hash but not the document within it; the
    /// manifest records <c>cik|accession|document</c> as the object's subject. Reading the name from
    /// there rather than reconstructing it keeps the pointer the acquisition actually used.
    /// </remarks>
    internal static Dictionary<string, (string Cik, string Accession, string Document)> DocumentNames(string repository)
    {
        var names = new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in Read(repository, Manifest).GetProperty("Objects").EnumerateArray())
        {
            if (entry.GetProperty("PayloadKind").GetString() != "RegulatoryFilingDocuments")
            {
                continue;
            }

            var subject = entry.GetProperty("Subject").GetString() ?? string.Empty;
            var parts = subject.Split('|');

            if (parts.Length != 3)
            {
                continue;
            }

            names[entry.GetProperty("Sha256").GetString()!] = (parts[0], parts[1], parts[2]);
        }

        return names;
    }

    /// <summary>The held SEC submissions index for each CIK, by content hash.</summary>
    internal static Dictionary<string, string> Submissions(string repository)
    {
        var byCik = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var entry in Read(repository, Manifest).GetProperty("Objects").EnumerateArray())
        {
            if (entry.GetProperty("PayloadKind").GetString() != "CompanyProfile")
            {
                continue;
            }

            var subject = entry.GetProperty("Subject").GetString();

            if (string.IsNullOrWhiteSpace(subject) || subject.Contains('|', StringComparison.Ordinal))
            {
                continue;
            }

            byCik[subject] = entry.GetProperty("Sha256").GetString()!;
        }

        return byCik;
    }

    /// <summary>The sealed-universe members whose candidates the gate refused, with everything held about them.</summary>
    internal static List<MemberGap> Members(string repository, IReadOnlyList<Candidate> candidates)
    {
        var documentNames = DocumentNames(repository);

        var prior = new Dictionary<string, (string Outcome, string? Detail, string? Stated, List<HeldDocument> Documents)>(
            StringComparer.Ordinal);

        var continuity = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (relative, stage) in new[] { (Dom4aEvidence, "DOM-4A"), (Dom4bEvidence, "DOM-4B"), (Dom4cEvidence, "DOM-4C") })
        {
            foreach (var claim in Read(repository, relative).GetProperty("Claims").EnumerateArray())
            {
                var symbol = claim.GetProperty("VendorSymbol").GetString()!;
                var outcome = claim.GetProperty("Outcome").GetString()!;

                if (stage == "DOM-4C")
                {
                    continuity[symbol] = outcome;
                }

                var documents = new List<HeldDocument>();

                if (claim.TryGetProperty("EvidenceDocuments", out var evidence) && evidence.ValueKind == JsonValueKind.Array)
                {
                    foreach (var document in evidence.EnumerateArray())
                    {
                        var sha = document.TryGetProperty("SourceDocumentSha256", out var hash) ? hash.GetString() : null;

                        if (string.IsNullOrWhiteSpace(sha) || !documentNames.TryGetValue(sha, out var pointer))
                        {
                            continue;
                        }

                        documents.Add(new HeldDocument(
                            pointer.Cik,
                            pointer.Accession,
                            pointer.Document,
                            document.GetProperty("Form").GetString() ?? string.Empty,
                            Date(document.GetProperty("FilingDate").GetString()!),
                            sha,
                            document.GetProperty("RelativeObjectPath").GetString()!,
                            stage));
                    }
                }

                if (prior.TryGetValue(symbol, out var held))
                {
                    held.Documents.AddRange(documents);

                    // DOM-4C's outcome is continuity, recorded separately; the instrument outcome stays.
                    if (stage != "DOM-4C")
                    {
                        prior[symbol] = (outcome, Detail(claim), Stated(claim) ?? held.Stated, held.Documents);
                    }

                    continue;
                }

                prior[symbol] = (outcome, Detail(claim), Stated(claim), documents);
            }
        }

        var members = new List<MemberGap>();

        foreach (var group in candidates
            .Where(candidate => candidate is { Resolved: false, InSealedUniverse: true })
            .GroupBy(candidate => candidate.VendorSymbol, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var symbol = group.Key;
            var record = prior.TryGetValue(symbol, out var value) ? value : ("NoPriorClaim", null, null, []);

            members.Add(new MemberGap(
                symbol,
                TickerOf(symbol),
                group.First().MemberCik ?? string.Empty,
                IssuerName(repository, symbol),
                [.. group.Select(candidate => candidate.EventDate).Order()],
                record.Item1,
                record.Item2,
                continuity.TryGetValue(symbol, out var outcome) ? outcome : null,
                record.Item3,
                [.. record.Item4
                    .GroupBy(document => document.Sha256, StringComparer.OrdinalIgnoreCase)
                    .Select(documents => documents.First())
                    .OrderBy(document => document.FilingDate)
                    .ThenBy(document => document.Accession, StringComparer.Ordinal)]));
        }

        return members;
    }

    private static string? Detail(JsonElement claim) =>
        claim.TryGetProperty("RefusalDetail", out var detail) && detail.ValueKind == JsonValueKind.String
            ? detail.GetString()
            : null;

    private static string? Stated(JsonElement claim) =>
        claim.TryGetProperty("IssuerStatedSymbolAtAnchors", out var stated) && stated.ValueKind == JsonValueKind.String
            ? stated.GetString()
            : null;

    private static string IssuerName(string repository, string symbol)
    {
        foreach (var relative in new[] { Dom4bEvidence, Dom4aEvidence, Dom4cEvidence })
        {
            foreach (var claim in Read(repository, relative).GetProperty("Claims").EnumerateArray())
            {
                if (claim.GetProperty("VendorSymbol").GetString() == symbol
                    && claim.TryGetProperty("IssuerNameAtSeal", out var name)
                    && name.ValueKind == JsonValueKind.String)
                {
                    return name.GetString()!;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>SHA-256, lower-case hex, over the UTF-8 bytes of a canonical text.</summary>
    internal static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
