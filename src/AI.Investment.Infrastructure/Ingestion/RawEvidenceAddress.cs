using System.Globalization;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>Where a raw evidence object physically lives. Two classes, and no more than two.</summary>
/// <remarks>
/// <para>
/// <strong>The split exists because one answer stopped fitting.</strong> Small sealed evidence - the
/// 74 archived split documents, the handful of reference payloads - belongs in the repository, where
/// a fresh checkout has it and a reviewer can read it. Bulk provider responses do not: DOM-3E added
/// 19 SEC <c>companyfacts</c> documents and 78 MB with them, and the 401 still missing would add
/// something between 0.03 and 2.97 GB depending on the issuers.
/// </para>
/// <para>
/// A third class would need a reason. Neither storage class changes what an object <em>is</em>: the
/// content hash is the identity in both, and a caller resolving an address does not care which one
/// answered.
/// </para>
/// </remarks>
public enum RawEvidenceStorageClass
{
    /// <summary>Committed to the repository. Durable by being in Git.</summary>
    TrackedRepository = 0,

    /// <summary>A configured directory outside the repository. Durable by being outside everything volatile.</summary>
    ExternalDurable = 1,
}

/// <summary>
/// The immutable logical address of one raw evidence object.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The hash is the identity.</strong> Not the filename, which is derived from the hash; not
/// the absolute path, which differs per machine and never appears in a canonical declaration; and
/// not the storage class, which says where to look and nothing about what the object is. An address
/// that survives a manifest and a configured root is enough to find and verify the bytes, which is
/// what DOM-3F §16 asks to be provable.
/// </para>
/// <para>
/// <strong>The relative path is validated, not trusted.</strong> A manifest is a file, and a file can
/// be edited; an object path that escapes its root with <c>..</c>, a drive letter or a UNC prefix
/// would turn a read into arbitrary filesystem access and a write into arbitrary overwrite. Every
/// form of that is refused here rather than at the point of use, so no caller can forget.
/// </para>
/// </remarks>
/// <param name="ContentHash">The SHA-256 of the bytes. Authoritative.</param>
/// <param name="Source">The provider that returned them, for reporting rather than for lookup.</param>
/// <param name="PayloadKind">The data category, likewise.</param>
/// <param name="StorageClass">Which store holds it.</param>
/// <param name="RelativeObjectPath">The object's path inside its root, forward-slashed and relative.</param>
public sealed record RawEvidenceAddress(
    ContentHash ContentHash,
    string? Source,
    string? PayloadKind,
    RawEvidenceStorageClass StorageClass,
    string RelativeObjectPath)
{
    /// <summary>The extension external objects carry. Tracked objects keep the archive's own.</summary>
    public const string ExternalExtension = ".raw";

    /// <summary>The directory the external layout nests everything under.</summary>
    public const string ExternalPrefix = "sha256";

    /// <summary>
    /// Builds the address of an object in the external store.
    /// </summary>
    /// <remarks>
    /// <c>sha256/ab/cd/&lt;full-sha256&gt;.raw</c>. The two-level fan-out keeps directories small, the
    /// prefix leaves room for a second algorithm without moving anything, and the full hash appears
    /// in the filename so an object found on its own still says what it claims to be.
    /// </remarks>
    public static RawEvidenceAddress External(ContentHash hash, string? source = null, string? payloadKind = null)
    {
        ArgumentNullException.ThrowIfNull(hash);

        var value = hash.Value;

        return new RawEvidenceAddress(
            hash,
            source,
            payloadKind,
            RawEvidenceStorageClass.ExternalDurable,
            string.Create(CultureInfo.InvariantCulture, $"{ExternalPrefix}/{value[..2]}/{value[2..4]}/{value}{ExternalExtension}"));
    }

    /// <summary>Builds the address of an object in the repository-tracked archive.</summary>
    /// <remarks>
    /// The layout the archive has always used - <c>ab/cd/&lt;sha&gt;.bin</c> - so every object already
    /// committed keeps the address it already had. DOM-3F moves no bytes.
    /// </remarks>
    public static RawEvidenceAddress Tracked(ContentHash hash, string? source = null, string? payloadKind = null)
    {
        ArgumentNullException.ThrowIfNull(hash);

        var value = hash.Value;

        return new RawEvidenceAddress(
            hash,
            source,
            payloadKind,
            RawEvidenceStorageClass.TrackedRepository,
            string.Create(CultureInfo.InvariantCulture, $"{value[..2]}/{value[2..4]}/{value}.bin"));
    }

    /// <summary>
    /// Why this relative path may not be joined to a root, or <see langword="null"/> when it may.
    /// </summary>
    /// <remarks>
    /// Fail closed and be specific. Each refusal below is a way a path can leave the directory it was
    /// supposed to stay inside, and a guard that merely said "invalid" would be one an operator works
    /// around by reformatting the same attack.
    /// </remarks>
    public static string? RefuseRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return "the object path is empty";
        }

        if (relativePath.Contains('\0', StringComparison.Ordinal))
        {
            return "the object path contains a null character";
        }

        if (Path.IsPathRooted(relativePath) || Path.IsPathFullyQualified(relativePath))
        {
            return "the object path is absolute, and an address may only ever be relative to a configured root";
        }

        if (relativePath.StartsWith("//", StringComparison.Ordinal)
            || relativePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return "the object path looks like a UNC share";
        }

        if (relativePath.Length >= 2 && relativePath[1] == ':')
        {
            return "the object path is drive-qualified";
        }

        foreach (var segment in relativePath.Split('/', '\\'))
        {
            if (segment is ".." or ".")
            {
                return "the object path walks out of its root with a relative segment";
            }
        }

        return null;
    }

    /// <summary>Resolves this address against a root, refusing anything that could escape it.</summary>
    /// <exception cref="RawEvidenceAddressException">The path is unsafe or escapes the root.</exception>
    public string ResolveAgainst(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        if (RefuseRelativePath(RelativeObjectPath) is { } refusal)
        {
            throw new RawEvidenceAddressException(
                $"The raw evidence address {ContentHash.Value} cannot be resolved: {refusal}.");
        }

        var root = Path.GetFullPath(rootPath);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        var combined = Path.GetFullPath(Path.Combine(
            root,
            RelativeObjectPath.Replace('/', Path.DirectorySeparatorChar)));

        // Belt and braces. The segment checks above should make this unreachable; it is here because
        // the cost of being wrong is a write outside the evidence store, and GetFullPath is the only
        // thing that knows what the operating system will actually do with the string.
        if (!combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new RawEvidenceAddressException(
                $"The raw evidence address {ContentHash.Value} resolves outside its configured root.");
        }

        return combined;
    }
}

/// <summary>A raw evidence address could not be trusted to stay inside its root.</summary>
public sealed class RawEvidenceAddressException(string message) : Exception(message);

/// <summary>A raw evidence object was asked for and is not there.</summary>
/// <remarks>
/// Distinct from corruption on purpose. "The bytes are gone" and "the bytes are wrong" call for
/// different responses, and DOM-3D's ledger exists because the first was once mistaken for nothing
/// at all.
/// </remarks>
public sealed class MissingRawEvidenceException(string message) : Exception(message);
