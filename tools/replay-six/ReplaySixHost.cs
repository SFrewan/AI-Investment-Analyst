using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AI.Investment.Tools.ReplaySix;

// =====================================================================================================================
// F8.24: the replay tool's host adapters - the only code in the tool that runs git or touches the backup file system.
//
// ReplaySixContract.cs decides from facts; this file gathers them. It is compiled into the tool and, by link, into
// AI.Investment.Api.Tests, so the exact production git invocation, NUL-separated diff parsing, committed-evidence retrieval
// and backup file-identity checks are exercised behaviourally against temporary git repositories, files, junctions and hard
// links. No database, no provider, no network.
//
// F8.23 M-1: every allowed-path check reads `git diff --no-renames --name-status -z`, so a rename is a deletion plus an
// addition and both paths are checked. M-2: the backup must be a plain file reached through no reparse point, whose opened
// handle resolves to exactly the authorised path, with one hard link, outside the repository's real path.
// =====================================================================================================================

/// <summary>One git invocation. <see cref="ExitCode"/> is -1 when git could not be started at all.</summary>
internal sealed record ReplayGitResult(int ExitCode, byte[] Stdout);

/// <summary>One changed path from a name-status diff. A rename or copy contributes both of its paths.</summary>
internal sealed record ReplayChangedPath(char Status, string Path);

/// <summary>The git facts the revision and EvidenceCommit guards judge. Arguments are argv entries, never a shell string.</summary>
internal static class ReplayGit
{
    public const string DefaultExecutable = "git";

    /// <summary>
    /// The strict diff form: no rename or copy detection, no external diff or text conversion, no colour, paths relative to the
    /// repository root, name-status, NUL-terminated fields (no quoting of spaces, tabs, newlines or non-ASCII).
    /// </summary>
    public static readonly IReadOnlyList<string> DiffArguments =
        ["-c", "core.quotepath=off", "diff", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--name-status", "-z"];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private const string StatusLetters = "ABCDMRTUX";

    public static ReplayGitResult Run(string repository, IReadOnlyList<string> arguments, string executable = DefaultExecutable)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(repository);

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";

        try
        {
            using var process = Process.Start(start);

            if (process is null)
            {
                return new ReplayGitResult(-1, []);
            }

            var stderr = process.StandardError.ReadToEndAsync();
            using var stdout = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(stdout);
            stderr.Wait();
            process.WaitForExit();

            return new ReplayGitResult(process.ExitCode, stdout.ToArray());
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException or AggregateException)
        {
            // Git missing or unstartable: every fact derived from it reads as unknown, and every guard refuses.
            return new ReplayGitResult(-1, []);
        }
    }

    public static string? Head(string repository, string executable = DefaultExecutable) =>
        Text(Run(repository, ["rev-parse", "--verify", "HEAD"], executable))?.Trim();

    public static string? PorcelainStatus(string repository, string executable = DefaultExecutable) =>
        Text(Run(repository, ["status", "--porcelain", "--untracked-files=all"], executable));

    /// <summary>True only when git answers "is an ancestor" (exit 0). "Not an ancestor" and every error read as false.</summary>
    public static bool IsAncestor(string repository, string ancestor, string descendant, string executable = DefaultExecutable) =>
        Run(repository, ["merge-base", "--is-ancestor", ancestor, descendant], executable).ExitCode == 0;

    /// <summary>True only for an existing commit object: a tag, tree or blob id is refused (F8.23 L-6).</summary>
    public static bool IsCommit(string repository, string objectId, string executable = DefaultExecutable) =>
        string.Equals(Text(Run(repository, ["cat-file", "-t", objectId], executable))?.Trim(), "commit", StringComparison.Ordinal);

    /// <summary>Every path touched between two revisions, from the strict diff form; null when git fails or its output is malformed.</summary>
    public static IReadOnlyList<ReplayChangedPath>? ChangedPaths(string repository, string from, string to, string executable = DefaultExecutable)
    {
        var result = Run(repository, [.. DiffArguments, from, to, "--"], executable);

        return result.ExitCode == 0 ? ParseNameStatus(result.Stdout) : null;
    }

