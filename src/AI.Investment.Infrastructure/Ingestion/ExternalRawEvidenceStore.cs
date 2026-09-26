using System.Collections.Immutable;
using System.Security.Cryptography;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Infrastructure.Configuration;
using Microsoft.Extensions.Options;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>
/// Decides whether a configured directory may hold external raw evidence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Stricter than the tracked class, and differently strict.</strong>
/// <see cref="DurableEvidenceRoot"/> refuses anything a build regenerates, which is right for both
/// classes. An external root must additionally be a real, absolute, writable directory that is not a
/// file and not inside the repository's own output - because the whole point of the class is to be
/// somewhere the repository is not.
/// </para>
/// <para>
/// <strong>It does not refuse the repository itself.</strong> The tracked class intentionally lives
/// there, and a policy that forbade the repository outright would forbid the storage class the 118
/// existing objects use. What is forbidden is the volatile part.
/// </para>
/// </remarks>
public static class ExternalEvidenceRoot
{
    /// <summary>The configuration key that names the external root.</summary>
    public const string ConfigurationKey = "RawEvidence:ExternalRootPath";

    /// <summary>Why a path may not be an external evidence root, or <see langword="null"/> when it may.</summary>
    public static string? Refuse(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return $"no external evidence root is configured; set {ConfigurationKey}";
        }

        if (!Path.IsPathFullyQualified(configuredPath))
        {
            return "the external evidence root must be an absolute path, so it cannot depend on where a "
                + "process was started or on which repository is checked out";
        }

        string full;

        try
        {
            full = Path.GetFullPath(configuredPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "the external evidence root is not a usable path";
        }

        if (File.Exists(full))
        {
            return "the external evidence root resolves to a file";
        }

        // Everything the tracked policy refuses, an external root refuses too.
        if (DurableEvidenceRoot.Refuse(full) is { } volatileRefusal)
        {
            return volatileRefusal;
        }

        return null;
    }

    /// <summary>Whether a configured path may be used as an external evidence root.</summary>
    public static bool IsAcceptable(string? configuredPath) => Refuse(configuredPath) is null;
}

/// <summary>What a store did with the bytes it was given.</summary>
public enum RawEvidenceWriteOutcome
{
    /// <summary>The object was not there and now is.</summary>
    Created = 0,

    /// <summary>The object was already there, verified, and reused.</summary>
    Reused = 1,
}

/// <summary>An object's address and what happened when it was written.</summary>
public sealed record RawEvidenceWriteResult(RawEvidenceAddress Address, RawEvidenceWriteOutcome Outcome, long SizeBytes);

/// <summary>
/// A content-addressed raw evidence store on a configured directory outside the repository.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Same protocol as the tracked archive, because the protocol was the part worth keeping.</strong>
/// Hash the bytes, write to a temporary file, fsync, read back and re-hash, move atomically into an
/// address that is never overwritten, and only then return. DOM-3D established that sequence after
/// 1,569 documents were lost by writes that succeeded somewhere disposable; the storage class
/// changed in DOM-3F and the sequence did not.
/// </para>
/// <para>
/// <strong>The caller's hash is never trusted.</strong> Bytes are hashed here, on the way in and
/// again on the way out. A store that believed an address it was handed would let a caller file one
/// document under another's name, which is the one way a content-addressed archive can lie.
/// </para>
/// <para>
/// <strong>Reads fail closed.</strong> Missing root, missing object and corrupt object are three
/// different answers and none of them is an empty result. Nothing here searches an alternative
/// location: an object is where its address says or it is not held.
/// </para>
/// </remarks>
public sealed class ExternalRawEvidenceStore
{
    private readonly RawEvidenceOptions _options;

    public ExternalRawEvidenceStore(IOptions<RawEvidenceOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options.Value;
    }

    /// <summary>Whether this store can be used at all, given configuration.</summary>
    public bool IsConfigured => ExternalEvidenceRoot.IsAcceptable(_options.ExternalRootPath);

