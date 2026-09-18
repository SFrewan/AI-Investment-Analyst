using AI.Investment.Infrastructure.Configuration;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>
/// Exactly where a component will put authoritative bytes, stated so two components can be
/// compared.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists because a green storage preflight proved nothing.</strong> In INT-1C′ the
/// preflight verified the external durable store - configured, present, writable, readable back,
/// hash-verifying, with capacity - and passed all seven checks, while the archive the acquisition
/// actually wrote through was routed somewhere else entirely. The preflight and the writer were
/// asking about two different stores and nothing compared them, so 56 MB of authoritative SEC
/// evidence landed in test build output behind a clean bill of health.
/// </para>
/// <para>
/// A descriptor is what makes that comparison possible. Each side resolves its own and
/// <see cref="AuthoritativeAcquisitionGate"/> refuses when they differ, so the gap closes by
/// construction rather than by anybody remembering to check.
/// </para>
/// <para>
/// <see cref="Identity"/> is deliberately the whole triple. Two stores with the same root and
/// different storage classes are not the same destination, and neither are two with the same class
/// and different roots.
/// </para>
/// </remarks>
/// <param name="StorageClass">Which class of store the component will write through.</param>
/// <param name="EffectiveRoot">The absolute, resolved directory. Not the configured value.</param>
/// <param name="IsSyntheticFixture">
/// Whether this root has been declared a throwaway fixture. A fixture is never authoritative.
/// </param>
/// <param name="IsContentAddressed">Whether objects are filed under their own content hash.</param>
public sealed record EffectiveStorageDescriptor(
    RawEvidenceStorageClass StorageClass,
    string EffectiveRoot,
    bool IsSyntheticFixture,
    bool IsContentAddressed)
{
    /// <summary>
    /// The comparable identity of this destination.
    /// </summary>
    /// <remarks>
    /// The root is compared as a full path with its trailing separator removed, so two spellings
    /// of one directory do not read as two destinations. Case is preserved: a comparison that
    /// lower-cased would be wrong on a case-sensitive filesystem, and the gate that consumes this
    /// uses <see cref="SameDestinationAs"/> rather than raw string equality.
    /// </remarks>
    public string Identity => $"{StorageClass}|{Normalise(EffectiveRoot)}|{IsSyntheticFixture}";

    /// <summary>
    /// Whether this destination may hold authoritative provider evidence at all.
    /// </summary>
    /// <remarks>
    /// Bulk provider bytes belong in the external durable store; the tracked repository archive is
    /// for small sealed reviewable sets and a synthetic fixture root is for things that are not
    /// evidence. Both of the other two are legitimate destinations for something - just never for
    /// an authoritative bulk acquisition.
    /// </remarks>
    public bool IsAuthoritative =>
        StorageClass == RawEvidenceStorageClass.ExternalDurable
        && !IsSyntheticFixture
        && EffectiveRoot.Length > 0;

    /// <summary>Whether two components would write to the same place in the same way.</summary>
    public bool SameDestinationAs(EffectiveStorageDescriptor other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return StorageClass == other.StorageClass
            && IsSyntheticFixture == other.IsSyntheticFixture
            && string.Equals(
                Normalise(EffectiveRoot),
                Normalise(other.EffectiveRoot),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public override string ToString() =>
        $"{StorageClass} at '{EffectiveRoot}'"
        + (IsSyntheticFixture ? " (synthetic fixture)" : string.Empty);

    /// <summary>
    /// A path in one canonical spelling, so two names for one directory compare equal.
    /// </summary>
    /// <remarks>
    /// <c>Path.GetFullPath</c> resolves <c>.</c>, <c>..</c> and mixed separators; the trailing
    /// separator is then removed because <c>C:\x</c> and <c>C:\x\</c> are the same directory and a
    /// substring comparison would otherwise call them different destinations.
    /// </remarks>
    internal static string Normalise(string path) => string.IsNullOrWhiteSpace(path)
        ? string.Empty
        : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
