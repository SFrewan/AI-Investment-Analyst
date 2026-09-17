using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Infrastructure.Ingestion;

namespace AI.Investment.Tests.Evidence;

/// <summary>
/// Reads the archived EODHD splits documents from the durable archive, verifying them as it goes.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists so the ratio halves come from bytes rather than from a transcription.</strong>
/// DOM-3B had to transcribe them: the only copy of the archive was
/// <c>tests/AI.Investment.Api.Tests/bin/Release/net8.0/archive</c>, which git ignores and a clean
/// removes, so a harness that read it would have silently asserted nothing the first time anyone
/// rebuilt. The documents now live in the tracked archive, and a transcription that no longer has
/// to exist is a second source of truth that can drift from the first.
/// </para>
/// <para>
/// <strong>Nothing here knows a machine path.</strong> The archive root is the one the shipped
/// <c>src/AI.Investment.Api/appsettings.json</c> configures, resolved by the production
/// <see cref="RawArchiveRoot"/> - the same type, the same rule and the same anchor the API host
/// uses. Reading the configured value rather than repeating it is deliberate: a constant copied
/// into a test is a constant that can disagree with the file it was copied from, and the
/// disagreement would surface as a harness reading an empty directory.
/// </para>
/// <para>
/// <strong>Every document is verified before it is believed.</strong> The archive is
/// content-addressed, so a file whose bytes changed no longer matches its own name; the reader
/// checks the name, the recorded size and the recorded SHA-256, and throws rather than returning a
/// document that failed any of them. A quiet skip is what this type was written to prevent, so
/// absence is an error too.
/// </para>
/// </remarks>
internal static class DurableSplitArchive
{
    /// <summary>The tracked manifest naming every archived split document.</summary>
    internal const string ManifestRelativePath =
        "declarations/split-archive-manifest-2021-2026.json";

    /// <summary>The settings file whose <c>RawArchive:RootPath</c> names the durable archive.</summary>
    private const string ApiSettingsRelativePath = "src/AI.Investment.Api/appsettings.json";

    /// <summary>The archive schema line that opens the manifest digest. Not the manifest's own.</summary>
    private const string ArchiveSchemaLine = "split-archive@1";

    /// <summary>One entry of one archived document: an effective date and the vendor's halves.</summary>
    internal sealed record ArchivedEntry(DateOnly Effective, SplitRatioHalves Ratio, string RatioText);

    /// <summary>One verified archived document.</summary>
    internal sealed record ArchivedDocument(
        string Sha256,
        string ArchiveRelativePath,
        int SizeBytes,
        string? SubjectIdentifier,
        IReadOnlyList<ArchivedEntry> Entries);

    /// <summary>The manifest and its documents, all verified against the bytes on disk.</summary>
    internal sealed record VerifiedArchive(
        string SourceArchiveManifestDigest,
        string RecomputedDigest,
        int DocumentCount,
        IReadOnlyList<ArchivedDocument> Documents)
    {
        /// <summary>Every split entry of every document, as flat rows ordered deterministically.</summary>
        internal IReadOnlyList<(string Symbol, DateOnly Effective, SplitRatioHalves Ratio)> Splits =>
            [.. Documents
                .Where(document => document.SubjectIdentifier is not null)
                .SelectMany(document => document.Entries.Select(entry =>
                    (Symbol: document.SubjectIdentifier!, entry.Effective, entry.Ratio)))
                .OrderBy(row => row.Symbol, StringComparer.Ordinal)
                .ThenBy(row => row.Effective)];
    }

    /// <summary>The repository root, found the way the production resolver finds it.</summary>
    internal static string Anchor() => RawArchiveRoot.Anchor();

    /// <summary>The durable archive directory, as the shipped API settings configure it.</summary>
    internal static string Location()
    {
        var settings = Path.Combine(Anchor(), ApiSettingsRelativePath.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(settings))
        {
            throw new InvalidOperationException(
                $"The API settings file is missing, so the archive root cannot be resolved: {ApiSettingsRelativePath}");
        }

        using var document = JsonDocument.Parse(File.ReadAllBytes(settings));

        var configured = document.RootElement
            .GetProperty("RawArchive")
            .GetProperty("RootPath")
            .GetString();

        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new InvalidOperationException(
                $"{ApiSettingsRelativePath} does not configure RawArchive:RootPath.");
        }

