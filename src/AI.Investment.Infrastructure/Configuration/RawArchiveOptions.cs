using System.ComponentModel.DataAnnotations;

namespace AI.Investment.Infrastructure.Configuration;

/// <summary>Where archived provider responses are kept.</summary>
/// <remarks>
/// <para>
/// <strong>Retention is deliberately absent from this type.</strong> The archive currently deletes
/// nothing, because storing every response is what makes the phase's exit criterion - any analysis
/// replays byte-identically - achievable at all. That is also unbounded growth, and some provider
/// licences cap how long data may be kept, so a retention policy is a real decision with legal as
/// well as storage consequences. It is being taken deliberately rather than defaulted here; until
/// then, nothing is deleted, which is the direction that cannot lose evidence.
/// </para>
/// </remarks>
public sealed class RawArchiveOptions
{
    public const string SectionName = "RawArchive";

    /// <summary>
    /// Root directory for the content-addressed store.
    /// </summary>
    /// <remarks>
    /// A local path suits a single instance. A shared or object store is the obvious later
    /// substitution and needs no change above <c>IRawResponseArchive</c>.
    /// </remarks>
    [Required]
    [MinLength(1)]
    public string RootPath { get; init; } = "archive";

    /// <summary>
    /// Declares this archive a throwaway fixture, so a disposable root is permitted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Default false, and the default is the point.</strong> A root that resolves into
    /// build output is refused unless someone said in code that the archive is meant to be thrown
    /// away. DOM-3C measured what the silent case costs: 1,654 documents lived in a test assembly's
    /// output folder because configuration happened to resolve there, and a build-output wipe took
    /// roughly 1,580 of them, including the bytes behind 43 <c>quarantined_payloads</c> rows.
    /// </para>
    /// <para>
    /// <strong>Tests and tools should set it, and should mean it.</strong> A fixture archive in a
    /// temporary directory is correct - far better than a test writing into the evidence store -
    /// but nothing it holds is evidence, and nothing should later be read out of it as though it
    /// were. Production configuration never sets it.
    /// </para>
    /// </remarks>
    public bool SyntheticFixtureArchive { get; init; }
}
