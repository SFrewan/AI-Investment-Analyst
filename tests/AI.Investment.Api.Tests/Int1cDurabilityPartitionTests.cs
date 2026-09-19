using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Analytics.Financial;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Ingestion;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The sealed 400 on both evidence axes at once, derived and hash-verified.
/// </summary>
/// <remarks>
/// <para>
/// <strong>INT-1C′'s 37 / 0 / 363 partition was not wrong, it was one-dimensional.</strong> It
/// asked only whether a member had financial observations. That question calls a member finished
/// when its figures exist and the authoritative bytes behind them are gone - which is true of 27
/// of the 37, because the DOM-3C wipe took 418 CompanyFacts documents and left every observation
/// normalised from them in place.
/// </para>
/// <para>
/// So this classifies on both axes. Durability is established by <em>reading the object and
/// hashing it</em>, never by trusting a manifest entry: a declaration that an object exists is not
/// the object, and the difference is exactly what a cleaned directory erases.
/// </para>
/// <para>
/// Read-only, and it makes no provider request of any kind.
/// </para>
/// </remarks>
public sealed class Int1cDurabilityPartitionTests
{
    internal const string GateVariable = "AIINV_PARTITION_INT1CPP";

    internal const string ConnectionStringVariable = "AIINV_PARTITION_INT1CPP_DB";

    internal const string EvidenceRootVariable = "AIINV_EVIDENCE_ROOT";

    internal const string OutputVariable = "AIINV_PARTITION_INT1CPP_OUT";

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    private static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    private readonly ITestOutputHelper _output;