        return RawArchiveRoot.Resolve(configured);
    }

    /// <summary>The tracked manifest's absolute path.</summary>
    internal static string ManifestPath() =>
        Path.Combine(Anchor(), ManifestRelativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Reads and verifies the whole archive.
    /// </summary>
    /// <remarks>
    /// Throws on a missing manifest, a missing document, a size that disagrees with the manifest, a
    /// SHA-256 that disagrees with the manifest, or a file whose name is not its own hash. Every one
    /// of those means the evidence is no longer the evidence, which is not a condition to skip past.
    /// </remarks>
    internal static VerifiedArchive Read()
    {
        var manifestPath = ManifestPath();

        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException($"The tracked archive manifest is missing: {ManifestRelativePath}");
        }

        using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));

        var root = manifest.RootElement;
        var declaredDigest = root.GetProperty("SourceArchiveManifestDigest").GetString()!;
        var source = root.GetProperty("Source").GetString()!;
        var declaredCount = root.GetProperty("DocumentCount").GetInt32();
        var archive = Location();

        var documents = new List<ArchivedDocument>();

        foreach (var entry in root.GetProperty("Documents").EnumerateArray())
        {
            var relative = entry.GetProperty("ArchiveRelativePath").GetString()!;
            var size = entry.GetProperty("SizeBytes").GetInt32();
            var sha = entry.GetProperty("Sha256").GetString()!;
            var subject = entry.GetProperty("SubjectIdentifier").ValueKind == JsonValueKind.Null
                ? null
                : entry.GetProperty("SubjectIdentifier").GetString();

            var path = Path.Combine(archive, relative.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"Archived document missing from the durable archive: {relative}");
            }

            var bytes = File.ReadAllBytes(path);
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            if (bytes.Length != size)
            {
                throw new InvalidOperationException(
                    $"Archived document {relative} is {bytes.Length} bytes; the manifest records {size}.");
            }

            if (!string.Equals(actual, sha, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Archived document {relative} hashes to {actual}; the manifest records {sha}.");
            }

            if (!string.Equals(Path.GetFileNameWithoutExtension(relative), sha, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Archived document {relative} is not stored under its own hash, so it is not content-addressed.");
            }

            documents.Add(new ArchivedDocument(sha, relative, size, subject, ParseEntries(bytes, relative)));
        }

        return new VerifiedArchive(
            declaredDigest,
            RecomputeDigest(source, declaredCount, documents),
            declaredCount,
            documents);
    }

    /// <summary>
    /// Recomputes the manifest digest from the verified documents, following the manifest's own rule.
    /// </summary>
    /// <remarks>
    /// The path that takes part is the archive-relative one, which is why the digest is the same
    /// whether the bytes sit in the durable archive or in the build output they were recovered from.
    /// That property is the whole proof that the copy changed nothing.
    /// </remarks>
    internal static string RecomputeDigest(string source, int count, IReadOnlyList<ArchivedDocument> documents)
    {
        var builder = new StringBuilder();

        builder.Append(ArchiveSchemaLine).Append('\n');
        builder.Append(source).Append('\n');
        builder.Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        var ordered = documents.OrderBy(document => document.Sha256, StringComparer.Ordinal).ToArray();

        for (var index = 0; index < ordered.Length; index++)
        {
            var document = ordered[index];

            builder
                .Append(document.ArchiveRelativePath)
                .Append('\t')
                .Append(document.SizeBytes.ToString(CultureInfo.InvariantCulture))
                .Append('\t')
                .Append(document.Sha256);

            if (index < ordered.Length - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>
    /// Parses one archived splits document into its entries.
    /// </summary>
    /// <remarks>
    /// The halves are read by <see cref="SplitRatioHalves.TryParse"/> - the production <c>@2</c>
    /// parser, not a second one written for the harness. An empty array is a real answer: it is a
    /// symbol the provider reported no splits for, and the archive holds exactly one such document
    /// because every empty response has the same bytes.
    /// </remarks>
    private static List<ArchivedEntry> ParseEntries(byte[] bytes, string relative)
    {
        using var document = JsonDocument.Parse(bytes);

        var entries = new List<ArchivedEntry>();

        foreach (var element in document.RootElement.EnumerateArray())
        {
            var date = element.GetProperty("date").GetString();
            var ratio = element.GetProperty("split").GetString();

            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var effective))
            {
                throw new InvalidOperationException($"Archived document {relative} has an unreadable date: {date}");
            }

            if (!SplitRatioHalves.TryParse(ratio, out var halves) || halves is null)
            {
                throw new InvalidOperationException($"Archived document {relative} has unreadable halves: {ratio}");
            }

            entries.Add(new ArchivedEntry(effective, halves, ratio!));
        }

        return entries;
    }
}
