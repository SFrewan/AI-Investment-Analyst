using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using Npgsql;

namespace AI.Investment.Tools.ReplaySix;

// =====================================================================================================================
// The F8.13 / F8.14 / F8.16 replay contract for the six Category-E members, as pure, database-free code.
//
// Everything in this file is deterministic and takes its facts as arguments: no database, no provider, no network, no
// clock, no environment and no file system. Program.cs gathers the facts and performs the one write path; this file
// decides. It is compiled into the tool and, by link, into AI.Investment.Api.Tests so every guard is tested without a
// database.
//
// Ratified owner decisions it encodes: O-1 whole stored series (no span clamp anywhere in this path); O-2 option M
// compensating controls (M1-M5); O-3 backup and restore rehearsal mandatory before any real replay.
// F8.16 fixes the F8.15 review findings F-01..F-07 and the LOW items recorded in stage-f8.16.
// =====================================================================================================================

/// <summary>One pinned member: identity, durable input, original run and the preflight-measured expectations.</summary>
internal sealed record ReplayMember(
    int Order,
    string Symbol,
    string Cik,
    string ContentHash,
    long PayloadBytes,
    string SidecarSha256,
    long SidecarBytes,
    string RetrievedAtUtc,
    string RunId,
    string CorrelationId,
    int ExpectedObservations,
    int ExpectedRejectedRows,
    int ExpectedSplitObservations,
    string HistoricalQuarantineRuleId,
    string HistoricalQuarantineAtUtc)
{
    public const string SubjectKind = "Security";
    public const string SourceId = "eodhd-eod";
    public const string Category = "MarketPrices";

    public string SubjectIdentifier => Symbol;

    public string IdempotencyKey => "normalization.record:" + RunId;
}

/// <summary>The six members, in the only order the tool processes them. SHPW is last by contract.</summary>
internal static class ReplaySixMembers
{
    /// <summary>The commit holding the 12 durable inputs (F8.11).</summary>
    public const string DurableInputCommit = "43b835579ba97deba547139fdb2c639978c6ba95";

    /// <summary>The F8.11 source-to-destination manifest digest, as recorded in stage-f8.11.</summary>
    public const string InputManifestSha256 = "ac100afd97a2568d8152a2962242bc00674aa9a2d1bbd18515c3ee941491d513";

    /// <summary>The durable archive root, relative to the repository. Build output is never read.</summary>
    public const string DurableArchiveRelativePath = "src/AI.Investment.Api/archive";

    public const string CloseAttribute = "security.close";

    public const string SplitAttribute = "security.split-ratio";

    public const int TotalExpectedObservations = 3832;

    // Values: F8.11 manifest and F8.12 section A (payload and sidecar hashes and lengths, re-verified on disk), and the
    // six-member preflight v2 machine record (run ids, correlations, admitted and rejected counts, historical quarantine).
    public static readonly IReadOnlyList<ReplayMember> All =
    [
        new(1, "NGM.US", "0001426332", "f82a23c8fb2927a987371760479fce7020ea2e1295a4b7215309f9b34bc7346d", 72300,
            "ac73024920131f85db69683ad82e5d27d944ee30fb26fe9321c38462dccabed2", 122, "2026-09-05T01:31:47.1127109Z",
            "83c9768b-6f83-480d-8701-df199ac77a43", "batch-NGM-MarketPrices", 653, 1, 0,
            "market-data.unreadable-row@1", "2026-09-05T01:31:49.6117630Z"),
        new(2, "SDC.US", "0001775625", "923871b18d3d52c03ad41705566a5e794b782ec9d8fe552b59978bca0841b16c", 63769,
            "7143fa3008bc218d1c9504f3c8d984a816c3b8be64463fdc2187a118cff32c48", 122, "2026-09-05T02:04:34.9755644Z",
            "2feb487e-9913-45ec-af42-dc494e3bc3ce", "batch-SDC-MarketPrices", 569, 2, 0,
            "market-data.unreadable-row@1", "2026-09-05T02:04:38.7280620Z"),
        new(3, "LGIQ.US", "0001335112", "6641c40203c2aa7fbddea7758f2380585d1544839ead0417bdb1b09924935513", 104779,
            "230864bf003af458bf6bdd9ef7de0ab9089f8179a242e07f8629f28499468e2d", 123, "2026-09-05T01:28:07.0935728Z",
            "8e29d1bf-8963-4a77-8e67-5a00a4d3632c", "batch-LGIQ-MarketPrices", 900, 3, 0,
            "market-data.unreadable-row@1", "2026-09-05T01:28:09.5326120Z"),
        new(4, "ONEM.US", "0001404123", "c4c76ee86cb00eb599a8dd6571f0a2665c0b33189f561aa27778c3c4957f81db", 42815,
            "df7703e5100b7705a817a688f04b67f221df6264b5a0dd2d1c284fa8b4cc0246", 122, "2026-09-05T01:57:24.9605289Z",
            "b86708d5-f95b-4330-bbe5-194156d91d91", "batch-ONEM-MarketPrices", 378, 3, 0,
            "market-data.unreadable-row@1", "2026-09-05T01:57:25.2466450Z"),
        new(5, "QUMU.US", "0000892482", "906e1576088351ea9ab4f8008641c5d184699dfb2c711e830c9d3a59f6c0ead9", 40250,
            "fcb2f2c09601600e514581842ec1e0caa80a74e0ad73ac792b969bee4c3f1e63", 122, "2026-09-05T01:59:30.9035762Z",
            "41321466-4866-471e-bea7-4826d9a32c85", "batch-QUMU-MarketPrices", 363, 5, 0,
            "market-data.unreadable-row@1", "2026-09-05T01:59:33.0311220Z"),
        new(6, "SHPW.US", "0001784851", "a4527d807a7006e0f9c989fe7383bb466b2fa73c26b85a03b48e865446095458", 108642,
            "a5ff9a715ae89c838026c65d7daac66a14214b7d49dde0dc57bcc6d415202a03", 123, "2026-09-05T02:06:32.0728098Z",
            "f1e15943-f09d-4780-903c-381119841084", "batch-SHPW-MarketPrices", 969, 20, 1,
            "market-data.unreadable-row@1", "2026-09-05T02:06:36.5430510Z"),
    ];

    /// <summary>The processing order, re-derived and asserted rather than assumed from the list literal.</summary>
    public static IReadOnlyList<ReplayMember> Ordered()
    {
        var ordered = All.OrderBy(m => m.Order).ToList();

        var expected = new[] { "NGM.US", "SDC.US", "LGIQ.US", "ONEM.US", "QUMU.US", "SHPW.US" };

        if (!ordered.Select(m => m.Symbol).SequenceEqual(expected, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("The pinned replay order is not NGM, SDC, LGIQ, ONEM, QUMU, SHPW.");
        }

        if (ordered.Sum(m => m.ExpectedObservations) != TotalExpectedObservations)
        {
            throw new InvalidOperationException("The pinned per-member observations do not total 3,832.");
        }

        return ordered;
    }

    /// <summary>A digest of every pinned input fact. An authorisation binds to this as well as to each value.</summary>
    public static string InputSetDigest() =>
        ReplayDigests.Sha256Lines(Ordered().Select(m => string.Join('|',
            m.Order.ToString(CultureInfo.InvariantCulture), m.Symbol, m.Cik, m.ContentHash,
            m.PayloadBytes.ToString(CultureInfo.InvariantCulture), m.SidecarSha256,
            m.SidecarBytes.ToString(CultureInfo.InvariantCulture), m.RetrievedAtUtc, m.RunId, m.CorrelationId,
            m.ExpectedObservations.ToString(CultureInfo.InvariantCulture),
            m.ExpectedRejectedRows.ToString(CultureInfo.InvariantCulture),
            m.ExpectedSplitObservations.ToString(CultureInfo.InvariantCulture),
            m.HistoricalQuarantineRuleId, m.HistoricalQuarantineAtUtc)));
}

/// <summary>SHA-256 helpers and the canonical text forms shared by the tool and its tests.</summary>
internal static class ReplayDigests
{
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Lines(IEnumerable<string> lines) => Sha256(Encoding.UTF8.GetBytes(string.Join('\n', lines)));

    /// <summary>Order-independent digest of a set of identifiers.</summary>
    public static string IdSetDigest(IEnumerable<string> ids) =>
        Sha256Lines(ids.Select(i => i.ToLowerInvariant()).OrderBy(i => i, StringComparer.Ordinal));

    /// <summary>Truncates an instant to PostgreSQL's one-microsecond timestamp precision, for comparison only.</summary>
    public static DateTime ToMicroseconds(DateTime instant) => new(instant.Ticks - (instant.Ticks % 10), instant.Kind);

    /// <summary>An instant at one microsecond, without a kind suffix, so a stored and an in-memory value compare equal.</summary>
    public static string Instant(DateTime instant) =>
        new DateTime(instant.Ticks - (instant.Ticks % 10), DateTimeKind.Unspecified).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    /// <summary>The canonical content of one close observation (F-09): identical for the normaliser's output and the stored row.</summary>
    public static string ObservationLine(DateTime asOf, DateTime published, DateTime retrieved, string value, string source, string? sourceRecordId) =>
        string.Join('|', Instant(asOf), Instant(published), Instant(retrieved), value, source, sourceRecordId ?? string.Empty);

    public static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static bool IsCommitHex(string? value) =>
        value is { Length: 40 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>Canonical JSON: object properties sorted ordinally, no whitespace, duplicate property names refused.</summary>
    public static string CanonicalJson(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, element);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);

        static void Write(Utf8JsonWriter writer, JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var properties = value.EnumerateObject().ToList();

                    if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Count)
                    {
                        throw new JsonException("duplicate property name");
                    }

                    writer.WriteStartObject();

                    foreach (var property in properties.OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(property.Name);
                        Write(writer, property.Value);
                    }

                    writer.WriteEndObject();
                    break;

                case JsonValueKind.Array:
                    writer.WriteStartArray();

