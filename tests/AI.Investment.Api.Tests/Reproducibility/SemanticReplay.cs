using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Infrastructure.Normalization;
using Npgsql;

namespace AI.Investment.Api.Tests;

/// <summary>Why a semantic replay refused to run. Every refusal happens before any semantic calculation.</summary>
public enum SemanticReplayFailure
{
    /// <summary>Not a failure. The zero value.</summary>
    None = 0,

    /// <summary>A durable or local object the manifest requires is absent. Never skipped.</summary>
    RequiredEvidenceObjectMissing = 1,

    /// <summary>A required object is present but its bytes do not hash to the manifest's digest.</summary>
    EvidenceDigestMismatch = 2,

    /// <summary>A tracked declaration's content differs from the digest the manifest was sealed against.</summary>
    DeclarationDigestMismatch = 3,

    /// <summary>The repository's definition digest differs from the one the manifest expects. No migration.</summary>
    DefinitionDigestMismatch = 4,

    /// <summary>A reconstructed input's canonical digest differs from the sealed one.</summary>
    InputDigestMismatch = 5,

    /// <summary>The Production session is not read-only.</summary>
    ProductionSessionNotReadOnly = 6,
}

/// <summary>A refused replay, carrying the reason and the manifest entry that caused it.</summary>
public sealed class SemanticReplayException(SemanticReplayFailure failure, string subject)
    : Exception(failure + ": " + subject)
{
    /// <summary>Why the replay refused.</summary>
    public SemanticReplayFailure Failure { get; } = failure;
}

/// <summary>
/// REPRO-SEAL-1: the permanent recipe that rebuilds the replay inputs of the MarketCap, Debt and Rule
/// 3/4/4 receipts from durable evidence, tracked declarations and read-only Production.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Content identities, not paths.</strong> A manifest names evidence by SHA-256 and by a
/// location relative to an evidence root that the operator supplies; no machine path enters any digest.
/// </para>
/// <para>
/// <strong>Canonical inputs.</strong> Each rebuilt input is written in one canonical form - UTC instants
/// in ISO 8601, ordinal line order, LF endings - and digested over its sorted lines, so time-zone
/// rendering, line order and line endings cannot change it. The historical scratch files these replace
/// were written in an unrecorded text form; their semantics, not their bytes, are what is reproduced.
/// </para>
/// </remarks>
public static class SemanticReplay
{
    /// <summary>The recipe's procedure identifier. Bumped, never edited, if the recipe changes.</summary>
    public const string ProcedureId = "repro-seal-1/semantic-replay@1";

    /// <summary>Schedule 13 selection window (SHAR-IDENTITY-SOURCE-1A, reproduced): acceptance in [start, end].</summary>
    public static readonly DateTime ScheduleWindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Inclusive end of the Schedule 13 selection window.</summary>
    public static readonly DateTime ScheduleWindowEnd = new(2026, 8, 31, 23, 59, 59, DateTimeKind.Utc);

    /// <summary>The read-only Production sources. The SQL is the recipe; rows are ordered so the export is deterministic.</summary>
    public static IReadOnlyDictionary<string, string> ProductionSql { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["px"] = "SELECT subject_identifier, as_of_utc, published_at_utc, value FROM observations "
            + "WHERE subject_kind = 'Security' AND source_id = 'eodhd-eod' AND attribute = 'security.close' ORDER BY 1, 2, 3, 4",
        ["splits"] = "SELECT subject_identifier, as_of_utc, published_at_utc, value FROM observations "
            + "WHERE subject_kind = 'Security' AND source_id = 'eodhd-splits' AND attribute = 'security.split-ratio' ORDER BY 1, 2, 3, 4",
        ["debt"] = "SELECT subject_identifier, as_of_utc, published_at_utc, value FROM observations "
            + "WHERE subject_kind = 'Company' AND source_id = 'sec-edgar' AND attribute = 'financials.total-debt' ORDER BY 1, 2, 3, 4",
        ["revenue"] = "SELECT subject_identifier, as_of_utc, published_at_utc, value, source_record_id, caveats->>0 FROM observations "
            + "WHERE subject_kind = 'Company' AND source_id = 'sec-edgar' AND attribute = 'financials.revenue' "
            + "AND subject_identifier = ANY(@population) ORDER BY 1, 2, 3, 4, 5",
    };