    /// <summary>Why the store is unusable, or <see langword="null"/>.</summary>
    public string? ConfigurationRefusal => ExternalEvidenceRoot.Refuse(_options.ExternalRootPath);

    /// <summary>The resolved root, or a refusal.</summary>
    /// <exception cref="RawEvidenceStoreUnavailableException">The configured root is unusable.</exception>
    public string Root()
    {
        if (ExternalEvidenceRoot.Refuse(_options.ExternalRootPath) is { } refusal)
        {
            throw new RawEvidenceStoreUnavailableException(
                "The external raw evidence store is unavailable: " + refusal + ". Raw provider bytes are the only "
                + "copy of what a source returned, so nothing is written anywhere else instead.");
        }

        return Path.GetFullPath(_options.ExternalRootPath);
    }

    /// <summary>
    /// Stores bytes and does not return until they are on disk and verified.
    /// </summary>
    /// <exception cref="RawEvidenceStoreUnavailableException">The root is unusable.</exception>
    /// <exception cref="RawEvidencePersistenceException">The bytes are not durably and verifiably stored.</exception>
    public async Task<RawEvidenceWriteResult> WriteAsync(
        ReadOnlyMemory<byte> payload,
        string? source = null,
        string? payloadKind = null,
        CancellationToken cancellationToken = default)
    {
        var root = Root();
        var hash = ContentHash.Compute(payload.Span);
        var address = RawEvidenceAddress.External(hash, source, payloadKind);
        var destination = address.ResolveAgainst(root);

        if (File.Exists(destination))
        {
            // Identical content converges on one object. Verified before reuse, because an address
            // that answers with the wrong bytes is worse than one that answers with none.
            await VerifyAsync(destination, hash, cancellationToken).ConfigureAwait(false);

            return new RawEvidenceWriteResult(address, RawEvidenceWriteOutcome.Reused, payload.Length);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("n");

        try
        {
            await using (var stream = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
            {
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);

                // flushToDisk: handing bytes to the operating system is not the same as surviving a
                // power cut, and evidence is worth the fsync.
                stream.Flush(flushToDisk: true);
            }

            // Verified before it is given its real name, so a temporary file is the worst thing a
            // failure here can leave behind.
            await VerifyAsync(temporary, hash, cancellationToken).ConfigureAwait(false);

            File.Move(temporary, destination, overwrite: false);
        }
        catch (IOException) when (File.Exists(destination))
        {
            // Another writer won the race with the same bytes. Content addressing means there is
            // nothing to reconcile - but it is still verified rather than assumed.
            await VerifyAsync(destination, hash, cancellationToken).ConfigureAwait(false);

            return new RawEvidenceWriteResult(address, RawEvidenceWriteOutcome.Reused, payload.Length);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        await VerifyAsync(destination, hash, cancellationToken).ConfigureAwait(false);

        return new RawEvidenceWriteResult(address, RawEvidenceWriteOutcome.Created, payload.Length);
    }

    /// <summary>Whether the object at this address is present. Existence only; no verification.</summary>
    public bool Exists(RawEvidenceAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        return IsConfigured && File.Exists(address.ResolveAgainst(Root()));
    }

    /// <summary>
    /// Reads an object, returning bytes only when they still answer to their own address.
    /// </summary>
    /// <exception cref="RawEvidenceStoreUnavailableException">The root is unusable.</exception>
    /// <exception cref="MissingRawEvidenceException">The object is not held.</exception>
    /// <exception cref="RawEvidencePersistenceException">The object is corrupt.</exception>
    public async Task<byte[]> ReadAsync(RawEvidenceAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);

        var path = address.ResolveAgainst(Root());

        if (!File.Exists(path))
        {
            throw new MissingRawEvidenceException(
                $"No raw evidence object is held at {address.RelativeObjectPath}. The address is well formed and the "
                + "store is available; the bytes are simply not here, and nothing else will be returned in their place.");
        }

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        if (!string.Equals(actual, address.ContentHash.Value, StringComparison.Ordinal))
        {
            throw new RawEvidencePersistenceException(
                $"The raw evidence object at {address.RelativeObjectPath} hashes to {actual}, not to the "
                + $"{address.ContentHash.Value} its address claims. A content-addressed object whose bytes do not "
                + "match its own name is corrupt, and corrupt evidence is not returned.");
        }

        return bytes;
    }

    /// <summary>Every object held, as addresses. Debris from an interrupted write is skipped.</summary>
    public ImmutableArray<RawEvidenceAddress> Enumerate()
    {
        if (!IsConfigured)
        {
            return [];
        }

        var root = Root();
        var prefix = Path.Combine(root, RawEvidenceAddress.ExternalPrefix);

        if (!Directory.Exists(prefix))
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<RawEvidenceAddress>();

        foreach (var path in Directory.EnumerateFiles(prefix, "*" + RawEvidenceAddress.ExternalExtension, SearchOption.AllDirectories))
        {
            if (ContentHash.TryCreate(Path.GetFileNameWithoutExtension(path), out var hash))
            {
                builder.Add(RawEvidenceAddress.External(hash));
            }
        }

        return builder.ToImmutable();
    }

    /// <summary>How many times a read-back is attempted while another handle transiently holds the object.</summary>
    public const int ReadBackAttempts = 10;

    /// <summary>
    /// Reads an object back for verification, tolerating only a transient sharing or lock violation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Why this exists.</strong> Concurrent writers of identical bytes converge on one object:
    /// one renames its temporary file into place while the others find the object already there and
    /// read it back. A rename holds the file with delete access for an instant, and a reader that
    /// shares only read access collides with it and gets a sharing violation. That is not a failure
    /// of durability - the bytes are there - but it was reported as one. SHAR-DATA-1D's flake gate
    /// caught it once in five suite runs; a stress harness reproduced it in 20 of 400 iterations.
    /// </para>
    /// <para>
    /// <strong>What it does not relax.</strong> The object is opened sharing read, write and delete,
    /// so it does not itself collide; only a sharing or lock violation is retried, a bounded number
    /// of times with a short growing pause; any other error, or a violation that outlasts the
    /// attempts, fails closed exactly as before. The bytes read are still hashed and must still match
    /// their address.
    /// </para>
    /// </remarks>
    private static async Task<byte[]> ReadBackAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, useAsync: true);
                using var buffer = new MemoryStream();

                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