                    foreach (var item in value.EnumerateArray())
                    {
                        Write(writer, item);
                    }

                    writer.WriteEndArray();
                    break;

                default:
                    value.WriteTo(writer);
                    break;
            }
        }
    }
}

/// <summary>The content-addressed durable archive convention: root/xx/yy/hash.bin and hash.json.</summary>
internal static class ReplayArchive
{
    public static (string Payload, string Sidecar) PathsFor(string archiveRoot, string contentHash)
    {
        if (!ReplayDigests.IsSha256Hex(contentHash))
        {
            throw new ArgumentException("A content hash is 64 lower-case hexadecimal characters.", nameof(contentHash));
        }

        var directory = Path.Combine(archiveRoot, contentHash[..2], contentHash[2..4]);

        return (Path.Combine(directory, contentHash + ".bin"), Path.Combine(directory, contentHash + ".json"));
    }

    /// <summary>The durable root for a repository. Refuses anything else, and build output always.</summary>
    public static IReadOnlyList<string> CheckRoot(string repositoryRoot, string archiveRoot)
    {
        var failures = new List<string>();
        var expected = Path.GetFullPath(Path.Combine(repositoryRoot, "src", "AI.Investment.Api", "archive"));
        var actual = Path.GetFullPath(archiveRoot);

        if (!string.Equals(expected.TrimEnd(Path.DirectorySeparatorChar), actual.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            failures.Add("archive root is not the durable root " + expected + ": " + actual);
        }

        var segments = actual.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (segments.Any(s => string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase)))
        {
            failures.Add("archive root lies inside build output: " + actual);
        }

        return failures;
    }
}

/// <summary>Verifies one member's durable payload and sidecar bytes against the pinned record. Nothing is trusted by name.</summary>
internal static class ReplayInputVerification
{
    public static IReadOnlyList<string> Verify(ReplayMember member, byte[]? payload, byte[]? sidecar)
    {
        ArgumentNullException.ThrowIfNull(member);

        var failures = new List<string>();

        if (payload is null)
        {
            failures.Add(member.Symbol + ": payload file missing");
        }
        else
        {
            var hash = ReplayDigests.Sha256(payload);

            if (!string.Equals(hash, member.ContentHash, StringComparison.Ordinal))
            {
                failures.Add(member.Symbol + ": payload SHA-256 " + hash + " is not the content address " + member.ContentHash);
            }

            if (payload.LongLength != member.PayloadBytes)
            {
                failures.Add(member.Symbol + ": payload length " + payload.LongLength.ToString(CultureInfo.InvariantCulture)
                    + " is not " + member.PayloadBytes.ToString(CultureInfo.InvariantCulture));
            }

            if (Array.IndexOf(payload, (byte)'\r') >= 0)
            {
                failures.Add(member.Symbol + ": payload contains a CR byte (line-ending conversion)");
            }
        }

        if (sidecar is null)
        {
            failures.Add(member.Symbol + ": sidecar file missing");

            return failures;
        }

        var sidecarHash = ReplayDigests.Sha256(sidecar);

        if (!string.Equals(sidecarHash, member.SidecarSha256, StringComparison.Ordinal))
        {
            failures.Add(member.Symbol + ": sidecar SHA-256 " + sidecarHash + " is not " + member.SidecarSha256);
        }

        if (sidecar.LongLength != member.SidecarBytes)
        {
            failures.Add(member.Symbol + ": sidecar length " + sidecar.LongLength.ToString(CultureInfo.InvariantCulture)
                + " is not " + member.SidecarBytes.ToString(CultureInfo.InvariantCulture));
        }

        if (Array.IndexOf(sidecar, (byte)'\r') >= 0)
        {
            failures.Add(member.Symbol + ": sidecar contains a CR byte (line-ending conversion)");
        }

        try
        {
            using var document = JsonDocument.Parse(sidecar);
            var root = document.RootElement;

            string? Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

            if (!string.Equals(Text("SourceId"), ReplayMember.SourceId, StringComparison.Ordinal))
            {
                failures.Add(member.Symbol + ": sidecar SourceId is not " + ReplayMember.SourceId);
            }

            if (!string.Equals(Text("MediaType"), "application/json", StringComparison.Ordinal))
            {
                failures.Add(member.Symbol + ": sidecar MediaType is not application/json");
            }

            if (!string.Equals(Text("RetrievedAtUtc"), member.RetrievedAtUtc, StringComparison.Ordinal))
            {
                failures.Add(member.Symbol + ": sidecar RetrievedAtUtc is not the retained " + member.RetrievedAtUtc);
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ByteLength", out var length) || length.ValueKind != JsonValueKind.Number
                || !length.TryGetInt64(out var byteLength) || byteLength != member.PayloadBytes)
            {
                failures.Add(member.Symbol + ": sidecar ByteLength does not equal the payload length "
                    + member.PayloadBytes.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (JsonException)
        {
            failures.Add(member.Symbol + ": sidecar is not valid JSON");
        }

        return failures;
    }
}

internal enum ReplayPhase
{
    Rehearsal,
    Real,
}

/// <summary>An explicit, parsed replay target (F-04: host literal, port, database and user are all explicit).</summary>
internal sealed record ReplayTarget(string Host, int Port, string Database, string User, string ConnectionString)
{
    /// <summary>The tool's own connection string: pooling off (F-11) and, for reads, a read-only session requested by the tool (F-08).</summary>
    public string ConnectionFor(bool readOnly)
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false };

        if (readOnly)
        {
            builder.Options = "-c default_transaction_read_only=on";
        }

        return builder.ConnectionString;
    }
}

/// <summary>What an opened session reports about itself.</summary>
internal sealed record ReplaySessionFacts(string Database, string? Address, int? Port, string TransactionReadOnly, string CurrentUser, string SearchPath, long UserNamedSchemas);

/// <summary>The explicit database target. There is no fallback: no test credential, no design-time string, no user secret.</summary>
internal static partial class ReplayTargetGuard
{
    public const string TargetVariable = "AIINV_REPLAY_TARGET";

    public const string RealDatabase = "ai_investment";

    /// <summary>PostgreSQL's default search path. Anything else could redirect unqualified table names.</summary>
    public const string ExpectedSearchPath = "\"$user\", public";

    private static readonly string[] Protected = ["ai_investment_tests", "postgres", "template0", "template1"];

    /// <summary>F-04: the only connection-string keys an operator may supply, by normalised name.</summary>
    private static readonly Dictionary<string, string> AllowedKeys = new(StringComparer.Ordinal)
    {
        ["host"] = "host",
        ["server"] = "host",
        ["port"] = "port",
        ["database"] = "database",
        ["db"] = "database",
        ["username"] = "username",
        ["userid"] = "username",
        ["user"] = "username",
        ["uid"] = "username",
        ["password"] = "password",
        ["pwd"] = "password",
        ["psw"] = "password",
        ["timeout"] = "timeout",
        ["commandtimeout"] = "commandtimeout",
        ["sslmode"] = "sslmode",
    };

    private static readonly string[] AllowedSslModes = ["disable", "prefer"];

    [GeneratedRegex("^aiinv_f8replay_[0-9]{8}t[0-9]{9}z_[0-9a-f]{6}_rehearsal$", RegexOptions.CultureInvariant)]
    private static partial Regex RehearsalName();

    public static bool IsRehearsalName(string database) => RehearsalName().IsMatch(database);

    /// <summary>Reads exactly one variable. Returns the target, or the reasons it was refused.</summary>
    public static (ReplayTarget? Target, IReadOnlyList<string> Failures) Require(Func<string, string?> environment, ReplayPhase phase)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var failures = new List<string>();
        var raw = environment(TargetVariable);

        if (string.IsNullOrWhiteSpace(raw))
        {
            failures.Add("no explicit " + TargetVariable + " is set; the tool never falls back to any other connection");

            return (null, failures);
        }