    /// <summary>
    /// Parses <c>--name-status -z</c> output: a status field, then one path (two for R and C), each NUL-terminated. Strict UTF-8.
    /// Any malformed field returns null, which every guard treats as unreadable and refuses.
    /// </summary>
    public static IReadOnlyList<ReplayChangedPath>? ParseNameStatus(byte[] output)
    {
        ArgumentNullException.ThrowIfNull(output);

        string text;

        try
        {
            text = StrictUtf8.GetString(output);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        if (text.Length == 0)
        {
            return [];
        }

        if (text[^1] != '\0')
        {
            return null;
        }

        var fields = text[..^1].Split('\0');
        var changes = new List<ReplayChangedPath>();

        for (var i = 0; i < fields.Length;)
        {
            var status = fields[i++];

            if (status.Length == 0 || !StatusLetters.Contains(status[0], StringComparison.Ordinal) || !status[1..].All(char.IsAsciiDigit))
            {
                return null;
            }

            var pathCount = status[0] is 'R' or 'C' ? 2 : 1;

            if (i + pathCount > fields.Length)
            {
                return null;
            }

            for (var p = 0; p < pathCount; p++)
            {
                var path = fields[i++];

                if (path.Length == 0)
                {
                    return null;
                }

                changes.Add(new ReplayChangedPath(status[0], path));
            }
        }

        return changes;
    }

    /// <summary>The exact bytes of one blob at a commit, from the object database (never the working tree); null when absent.</summary>
    public static byte[]? Blob(string repository, string commit, string path, string executable = DefaultExecutable)
    {
        var result = Run(repository, ["cat-file", "blob", commit + ":" + path], executable);

        return result.ExitCode == 0 ? result.Stdout : null;
    }

    public static ReplayRevisionFacts RevisionFacts(string repository, string toolCommit, string? embeddedRevision, string? embeddedDirty, bool lockPresent, string executable = DefaultExecutable) =>
        new(
            embeddedRevision,
            embeddedDirty,
            Head(repository, executable),
            PorcelainStatus(repository, executable),
            IsAncestor(repository, toolCommit, "HEAD", executable),
            ChangedPaths(repository, toolCommit, "HEAD", executable)?.Select(c => c.Path).ToList(),
            lockPresent);

    public static ReplayEvidenceCommitFacts EvidenceFacts(string repository, ReplayAuthorization authorization, string executable = DefaultExecutable)
    {
        ArgumentNullException.ThrowIfNull(authorization);

        if (authorization.Phase != ReplayPhase.Real
            || !ReplayDigests.IsCommitHex(authorization.EvidenceCommit)
            || !ReplayDigests.IsCommitHex(authorization.ToolCommit)
            || !ReplayDigests.IsSha256Hex(authorization.RehearsalAuthorizationDigest))
        {
            return new ReplayEvidenceCommitFacts(false, false, false, null, null, null, null, null);
        }

        var evidence = authorization.EvidenceCommit!;
        var directory = ReplayEvidenceLocation.RelativeRoot + "/" + authorization.RehearsalAuthorizationDigest + "/";

        return new ReplayEvidenceCommitFacts(
            IsCommit(repository, evidence, executable),
            IsAncestor(repository, authorization.ToolCommit, evidence, executable),
            IsAncestor(repository, evidence, "HEAD", executable),
            ChangedPaths(repository, authorization.ToolCommit, evidence, executable)?.Select(c => c.Path).ToList(),
            ChangedPaths(repository, evidence, "HEAD", executable)?.Select(c => c.Path).ToList(),
            Blob(repository, evidence, directory + ReplayEvidenceLocation.SummaryName, executable),
            Blob(repository, evidence, directory + ReplayEvidenceLocation.FinalMemberRecordName, executable),
            Blob(repository, evidence, directory + ReplayEvidenceLocation.Gate6EvaluationName, executable));
    }

    private static string? Text(ReplayGitResult result)
    {
        if (result.ExitCode != 0)
        {
            return null;
        }

        try
        {
            return StrictUtf8.GetString(result.Stdout);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}

/// <summary>
/// F8.24 (F8.23 M-2): the authorised backup's real file identity and bytes. Fail closed: anything that cannot be proven to be one
/// plain external file, reached without aliasing, is refused.
/// </summary>
internal static class ReplayBackupFile
{
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;

    /// <summary>
    /// Verifies path shape, repository containment (lexical and real), the reparse-free path chain, and - from one open handle -
    /// the final path, hard-link count, size and streamed SHA-256. When <paramref name="hold"/> is true and every check passes,
    /// the handle is returned open with <see cref="FileShare.Read"/>: while it is held nobody can write, rename or delete the backup.
    /// </summary>
    public static (IReadOnlyList<string> Failures, FileStream? Held) Verify(ReplayAuthorization authorization, string repositoryRoot, bool hold)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(repositoryRoot);

        var path = authorization.BackupPath;
        var shape = ReplayAuthorizationGuard.BackupPathShape(path);

        if (shape.Count > 0)
        {
            return (shape, null);
        }

        if (!OperatingSystem.IsWindows())
        {
            return (["backup-path-refused: backup file identity can only be verified on Windows; refusing"], null);
        }

        string repositoryFull;
        string? repositoryReal;

        try
        {
            repositoryFull = TrimSeparators(Path.GetFullPath(repositoryRoot));
            repositoryReal = RealDirectoryPath(repositoryFull);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (["backup-path-refused: the repository's real path cannot be established (" + exception.GetType().Name + ")"], null);
        }

        if (repositoryReal is null)
        {
            return (["backup-path-refused: the repository path contains a reparse point whose target cannot be resolved"], null);
        }

        if (IsInside(path, repositoryFull) || IsInside(path, repositoryReal))
        {
            return (["backup-path-refused: the backup lies inside the repository: " + path], null);
        }

        var chain = ChainFailure(path);

        if (chain is not null)
        {
            return ([chain], null);
        }

        FileStream stream;

#pragma warning disable CA1031 // Deliberate: any failure to open the backup refuses; nothing is consumed or written.
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return (["backup-missing: the authorised backup does not exist: " + path], null);
        }
        catch (Exception exception)
        {
            return (["backup-missing: the authorised backup cannot be opened for verification (" + exception.GetType().Name + "): " + path], null);
        }
#pragma warning restore CA1031

        var keep = false;

        try
        {
            var failures = new List<string>();

#pragma warning disable CA1031 // Deliberate: any failure while verifying the opened handle refuses.
            try
            {
                failures.AddRange(HandleIdentityFailures(stream.SafeFileHandle, path, repositoryFull, repositoryReal));

                if (failures.Count == 0)
                {
                    failures.AddRange(ReplayBackupGuard.VerifyStream(authorization, stream));
                }
            }
            catch (Exception exception)
            {
                failures.Add("backup-missing: the authorised backup could not be verified (" + exception.GetType().Name + "): " + path);
            }
#pragma warning restore CA1031

            keep = hold && failures.Count == 0;

            return (failures, keep ? stream : null);
        }
        finally
        {
            if (!keep)
            {
                stream.Dispose();
            }
        }
    }

    private static List<string> HandleIdentityFailures(SafeFileHandle handle, string path, string repositoryFull, string repositoryReal)
    {
        if (!NativeMethods.GetFileInformationByHandle(handle, out var information))
        {
            return ["backup-missing: the backup's file information cannot be read (Win32 error " + Marshal.GetLastPInvokeError() + ")"];
        }

        // One precise reason per refusal, in order: kind, link count, then the path the handle really resolves to.
        if ((information.FileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0)
        {
            return ["backup-path-refused: the opened backup is a reparse point or a directory, not a plain file"];
        }

        if (information.NumberOfLinks != 1)
        {
            return ["backup-path-refused: the backup has " + information.NumberOfLinks + " hard links; its external ownership cannot be proven"];
        }

        var finalPath = FinalPath(handle);

        if (finalPath is null)
        {
            return ["backup-path-refused: the backup's final path cannot be read from its handle"];
        }

        if (!string.Equals(finalPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return ["backup-path-refused: the opened backup resolves to " + finalPath + ", not the authorised path " + path];
        }

        return IsInside(finalPath, repositoryFull) || IsInside(finalPath, repositoryReal)
            ? ["backup-path-refused: the opened backup lies inside the repository: " + finalPath]
            : [];
    }

    /// <summary>The handle's normalised DOS path without the \\?\ prefix; null for a network path or when it cannot be read.</summary>
    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var length = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);

        if (length >= buffer.Length)
        {
            buffer = new char[length + 1];
            length = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }

        if (length == 0 || length >= buffer.Length)
        {
            return null;
        }

        var text = new string(buffer, 0, (int)length);

        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
    }

    /// <summary>Every existing component from the root to the file must be a plain directory or file; the last must be a file.</summary>
    private static string? ChainFailure(string path)
    {
        var root = Path.GetPathRoot(path);

        if (string.IsNullOrEmpty(root))
        {
            return "backup-path-refused: the backup path has no root: " + path;
        }

        var current = root;
        var segments = path[root.Length..].Split(Path.DirectorySeparatorChar);

        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var last = i == segments.Length - 1;
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);

            if (!info.Exists)
            {
                return "backup-missing: the authorised backup does not exist: " + path;
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return "backup-path-refused: a reparse point (junction, symbolic link or mount point) is in the backup path: " + current;
            }

            if (last && info is DirectoryInfo)
            {
                return "backup-path-refused: the backup path names a directory, not a file: " + path;
            }

            if (!last && info is not DirectoryInfo)
            {
                return "backup-missing: a component of the backup path is not a directory: " + current;
            }
        }

