using AI.Investment.Domain.Sources;

namespace AI.Investment.Domain.Securities;

/// <summary>Whether a market identifier code names an operating venue or one segment of it.</summary>
public enum MicLevel
{
    /// <summary>Not established from a held ISO 10383 record. Never binds.</summary>
    Unknown = 0,
    Operating = 1,
    Segment = 2,
}

/// <summary>A market identifier code proposed for a venue. A candidate only: it maps no name and states no interval.</summary>
public sealed record VenueMicCandidate(VenueId Mic, string VenueName, MicLevel Level, string RequiredDocument);

/// <summary>
/// One sealed mapping from a venue name, exactly as one source prints it, to a canonical venue. Both ends of the interval
/// are required: an alias is true only for the dates its evidence covers, and is never carried forward.
/// </summary>
/// <param name="SourceId">The source that prints the name.</param>
/// <param name="SourceVenueName">The exact name. Matched ordinally; no trimming, casing or similarity.</param>
/// <param name="VenueId">The canonical venue (its MIC).</param>
/// <param name="Level">Operating or segment.</param>
/// <param name="OperatingMic">The operating MIC: the venue itself for an operating MIC, its parent for a segment.</param>
/// <param name="MappingAuthority">Who established the mapping. Only a primary authority binds.</param>
/// <param name="ValidFrom">First date the evidence covers.</param>
/// <param name="ValidTo">Last date the evidence covers.</param>
/// <param name="EvidenceSha256">The held document that establishes the mapping.</param>
/// <param name="AvailableAtUtc">When that document was provably available here.</param>
/// <param name="Version">The mapping version. Only <see cref="VenueAliasCatalog.Version"/>.</param>
public sealed record VenueAliasMapping(
    SourceId SourceId, string SourceVenueName, VenueId VenueId, MicLevel Level, VenueId OperatingMic, SourceAuthority MappingAuthority,
    DateOnly ValidFrom, DateOnly ValidTo, string EvidenceSha256, DateTime AvailableAtUtc, string Version);

/// <summary>The bound venue, or null and the reason it is unresolved.</summary>
public sealed record VenueAliasResolution(VenueId? VenueId, string Disposition);

/// <summary>
/// LISTING-SOURCE-AND-VENUE-FOUNDATION-1 §5: venue identity. <see cref="Sealed"/> is empty because no ISO 10383 record or
/// exchange document that maps a name is held; the candidates are owner-ratified identities, not mappings.
/// </summary>
public static class VenueAliasCatalog
{
    public const string Version = "venue-alias-map@1";

    public const string Mapped = "VenueMapped";
    public const string Unmapped = "VenueAliasUnmapped";
    public const string Expired = "VenueAliasExpired";
    public const string NotYetValid = "VenueAliasNotYetValid";
    public const string OutsideIntervals = "VenueAliasOutsideIntervals";
    public const string Ambiguous = "VenueAliasAmbiguous";
    public const string Untrusted = "VenueAliasUntrusted";
    public const string MicLevelNotEstablished = "MicLevelNotEstablished";

    private const string IsoRegister = "ISO 10383 register record for this code: level, operating MIC, creation and last-update dates";

    /// <summary>The candidate venue identities.</summary>
    public static IReadOnlyList<VenueMicCandidate> Candidates { get; } = new VenueMicCandidate[]
    {
        new(VenueId.Create("XNYS"), "New York Stock Exchange", MicLevel.Unknown, IsoRegister),
        new(VenueId.Create("XNAS"), "Nasdaq", MicLevel.Unknown, IsoRegister),
        new(VenueId.Create("XASE"), "NYSE American", MicLevel.Unknown, IsoRegister),
    }.AsReadOnly();

    /// <summary>The sealed mappings. None.</summary>
    public static IReadOnlyList<VenueAliasMapping> Sealed { get; } = [];

    /// <summary>Resolves a printed venue name on a date, using only mappings available by the cut-off.</summary>
    public static VenueAliasResolution Resolve(SourceId sourceId, string? sourceVenueName, DateOnly date, DateTime knowledgeCutoffUtc, IEnumerable<VenueAliasMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(mappings);

        var named = mappings.Where(m => m.SourceId == sourceId && string.Equals(m.SourceVenueName, sourceVenueName, StringComparison.Ordinal)
            && m.AvailableAtUtc <= knowledgeCutoffUtc).ToList();

        if (named.Count == 0)
        {
            return new(null, Unmapped);
        }

        if (named.Any(m => m.MappingAuthority != SourceAuthority.Primary || m.AvailableAtUtc.Kind != DateTimeKind.Utc || m.ValidTo < m.ValidFrom
            || !ListingStatusProjector.IsDigest(m.EvidenceSha256) || !string.Equals(m.Version, Version, StringComparison.Ordinal)))
        {
            return new(null, Untrusted);
        }

        var covering = named.Where(m => m.ValidFrom <= date && date <= m.ValidTo).ToList();

        if (covering.Count == 0)
        {
            return new(null, named.All(m => m.ValidTo < date) ? Expired : named.All(m => m.ValidFrom > date) ? NotYetValid : OutsideIntervals);
        }

        if (covering.Select(m => (m.VenueId, m.Level, m.OperatingMic)).Distinct().Count() > 1)
        {
            return new(null, Ambiguous);
        }

        var match = covering[0];
        var consistent = match.Level switch
        {
            MicLevel.Operating => match.OperatingMic == match.VenueId,
            MicLevel.Segment => match.OperatingMic != match.VenueId,
            _ => false,
        };

        return consistent ? new(match.VenueId, Mapped) : new(null, MicLevelNotEstablished);
    }
}
