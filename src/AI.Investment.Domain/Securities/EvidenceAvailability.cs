namespace AI.Investment.Domain.Securities;

/// <summary>What a record offered as proof of when evidence was held actually is.</summary>
public enum AvailabilityRecordKind
{
    /// <summary>Unset. Never proves anything.</summary>
    Unknown = 0,

    /// <summary>The archive's own receipt, written beside the digest-addressed object when it was stored. Proves original ingestion.</summary>
    ArchiveReceipt = 1,

    /// <summary>The held bytes were re-hashed at this instant. Proves availability from then on, never before.</summary>
    ReVerification = 2,

    /// <summary>A commit that mentions the digest. Never proves the bytes were held: a hash can be written down without them.</summary>
    GitReference = 3,

    /// <summary>A file-system timestamp. Never proves anything: copies and restores rewrite it.</summary>
    FileSystemTimestamp = 4,
}

/// <summary>One record offered as proof of when the bytes behind <paramref name="Sha256"/> were held.</summary>
public sealed record AvailabilityRecord(AvailabilityRecordKind Kind, string Sha256, DateTime AtUtc, long? ByteLength, string Reference);

/// <summary>
/// When one document was available here. The two instants are never interchangeable: a re-verification is prospective and
/// is never reported as the original ingestion.
/// </summary>
public sealed record EvidenceAvailability(string Sha256, DateTime? OriginalIngestedUtc, DateTime? VerifiedAvailableAtUtc, string Reason);

/// <summary>
/// LISTING-SOURCE-AND-VENUE-FOUNDATION-1 §6: resolves evidence availability. Pure: the caller re-hashes the bytes and
/// supplies the clock.
/// </summary>
public static class EvidenceAvailabilityRule
{
    public const string OriginalIngestionProven = "OriginalIngestionProven";
    public const string ReVerifiedProspectively = "OriginalIngestionUnknownReVerifiedProspectively";
    public const string Unknown = "AvailabilityUnknown";
    public const string BytesNotVerified = "BytesNotVerified";

    /// <param name="sha256">The document's digest.</param>
    /// <param name="byteLength">The length of the held bytes.</param>
    /// <param name="bytesVerified">The caller re-hashed the held bytes and they matched.</param>
    /// <param name="publishedAtUtc">When the document was published; a record before it is impossible and is ignored.</param>
    /// <param name="nowUtc">The current instant; a record after it is impossible and is ignored.</param>
    /// <param name="records">Everything offered as proof. Order never matters.</param>
    public static EvidenceAvailability Resolve(
        string sha256, long byteLength, bool bytesVerified, DateTime? publishedAtUtc, DateTime nowUtc, IEnumerable<AvailabilityRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (nowUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("The current instant must be UTC.", nameof(nowUtc));
        }

        if (!bytesVerified || !ListingStatusProjector.IsDigest(sha256))
        {
            return new(sha256, null, null, BytesNotVerified);
        }

        var usable = records.Where(r => string.Equals(r.Sha256, sha256, StringComparison.Ordinal) && r.ByteLength == byteLength
            && r.AtUtc.Kind == DateTimeKind.Utc && r.AtUtc <= nowUtc && (publishedAtUtc is null || r.AtUtc >= publishedAtUtc)).ToList();
        var original = Earliest(usable, AvailabilityRecordKind.ArchiveReceipt);
        var verified = Earliest(usable, AvailabilityRecordKind.ReVerification);

        // A re-verification dated before the proven ingestion is impossible and is dropped.
        if (original is not null && verified < original)
        {
            verified = null;
        }

        return new(sha256, original, verified, original is not null ? OriginalIngestionProven : verified is not null ? ReVerifiedProspectively : Unknown);
    }

    private static DateTime? Earliest(List<AvailabilityRecord> records, AvailabilityRecordKind kind) =>
        records.Where(r => r.Kind == kind).Select(r => (DateTime?)r.AtUtc).Min();
}