        return null;
    }

    /// <summary>The directory's path with every reparse-point component resolved to its final target; null when one cannot be resolved.</summary>
    private static string? RealDirectoryPath(string directory)
    {
        var root = Path.GetPathRoot(directory);

        if (string.IsNullOrEmpty(root))
        {
            return null;
        }

        var current = root;

        foreach (var segment in directory[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var info = new DirectoryInfo(current);

            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);

                if (target is null)
                {
                    return null;
                }

                current = TrimSeparators(Path.GetFullPath(target.FullName));
            }
        }

        return TrimSeparators(current);
    }

    private static bool IsInside(string path, string directory) =>
        string.Equals(path, directory, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string TrimSeparators(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);
    }
}

/// <summary>
/// F8.24: the write-free verification performed before the lock (check A) and again immediately before consumption (check B):
/// backup identity and bytes, and for a real phase the EvidenceCommit with its committed rehearsal evidence. Check B keeps the
/// verified backup handle open until disposal, so the backup cannot be written, renamed or deleted during the run.
/// </summary>
internal sealed class ReplayPreconsumption : IDisposable
{
    private readonly string _repository;
    private readonly ReplayAuthorization _authorization;
    private readonly string _gitExecutable;
    private FileStream? _heldBackup;

    public ReplayPreconsumption(string repository, ReplayAuthorization authorization, string gitExecutable = ReplayGit.DefaultExecutable)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _gitExecutable = gitExecutable ?? throw new ArgumentNullException(nameof(gitExecutable));
    }

    public bool HoldsBackup => _heldBackup is not null;

    /// <summary>
    /// F8.26 (F8.25 LOW-1): the opened backup is owned by this local until ownership transfers to <see cref="_heldBackup"/>,
    /// which happens exactly once and only when every check has passed. Any refusal, and any exception thrown while the
    /// evidence is read, disposes it in the finally - never a finalizer.
    /// </summary>
    public IReadOnlyList<string> Verify(bool holdBackup)
    {
        ReleaseBackup();

        var (backupFailures, held) = ReplayBackupFile.Verify(_authorization, _repository, holdBackup);
        var transferred = false;

        try
        {
            var evidenceFailures = ReplayEvidenceCommitGuard.Check(_authorization, ReplayGit.EvidenceFacts(_repository, _authorization, _gitExecutable));

            if (evidenceFailures.Count == 0)
            {
                _heldBackup = held;
                transferred = true;
            }

            return [.. backupFailures, .. evidenceFailures];
        }
        finally
        {
            if (!transferred)
            {
                held?.Dispose();
            }
        }
    }

    public void Dispose() => ReleaseBackup();

    private void ReleaseBackup()
    {
        _heldBackup?.Dispose();
        _heldBackup = null;
    }
}
