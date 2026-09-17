using System.Collections.Immutable;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>
/// Decides whether a resolved archive root is somewhere raw evidence may durably live.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This exists because the alternative was measured.</strong> Every payload this system had
/// acquired came to be written beneath <c>tests/AI.Investment.Api.Tests/bin/Release/net8.0/archive</c>,
/// because the archive root used to be resolved against the working directory and under
/// <c>dotnet test</c> that is the test assembly's output folder. In DOM-3C a routine build-output
/// wipe removed 1,654 archived documents from it. The 74 split documents had been copied to the
/// tracked archive first and survived; roughly 1,580 others had not and did not, and 43 rows in
/// <c>quarantined_payloads</c> now point at bytes that no longer exist anywhere.
/// </para>
/// <para>
/// <strong>So the root is checked rather than trusted.</strong> <see cref="RawArchiveRoot"/> already
/// guarantees the root does not depend on the working directory; it says nothing about whether the
/// resulting directory survives a build. That is what this decides, and it decides it before a
/// single byte is written rather than after the bytes are gone.
/// </para>
/// <para>
/// <strong>A disposable root is still legitimate - but only when it is declared.</strong> Tests and
/// tools genuinely want a throwaway archive, and forbidding that would push them into sharing the
/// evidence store, which is worse. They set <c>RawArchive:SyntheticFixtureArchive</c> and say so out
/// loud. What is refused is the silent case: production configuration that happens to resolve into
/// build output, which is exactly how the loss happened.
/// </para>
/// </remarks>
public static class DurableEvidenceRoot
{
    /// <summary>
    /// The durable archive, relative to the repository root.
    /// </summary>
    /// <remarks>
    /// The same value <c>src/AI.Investment.Api/appsettings.json</c> configures and that
    /// <c>ReplaySixMembers.DurableArchiveRelativePath</c> already named with the note "Build output
    /// is never read". It is stated here so production code owns it rather than a tool.
    /// </remarks>
    public const string RepositoryRelativePath = "src/AI.Investment.Api/archive";

    /// <summary>The configuration key that declares a root deliberately disposable.</summary>
    public const string SyntheticFixtureKey = "RawArchive:SyntheticFixtureArchive";

    /// <summary>
    /// Path segments that mark a directory as regenerated, disposable or machine-temporary.
    /// </summary>
    /// <remarks>
    /// Matched as whole segments, case-insensitively, so a directory legitimately called
    /// <c>binaries</c> or <c>objects</c> is not caught while <c>bin</c> and <c>obj</c> are. The list
    /// is deliberately short: every entry is somewhere this repository, its SDK or Windows itself
    /// already deletes without asking.
    /// </remarks>
    public static ImmutableArray<string> VolatileSegments { get; } =
        ["bin", "obj", "artifacts", "TestResults", "Temp", "tmp", ".vs"];

    /// <summary>Whether an absolute path may hold durable raw evidence.</summary>
    public static bool IsDurable(string? absolutePath) => Refuse(absolutePath) is null;

    /// <summary>
    /// Why a root may not hold durable evidence, or <see langword="null"/> when it may.
    /// </summary>
    /// <remarks>
    /// Returns the reason rather than a bare <see langword="false"/> so the refusal can name the
    /// offending segment. A guard that says only "no" is one an operator works around.
    /// </remarks>
    public static string? Refuse(string? absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            return "no archive root was resolved at all";
        }

        var full = Path.GetFullPath(absolutePath);

        foreach (var segment in full.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var volatileSegment in VolatileSegments)
            {
                if (string.Equals(segment, volatileSegment, StringComparison.OrdinalIgnoreCase))
                {
                    return $"it lies under a '{segment}' directory, which is regenerated or disposable";
                }
            }
        }

        // The assembly's own output directory is the specific trap DOM-3C fell into: it is stable
        // for the life of a process, which is exactly long enough for everything to look correct.
        var baseDirectory = Path.GetFullPath(AppContext.BaseDirectory);

        if (full.Equals(baseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(
                baseDirectory.EndsWith(Path.DirectorySeparatorChar) ? baseDirectory : baseDirectory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            return "it lies under the running assembly's own output directory";
        }

        return null;
    }
}

/// <summary>
/// A raw-evidence archive was pointed at a directory that cannot hold evidence durably.
/// </summary>
/// <remarks>
/// Thrown at construction, before anything is fetched or written. Failing here costs a
/// misconfiguration; failing later costs the bytes.
/// </remarks>
public sealed class VolatileEvidenceRootException(string message) : Exception(message);

/// <summary>Raw evidence could not be persisted durably, so nothing downstream may proceed.</summary>
/// <remarks>
/// The whole point of DOM-3D's ordering - bytes, then hash, then normalisation - is that this
/// throws instead of letting a database fact outlive the evidence it was derived from.
/// </remarks>
public sealed class RawEvidencePersistenceException : Exception
{
    public RawEvidencePersistenceException(string message)
        : base(message)
    {
    }

    public RawEvidencePersistenceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