        // F-04: tokenise the operator's string ourselves, so an unknown, duplicated or quoted key cannot slip past a
        // lenient builder. Quoting is refused outright: the approved contract needs none.
        if (raw.Contains('"', StringComparison.Ordinal) || raw.Contains('\'', StringComparison.Ordinal))
        {
            failures.Add("the target must not use quoted values");

            return (null, failures);
        }

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var segment in raw.Split(';'))
        {
            if (segment.Trim().Length == 0)
            {
                continue;
            }

            var equals = segment.IndexOf('=', StringComparison.Ordinal);

            if (equals <= 0)
            {
                failures.Add("the target contains a segment that is not key=value");

                continue;
            }

            var key = segment[..equals].Replace(" ", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            var value = segment[(equals + 1)..].Trim();

            if (!AllowedKeys.TryGetValue(key, out var canonical))
            {
                failures.Add("the target contains a connection-string key outside the approved contract: " + segment[..equals].Trim());

                continue;
            }

            if (!seen.TryAdd(canonical, value))
            {
                failures.Add("the target names '" + canonical + "' more than once");
            }
        }

        if (failures.Count > 0)
        {
            return (null, failures);
        }

        if (seen.TryGetValue("sslmode", out var sslMode) && !AllowedSslModes.Contains(sslMode, StringComparer.OrdinalIgnoreCase))
        {
            failures.Add("the target SSL Mode must be Disable or Prefer for the loopback target: " + sslMode);
        }

        NpgsqlConnectionStringBuilder builder;

        try
        {
            builder = new NpgsqlConnectionStringBuilder(raw);
        }
        catch (ArgumentException)
        {
            failures.Add(TargetVariable + " is not a readable connection string");

            return (null, failures);
        }

        var host = builder.Host?.Trim() ?? string.Empty;

        // F-16: an IP literal only. No name, not even localhost, so no resolution of any kind is involved.
        if (host.Length == 0
            || host.Contains(',', StringComparison.Ordinal)
            || !System.Net.IPAddress.TryParse(host, out var address)
            || !string.Equals(address.ToString(), host, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add("the target host must be exactly one IP literal: " + host);
        }

        if (!seen.ContainsKey("port") || builder.Port <= 0)
        {
            failures.Add("the target must name a port");
        }

        var user = builder.Username ?? string.Empty;

        if (user.Trim().Length == 0)
        {
            failures.Add("the target must name its user");
        }

        var database = builder.Database ?? string.Empty;

        if (database.Length == 0)
        {
            failures.Add("the target must name its database");
        }
        else if (Protected.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            failures.Add("the target database is protected: " + database);
        }
        else if (phase == ReplayPhase.Real && !string.Equals(database, RealDatabase, StringComparison.Ordinal))
        {
            failures.Add("a real replay targets exactly " + RealDatabase + ", not " + database);
        }
        else if (phase == ReplayPhase.Rehearsal && !IsRehearsalName(database))
        {
            failures.Add("a rehearsal targets a generated aiinv_f8replay_<stamp>_<hex>_rehearsal database, not " + database);
        }

        return failures.Count == 0
            ? (new ReplayTarget(host, builder.Port, database, user, builder.ConnectionString), failures)
            : (null, failures);
    }

    /// <summary>A census reads either the real database or a generated rehearsal database, and nothing else.</summary>
    public static (ReplayTarget? Target, IReadOnlyList<string> Failures) RequireCensusTarget(Func<string, string?> environment)
    {
        var real = Require(environment, ReplayPhase.Real);

        if (real.Target is not null)
        {
            return real;
        }

        var rehearsal = Require(environment, ReplayPhase.Rehearsal);

        return rehearsal.Target is not null ? rehearsal : (null, real.Failures.Concat(rehearsal.Failures).Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>The opened session must be the explicit target and user, on the default search path, with no user-named schema.</summary>
    public static IReadOnlyList<string> VerifySession(ReplayTarget target, ReplaySessionFacts session, bool expectReadOnly)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(session);

        var failures = new List<string>();

        if (!string.Equals(session.Database, target.Database, StringComparison.Ordinal))
        {
            failures.Add("session database " + session.Database + " is not the target " + target.Database);
        }

        if (session.Address is null || session.Port is null)
        {
            failures.Add("session is not a TCP connection with a reported server address");
        }
        else
        {
            if (session.Port != target.Port)
            {
                failures.Add("session port " + session.Port.Value.ToString(CultureInfo.InvariantCulture) + " is not the target port");
            }

            if (!string.Equals(session.Address, target.Host, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add("session server address " + session.Address + " is not the target host " + target.Host);
            }
        }

        if (!string.Equals(session.CurrentUser, target.User, StringComparison.Ordinal))
        {
            failures.Add("session user " + session.CurrentUser + " is not the target user " + target.User);
        }

        if (!string.Equals(session.SearchPath, ExpectedSearchPath, StringComparison.Ordinal))
        {
            failures.Add("session search_path '" + session.SearchPath + "' is not the default " + ExpectedSearchPath);
        }

        if (session.UserNamedSchemas != 0)
        {
            failures.Add("a schema named after the session user exists and would shadow public tables");
        }

        if (!string.Equals(session.TransactionReadOnly, expectReadOnly ? "on" : "off", StringComparison.Ordinal))
        {
            failures.Add(expectReadOnly
                ? "session is not read-only; a read session must be"
                : "session is read-only; the replay write session must not be");
        }

        return failures;
    }
}

/// <summary>What the tool observed about its own process before any write (M2).</summary>
internal sealed record ReplayEnvironmentFacts(
    IReadOnlyDictionary<string, string> ProcessEnvironment,
    string HostEnvironmentName,
    KillSwitchState KillSwitch,
    bool DataIngestionEnabled,
    int RegisteredDataProviders,
    string? EodhdEnabledSetting,
    string? SecEdgarEnabledSetting);

/// <summary>M2 and the provider prohibition: environment, kill switch, capability, providers and AIINV_* variables.</summary>
internal static class ReplayEnvironmentGuard
{
    public static IReadOnlyList<string> Check(ReplayEnvironmentFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var failures = CheckVariables(facts.ProcessEnvironment).ToList();

        if (!string.Equals(facts.HostEnvironmentName, "Development", StringComparison.Ordinal))
        {
            failures.Add("host environment is " + facts.HostEnvironmentName + ", not Development");
        }

        if (facts.KillSwitch != KillSwitchState.Disengaged)
        {
            failures.Add("kill switch is " + facts.KillSwitch + "; it must be Disengaged");
        }

        if (!facts.DataIngestionEnabled)
        {
            failures.Add("DataIngestion capability is not enabled");
        }

        if (facts.RegisteredDataProviders != 0)
        {
            failures.Add(facts.RegisteredDataProviders.ToString(CultureInfo.InvariantCulture) + " data provider(s) registered; none may be");
        }

        if (!string.Equals(facts.EodhdEnabledSetting, "false", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(facts.SecEdgarEnabledSetting, "false", StringComparison.OrdinalIgnoreCase))
        {
            failures.Add("provider configuration is not pinned Enabled=false");
        }

        return failures;
    }

    /// <summary>The process variables alone: no AIINV_* other than the target, no ambient connection, no enabled provider.</summary>
    public static IReadOnlyList<string> CheckVariables(IReadOnlyDictionary<string, string> processEnvironment)
    {
        ArgumentNullException.ThrowIfNull(processEnvironment);

        var failures = new List<string>();

        foreach (var name in processEnvironment.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (name.StartsWith("AIINV_", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, ReplayTargetGuard.TargetVariable, StringComparison.Ordinal))
            {
                failures.Add("unauthorised variable present: " + name);
            }

            if (string.Equals(name, "Database__ConnectionString", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add("an ambient connection variable is present and could be mistaken for the target: " + name);
            }
        }

        foreach (var provider in new[] { "Providers__Eodhd__Enabled", "Providers__SecEdgar__Enabled" })
        {
            if (processEnvironment.TryGetValue(provider, out var value)
                && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(provider + " is set to '" + value + "'; providers must be disabled");
            }
        }

        return failures;
    }
}

/// <summary>F-07: what the running binary says about its own source, and what git says about the repository.</summary>
internal sealed record ReplayRevisionFacts(
    string? EmbeddedSourceRevision,
    string? EmbeddedSourceDirty,
    string? Head,
    string? PorcelainStatus,
    bool ToolCommitIsAncestorOfHead,
    IReadOnlyList<string>? PathsChangedSinceToolCommit,
    bool LockPresent);

/// <summary>
/// F-07: the authorised replay can only run from a binary built, from a clean tree, at the authorised tool commit; the
/// checkout may have moved on only by committing replay evidence or the authorisation itself.
/// </summary>
internal static class ReplayRevisionGuard
{
    /// <summary>The only paths a commit after the tool commit may touch.</summary>
    public static readonly IReadOnlyList<string> AllowedChangedPrefixes = ["tools/replay-six/evidence/", "declarations/replay-authorization-"];

    public static IReadOnlyList<string> Check(ReplayRevisionFacts facts, string authorizedToolCommit)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var failures = new List<string>();

        if (!ReplayDigests.IsCommitHex(facts.EmbeddedSourceRevision))
        {
            failures.Add("the running binary carries no build source revision");
        }
        else if (!string.Equals(facts.EmbeddedSourceRevision, authorizedToolCommit, StringComparison.Ordinal))
        {
            failures.Add("the running binary was built at " + facts.EmbeddedSourceRevision + ", not the authorised tool commit " + authorizedToolCommit);
        }

        if (!string.Equals(facts.EmbeddedSourceDirty, "false", StringComparison.Ordinal))
        {
            failures.Add("the running binary was built from a working tree with uncommitted tool or production changes");
        }

        var head = facts.Head?.Trim();

        if (!ReplayDigests.IsCommitHex(head))
        {
            failures.Add("HEAD could not be read");
        }
        else if (!string.Equals(head, authorizedToolCommit, StringComparison.Ordinal))
        {
            if (!facts.ToolCommitIsAncestorOfHead)
            {
                failures.Add("HEAD " + head + " does not descend from the authorised tool commit " + authorizedToolCommit);
            }

            if (facts.PathsChangedSinceToolCommit is null)
            {
                failures.Add("the changes since the authorised tool commit could not be read");
            }
            else
            {
                foreach (var path in facts.PathsChangedSinceToolCommit.Where(p => !AllowedChangedPrefixes.Any(a => p.StartsWith(a, StringComparison.Ordinal))))
                {
                    failures.Add("a commit after the authorised tool commit changed " + path);
                }
            }
        }

        if (facts.PorcelainStatus is null)
        {
            failures.Add("working tree status could not be read");
        }
        else if (facts.PorcelainStatus.Trim().Length != 0)
        {
            failures.Add("working tree is not clean");
        }

        if (facts.LockPresent)
        {
            failures.Add("a replay runner lock is present; a previous run did not finish cleanly and must be reviewed");
        }

        return failures;
    }
}

internal enum ReplayToolMode
{
    VerifyInputs,
    Census,
    Execute,
}

internal sealed record ReplayCommandLine(ReplayToolMode Mode, string Repository, ReplayPhase? Phase, string? Authorization, string? AuthorizationDigest, string? Out);

/// <summary>The command line: exactly one mode, no member or order selection of any kind.</summary>
internal static class ReplayCommandLineParser
{
    private static readonly string[] ValueOptions = ["--phase", "--repository", "--authorization", "--authorization-digest", "--out"];

    private static readonly string[] Flags = ["--verify-inputs", "--census", "--execute"];

    public static ReplayCommandLine? Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Count; i++)
        {
            if (ValueOptions.Contains(args[i], StringComparer.Ordinal))
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(args[i], args[i + 1]))
                {
                    return null;
                }

                i++;
            }
            else if (Flags.Contains(args[i], StringComparer.Ordinal))
            {
                if (!flags.Add(args[i]))
                {
                    return null;
                }
            }
            else
            {
                return null;
            }
        }

        if (flags.Count != 1 || !values.TryGetValue("--repository", out var repository))
        {
            return null;
        }

        if (flags.Contains("--verify-inputs"))
        {
            return values.Count == 1 ? new ReplayCommandLine(ReplayToolMode.VerifyInputs, repository, null, null, null, null) : null;
        }

        if (flags.Contains("--census"))
        {
            return values.Keys.All(k => k is "--repository" or "--out")
                ? new ReplayCommandLine(ReplayToolMode.Census, repository, null, null, null, values.GetValueOrDefault("--out"))
                : null;
        }

        ReplayPhase? phase = values.GetValueOrDefault("--phase") switch
        {
            "rehearsal" => ReplayPhase.Rehearsal,
            "real" => ReplayPhase.Real,
            _ => null,
        };

        return phase is not null && values.Count == 4
            && values.TryGetValue("--authorization", out var authorization)
            && values.TryGetValue("--authorization-digest", out var digest)
            ? new ReplayCommandLine(ReplayToolMode.Execute, repository, phase, authorization, digest, null)
            : null;
    }
}