    public Int1cDurabilityPartitionTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Every_sealed_member_is_placed_on_both_evidence_axes()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The INT-1C″ partition is off. Set {GateVariable}=1, {ConnectionStringVariable} and "
            + $"{EvidenceRootVariable}.");

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;
        var evidenceRoot = Environment.GetEnvironmentVariable(EvidenceRootVariable);

        Assert.Contains("default_transaction_read_only=on", connectionString, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(evidenceRoot), $"{EvidenceRootVariable} must name the durable store.");

        await using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
            new ScopedWriteAuthorization());

        Assert.Equal(
            "on",
            await context.Database.SqlQueryRaw<string>(
                "select current_setting('transaction_read_only') as \"Value\"").SingleAsync());

        var database = await context.Database
            .SqlQueryRaw<string>("select current_database() as \"Value\"").SingleAsync();

        // ---- axis B: what the durable stores actually hold, verified by hash -----------------
        //
        // Both durable roots, not just the external one. The repository keeps authoritative bytes
        // in two storage classes - ExternalDurable for bulk provider responses, and the tracked
        // repository archive for small sealed sets - and a scan of one of them would report the
        // other's contents as missing. That is the same one-sided reading this whole stage exists
        // to correct, one level down.
        var roots = new[]
        {
            Path.Combine(evidenceRoot!, "sha256"),
            Path.Combine(RawArchiveRoot.Anchor(), "src", "AI.Investment.Api", "archive"),
        };

        var durable = VerifiedCompanyFactsSubjects(roots, out var scanned, out var corrupt);

        _output.WriteLine($"durable objects scanned across {roots.Length} roots: {scanned}");
        _output.WriteLine($"CompanyFacts documents held and hash-verified: {durable.Count}");
        _output.WriteLine($"objects whose bytes did not match their address: {corrupt}");

        Assert.Equal(0, corrupt);

        // ---- axis A: what production derived ---------------------------------------------------
        var rows = await context.Observations
            .AsNoTracking()
            .Where(o => o.Subject.Kind == "Company"
                && o.Subject.Identifier != null
                && o.Provenance.SourceId == SecEdgar
                && o.Attribute.StartsWith("financials."))
            .Select(o => new { Cik = o.Subject.Identifier!, o.Attribute, Period = o.Provenance.AsOfUtc })
            .ToListAsync();

        var byMember = rows
            .GroupBy(row => row.Cik, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        // ---- the partition ----------------------------------------------------------------------
        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        Assert.Equal(400, members.Count);

        var states = new List<SubjectEvidenceState>();
        var buckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var member in members.OrderBy(m => m.Cik, StringComparer.Ordinal))
        {
            var held = byMember.TryGetValue(member.Cik, out var found) ? found : [];

            var annualRevenuePeriods = held
                .Where(row => string.Equals(row.Attribute, FinancialFigures.Revenue, StringComparison.Ordinal))
                .Select(row => row.Period)
                .Distinct()
                .Count();

            var coverage = held.Count == 0
                ? ObservationCoverageStatus.None
                : annualRevenuePeriods > 0
                    ? ObservationCoverageStatus.Sufficient
                    : ObservationCoverageStatus.Partial;

            var durability = durable.Contains(member.Cik)
                ? RawEvidenceDurabilityStatus.HeldAndVerified
                : RawEvidenceDurabilityStatus.Absent;

            var state = new SubjectEvidenceState(
                member.Cik, coverage, durability, IsTargetable(member.Cik));

            states.Add(state);

            var bucket = Bucket(state);

            if (!buckets.TryGetValue(bucket, out var list))
            {
                list = [];
                buckets[bucket] = list;
            }

            list.Add(member.Cik);
        }

        foreach (var name in BucketNames)
        {
            buckets.TryAdd(name, []);

            _output.WriteLine($"  {name} = {buckets[name].Count}");
        }

        // ---- the accounting must close ------------------------------------------------------------
        Assert.Equal(400, buckets.Values.Sum(list => list.Count));
        Assert.Equal(400, states.Select(state => state.SubjectKey).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(states, state => state.Coverage == ObservationCoverageStatus.Unjudged);
        Assert.DoesNotContain(states, state => state.Durability == RawEvidenceDurabilityStatus.Unjudged);

        // Nobody is fully satisfied without both axes. The invariant, measured rather than argued.
        Assert.All(
            states.Where(state => state.IsFullySatisfied),
            state => Assert.Equal(RawEvidenceDurabilityStatus.HeldAndVerified, state.Durability));

        var satisfied = states.Count(state => state.IsFullySatisfied);
        var covered = states.Count(state => state.Coverage != ObservationCoverageStatus.None);

        _output.WriteLine($"  observation-covered = {covered}");
        _output.WriteLine($"  fully satisfied (both axes) = {satisfied}");

        // Satisfaction is a subset of coverage, always: a member cannot be complete on both axes
        // without being covered on one of them. This is the invariant.
        //
        // It replaces an assertion INT-1C″ wrote as `satisfied < covered`, which encoded that
        // stage's measurement - 10 satisfied against 37 covered - as though it were a rule. It was
        // a snapshot of a debt, and INT-1C′R closed that debt by acquiring the missing bytes, at
        // which point the assertion started demanding that the debt still exist. A test that fails
        // because the thing it was measuring got fixed is measuring the wrong thing; the gap is
        // reported below rather than required.
        Assert.True(
            satisfied <= covered,
            $"{satisfied} members are complete on both axes but only {covered} are covered at all. "
            + "Satisfaction cannot exceed coverage; one of the two measurements is wrong.");

        _output.WriteLine($"  durability debt (covered but not durable) = {covered - satisfied}");

        // ---- the derived next-stage target count ---------------------------------------------------
        var needs = states
            .GroupBy(state => state.Need)
            .ToDictionary(group => group.Key.ToString(), group => group.Count(), StringComparer.Ordinal);

        foreach (var entry in needs.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            _output.WriteLine($"  need {entry.Key} = {entry.Value}");
        }

        var providerTargets = states.Count(state =>
            state.Need is EvidenceAcquisitionNeed.ProviderAcquisitionRequired
                or EvidenceAcquisitionNeed.DurabilityBackfillRequired);

        _output.WriteLine($"  EXACT next provider target count = {providerTargets}");

        var partitionDigest = Digest(states.Select(state => state.Canonical()));

        _output.WriteLine($"  partition digest = {partitionDigest}");

        await WriteAsync(database, evidenceRoot!, scanned, durable, buckets, needs, providerTargets,
            partitionDigest, states);
    }

    // ---- buckets -------------------------------------------------------------------------------------

    private static readonly string[] BucketNames =
    [
        "CoveredAndDurable",
        "CoveredButRawMissing",
        "NotCoveredButDurableRawAvailable",
        "NotCoveredAndRawMissing",
        "ProviderPrerequisiteUnavailable",
        "OtherExplicitRefusal",
    ];

    private static string Bucket(SubjectEvidenceState state)
    {
        var durable = state.Durability == RawEvidenceDurabilityStatus.HeldAndVerified;
        var covered = state.Coverage != ObservationCoverageStatus.None;

        if (!state.IsTargetable && !durable && !covered)
        {
            return "ProviderPrerequisiteUnavailable";
        }

        return (covered, durable) switch
        {
            (true, true) => "CoveredAndDurable",
            (true, false) => "CoveredButRawMissing",
            (false, true) => "NotCoveredButDurableRawAvailable",
            (false, false) => "NotCoveredAndRawMissing",
        };
    }

    /// <summary>A CompanyFacts request needs a CIK and nothing else.</summary>
    private static bool IsTargetable(string cik) =>
        cik.Length == 10 && cik.All(char.IsAsciiDigit) && cik.TrimStart('0').Length > 0;

    // ---- the durable store ------------------------------------------------------------------------------

    /// <summary>
    /// Every subject the durable store holds a verified CompanyFacts document for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Read from the bytes, not from the manifest.</strong> A CompanyFacts document names
    /// its own CIK in its first field, so the subject is derived from the content rather than from
    /// a declaration that could have drifted. Every candidate is then hashed and compared with the
    /// address it is filed under, because an object that does not hash to its own name is not the
    /// object the manifest is talking about.
    /// </para>
    /// <para>
    /// Only the header is read to classify, and only classified documents are hashed in full - the
    /// store holds several hundred megabytes of market-price objects that are not candidates.
    /// </para>
    /// </remarks>
    private static HashSet<string> VerifiedCompanyFactsSubjects(
        IReadOnlyList<string> roots,
        out int scanned,
        out int corrupt)
    {
        var subjects = new HashSet<string>(StringComparer.Ordinal);

        scanned = 0;
        corrupt = 0;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileNameWithoutExtension(file);

                // Content-addressed objects only. The stores also hold small JSON sidecars, and
                // the extension differs by storage class - .raw externally, .bin in the tracked
                // archive - so the 64-hex name is what identifies a payload rather than the suffix.
                if (name.Length != 64 || !name.All(Uri.IsHexDigit))
                {
                    continue;
                }

                scanned++;

                var cik = CompanyFactsSubject(file);

                if (cik is null)
                {
                    continue;
                }

                var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

                if (!string.Equals(name, actual, StringComparison.OrdinalIgnoreCase))
                {
                    corrupt++;
                    continue;
                }

                subjects.Add(cik);
            }
        }

        return subjects;
    }

    /// <summary>The CIK a CompanyFacts document declares, or null if it is not one.</summary>
    private static string? CompanyFactsSubject(string file)
    {
        Span<byte> head = stackalloc byte[256];

        using var stream = File.OpenRead(file);

        var read = stream.Read(head);

        if (read <= 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(head[..read]);

        const string Marker = "\"cik\":";

        var start = text.IndexOf(Marker, StringComparison.Ordinal);

        if (start < 0)
        {
            return null;
        }

        var digits = text[(start + Marker.Length)..].TrimStart();
        var end = 0;

        while (end < digits.Length && char.IsAsciiDigit(digits[end]))
        {
            end++;
        }

        return end == 0 ? null : digits[..end].PadLeft(10, '0');
    }

    private static string Digest(IEnumerable<string> lines)
    {
        var ordered = lines.OrderBy(line => line, StringComparer.Ordinal).ToList();

        var builder = new StringBuilder();

        builder.Append("int1cpp-partition@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in ordered)
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    private async Task WriteAsync(
        string database,
        string evidenceRoot,
        int scanned,
        HashSet<string> durable,
        Dictionary<string, List<string>> buckets,
        Dictionary<string, int> needs,
        int providerTargets,
        string partitionDigest,
        List<SubjectEvidenceState> states)
    {
        var destination = Environment.GetEnvironmentVariable(OutputVariable);

        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(
            new
            {
                Schema = "int1cpp-two-dimensional-partition@1",
                Database = database,
                DurableStoreObjectsScanned = scanned,
                VerifiedCompanyFactsSubjects = durable.Count,
                SealedUniverseMembers = 400,
                Buckets = BucketNames.ToDictionary(
                    name => name, name => buckets[name].Count, StringComparer.Ordinal),
                BucketDigests = BucketNames.ToDictionary(
                    name => name, name => Digest(buckets[name]), StringComparer.Ordinal),
                BucketMembers = BucketNames.ToDictionary(
                    name => name, name => buckets[name], StringComparer.Ordinal),
                AcquisitionNeeds = needs,
                ExactNextProviderTargetCount = providerTargets,
                PartitionDigest = partitionDigest,
                Members = states.Select(state => new
                {
                    state.SubjectKey,
                    Coverage = state.Coverage.ToString(),
                    Durability = state.Durability.ToString(),
                    Need = state.Need.ToString(),
                    state.IsFullySatisfied,
                }),
            },
            Format));

        _output.WriteLine($"written: {destination}");
    }
}