    /// <summary>The file each rebuilt input is written to, as the gated bulk tests read it.</summary>
    public static IReadOnlyDictionary<string, string> InputFile { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["sched13-manifest"] = "sched13-manifest.txt",
        ["px"] = "px.txt",
        ["splits"] = "splits.txt",
        ["debt"] = "debt.txt",
        ["revenue"] = "revenue.txt",
    };

    /// <summary>SHA-256 of bytes, lower-case hex.</summary>
    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>SHA-256 of a file's bytes.</summary>
    public static string FileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// A tracked declaration's digest over its text with CRLF normalised to LF, so a checkout's line-ending
    /// setting cannot change it.
    /// </summary>
    public static string DeclarationDigest(string path) =>
        Sha256(Encoding.UTF8.GetBytes(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal)));

    /// <summary>The canonical digest of an input: its non-empty lines, sorted ordinally, under a named schema.</summary>
    public static string CanonicalDigest(string name, IEnumerable<string> lines) =>
        TotalDebtDefinition.Digest("repro-seal-1-input@1|" + name,
            lines.Where(l => !string.IsNullOrWhiteSpace(l)).Order(StringComparer.Ordinal).ToList());

    /// <summary>A set digest over identities, order-invariant.</summary>
    public static string SetDigest(string name, IEnumerable<string> members) =>
        TotalDebtDefinition.Digest("repro-seal-1-set@1|" + name, members.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());

    /// <summary>A UTC instant in the canonical text form every rebuilt input uses.</summary>
    public static string Instant(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ---- durable evidence ------------------------------------------------------------------------------

    /// <summary>The path of a content-addressed object in the SEC durable store.</summary>
    public static string StoreObject(string sha256Root, string digest) =>
        Path.Combine(sha256Root, digest[..2], digest.Substring(2, 2), digest + ".raw");

    /// <summary>The set digest of the companyfacts payloads the Debt V2 and V3 steps read.</summary>
    public const string CompanyFactsSetDigest = "ceabdf5451475a51ab2eb5ad3ad841a2c9d389d1b37bc9b914ea2a7d841ea747";

    /// <summary>
    /// The sealed members of one object set (declarations/reproducibility/sealed-store-members.json). The replay reads exactly
    /// these, so evidence added to the shared store later can neither join nor replace them.
    /// </summary>
    public static IReadOnlyList<string> SealedMembers(string id, string expectedSetDigest, string? path = null)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path ?? Universe.RepositoryPath("declarations", "reproducibility", "sealed-store-members.json")));
        var members = doc.RootElement.GetProperty(id).EnumerateArray().Select(x => x.GetString()!).ToList();

        return SetDigest(id, members) == expectedSetDigest && members.Distinct(StringComparer.Ordinal).Count() == members.Count
            ? members
            : throw new SemanticReplayException(SemanticReplayFailure.EvidenceDigestMismatch, id + " members");
    }

    /// <summary>The sealed companyfacts payloads, each re-hashed against its name before anything reads it.</summary>
    public static IReadOnlyList<string> CompanyFacts(string sha256Root)
    {
        var members = SealedMembers("sec-companyfacts", CompanyFactsSetDigest);
        VerifyObjectSet("sec-companyfacts", members, d => StoreObject(sha256Root, d), CompanyFactsSetDigest);
        return [.. members.Select(d => StoreObject(sha256Root, d))];
    }

    /// <summary>The digest and CIK of each named submissions feed. Each must be held, untouched and a feed.</summary>
    public static IReadOnlyList<(string Digest, string Cik)> SubmissionsFeeds(string sha256Root, IReadOnlyList<string> members)
    {
        VerifyObjectSet("sec-submissions-feeds", members, d => StoreObject(sha256Root, d), SetDigest("sec-submissions-feeds", members));
        return [.. members.Select(d =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(StoreObject(sha256Root, d)));
            return doc.RootElement.TryGetProperty("filings", out var filings) && filings.TryGetProperty("recent", out _) && doc.RootElement.TryGetProperty("cik", out var cik)
                ? (d, cik.ToString().PadLeft(10, '0'))
                : throw new SemanticReplayException(SemanticReplayFailure.EvidenceDigestMismatch, "sec-submissions-feeds " + d);
        })];
    }

    /// <summary>One Schedule 13 filing listed in a member's submissions feed.</summary>
    public sealed record ScheduleCandidate(string Cik, string Accession, string Form, string Acceptance);

    /// <summary>The Schedule 13 candidates (form prefix <c>SC 13</c>) a feed lists, attributed to the feed's CIK (the subject).</summary>
    public static IEnumerable<ScheduleCandidate> ScheduleCandidates(JsonElement feed, string cik)
    {
        var recent = feed.GetProperty("filings").GetProperty("recent");
        var accession = recent.GetProperty("accessionNumber");
        var form = recent.GetProperty("form");
        var acceptance = recent.GetProperty("acceptanceDateTime");

        for (var i = 0; i < accession.GetArrayLength(); i++)
        {
            if (form[i].GetString() is { } f && f.StartsWith("SC 13", StringComparison.Ordinal))
            {
                yield return new ScheduleCandidate(cik, accession[i].GetString()!, f, acceptance[i].GetString()!);
            }
        }
    }

    /// <summary>
    /// The SHAR-IDENTITY-SOURCE-1A selection, per member: the earliest Schedule overall, the earliest within
    /// the window and the latest within it. Ties on acceptance resolve to the ordinally smallest accession.
    /// Input order cannot change the result.
    /// </summary>
    public static IReadOnlyList<ScheduleCandidate> SelectSchedules(IEnumerable<ScheduleCandidate> candidates, ISet<string> population)
    {
        var selected = new List<ScheduleCandidate>();

        foreach (var member in candidates
            .Where(c => population.Contains(c.Cik))
            .GroupBy(c => (c.Cik, c.Accession))
            .Select(g => g.OrderBy(c => c.Form, StringComparer.Ordinal).ThenBy(c => c.Acceptance, StringComparer.Ordinal).First())
            .GroupBy(c => c.Cik, StringComparer.Ordinal))
        {
            var ordered = member
                .Select(c => (Candidate: c, At: Parse(c.Acceptance)))
                .OrderBy(x => x.At).ThenBy(x => x.Candidate.Accession, StringComparer.Ordinal)
                .ToList();

            selected.Add(ordered[0].Candidate);

            var inWindow = ordered.Where(x => x.At >= ScheduleWindowStart && x.At <= ScheduleWindowEnd).ToList();

            if (inWindow.Count > 0)
            {
                selected.Add(inWindow[0].Candidate);

                var latest = inWindow.Max(x => x.At);
                selected.Add(inWindow.First(x => x.At == latest).Candidate);
            }
        }

        return [.. selected.Distinct().OrderBy(c => c.Cik, StringComparer.Ordinal).ThenBy(c => c.Accession, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The Schedule 13 acquisition manifest the bulk read consumes: <c>cik|accession|form|digest|acceptance|status</c>.
    /// The document digest comes from the store's <c>idx-{accession}.txt</c>; an accession with none is <c>failed</c>.
    /// </summary>
    public static IReadOnlyList<string> ScheduleManifest(IEnumerable<ScheduleCandidate> selected, IReadOnlyDictionary<string, string> documentByAccession) =>
        [.. selected.Select(c => documentByAccession.TryGetValue(c.Accession, out var digest)
                ? string.Join('|', c.Cik, c.Accession, c.Form, digest, c.Acceptance, "ok")
                : string.Join('|', c.Cik, c.Accession, c.Form, string.Empty, c.Acceptance, "failed"))
            .Order(StringComparer.Ordinal)];

    /// <summary>The sealed accession-to-document index. Each <c>idx-</c> sidecar must still say the same.</summary>
    public static IReadOnlyDictionary<string, string> ScheduleDocuments(string scheduleRoot, IReadOnlyList<string> members)
    {
        var index = members.Select(m => m.Split('|')).ToDictionary(f => f[0], f => f[1], StringComparer.Ordinal);

        foreach (var (accession, digest) in index)
        {
            var sidecar = Path.Combine(scheduleRoot, "idx-" + accession + ".txt");

            if (!File.Exists(sidecar))
            {
                throw new SemanticReplayException(SemanticReplayFailure.RequiredEvidenceObjectMissing, "sec-schedule13-index " + accession);
            }

            if (File.ReadAllText(sidecar).Trim() != digest)
            {
                throw new SemanticReplayException(SemanticReplayFailure.EvidenceDigestMismatch, "sec-schedule13-index " + accession);
            }
        }

        return index;
    }

    // ---- read-only Production -----------------------------------------------------------------------

    /// <summary>
    /// Exports one Production source in canonical form. Refuses unless the server reports the session
    /// read-only. Instants are written as UTC; the revenue period end is the UTC date.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ExportAsync(NpgsqlConnection connection, string source, IReadOnlyList<string> population)
    {
        await using (var check = new NpgsqlCommand("select current_setting('transaction_read_only')", connection))
        {
            if (!string.Equals((string?)await check.ExecuteScalarAsync(), "on", StringComparison.Ordinal))
            {
                throw new SemanticReplayException(SemanticReplayFailure.ProductionSessionNotReadOnly, source);
            }
        }

        await using var command = new NpgsqlCommand(ProductionSql[source], connection);

        if (source == "revenue")
        {
            command.Parameters.AddWithValue("population", population.ToArray());
        }

        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var asOf = reader.GetFieldValue<DateTime>(1);
            var published = reader.GetFieldValue<DateTime>(2);

            lines.Add(source == "revenue"
                ? string.Join('|', reader.GetString(0), asOf.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Instant(published), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? string.Empty : reader.GetString(5))
                : string.Join('|', reader.GetString(0), Instant(asOf), Instant(published), reader.GetString(3)));
        }

        return lines;
    }

    // ---- manifest verification ---------------------------------------------------------------------

    /// <summary>
    /// Verifies every binding a replay manifest declares, before any calculation: each required object
    /// exists and hashes to its digest, each declaration matches, each definition digest equals the
    /// repository's. Throws on the first refusal; nothing is skipped and nothing is migrated.
    /// </summary>
    /// <param name="manifest">The replay manifest.</param>
    /// <param name="evidenceRoot">The operator-supplied durable evidence root.</param>
    /// <param name="repositoryRoot">The repository root.</param>
    /// <param name="definitions">The repository's current definition digests, by name.</param>
    public static void Verify(JsonElement manifest, string evidenceRoot, string repositoryRoot, IReadOnlyDictionary<string, string> definitions)
    {
        foreach (var definition in manifest.GetProperty("Definitions").EnumerateObject())
        {
            if (!definitions.TryGetValue(definition.Name, out var actual) || actual != definition.Value.GetString())
            {
                throw new SemanticReplayException(SemanticReplayFailure.DefinitionDigestMismatch, definition.Name);
            }
        }

        foreach (var declaration in manifest.GetProperty("Declarations").EnumerateArray())
        {
            var path = Path.Combine(repositoryRoot, declaration.GetProperty("Path").GetString()!.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(path))
            {
                throw new SemanticReplayException(SemanticReplayFailure.RequiredEvidenceObjectMissing, declaration.GetProperty("Path").GetString()!);
            }

            if (DeclarationDigest(path) != declaration.GetProperty("Sha256").GetString())
            {
                throw new SemanticReplayException(SemanticReplayFailure.DeclarationDigestMismatch, declaration.GetProperty("Path").GetString()!);
            }
        }

        foreach (var evidence in manifest.GetProperty("Evidence").EnumerateArray())
        {
            var id = evidence.GetProperty("Id").GetString()!;
            var root = evidence.GetProperty("Root").GetString() == "Repository" ? repositoryRoot : evidenceRoot;
            var relative = evidence.GetProperty("Locator").GetString()!.Replace('/', Path.DirectorySeparatorChar);
            var path = Path.Combine(root, relative);

            if (!File.Exists(path))
            {
                throw new SemanticReplayException(SemanticReplayFailure.RequiredEvidenceObjectMissing, id);
            }

            if (FileSha256(path) != evidence.GetProperty("Sha256").GetString())
            {
                throw new SemanticReplayException(SemanticReplayFailure.EvidenceDigestMismatch, id);
            }
        }
    }

    /// <summary>
    /// Verifies a set of content-addressed objects: each listed digest must exist under the root and hash to
    /// its own name, and the set digest must equal the sealed one.
    /// </summary>
    public static void VerifyObjectSet(string name, IReadOnlyCollection<string> digests, Func<string, string> locate, string expectedSetDigest)
    {
        foreach (var digest in digests)
        {
            var path = locate(digest);

            if (!File.Exists(path))
            {
                throw new SemanticReplayException(SemanticReplayFailure.RequiredEvidenceObjectMissing, name + " " + digest);
            }

            if (FileSha256(path) != digest)
            {
                throw new SemanticReplayException(SemanticReplayFailure.EvidenceDigestMismatch, name + " " + digest);
            }
        }

        if (SetDigest(name, digests) != expectedSetDigest)
        {
            throw new SemanticReplayException(SemanticReplayFailure.EvidenceDigestMismatch, name + " set");
        }
    }

    private static DateTime Parse(string instant) =>
        DateTime.Parse(instant, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

}