/// <summary>The validated, complete written owner authorisation (F-06). This tool never creates one.</summary>
internal sealed record ReplayAuthorization(
    string AuthorizationId,
    string AuthorizationDigest,
    string Issuer,
    DateTime IssuedAtUtc,
    DateTime ExpiresAtUtc,
    ReplayPhase Phase,
    string ToolCommit,
    ReplayTarget Target,
    string BaselineCensusDigest,
    string BackupSha256,
    string? RehearsalAuthorizationDigest,
    string? RehearsalSummarySha256);

/// <summary>replay-authorization@1: every clause of F8.13 D6 is bound, canonically digested and verified.</summary>
internal static class ReplayAuthorizationGuard
{
    public const string Schema = "replay-authorization@1";

    public const string Purpose =
        "faithful data-recovery measurement; replay does not alter Gate-6 V1 semantics; the sealed result 24 / 130 / 0 is unchanged";

    public const string NoAcquisition = "no provider call, no network, no SEC or EODHD unit, no new ingestion run";

    public const string SingleUse =
        "single use: consumed by the digest-keyed start marker tools/replay-six/evidence/<AuthorizationDigest>/started.json, written before "
        + "the first write and never removed; bound to the target's baseline census; a restored database requires explicit owner "
        + "recovery and a new authorisation";

    public const string StopConditions =
        "F8.13 D7 stop conditions 1-25 as enforced by tools/replay-six; any stop is final; no retry; no next member";

    public const string Prohibitions =
        "no provider or network call; no acquisition unit; no new ingestion run; no mutation beyond the authorised deltas; no update or "
        + "delete; no unrelated table; no migration or schema change; no declaration or code change during the sequence; no member "
        + "other than the six; no replay of the empty-array or split payloads; no deletion; recovery restore only with separate owner "
        + "confirmation";

    public const string EvidenceRequirements =
        "the digest-keyed start marker, one replay-evidence@1 record per invoked member and replay-run-summary@1, committed to the "
        + "repository after the run";

    private static readonly string[] TopLevelKeys =
    [
        "AuthorizationDigest", "AuthorizationId", "Deltas", "EvidenceRequirements", "ExpiresAtUtc", "Inputs", "IssuedAtUtc", "Issuer",
        "Members", "NoAcquisition", "Phase", "PostReplayEvaluation", "Prohibitions", "Purpose", "Recovery", "Rehearsal", "Schema",
        "SingleUse", "StopConditions", "Target", "ToolCommit", "V1Semantics",
    ];

    /// <summary>Every clause whose value is fixed by the contract, the pinned members and the explicit target.</summary>
    public static JsonObject ExpectedFixedClauses(ReplayPhase phase, ReplayTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var members = new JsonArray();
        var perMember = new JsonArray();

        foreach (var m in ReplaySixMembers.Ordered())
        {
            members.Add(new JsonObject
            {
                ["Order"] = m.Order,
                ["Symbol"] = m.Symbol,
                ["Cik"] = m.Cik,
                ["PayloadSha256"] = m.ContentHash,
                ["PayloadBytes"] = m.PayloadBytes,
                ["SidecarSha256"] = m.SidecarSha256,
                ["SidecarBytes"] = m.SidecarBytes,
                ["RetrievedAtUtc"] = m.RetrievedAtUtc,
                ["OriginalRunId"] = m.RunId,
                ["IdempotencyKey"] = m.IdempotencyKey,
                ["ExpectedRejectedRows"] = m.ExpectedRejectedRows,
                ["ExpectedSplitObservations"] = m.ExpectedSplitObservations,
            });

            perMember.Add(new JsonObject { ["Symbol"] = m.Symbol, ["Observations"] = m.ExpectedObservations });
        }

        return new JsonObject
        {
            ["Schema"] = Schema,
            ["Phase"] = phase == ReplayPhase.Real ? "real" : "rehearsal",
            ["Purpose"] = Purpose,
            ["NoAcquisition"] = NoAcquisition,
            ["SingleUse"] = SingleUse,
            ["StopConditions"] = StopConditions,
            ["Prohibitions"] = Prohibitions,
            ["EvidenceRequirements"] = EvidenceRequirements,
            ["Members"] = members,
            ["Inputs"] = new JsonObject
            {
                ["DurableInputCommit"] = ReplaySixMembers.DurableInputCommit,
                ["InputManifestSha256"] = ReplaySixMembers.InputManifestSha256,
                ["InputSetDigest"] = ReplaySixMembers.InputSetDigest(),
                ["DurableFileCount"] = 12,
            },
            ["Target"] = new JsonObject
            {
                ["Host"] = target.Host,
                ["Port"] = target.Port,
                ["Database"] = target.Database,
                ["User"] = target.User,
                ["SearchPath"] = ReplayTargetGuard.ExpectedSearchPath,
                ["Environment"] = "Development",
                ["RequiredCapability"] = "DataIngestion",
                ["KillSwitch"] = "Disengaged",
                ["ProvidersDisabled"] = true,
            },
            ["V1Semantics"] = new JsonObject
            {
                ["DeclarationSha256"] = "23a4db2c5cadded0e030fced47457e3e461fc536fbf45580a761074e987f53d9",
                ["Comparator"] = "strictly-greater-than-0.5",
                ["RefusalPrecedence"] = "refusal-before-no-series-and-gap-checks",
                ["FirstQualifyingRefusalOnly"] = true,
                ["SpanScope"] = "whole-stored-series-within-acquired-window (O-1 ratified)",
            },
            ["Deltas"] = new JsonObject
            {
                ["PerMemberObservations"] = perMember,
                ["TotalObservations"] = ReplaySixMembers.TotalExpectedObservations,
                ["ProcessedActionsPerMember"] = 1,
                ["ActionExecutionsPerMember"] = 1,
                ["AuditRecordsPerMember"] = 2,
                ["IngestionRuns"] = 0,
                ["QuarantinedPayloads"] = 0,
                ["UpdatesOrDeletes"] = 0,
                ["UnrelatedTableMutations"] = 0,
            },
            ["PostReplayEvaluation"] = new JsonObject
            {
                ["Count"] = 1,
                ["Harness"] = "tests/AI.Investment.Api.Tests/GateSixFaultTwoStoreEvaluationTests",
                ["Gate"] = "AIINV_GATE6_FAULT2_EVALUATION=1",
                ["ReadOnlyTarget"] = true,
                ["NewResultOnly"] = true,
            },
        };
    }

    /// <summary>SHA-256 of the canonical JSON of the document without its own AuthorizationDigest property.</summary>
    public static string ComputeDigest(JsonElement document)
    {
        // Refuses duplicate property names (JsonException) before anything else reads the document.
        _ = ReplayDigests.CanonicalJson(document);

        var node = JsonNode.Parse(document.GetRawText())!.AsObject();
        node.Remove("AuthorizationDigest");

        using var withoutDigest = JsonDocument.Parse(node.ToJsonString());

        return ReplayDigests.Sha256(Encoding.UTF8.GetBytes(ReplayDigests.CanonicalJson(withoutDigest.RootElement)));
    }

    public static (ReplayAuthorization? Authorization, IReadOnlyList<string> Failures) Validate(
        byte[]? document,
        string? expectedDigest,
        DateTime nowUtc,
        ReplayPhase phase,
        ReplayTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var failures = new List<string>();

        if (document is null)
        {
            failures.Add("no authorisation document was supplied; a replay cannot run without a written owner authorisation");

            return (null, failures);
        }

        if (!ReplayDigests.IsSha256Hex(expectedDigest))
        {
            failures.Add("the expected authorisation digest was not supplied as 64 lower-case hexadecimal characters");

            return (null, failures);
        }

        JsonDocument parsed;

        try
        {
            parsed = JsonDocument.Parse(document);
        }
        catch (JsonException)
        {
            failures.Add("the authorisation is not valid JSON");

            return (null, failures);
        }

        using (parsed)
        {
            var root = parsed.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                failures.Add("the authorisation is not a JSON object");

                return (null, failures);
            }

            string digest;

            try
            {
                digest = ComputeDigest(root);
            }
            catch (JsonException)
            {
                failures.Add("the authorisation contains a duplicated property name");

                return (null, failures);
            }

            var keys = root.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToList();

            if (!keys.SequenceEqual(TopLevelKeys.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                failures.Add("the authorisation's clauses are not exactly the replay-authorization@1 set");
            }

            string? Text(JsonElement e, string name) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

            if (!string.Equals(Text(root, "AuthorizationDigest"), digest, StringComparison.Ordinal))
            {
                failures.Add("the authorisation's AuthorizationDigest is not its canonical digest");
            }

            if (!string.Equals(expectedDigest, digest, StringComparison.Ordinal))
            {
                failures.Add("the authorisation's canonical digest is not the one supplied on the command line");
            }

            // Every fixed clause must be exactly the contract's value.
            foreach (var (name, expectedClause) in ExpectedFixedClauses(phase, target))
            {
                using var expected = JsonDocument.Parse(expectedClause!.ToJsonString());

                if (!root.TryGetProperty(name, out var actual)
                    || !string.Equals(Canonical(actual), ReplayDigests.CanonicalJson(expected.RootElement), StringComparison.Ordinal))
                {
                    failures.Add("authorisation clause " + name + " is not exactly the contract's value");
                }
            }

            var id = Text(root, "AuthorizationId");
            var issuer = Text(root, "Issuer");
            var toolCommit = Text(root, "ToolCommit");

            if (string.IsNullOrWhiteSpace(id))
            {
                failures.Add("authorisation AuthorizationId is missing");
            }

            if (string.IsNullOrWhiteSpace(issuer))
            {
                failures.Add("authorisation Issuer is missing");
            }

            if (!ReplayDigests.IsCommitHex(toolCommit))
            {
                failures.Add("authorisation ToolCommit is not a 40-character lower-case commit");
            }

            DateTime? Instant(string name)
            {
                var text = Text(root, name);

                return text is not null && text.EndsWith('Z')
                    && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var v)
                    ? v : null;
            }

            var issued = Instant("IssuedAtUtc");
            var expires = Instant("ExpiresAtUtc");

            if (issued is null || expires is null || !(issued < expires))
            {
                failures.Add("the authorisation's IssuedAtUtc and ExpiresAtUtc are not two ordered UTC instants");
            }
            else if (!(issued <= nowUtc && nowUtc < expires))
            {
                failures.Add("the authorisation is not valid now (IssuedAtUtc <= now < ExpiresAtUtc)");
            }

            var recovery = root.TryGetProperty("Recovery", out var r) ? r : default;
            var baseline = Text(recovery, "BaselineCensusDigest");
            var backup = Text(recovery, "BackupSha256");

            if (recovery.ValueKind != JsonValueKind.Object
                || recovery.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["BackupSha256", "BaselineCensusDigest", "PartialFailurePolicy"], StringComparer.Ordinal) is false
                || !string.Equals(Text(recovery, "PartialFailurePolicy"), "M", StringComparison.Ordinal))
            {
                failures.Add("authorisation Recovery must be exactly PartialFailurePolicy M, BackupSha256 and BaselineCensusDigest");
            }

