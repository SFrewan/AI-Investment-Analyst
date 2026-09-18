using System.Collections.Immutable;
using AI.Investment.Infrastructure.Configuration;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>One reason an authoritative acquisition was refused before it could dispatch.</summary>
/// <param name="Rule">A stable identifier for the rule that refused.</param>
/// <param name="Detail">What was wrong, in terms an operator can act on.</param>
public sealed record AcquisitionRefusal(string Rule, string Detail)
{
    public override string ToString() => $"[{Rule}] {Detail}";
}

/// <summary>
/// Decides whether an authoritative provider acquisition may dispatch at all.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Everything here runs before the first request.</strong> A provider request that cannot
/// be kept is worse than one never made: the bytes arrive, the fair-access budget is spent, the
/// ledger records something, and the evidence is gone. INT-1C′ spent 48 such requests.
/// </para>
/// <para>
/// The gate is deliberately a pure function over two descriptors and a set of forbidden roots. It
/// opens no file and contacts nothing, so it can be exercised exhaustively by unit tests and
/// called from any composition - the operational tool, a canary, or an integration test - without
/// any of them being able to hold a different opinion about what is allowed.
/// </para>
/// </remarks>
public static class AuthoritativeAcquisitionGate
{
    public const string SameStoreRule = "acquisition.preflight-matches-writer@1";
    public const string ExternalDurableRule = "acquisition.authoritative-storage-class@1";
    public const string NotSyntheticRule = "acquisition.not-synthetic-fixture@1";
    public const string DurableLocationRule = "acquisition.durable-location@1";
    public const string PreflightPassedRule = "acquisition.storage-preflight-passed@1";

    /// <summary>
    /// Path segments that may never hold authoritative provider evidence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every one of these is a directory something routinely deletes: a build, a clean, a test
    /// run, a cache sweep. <c>bin</c> is on the list because that is where DOM-3C lost roughly
    /// 1,580 raw documents, and <c>tests</c> because that is where INT-1C′ nearly lost 24 more.
    /// </para>
    /// <para>
    /// Matched as whole path segments against the canonical full path, never as a substring. A
    /// directory legitimately named <c>robins</c> contains the letters of <c>bin</c>, and a
    /// substring rule would refuse an operator's evidence store for a spelling accident.
    /// </para>
    /// </remarks>
    public static readonly ImmutableArray<string> ForbiddenSegments =
        ["bin", "obj", "tests", "test", "artifacts", "temp", "tmp", ".git"];

    /// <summary>
    /// Every reason this acquisition may not proceed. Empty means it may.
    /// </summary>
    /// <param name="preflightVerified">The store the storage preflight actually checked.</param>
    /// <param name="archiveWriter">The store the archive will actually write through.</param>
    /// <param name="preflightPassed">Whether that preflight reported success.</param>
    public static ImmutableArray<AcquisitionRefusal> Evaluate(
        EffectiveStorageDescriptor preflightVerified,
        EffectiveStorageDescriptor archiveWriter,
        bool preflightPassed)
    {
        ArgumentNullException.ThrowIfNull(preflightVerified);
        ArgumentNullException.ThrowIfNull(archiveWriter);

        var refusals = ImmutableArray.CreateBuilder<AcquisitionRefusal>();

        if (!preflightPassed)
        {
            refusals.Add(new AcquisitionRefusal(
                PreflightPassedRule,
                "The storage preflight did not pass. Nothing is dispatched against a store that "
                + "has not proved it can hold what the response will contain."));
        }

        // The H2 check, and the reason this type exists. Everything else here was already true in
        // INT-1C′ of the store the preflight looked at; what nobody compared was whether the
        // writer was going to use that store.
        if (!preflightVerified.SameDestinationAs(archiveWriter))
        {
            refusals.Add(new AcquisitionRefusal(
                SameStoreRule,
                $"The preflight verified {preflightVerified} and the archive writes through "
                + $"{archiveWriter}. A preflight against a different store is a clean bill of "
                + "health for somewhere the evidence will never be."));
        }

        if (archiveWriter.StorageClass != RawEvidenceStorageClass.ExternalDurable)
        {
            refusals.Add(new AcquisitionRefusal(
                ExternalDurableRule,
                $"Authoritative provider evidence requires {RawEvidenceStorageClass.ExternalDurable} "
                + $"and the writer is {archiveWriter.StorageClass}. The tracked repository archive "
                + "is for small sealed reviewable sets, not for a bulk acquisition."));
        }

        if (archiveWriter.IsSyntheticFixture)
        {
            refusals.Add(new AcquisitionRefusal(
                NotSyntheticRule,
                "The archive is declared a synthetic fixture. A fixture root is exempt from the "
                + "durable-root guard and forces tracked-repository semantics, so an acquisition "
                + "through one writes evidence somewhere nothing treats as evidence."));
        }

        foreach (var descriptor in new[] { preflightVerified, archiveWriter })
        {
            if (ForbiddenLocation(descriptor.EffectiveRoot) is { } segment)
            {
                refusals.Add(new AcquisitionRefusal(
                    DurableLocationRule,
                    $"'{descriptor.EffectiveRoot}' lies under a '{segment}' directory. That is a "
                    + "location a build, a clean or a test run removes, and raw provider bytes are "
                    + "the only copy of what a source returned."));
            }
        }

        return refusals.ToImmutable();
    }

    /// <summary>Whether an acquisition may dispatch.</summary>
    public static bool Permits(
        EffectiveStorageDescriptor preflightVerified,
        EffectiveStorageDescriptor archiveWriter,
        bool preflightPassed) =>
        Evaluate(preflightVerified, archiveWriter, preflightPassed).Length == 0;

    /// <summary>
    /// The forbidden path segment this root sits under, or null.
    /// </summary>
    /// <remarks>
    /// Whole-segment containment against the canonical full path. The root's own final segment
    /// counts too: a store rooted directly at <c>…\temp</c> is as volatile as one inside it.
    /// </remarks>
    public static string? ForbiddenLocation(string? absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            return null;
        }

        var full = EffectiveStorageDescriptor.Normalise(absolutePath);

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var segments = full.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            foreach (var forbidden in ForbiddenSegments)
            {
                if (string.Equals(segment, forbidden, comparison))
                {
                    return forbidden;
                }
            }
        }

        return null;
    }
}
