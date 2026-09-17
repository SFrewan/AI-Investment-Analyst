using System.ComponentModel.DataAnnotations;
using AI.Investment.Infrastructure.Ingestion;

namespace AI.Investment.Infrastructure.Configuration;

/// <summary>Where raw evidence is written, and which storage class is the default.</summary>
/// <remarks>
/// <para>
/// <strong>The default is external, and that is the decision DOM-3F exists to make.</strong> DOM-3D
/// stopped evidence landing in build output; it left the repository as the only durable place, which
/// worked for 74 small documents and stopped working the moment DOM-3E fetched 19 SEC
/// <c>companyfacts</c> documents and added 78 MB. Bulk provider responses now default to a
/// configured directory outside the repository, and a caller that wants the repository has to say so.
/// </para>
/// <para>
/// <strong>An unconfigured external root is a refusal, never a fallback.</strong> Falling back to the
/// repository would mean the first bulk recovery silently committed gigabytes; falling back to build
/// output would repeat DOM-3C exactly. So acquisition fails, and it fails before a provider is
/// dispatched, because bytes that cannot be retained should not be fetched.
/// </para>
/// </remarks>
public sealed class RawEvidenceOptions
{
    public const string SectionName = "RawEvidence";

    /// <summary>
    /// The directory outside the repository that holds bulk raw evidence.
    /// </summary>
    /// <remarks>
    /// Absolute, operator-configured, and deliberately absent from every committed file. It is a
    /// property of a machine, not of the system, and a canonical manifest that named one would stop
    /// being verifiable anywhere else.
    /// </remarks>
    public string ExternalRootPath { get; init; } = string.Empty;

    /// <summary>Which class new evidence is written to when nothing says otherwise.</summary>
    public RawEvidenceStorageClass DefaultStorageClass { get; init; } = RawEvidenceStorageClass.ExternalDurable;

    /// <summary>Bytes to keep free beyond a declared budget before an acquisition may start.</summary>
    /// <remarks>
    /// One gigabyte. Enough that filling the volume needs a genuinely large operation rather than an
    /// ordinary one, and small enough not to refuse work on a modest disk. The figure is a policy, so
    /// it is configurable; what is not configurable is that the check happens.
    /// </remarks>
    [Range(0, long.MaxValue)]
    public long CapacityReserveBytes { get; init; } = 1L * 1024 * 1024 * 1024;
}