            if (!ReplayDigests.IsSha256Hex(baseline))
            {
                failures.Add("authorisation Recovery.BaselineCensusDigest is not a SHA-256");
            }

            if (!ReplayDigests.IsSha256Hex(backup))
            {
                failures.Add("authorisation Recovery.BackupSha256 is not a SHA-256: a verified backup is mandatory");
            }

            var rehearsal = root.TryGetProperty("Rehearsal", out var reh) ? reh : default;
            string? rehearsalDigest = null;
            string? rehearsalSummary = null;

            if (phase == ReplayPhase.Rehearsal)
            {
                if (rehearsal.ValueKind != JsonValueKind.Null)
                {
                    failures.Add("a rehearsal authorisation carries Rehearsal: null");
                }
            }
            else
            {
                rehearsalDigest = Text(rehearsal, "AuthorizationDigest");
                rehearsalSummary = Text(rehearsal, "SummarySha256");

                if (rehearsal.ValueKind != JsonValueKind.Object || rehearsal.EnumerateObject().Count() != 2
                    || !ReplayDigests.IsSha256Hex(rehearsalDigest) || !ReplayDigests.IsSha256Hex(rehearsalSummary))
                {
                    failures.Add("a real replay requires Rehearsal { AuthorizationDigest, SummarySha256 }: the restore rehearsal is mandatory first");
                }
            }

            return failures.Count == 0
                ? (new ReplayAuthorization(id!, digest, issuer!, issued!.Value, expires!.Value, phase, toolCommit!, target, baseline!, backup!, rehearsalDigest, rehearsalSummary), failures)
                : (null, failures);
        }

        static string Canonical(JsonElement element)
        {
            try
            {
                return ReplayDigests.CanonicalJson(element);
            }
            catch (JsonException)
            {
                return string.Empty;
            }
        }
    }
}

/// <summary>
/// F-05: consumption keyed by the authorisation's canonical content digest and identifier, in the fixed, git-tracked evidence
/// location. A copied authorisation has the same digest and is refused; a re-issued one with the same identifier is refused.
/// </summary>
/// <remarks>
/// The honest limit, stated rather than hidden: no mechanism local to one checkout can stop a replay from a different clone that
/// lacks uncommitted evidence against a database restored to the authorised baseline. That combination requires a restore,
/// which is itself an explicit owner recovery; the baseline census binding refuses the authorisation against any database
/// that a previous invocation touched, and the member preconditions refuse any member already replayed.
/// </remarks>
internal static class ReplayEvidenceLocation
{
    public const string RelativeRoot = "tools/replay-six/evidence";

    public const string StartMarkerName = "started.json";

    public const string SummaryName = "replay-run-summary.json";

    public static string DirectoryFor(string repository, string authorizationDigest) =>
        Path.Combine(repository, "tools", "replay-six", "evidence", authorizationDigest);

    /// <param name="existing">Every existing evidence directory: its name, and the AuthorizationId its start marker records, if any.</param>
    public static IReadOnlyList<string> CheckUnconsumed(IReadOnlyList<(string DirectoryName, string? AuthorizationId)> existing, string authorizationDigest, string authorizationId)
    {
        ArgumentNullException.ThrowIfNull(existing);

        var failures = new List<string>();

        if (existing.Any(e => string.Equals(e.DirectoryName, authorizationDigest, StringComparison.OrdinalIgnoreCase)))
        {
            failures.Add("this authorisation (digest " + authorizationDigest + ") has already been consumed; it is single use and never re-armed");
        }

        if (existing.Any(e => string.Equals(e.AuthorizationId, authorizationId, StringComparison.Ordinal)))
        {
            failures.Add("an authorisation with the identifier " + authorizationId + " has already been consumed");
        }

        if (existing.Any(e => e.AuthorizationId is null))
        {
            failures.Add("an evidence directory without a readable start marker exists; the consumption state is ambiguous and needs owner review");
        }

        return failures;
    }

    /// <summary>A real replay must point at a committed, completed rehearsal summary produced by the same tool and inputs.</summary>
    public static IReadOnlyList<string> VerifyRehearsal(ReplayAuthorization authorization, byte[]? summary)
    {
        ArgumentNullException.ThrowIfNull(authorization);

        if (authorization.Phase != ReplayPhase.Real)
        {
            return [];
        }

        var failures = new List<string>();

        if (summary is null)
        {
            return ["the rehearsal summary for " + authorization.RehearsalAuthorizationDigest + " is not present in the evidence location"];
        }

        if (!string.Equals(ReplayDigests.Sha256(summary), authorization.RehearsalSummarySha256, StringComparison.Ordinal))
        {
            failures.Add("the rehearsal summary's SHA-256 is not the authorised one");
        }

        try
        {
            using var document = JsonDocument.Parse(summary);
            var root = document.RootElement;

            string? Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            bool Flag(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

            if (!string.Equals(Text("Schema"), ReplayRunSummary.SchemaName, StringComparison.Ordinal)
                || !string.Equals(Text("Phase"), "rehearsal", StringComparison.Ordinal)
                || !string.Equals(Text("AuthorizationDigest"), authorization.RehearsalAuthorizationDigest, StringComparison.Ordinal)
                || !string.Equals(Text("ToolCommit"), authorization.ToolCommit, StringComparison.Ordinal)
                || !string.Equals(Text("InputSetDigest"), ReplaySixMembers.InputSetDigest(), StringComparison.Ordinal)
                || !string.Equals(Text("BaselineCensusDigest"), authorization.BaselineCensusDigest, StringComparison.Ordinal)
                || !Flag("CompletedAllSix")
                || root.TryGetProperty("RecoveryRequired", out var recovery) && recovery.ValueKind != JsonValueKind.False)
            {
                failures.Add("the rehearsal summary is not a completed, recovery-free rehearsal of the same tool, inputs and baseline");
            }
        }
        catch (JsonException)
        {
            failures.Add("the rehearsal summary is not valid JSON");
        }

        return failures;
    }
}

/// <summary>A run that archived a payload, as the store reports it.</summary>
internal sealed record ReplayRunFact(string RunId, string SubjectKind, string SubjectIdentifier, string SourceId, string Category, string Outcome, IReadOnlyList<string> Artifacts, string CorrelationId);

/// <summary>Everything the store says about a member before its write. Read-only.</summary>
internal sealed record ReplayStoreFacts(
    IReadOnlyList<ReplayRunFact> RunsHoldingPayload,
    int ExistingCloses,
    int ExistingSplits,
    bool KeyClaimed,
    string? QuarantineRuleId,
    DateTime? QuarantinedAtUtc,
    int OtherClientSessions);

/// <summary>The current normaliser's in-memory reading of the durable bytes. No write.</summary>
internal sealed record ReplayNormalizerProbe(bool Quarantined, int Admitted, int Rejected, IReadOnlyList<string> ContentLines);

internal enum ReplayPreconditionVerdict
{
    Ready,
    Refused,

    /// <summary>M3: the key is claimed and the subject holds no closes - a partial failure only a restore can undo.</summary>
    RecoveryRequired,
}

/// <summary>Per-member preconditions (F8.14 section 7 and M5). Any mismatch refuses the member.</summary>
internal static class ReplayPreconditions
{
    public static (ReplayPreconditionVerdict Verdict, IReadOnlyList<string> Failures) Evaluate(ReplayMember member, ReplayStoreFacts facts, ReplayNormalizerProbe probe)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(probe);

        var failures = new List<string>();

        if (facts.KeyClaimed && facts.ExistingCloses == 0)
        {
            return (ReplayPreconditionVerdict.RecoveryRequired,
                [member.Symbol + ": idempotency key " + member.IdempotencyKey + " is claimed with zero closing observations - recovery required, never retried"]);
        }

        if (facts.KeyClaimed)
        {
            failures.Add(member.Symbol + ": idempotency key already claimed");
        }

        if (facts.ExistingCloses != 0)
        {
            failures.Add(member.Symbol + ": subject already holds " + facts.ExistingCloses.ToString(CultureInfo.InvariantCulture)
                + " closing observation(s); no reconciliation is attempted");
        }

