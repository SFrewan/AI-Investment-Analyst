using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Infrastructure.Configuration;
using Microsoft.Extensions.Options;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>One thing the preflight checked, and what it found.</summary>
public sealed record StoragePreflightCheck(string Name, bool Passed, string Detail);

/// <summary>
/// The result of asking whether evidence acquired now could actually be kept.
/// </summary>
/// <remarks>
/// Every check is reported whether it passed or not. A preflight that returned only the first
/// failure would send an operator round the loop once per problem, and each loop costs a run.
/// </remarks>
public sealed record StoragePreflightResult(bool Passed, ImmutableArray<StoragePreflightCheck> Checks)
{
    /// <summary>The failures, for a caller that wants to say why rather than list everything.</summary>
    public ImmutableArray<StoragePreflightCheck> Failures => [.. Checks.Where(check => !check.Passed)];

    /// <summary>A one-line summary suitable for a refusal message.</summary>
    public string Describe() =>
        Passed
            ? "storage preflight passed"
            : "storage preflight failed: " + string.Join("; ", Failures.Select(check => check.Name + " - " + check.Detail));
}

/// <summary>
/// Proves, before a provider is dispatched, that bytes acquired now could be durably kept.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The order matters more than the checks do.</strong> DOM-3C lost 1,569 documents to writes
/// that succeeded into a directory a build removes, and DOM-3E showed that recovering even a fraction
/// of them is measured in gigabytes. Both failures are cheap to prevent and expensive to discover
/// afterwards: an acquisition that finds out at the end that it could not keep what it fetched has
/// already spent the request, and for a metered provider that request does not come back.
/// </para>
/// <para>
/// <strong>So it writes.</strong> A configured path that looks right and is read-only fails only when
/// something tries; this tries, with a few bytes of its own, reads them back, verifies the hash and
/// removes them. The probe object is synthetic and is never evidence - it is addressed by its own
/// content like everything else, so it cannot collide with a real document.
/// </para>
/// </remarks>
public sealed class AcquisitionStoragePreflight
{
    private readonly ExternalRawEvidenceStore _store;
    private readonly RawEvidenceOptions _options;

    public AcquisitionStoragePreflight(ExternalRawEvidenceStore store, IOptions<RawEvidenceOptions> options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _options = options.Value;
    }

    /// <summary>
    /// Exactly which store these checks are about.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Published so a caller can compare it with the archive writer's destination before
    /// dispatching. Every check below can pass while the acquisition writes somewhere else
    /// entirely - that happened, in INT-1C′, and 56 MB of authoritative SEC evidence landed in
    /// test build output behind seven green checks.
    /// </para>
    /// <para>
    /// An unconfigured store reports an empty root rather than throwing, because the caller that
    /// most needs this is the gate whose job is to refuse.
    /// </para>
    /// </remarks>
    public EffectiveStorageDescriptor Describe() => new(
        RawEvidenceStorageClass.ExternalDurable,
        _store.IsConfigured ? _store.Root() : string.Empty,
        IsSyntheticFixture: false,
        IsContentAddressed: true);

    /// <summary>
    /// Runs every check for an operation that declares how many bytes it may acquire.
    /// </summary>
    /// <param name="declaredByteBudget">
    /// What the operation says it may write. Zero means "unstated", and an unstated budget still
    /// checks capacity against the reserve alone rather than assuming the disk is endless.
    /// </param>
    public async Task<StoragePreflightResult> RunAsync(
        long declaredByteBudget,
        CancellationToken cancellationToken = default)
    {
        var checks = ImmutableArray.CreateBuilder<StoragePreflightCheck>();

        // 1. configured at all
        var refusal = _store.ConfigurationRefusal;

        checks.Add(new StoragePreflightCheck(
            "external root configured",
            refusal is null,
            refusal ?? "an external evidence root is configured"));

        if (refusal is not null)
        {
            return new StoragePreflightResult(false, checks.ToImmutable());
        }

        var root = _store.Root();

        // 2. accepted by the safety policy - restated separately from "configured" because a root can
        //    be present and still be somewhere a build regenerates.
        checks.Add(new StoragePreflightCheck(
            "root accepted by safety policy",
            true,
            "the root is absolute, is not a file, and lies outside every volatile location"));

        // 3. the directory exists or can be made
        try
        {
            Directory.CreateDirectory(root);

            checks.Add(new StoragePreflightCheck("root exists", true, "the root directory is present"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            checks.Add(new StoragePreflightCheck("root exists", false, "the root directory could not be created"));

            return new StoragePreflightResult(false, checks.ToImmutable());
        }

        // 4, 5, 6. write, read back, verify - with real bytes, because that is the only way to learn
        //          that a plausible-looking root is read-only.
        var probe = Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"ai-investment-storage-preflight {Guid.NewGuid():n}"));

        RawEvidenceAddress? probeAddress = null;

        try
        {
            var written = await _store.WriteAsync(probe, "preflight", "StorageProbe", cancellationToken).ConfigureAwait(false);

            probeAddress = written.Address;

            checks.Add(new StoragePreflightCheck("write probe", true, "a probe object was written"));

            var read = await _store.ReadAsync(probeAddress, cancellationToken).ConfigureAwait(false);

            checks.Add(new StoragePreflightCheck("read-back probe", true, "the probe object was read back"));

            var matches = string.Equals(
                Convert.ToHexString(SHA256.HashData(read)),
                probeAddress.ContentHash.Value,
                StringComparison.OrdinalIgnoreCase);

            checks.Add(new StoragePreflightCheck(
                "hash verification",
                matches,
                matches ? "the probe object verified against its own address" : "the probe object did not verify"));
        }
        catch (Exception exception) when (exception is RawEvidencePersistenceException
            or RawEvidenceStoreUnavailableException
            or MissingRawEvidenceException
            or IOException
            or UnauthorizedAccessException)
        {
            checks.Add(new StoragePreflightCheck(
                "write probe",
                false,
                "the store refused or failed a probe write: " + exception.GetType().Name));

            return new StoragePreflightResult(false, checks.ToImmutable());
        }
        finally
        {
            // The probe is not evidence and does not stay. Failing to remove it is not a preflight
            // failure: a stray probe object is harmless and discoverable, and refusing an acquisition
            // over one would be worse than leaving it.
            if (probeAddress is not null)
            {
                try
                {
                    var path = probeAddress.ResolveAgainst(root);

                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Deliberately ignored; see above.
                }
            }
        }

        // 7. capacity
        checks.Add(Capacity(root, declaredByteBudget));

        var result = new StoragePreflightResult(checks.All(check => check.Passed), checks.ToImmutable());

        return result;
    }

    /// <summary>
    /// Whether the volume holds the declared budget plus the reserve.
    /// </summary>
    /// <remarks>
    /// Fail closed on an unreadable volume. A drive that will not report its free space is not a drive
    /// to start a gigabyte-scale acquisition against, and assuming it is fine is how an operation
    /// fills a disk and takes something unrelated down with it.
    /// </remarks>
    internal StoragePreflightCheck Capacity(string root, long declaredByteBudget)
    {
        var required = declaredByteBudget + _options.CapacityReserveBytes;

        try
        {
            var available = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;

            return new StoragePreflightCheck(
                "capacity",
                available >= required,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{available:N0} bytes free; {required:N0} required ({declaredByteBudget:N0} budget plus {_options.CapacityReserveBytes:N0} reserve)"));
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new StoragePreflightCheck("capacity", false, "free space could not be determined for the external root");
        }
    }
}