                return buffer.ToArray();
            }
            catch (IOException exception) when (IsTransientSharingViolation(exception) && attempt < ReadBackAttempts)
            {
                await Task.Delay(10 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION, and nothing else.</summary>
    public static bool IsTransientSharingViolation(IOException exception) =>
        (exception.HResult & 0xFFFF) is 32 or 33 && exception is not FileNotFoundException and not DirectoryNotFoundException;

    private static async Task VerifyAsync(string path, ContentHash expected, CancellationToken cancellationToken)
    {
        byte[] stored;

        try
        {
            stored = await ReadBackAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            throw new RawEvidencePersistenceException(
                $"The raw evidence object {expected.Value} could not be read back after being written, so it is not "
                + "known to be durably stored and nothing may be derived from it.",
                exception);
        }

        var actual = Convert.ToHexString(SHA256.HashData(stored)).ToLowerInvariant();

        if (!string.Equals(actual, expected.Value, StringComparison.Ordinal))
        {
            throw new RawEvidencePersistenceException(
                $"The raw evidence object at the address {expected.Value} hashes to {actual}. It is not overwritten "
                + "and it is not reused, because either the stored bytes or the incoming bytes are wrong and this "
                + "cannot tell which.");
        }
    }
}

/// <summary>The external raw evidence store cannot be used, so nothing may be written.</summary>
/// <remarks>
/// Deliberately not a silent fallback. DOM-3F §18 is explicit that an unavailable external root must
/// stop an acquisition rather than divert it, and stop it before a provider is dispatched: bytes that
/// cannot be retained should not be fetched.
/// </remarks>
public sealed class RawEvidenceStoreUnavailableException(string message) : Exception(message);