        if (facts.ExistingSplits != member.ExpectedSplitObservations)
        {
            failures.Add(member.Symbol + ": split observations " + facts.ExistingSplits.ToString(CultureInfo.InvariantCulture)
                + " are not the expected " + member.ExpectedSplitObservations.ToString(CultureInfo.InvariantCulture));
        }

        if (facts.OtherClientSessions != 0)
        {
            failures.Add(member.Symbol + ": other client sessions are connected to the target");
        }

        if (facts.RunsHoldingPayload.Count != 1)
        {
            failures.Add(member.Symbol + ": " + facts.RunsHoldingPayload.Count.ToString(CultureInfo.InvariantCulture) + " runs hold the payload, not exactly one");
        }
        else
        {
            var run = facts.RunsHoldingPayload[0];

            void Equal(string what, string actual, string expected, StringComparison comparison = StringComparison.Ordinal)
            {
                if (!string.Equals(actual, expected, comparison))
                {
                    failures.Add(member.Symbol + ": run " + what + " is '" + actual + "', not '" + expected + "'");
                }
            }

            Equal("id", run.RunId, member.RunId, StringComparison.OrdinalIgnoreCase);
            Equal("subject kind", run.SubjectKind, ReplayMember.SubjectKind);
            Equal("subject", run.SubjectIdentifier, member.SubjectIdentifier);
            Equal("source", run.SourceId, ReplayMember.SourceId);
            Equal("category", run.Category, ReplayMember.Category);
            Equal("outcome", run.Outcome, "Succeeded");
            Equal("correlation", run.CorrelationId, member.CorrelationId);

            if (run.Artifacts.Count != 1 || !string.Equals(run.Artifacts[0], member.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(member.Symbol + ": run artifacts are not exactly the one pinned payload");
            }
        }

        var pinnedQuarantine = DateTime.Parse(member.HistoricalQuarantineAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        if (!string.Equals(facts.QuarantineRuleId, member.HistoricalQuarantineRuleId, StringComparison.Ordinal)
            || facts.QuarantinedAtUtc is null
            || ReplayDigests.ToMicroseconds(facts.QuarantinedAtUtc.Value) != ReplayDigests.ToMicroseconds(pinnedQuarantine))
        {
            failures.Add(member.Symbol + ": historical quarantine record is absent or changed");
        }

        if (probe.Quarantined)
        {
            failures.Add(member.Symbol + ": the current normaliser quarantines the payload");
        }

        if (probe.Admitted != member.ExpectedObservations || probe.Rejected != member.ExpectedRejectedRows || probe.ContentLines.Count != member.ExpectedObservations)
        {
            failures.Add(member.Symbol + ": normaliser admits " + probe.Admitted.ToString(CultureInfo.InvariantCulture) + " and rejects "
                + probe.Rejected.ToString(CultureInfo.InvariantCulture) + ", not the pinned "
                + member.ExpectedObservations.ToString(CultureInfo.InvariantCulture) + " / " + member.ExpectedRejectedRows.ToString(CultureInfo.InvariantCulture));
        }

        return (failures.Count == 0 ? ReplayPreconditionVerdict.Ready : ReplayPreconditionVerdict.Refused, failures);
    }
}

/// <summary>M1: the five outcomes. There is deliberately no AlreadyRecorded here.</summary>
internal enum ReplayOutcome
{
    Executed,
    Denied,
    Duplicate,
    Failed,
    Refused,
}

/// <summary>Row-count deltas across one invocation.</summary>
internal sealed record ReplayDeltas(long Observations, long ProcessedActions, long ActionExecutions, long AuditRecords, long IngestionRuns, long QuarantinedPayloads)
{
    public bool NoWrites => Observations == 0 && ProcessedActions == 0 && ActionExecutions == 0 && AuditRecords == 0 && IngestionRuns == 0 && QuarantinedPayloads == 0;

    public SortedDictionary<string, long> ToDictionary() => new(StringComparer.Ordinal)
    {
        ["action_executions"] = ActionExecutions,
        ["audit_records"] = AuditRecords,
        ["ingestion_runs"] = IngestionRuns,
        ["observations"] = Observations,
        ["processed_actions"] = ProcessedActions,
        ["quarantined_payloads"] = QuarantinedPayloads,
    };

    public static ReplayDeltas ExpectedFor(ReplayMember member) => new(member.ExpectedObservations, 1, 1, 2, 0, 0);
}

/// <summary>One audit record the seam wrote for this invocation.</summary>
internal sealed record ReplayAuditFact(string Id, AuditEventType EventType, string? PolicyOutcome);

/// <summary>One action execution the seam recorded for the member's key.</summary>
internal sealed record ReplayExecutionFact(string Id, ActionExecutionStatus? Status);

/// <summary>What one invocation left behind: the service's answer (never trusted alone), deltas, and the seam's own records.</summary>
internal sealed record ReplayInvocationFacts(
    ArchivedReplayStatus? ServiceStatus,
    string? ExceptionType,
    ReplayDeltas Deltas,
    IReadOnlyList<ReplayAuditFact> Audits,
    IReadOnlyList<ReplayExecutionFact> Executions,
    bool KeyClaimedAfter,
    string? ProcessedActionClaimedAtUtc,
    int ClosesAfter);

internal static class ReplayOutcomeClassifier
{
    private static readonly ArchivedReplayStatus[] RefusalStatuses =
    [
        ArchivedReplayStatus.NoRunHoldsThisPayload,
        ArchivedReplayStatus.MoreThanOneRunHoldsThisPayload,
        ArchivedReplayStatus.RunDidNotSucceed,
        ArchivedReplayStatus.ArchiveNoLongerHoldsThePayload,
        ArchivedReplayStatus.PayloadStillUnreadable,
    ];

    /// <summary>F-10: audit events compared as a multiset, never by timestamp order.</summary>
    private static bool Events(ReplayInvocationFacts facts, params AuditEventType[] expected) =>
        facts.Audits.Select(a => a.EventType).OrderBy(e => e).SequenceEqual(expected.OrderBy(e => e));

    /// <summary>Classifies from the database signature. A failure is never a duplicate and a denial is never AlreadyRecorded.</summary>
    public static (ReplayOutcome Outcome, bool RecoveryRequired, string Reason) Classify(ReplayMember member, ReplayInvocationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(facts);

        var d = facts.Deltas;
        var statuses = facts.Executions.Select(e => e.Status).ToList();
        var wroteSomething = d.Observations != 0 || d.ProcessedActions != 0 || d.ActionExecutions != 0 || d.IngestionRuns != 0 || d.QuarantinedPayloads != 0;

        // M3 first: a claimed key with no closes is a partial failure whatever else was reported.
        if (facts.KeyClaimedAfter && facts.ClosesAfter == 0)
        {
            return (ReplayOutcome.Failed, true, "idempotency key claimed with zero closing observations");
        }

        if (facts.ExceptionType is not null
            || facts.Audits.Any(a => a.EventType == AuditEventType.ActionFailed)
            || statuses.Contains(ActionExecutionStatus.Failed))
        {
            return (ReplayOutcome.Failed, true, "the invocation failed: " + (facts.ExceptionType ?? "execution recorded Failed"));
        }

        if (Events(facts, AuditEventType.PolicyEvaluated, AuditEventType.ActionExecuted)
            && facts.Audits.All(a => string.Equals(a.PolicyOutcome, nameof(PolicyOutcome.Execute), StringComparison.Ordinal))
            && statuses.Count == 1 && statuses[0] == ActionExecutionStatus.Succeeded
            && facts.ServiceStatus == ArchivedReplayStatus.Replayed
            && d == ReplayDeltas.ExpectedFor(member)
            && facts.KeyClaimedAfter && facts.ClosesAfter == member.ExpectedObservations)
        {
            return (ReplayOutcome.Executed, false, "executed with the exact authorised deltas");
        }

        if ((Events(facts, AuditEventType.ActionDenied) || Events(facts, AuditEventType.ApprovalRequired))
            && !wroteSomething && d.AuditRecords == 1 && statuses.Count == 0 && !facts.KeyClaimedAfter)
        {
            return (ReplayOutcome.Denied, false, "the policy seam did not permit execution (" + facts.Audits[0].EventType + ")");
        }

        if (Events(facts, AuditEventType.PolicyEvaluated, AuditEventType.DuplicateSuppressed)
            && !wroteSomething && d.AuditRecords == 2 && statuses.Count == 0)
        {
            return (ReplayOutcome.Duplicate, false, "the seam suppressed a true duplicate");
        }

        if (facts.ServiceStatus is { } status && RefusalStatuses.Contains(status) && facts.Audits.Count == 0 && d.NoWrites && !facts.KeyClaimedAfter)
        {
            return (ReplayOutcome.Refused, false, "the replay service refused before the seam: " + status);
        }

        // Anything else is an unrecognised signature, treated as a failure that needs recovery: guessing which benign
        // outcome it resembles is how a partial write gets called a duplicate.
        return (ReplayOutcome.Failed, true,
            "unrecognised outcome signature (status " + (facts.ServiceStatus?.ToString() ?? "none") + ", audit "
            + string.Join('+', facts.Audits.Select(a => a.EventType)) + ", deltas obs " + d.Observations.ToString(CultureInfo.InvariantCulture) + ")");
    }
}

/// <summary>A census row: exact count and additive content checksum.</summary>
internal sealed record ReplayTableCensus(long Rows, decimal Checksum);

/// <summary>The deterministic database census used before and after each member.</summary>
internal sealed record ReplayCensus(IReadOnlyDictionary<string, ReplayTableCensus> Tables, string RelationsDigest, string ColumnsDigest, string MigrationsDigest)
{
    public string Digest() => ReplayDigests.Sha256Lines(
        Tables.OrderBy(t => t.Key, StringComparer.Ordinal)
            .Select(t => "table|" + t.Key + "|" + t.Value.Rows.ToString(CultureInfo.InvariantCulture) + "|" + t.Value.Checksum.ToString(CultureInfo.InvariantCulture))
            .Concat(["relations|" + RelationsDigest, "columns|" + ColumnsDigest, "migrations|" + MigrationsDigest]));

    /// <summary>Row deltas for every table present in either census.</summary>
    public static SortedDictionary<string, long> RowDeltas(ReplayCensus before, ReplayCensus after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var deltas = new SortedDictionary<string, long>(StringComparer.Ordinal);

        foreach (var table in before.Tables.Keys.Union(after.Tables.Keys, StringComparer.Ordinal))
        {
            deltas[table] = (after.Tables.TryGetValue(table, out var a) ? a.Rows : 0) - (before.Tables.TryGetValue(table, out var b) ? b.Rows : 0);
        }

        return deltas;
    }
}

/// <summary>The member's inserted rows, read back after an invocation.</summary>
internal sealed record ReplayInsertedFacts(
    IReadOnlyList<string> ObservationIds,
    IReadOnlyList<string> ContentLines,
    decimal InsertedChecksum,
    IReadOnlyList<DateTime> RetrievedAt,
    int DuplicateGroups);

/// <summary>Post-write invariants. Any failure stops the run and marks recovery required; Executed is never kept.</summary>
internal static class ReplayPostWriteInvariants
{
    public static readonly IReadOnlySet<string> ApprovedTables =
        new HashSet<string>(StringComparer.Ordinal) { "public.observations", "public.processed_actions", "public.action_executions", "public.audit_records" };

    public static SortedDictionary<string, long> ExpectedTableDeltas(ReplayMember member, ReplayCensus before)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(before);

        var expected = new SortedDictionary<string, long>(StringComparer.Ordinal);

        foreach (var table in before.Tables.Keys)
        {
            expected[table] = 0;
        }

        expected["public.observations"] = member.ExpectedObservations;
        expected["public.processed_actions"] = 1;
        expected["public.action_executions"] = 1;
        expected["public.audit_records"] = 2;

        return expected;
    }

    public static IReadOnlyList<string> Check(ReplayMember member, ReplayCensus before, ReplayCensus after, ReplayInsertedFacts inserted, ReplayNormalizerProbe probe, IReadOnlyList<string> inputFailuresAfter)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(inserted);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(inputFailuresAfter);

        var failures = new List<string>(inputFailuresAfter);

        if (!before.Tables.Keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(after.Tables.Keys.OrderBy(k => k, StringComparer.Ordinal), StringComparer.Ordinal))
        {
            failures.Add("the set of tables changed");
        }

        if (!string.Equals(before.RelationsDigest, after.RelationsDigest, StringComparison.Ordinal)
            || !string.Equals(before.ColumnsDigest, after.ColumnsDigest, StringComparison.Ordinal)
            || !string.Equals(before.MigrationsDigest, after.MigrationsDigest, StringComparison.Ordinal))
        {
            failures.Add("schema or migration digest changed");
        }

        var expected = ExpectedTableDeltas(member, before);

        foreach (var (table, b) in before.Tables)
        {
            if (!after.Tables.TryGetValue(table, out var a))
            {
                continue;
            }

            if (ApprovedTables.Contains(table))
            {
                if (a.Rows - b.Rows != expected[table])
                {
                    failures.Add(table + " delta " + (a.Rows - b.Rows).ToString(CultureInfo.InvariantCulture) + " is not +" + expected[table].ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (a.Rows != b.Rows || a.Checksum != b.Checksum)
            {
                failures.Add("mutation outside the approved tables: " + table);
            }
        }

        if (before.Tables.TryGetValue("public.observations", out var ob) && after.Tables.TryGetValue("public.observations", out var oa)
            && oa.Checksum - ob.Checksum != inserted.InsertedChecksum)
        {
            failures.Add("observations checksum moved by more than the inserted rows: an existing row changed");
        }

        if (inserted.ObservationIds.Count != member.ExpectedObservations || inserted.ContentLines.Count != member.ExpectedObservations)
        {
            failures.Add("subject holds " + inserted.ObservationIds.Count.ToString(CultureInfo.InvariantCulture) + " closes, not "
                + member.ExpectedObservations.ToString(CultureInfo.InvariantCulture));
        }

        if (inserted.DuplicateGroups != 0)
        {
            failures.Add("duplicate observation groups present");
        }

        var sidecar = ReplayDigests.ToMicroseconds(DateTime.Parse(member.RetrievedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        var distinct = inserted.RetrievedAt.Select(ReplayDigests.ToMicroseconds).Distinct().ToList();

        if (distinct.Count != 1 || distinct[0].Ticks != sidecar.Ticks)
        {
            failures.Add("retrieved_at_utc is not the single sidecar instant at 1 microsecond");
        }

        // F-09: the stored rows are exactly what the normaliser produced from the verified bytes.
        if (!inserted.ContentLines.Order(StringComparer.Ordinal).SequenceEqual(probe.ContentLines.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            failures.Add("the stored rows are not exactly the normaliser's output for the verified payload");
        }

        return failures;
    }
}

/// <summary>An expected-versus-actual count for the evidence record. Actual is null when it was never observed.</summary>
internal sealed record ReplayExpectedActualCount(int Expected, int? Actual);

/// <summary>Expected-versus-actual deltas for the evidence record. Actual is null when it was never observed.</summary>
internal sealed record ReplayExpectedActualDeltas(SortedDictionary<string, long> Expected, SortedDictionary<string, long>? Actual);

/// <summary>The mandatory per-member replay evidence record (F8.13 D5, completed in F8.16). A file, never a database marker.</summary>
internal sealed record ReplayEvidenceRecord(
    string Schema,
    string AuthorizationId,
    string AuthorizationDigest,
    string ToolCommit,
    string Phase,
    string TargetDatabase,
    string TargetServer,
    string TargetUser,
    int Order,
    string Member,
    string Cik,
    string OriginalRunId,
    string IdempotencyKey,
    string PayloadSha256,
    string SidecarSha256,
    string Outcome,
    bool RecoveryRequired,
    string RequiredAction,
    string OutcomeReason,
    string? ServiceStatus,
    string? ExceptionType,
    bool? InvariantsPassed,
    IReadOnlyList<ReplayAuditFact> Audits,
    IReadOnlyList<ReplayExecutionFact> Executions,
    bool? ProcessedActionClaimed,
    string? ProcessedActionClaimedAtUtc,
    ReplayExpectedActualDeltas RowDeltas,
    ReplayExpectedActualDeltas TableDeltas,
    ReplayExpectedActualCount ProbeAdmitted,
    ReplayExpectedActualCount ProbeRejected,
    ReplayExpectedActualCount Observations,
    int ObservationsBefore,
    int InsertedObservationCount,
    string? InsertedObservationIdsDigest,
    string? InsertedObservationContentDigest,
    string CensusBeforeDigest,
    string? CensusAfterDigest,
    string StartedAtUtc,
    string FinishedAtUtc,
    IReadOnlyList<string> Failures)
{
    public const string SchemaName = "replay-evidence@1";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public string FileName => Order.ToString("00", CultureInfo.InvariantCulture) + "-" + Member.Replace(".", "-", StringComparison.Ordinal).ToLowerInvariant() + ".replay-evidence.json";

    public static string RecoveryAction(string backupSha256) =>
        "STOP. Restore the target database from the verified backup " + backupSha256
        + " with explicit owner confirmation. Do not retry; a new authorisation is required afterwards.";

    public const string NoAction = "none";

    public const string ReviewAction = "STOP. Owner review required; the authorisation is consumed and a new one is needed to continue.";
}

/// <summary>replay-run-summary@1.</summary>
internal sealed record ReplayRunSummary(
    string Schema,
    string AuthorizationId,
    string AuthorizationDigest,
    string Phase,
    string ToolCommit,
    string InputSetDigest,
    string BaselineCensusDigest,
    string Target,
    bool CompletedAllSix,
    bool RecoveryRequired,
    string RequiredAction,
    string? StoppedAt,
    int TotalInsertedObservations,
    IReadOnlyList<string> WrittenEvidence,
    bool EvidenceComplete,
    IReadOnlyList<string> Failures)
{
    public const string SchemaName = "replay-run-summary@1";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}

/// <summary>Everything the runner needs from the outside world. Program.cs implements it; tests fake it.</summary>
internal interface IReplaySixPort
{
    (byte[]? Payload, byte[]? Sidecar) ReadInputs(ReplayMember member);

    Task<ReplayNormalizerProbe> ProbeNormalizerAsync(ReplayMember member, byte[] payload);

    Task<ReplayStoreFacts> ReadStoreFactsAsync(ReplayMember member);

    Task<ReplayCensus> CensusAsync();

    /// <summary>Writes the digest-keyed start marker (consumption). Called once, immediately before the first write.</summary>
    Task WriteStartMarkerAsync();

    /// <summary>Exactly one replay invocation, with its deltas and the seam's own records gathered around it.</summary>
    Task<ReplayInvocationFacts> InvokeAsync(ReplayMember member);

    Task<ReplayInsertedFacts> ReadInsertedAsync(ReplayMember member);

    void WriteEvidence(ReplayEvidenceRecord record);

    DateTime UtcNow();
}

internal sealed record ReplaySixRunResult(
    bool CompletedAllSix,
    bool RecoveryRequired,
    bool StartMarkerWritten,
    string? StoppedAt,
    IReadOnlyList<ReplayEvidenceRecord> WrittenRecords,
    ReplayEvidenceRecord? UnwrittenRecord,
    IReadOnlyList<string> Failures,
    int TotalInsertedObservations)
{
    public string RequiredAction(string backupSha256) =>
        RecoveryRequired ? ReplayEvidenceRecord.RecoveryAction(backupSha256)
        : CompletedAllSix ? ReplayEvidenceRecord.NoAction
        : StartMarkerWritten ? ReplayEvidenceRecord.ReviewAction
        : "STOP before any write. The authorisation is not consumed.";
}

/// <summary>The ordered six-member run. One invocation per member, stop at the first deviation, never retry.</summary>
internal static class ReplaySixRunner
{
    public static async Task<ReplaySixRunResult> RunAsync(IReplaySixPort port, ReplayAuthorization authorization)
    {
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(authorization);

        var written = new List<ReplayEvidenceRecord>();
        var members = ReplaySixMembers.Ordered();
        var markerWritten = false;
        var totalInserted = 0;
        string? previousCensusDigest = null;

        if (!string.Equals(members[^1].Symbol, "SHPW.US", StringComparison.Ordinal))
        {
            return Result(false, false, members[^1].Symbol, null, ["SHPW is not last"]);
        }

        foreach (var member in members)
        {
            var started = port.UtcNow();
            var writeMayHaveHappened = false;

            ReplayNormalizerProbe? probe = null;
            ReplayStoreFacts? facts = null;
            ReplayCensus? before = null;
            ReplayInvocationFacts? invocation = null;
            ReplayCensus? after = null;
            ReplayInsertedFacts? inserted = null;

#pragma warning disable CA1031 // Deliberate (F-01): every exception is classified, recorded and stops the run. None is retried.
            try
            {
                // ---- S-pre: expiry, inputs, probe, store facts, census continuity. Read only. ---------------------------
                if (port.UtcNow() >= authorization.ExpiresAtUtc)
                {
                    return Result(false, false, member.Symbol, null, [member.Symbol + ": the authorisation expired before this member's write"]);
                }

                var (payload, sidecar) = port.ReadInputs(member);
                var inputFailures = ReplayInputVerification.Verify(member, payload, sidecar);

                if (inputFailures.Count > 0)
                {
                    return Result(false, false, member.Symbol, null, inputFailures);
                }

                probe = await port.ProbeNormalizerAsync(member, payload!).ConfigureAwait(false);
                facts = await port.ReadStoreFactsAsync(member).ConfigureAwait(false);
                var (verdict, preconditionFailures) = ReplayPreconditions.Evaluate(member, facts, probe);

                if (verdict != ReplayPreconditionVerdict.Ready)
                {
                    return Result(false, verdict == ReplayPreconditionVerdict.RecoveryRequired, member.Symbol, null, preconditionFailures);
                }

                before = await port.CensusAsync().ConfigureAwait(false);
                var expectedBefore = previousCensusDigest ?? authorization.BaselineCensusDigest;

                if (!string.Equals(before.Digest(), expectedBefore, StringComparison.Ordinal))
                {
                    return Result(false, false, member.Symbol, null, [member.Symbol + ": census before the write is not the "
                        + (previousCensusDigest is null ? "authorised baseline" : "previous member's verified census")]);
                }

                // ---- consumption, once ----------------------------------------------------------------------------------
                if (!markerWritten)
                {
                    // Counted as consumed before the call: a marker write that throws leaves the consumption state for owner review.
                    markerWritten = true;
                    await port.WriteStartMarkerAsync().ConfigureAwait(false);
                }

                // ---- the one write: from here on, any exception is Failed and recovery required -----------------------
                writeMayHaveHappened = true;
                invocation = await port.InvokeAsync(member).ConfigureAwait(false);
                var (outcome, recovery, reason) = ReplayOutcomeClassifier.Classify(member, invocation);

                after = await port.CensusAsync().ConfigureAwait(false);
                var failures = new List<string>();
                bool? invariantsPassed = null;

                if (outcome == ReplayOutcome.Executed)
                {
                    inserted = await port.ReadInsertedAsync(member).ConfigureAwait(false);
                    var (payloadAfter, sidecarAfter) = port.ReadInputs(member);
                    failures.AddRange(ReplayPostWriteInvariants.Check(member, before, after, inserted, probe, ReplayInputVerification.Verify(member, payloadAfter, sidecarAfter)));
                    invariantsPassed = failures.Count == 0;

                    if (!invariantsPassed.Value)
                    {
                        // F-02: Executed is kept only when every invariant passes.
                        outcome = ReplayOutcome.Failed;
                        recovery = true;
                        reason = "post-write invariants failed";
                    }
                }
                else
                {
                    failures.Add(member.Symbol + ": outcome " + outcome + " - " + reason);
                }

                var record = Record(member, outcome, recovery, reason, invariantsPassed, null, started, probe, facts, before, invocation, after, inserted, failures);

                if (!TryWrite(record, out var unwritten, out var writeFailure))
                {
                    return Result(false, true, member.Symbol, unwritten, [.. failures, writeFailure!]);
                }

                if (outcome != ReplayOutcome.Executed)
                {
                    return Result(false, recovery, member.Symbol, null, failures);
                }

                totalInserted += inserted!.ObservationIds.Count;
                previousCensusDigest = record.CensusAfterDigest;
            }
            catch (Exception exception) when (writeMayHaveHappened)
            {
                var failures = new List<string> { member.Symbol + ": exception after the first possible write: " + exception.GetType().FullName };
                var record = Record(member, ReplayOutcome.Failed, true, "an exception followed the first possible write", null, exception.GetType().FullName,
                    started, probe, facts, before, invocation, after, inserted, failures);

                if (!TryWrite(record, out var unwritten, out var writeFailure))
                {
                    return Result(false, true, member.Symbol, unwritten, [.. failures, writeFailure!]);
                }

                return Result(false, true, member.Symbol, null, failures);
            }
            catch (Exception exception)
            {
                // Before the first possible write: nothing was mutated by this member. The run still stops.
                return Result(false, false, member.Symbol, null, [member.Symbol + ": exception before any write: " + exception.GetType().FullName]);
            }
#pragma warning restore CA1031
        }

        if (totalInserted != ReplaySixMembers.TotalExpectedObservations)
        {
            return Result(false, true, members[^1].Symbol, null, ["the six executed members inserted " + totalInserted.ToString(CultureInfo.InvariantCulture) + " observations, not 3,832"]);
        }

        return Result(true, false, null, null, []);

        ReplaySixRunResult Result(bool completed, bool recovery, string? stoppedAt, ReplayEvidenceRecord? unwritten, IReadOnlyList<string> failures) =>
            new(completed, recovery, markerWritten, stoppedAt, written, unwritten, failures, totalInserted);

        bool TryWrite(ReplayEvidenceRecord record, out ReplayEvidenceRecord? unwritten, out string? failure)
        {
#pragma warning disable CA1031 // Deliberate: an evidence write failure is itself a recovery-required stop, never success.
            try
            {
                port.WriteEvidence(record);
                written.Add(record);
                unwritten = null;
                failure = null;

                return true;
            }
            catch (Exception exception)
            {
                failure = record.Member + ": the evidence record could not be written (" + exception.GetType().FullName + "); it was NOT written";

                // An evidence write failure follows the first possible write: the unwritten record is Failed and recovery required.
                unwritten = record with
                {
                    Outcome = nameof(ReplayOutcome.Failed),
                    RecoveryRequired = true,
                    RequiredAction = ReplayEvidenceRecord.RecoveryAction(authorization.BackupSha256),
                    OutcomeReason = "the evidence record could not be written",
                    Failures = [.. record.Failures, failure],
                };

                return false;
            }
#pragma warning restore CA1031
        }

        ReplayEvidenceRecord Record(
            ReplayMember member, ReplayOutcome outcome, bool recovery, string reason, bool? invariantsPassed, string? exceptionType, DateTime started,
            ReplayNormalizerProbe? probe, ReplayStoreFacts? facts, ReplayCensus? before, ReplayInvocationFacts? invocation, ReplayCensus? after,
            ReplayInsertedFacts? inserted, List<string> failures)
        {
            var expectedTable = before is null ? new SortedDictionary<string, long>(StringComparer.Ordinal) : ReplayPostWriteInvariants.ExpectedTableDeltas(member, before);

            return new ReplayEvidenceRecord(
                ReplayEvidenceRecord.SchemaName,
                authorization.AuthorizationId,
                authorization.AuthorizationDigest,
                authorization.ToolCommit,
                authorization.Phase == ReplayPhase.Real ? "real" : "rehearsal",
                authorization.Target.Database,
                authorization.Target.Host + ":" + authorization.Target.Port.ToString(CultureInfo.InvariantCulture),
                authorization.Target.User,
                member.Order,
                member.Symbol,
                member.Cik,
                member.RunId,
                member.IdempotencyKey,
                member.ContentHash,
                member.SidecarSha256,
                outcome.ToString(),
                recovery,
                recovery ? ReplayEvidenceRecord.RecoveryAction(authorization.BackupSha256) : outcome == ReplayOutcome.Executed ? ReplayEvidenceRecord.NoAction : ReplayEvidenceRecord.ReviewAction,
                reason,
                invocation?.ServiceStatus?.ToString(),
                exceptionType ?? invocation?.ExceptionType,
                invariantsPassed,
                invocation?.Audits ?? [],
                invocation?.Executions ?? [],
                invocation?.KeyClaimedAfter,
                invocation?.ProcessedActionClaimedAtUtc,
                new(ReplayDeltas.ExpectedFor(member).ToDictionary(), invocation?.Deltas.ToDictionary()),
                new(expectedTable, before is not null && after is not null ? ReplayCensus.RowDeltas(before, after) : null),
                new(member.ExpectedObservations, probe?.Admitted),
                new(member.ExpectedRejectedRows, probe?.Rejected),
                new(member.ExpectedObservations, invocation?.ClosesAfter),
                facts?.ExistingCloses ?? 0,
                inserted?.ObservationIds.Count ?? 0,
                inserted is null ? null : ReplayDigests.IdSetDigest(inserted.ObservationIds),
                inserted is null ? null : ReplayDigests.Sha256Lines(inserted.ContentLines.Order(StringComparer.Ordinal)),
                before?.Digest() ?? string.Empty,
                after?.Digest(),
                started.ToString("O", CultureInfo.InvariantCulture),
                port.UtcNow().ToString("O", CultureInfo.InvariantCulture),
                failures);
        }
    }
}
