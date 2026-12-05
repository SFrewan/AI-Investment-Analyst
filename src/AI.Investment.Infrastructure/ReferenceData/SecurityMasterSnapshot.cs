using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Domain.Securities;
using Npgsql;

namespace AI.Investment.Infrastructure.ReferenceData;

/// <summary>A company as the Paper reference copy needs it: identity and the columns the master table requires. No research data.</summary>
public sealed record SnapshotCompany(Guid CompanyId, string Name, string? Cik, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

/// <summary>One point-in-time identifier of a security (Ticker, VendorSymbol, ...): a display label, never the identity.</summary>
public sealed record SnapshotIdentifier(Guid IdentifierId, int Kind, string Value, DateOnly ValidFrom, DateOnly? ValidTo, string SourceId);

/// <summary>One Security Master security: its immutable identity (SecurityId, CompanyId), its class and its identifiers.</summary>
public sealed record SnapshotSecurity(Guid SecurityId, Guid CompanyId, DateTime CreatedAtUtc, InstrumentClass InstrumentClass, string InstrumentClassSource,
    IReadOnlyList<SnapshotIdentifier> Identifiers);

/// <summary>Where the snapshot came from. No credential, host or user name.</summary>
public sealed record SnapshotSource(string ClusterSystemIdentifier, string Database, int MigrationCount, string LastMigration)
{
    public string Identity => "cluster=" + ClusterSystemIdentifier + ";database=" + Database + ";migrations=" + MigrationCount.ToString(CultureInfo.InvariantCulture) + ";last=" + LastMigration;
}

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: a canonical, digest-pinned snapshot of the Production Security Master, the one input
/// of the one-way Production (read only) -> Paper import. Records are ordered by id; the content digest covers everything
/// but the production time, so the same content always has the same digest.
/// </summary>
public sealed record SecurityMasterSnapshot(
    string SchemaVersion, DateTime ProducedAtUtc, DateTime AsOfUtc, SnapshotSource Source,
    IReadOnlyList<SnapshotCompany> Companies, IReadOnlyList<SnapshotSecurity> Securities, string ContentDigest,
    string? ClassificationDeclarationDigest = null)
{
    public const string Schema = "security-master-snapshot@1";

    /// <summary>INSTRUMENT-CLASS-FOUNDATION: @1 plus the classification declaration digest, bound into the content digest.</summary>
    public const string Schema2 = "security-master-snapshot@2";

    public int IdentifierCount => Securities.Sum(s => s.Identifiers.Count);

    private static string T(DateTime d) => d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture);

    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>The canonical digest of one security's record (identity, class, identifiers in id order).</summary>
    public static string RecordDigest(SnapshotSecurity s) => Hash(string.Join('\n',
    [
        "security|" + s.SecurityId.ToString("D") + "|" + s.CompanyId.ToString("D") + "|" + T(s.CreatedAtUtc) + "|" + s.InstrumentClass + "|" + s.InstrumentClassSource,
        .. s.Identifiers.OrderBy(i => i.IdentifierId).Select(i => "identifier|" + i.IdentifierId.ToString("D") + "|" + i.Kind.ToString(CultureInfo.InvariantCulture) + "|" + i.Value
            + "|" + D(i.ValidFrom) + "|" + (i.ValidTo is { } to ? D(to) : "-") + "|" + i.SourceId),
    ]));

    /// <summary>The content digest: schema, as-of, source, counts, every company, every security record - in id order.</summary>
    public static string Digest(string schemaVersion, DateTime asOfUtc, SnapshotSource source, IEnumerable<SnapshotCompany> companies, IEnumerable<SnapshotSecurity> securities,
        string? classificationDeclarationDigest = null)
    {
        var c = companies.OrderBy(x => x.CompanyId).ToList();
        var s = securities.OrderBy(x => x.SecurityId).ToList();

        return Hash(string.Join('\n',
        [
            "schema|" + schemaVersion, "asOf|" + T(asOfUtc), "source|" + source.Identity,
            .. (schemaVersion == Schema2 ? (string[])["classification|" + (classificationDeclarationDigest ?? "-")] : []),
            "counts|" + s.Count.ToString(CultureInfo.InvariantCulture) + "|" + c.Count.ToString(CultureInfo.InvariantCulture) + "|" + s.Sum(x => x.Identifiers.Count).ToString(CultureInfo.InvariantCulture),
            .. c.Select(x => "company|" + x.CompanyId.ToString("D") + "|" + x.Name + "|" + (x.Cik ?? "-") + "|" + T(x.CreatedAtUtc) + "|" + T(x.UpdatedAtUtc)),
            .. s.Select(x => "record|" + x.SecurityId.ToString("D") + "|" + RecordDigest(x)),
        ]));
    }

    public static SecurityMasterSnapshot Create(DateTime producedAtUtc, DateTime asOfUtc, SnapshotSource source, IEnumerable<SnapshotCompany> companies, IEnumerable<SnapshotSecurity> securities)
    {
        var c = companies.OrderBy(x => x.CompanyId).ToList();
        var s = securities.Select(x => x with { Identifiers = [.. x.Identifiers.OrderBy(i => i.IdentifierId)] }).OrderBy(x => x.SecurityId).ToList();

        return new SecurityMasterSnapshot(Schema, producedAtUtc, asOfUtc, source, c, s, Digest(Schema, asOfUtc, source, c, s));
    }

    /// <summary>The canonical JSON: fixed property order, invariant formats, records in id order.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();

        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString(nameof(SchemaVersion), SchemaVersion);
            w.WriteString(nameof(ProducedAtUtc), T(ProducedAtUtc));
            w.WriteString(nameof(AsOfUtc), T(AsOfUtc));
            w.WriteStartObject("ProductionSourceIdentity");
            w.WriteString("ClusterSystemIdentifier", Source.ClusterSystemIdentifier);
            w.WriteString("Database", Source.Database);
            w.WriteNumber("MigrationCount", Source.MigrationCount);
            w.WriteString("LastMigration", Source.LastMigration);
            w.WriteEndObject();
            w.WriteNumber("SecurityCount", Securities.Count);
            w.WriteNumber("CompanyCount", Companies.Count);
            w.WriteNumber(nameof(IdentifierCount), IdentifierCount);

            if (ClassificationDeclarationDigest is { } declaration)
            {
                w.WriteString(nameof(ClassificationDeclarationDigest), declaration);
            }

            w.WriteStartArray(nameof(Companies));

            foreach (var c in Companies)
            {
                w.WriteStartObject();
                w.WriteString("CompanyId", c.CompanyId.ToString("D"));
                w.WriteString("Name", c.Name);

                if (c.Cik is { } cik)
                {
                    w.WriteString("Cik", cik);
                }
                else
                {
                    w.WriteNull("Cik");
                }

                w.WriteString("CreatedAtUtc", T(c.CreatedAtUtc));
                w.WriteString("UpdatedAtUtc", T(c.UpdatedAtUtc));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray(nameof(Securities));

            foreach (var s in Securities)
            {
                w.WriteStartObject();
                w.WriteString("SecurityId", s.SecurityId.ToString("D"));
                w.WriteString("CompanyId", s.CompanyId.ToString("D"));
                w.WriteString("CreatedAtUtc", T(s.CreatedAtUtc));
                w.WriteString("InstrumentClass", s.InstrumentClass.ToString());
                w.WriteString("InstrumentClassSource", s.InstrumentClassSource);
                w.WriteString("RecordDigest", RecordDigest(s));
                w.WriteStartArray("Identifiers");

                foreach (var i in s.Identifiers)
                {
                    w.WriteStartObject();
                    w.WriteString("IdentifierId", i.IdentifierId.ToString("D"));
                    w.WriteNumber("Kind", i.Kind);
                    w.WriteString("Value", i.Value);
                    w.WriteString("ValidFrom", D(i.ValidFrom));

                    if (i.ValidTo is { } to)
                    {
                        w.WriteString("ValidTo", D(to));
                    }
                    else
                    {
                        w.WriteNull("ValidTo");
                    }

                    w.WriteString("SourceId", i.SourceId);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteString(nameof(ContentDigest), ContentDigest);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public static SecurityMasterSnapshot Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var r = document.RootElement;
        var src = r.GetProperty("ProductionSourceIdentity");
        static DateTime Time(JsonElement e) => DateTime.Parse(e.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        return new SecurityMasterSnapshot(
            r.GetProperty(nameof(SchemaVersion)).GetString()!,
            Time(r.GetProperty(nameof(ProducedAtUtc))),
            Time(r.GetProperty(nameof(AsOfUtc))),
            new SnapshotSource(src.GetProperty("ClusterSystemIdentifier").GetString()!, src.GetProperty("Database").GetString()!,
                src.GetProperty("MigrationCount").GetInt32(), src.GetProperty("LastMigration").GetString()!),
            [.. r.GetProperty(nameof(Companies)).EnumerateArray().Select(c => new SnapshotCompany(Guid.Parse(c.GetProperty("CompanyId").GetString()!), c.GetProperty("Name").GetString()!,
                c.GetProperty("Cik").ValueKind == JsonValueKind.Null ? null : c.GetProperty("Cik").GetString(), Time(c.GetProperty("CreatedAtUtc")), Time(c.GetProperty("UpdatedAtUtc"))))],
            [.. r.GetProperty(nameof(Securities)).EnumerateArray().Select(s => new SnapshotSecurity(Guid.Parse(s.GetProperty("SecurityId").GetString()!), Guid.Parse(s.GetProperty("CompanyId").GetString()!),
                Time(s.GetProperty("CreatedAtUtc")), Enum.Parse<InstrumentClass>(s.GetProperty("InstrumentClass").GetString()!, ignoreCase: false), s.GetProperty("InstrumentClassSource").GetString()!,
                [.. s.GetProperty("Identifiers").EnumerateArray().Select(i => new SnapshotIdentifier(Guid.Parse(i.GetProperty("IdentifierId").GetString()!), i.GetProperty("Kind").GetInt32(),
                    i.GetProperty("Value").GetString()!, DateOnly.ParseExact(i.GetProperty("ValidFrom").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    i.GetProperty("ValidTo").ValueKind == JsonValueKind.Null ? null : DateOnly.ParseExact(i.GetProperty("ValidTo").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    i.GetProperty("SourceId").GetString()!))]))],
            r.GetProperty(nameof(ContentDigest)).GetString()!,
            r.TryGetProperty(nameof(ClassificationDeclarationDigest), out var decl) ? decl.GetString() : null);
    }
}

/// <summary>
/// The one-way export from the Production Security Master. It refuses a connection that is not a read-only session, reads
/// only identity, the required company columns and point-in-time identifiers as of <c>asOfUtc</c>, classifies nothing
/// (InstrumentClass Unknown: no authoritative source exists), and writes nothing anywhere.
/// </summary>
public static class SecurityMasterExporter
{
    public static async Task<SecurityMasterSnapshot> ExportAsync(NpgsqlConnection production, DateTime asOfUtc, DateTime producedAtUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(production);

        if (!string.Equals(await ScalarAsync(production, "SHOW transaction_read_only", cancellationToken), "on", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SecurityMasterExportRefused: the Production session is not read-only.");
        }

        string cluster;

        try
        {
            cluster = await ScalarAsync(production, "SELECT system_identifier::text FROM pg_control_system()", cancellationToken);
        }
        catch (PostgresException)
        {
            cluster = "unavailable";
        }

        var source = new SnapshotSource(cluster, production.Database,
            int.Parse(await ScalarAsync(production, "SELECT count(*) FROM \"__EFMigrationsHistory\"", cancellationToken), CultureInfo.InvariantCulture),
            await ScalarAsync(production, "SELECT max(\"MigrationId\") FROM \"__EFMigrationsHistory\"", cancellationToken));
        var asOfDate = DateOnly.FromDateTime(asOfUtc);

        var securities = new List<(Guid Id, Guid Company, DateTime Created)>();

        await using (var command = new NpgsqlCommand("SELECT id, company_id, created_at_utc FROM securities WHERE created_at_utc <= @asOf ORDER BY id", production))
        {
            command.Parameters.AddWithValue("asOf", asOfUtc);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                securities.Add((reader.GetGuid(0), reader.GetGuid(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)));
            }
        }

        var identifiers = new Dictionary<Guid, List<SnapshotIdentifier>>();

        await using (var command = new NpgsqlCommand("SELECT id, security_id, kind, value, valid_from, valid_to, source_id FROM security_identifiers WHERE valid_from <= @asOf ORDER BY id", production))
        {
            command.Parameters.AddWithValue("asOf", asOfDate);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var list = identifiers.TryGetValue(reader.GetGuid(1), out var l) ? l : identifiers[reader.GetGuid(1)] = [];
                list.Add(new SnapshotIdentifier(reader.GetGuid(0), reader.GetInt32(2), reader.GetString(3), reader.GetFieldValue<DateOnly>(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5), reader.GetString(6)));
            }
        }

        var companies = new List<SnapshotCompany>();
        var wanted = securities.Select(s => s.Company).Distinct().ToArray();

        await using (var command = new NpgsqlCommand("SELECT id, name, cik, created_at_utc, updated_at_utc FROM companies WHERE id = ANY(@ids) ORDER BY id", production))
        {
            command.Parameters.AddWithValue("ids", wanted);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                companies.Add(new SnapshotCompany(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)));
            }
        }

        return SecurityMasterSnapshot.Create(producedAtUtc, asOfUtc, source, companies,
            securities.Select(s => new SnapshotSecurity(s.Id, s.Company, s.Created, InstrumentClass.Unknown, InstrumentClassPolicy.NoAuthoritativeSource,
                identifiers.TryGetValue(s.Id, out var ids) ? ids : [])));
    }

    private static async Task<string> ScalarAsync(NpgsqlConnection c, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? string.Empty;
    }
}

public enum SecurityMasterImportOutcome
{
    Unknown = 0,
    Imported = 1,

    /// <summary>The same snapshot (same content digest) was imported before; nothing changed.</summary>
    AlreadyImported = 2,

    Refused = 3,
}

public sealed record SecurityMasterImportResult(SecurityMasterImportOutcome Outcome, string Reason, int SecuritiesAdded, int IdentifiersAdded, int VersionsAppended, int InstrumentsRegistered)
{
    public static SecurityMasterImportResult Refused(string reason) => new(SecurityMasterImportOutcome.Refused, reason, 0, 0, 0, 0);
}

/// <summary>
/// The Paper side of the one-way flow, run by the operator (paper_migrator) in ONE transaction. It validates the snapshot
/// (schema, digest, duplicates, temporal ranges, reserved identities), refuses every identity mutation (a security changing
/// company, a synthetic identity, an identifier rewritten), appends - never updates or deletes - the reference state, and
/// registers each security as a SecurityMaster paper instrument. It makes nothing eligible: the Shari'ah gate and the
/// real-security switch are untouched.
/// </summary>
public static class SecurityMasterImporter
{
    public static SecurityMasterImportResult? Validate(SecurityMasterSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);

        if (s.SchemaVersion is not (SecurityMasterSnapshot.Schema or SecurityMasterSnapshot.Schema2))
        {
            return SecurityMasterImportResult.Refused("SchemaVersionUnsupported");
        }

        if (SecurityMasterSnapshot.Digest(s.SchemaVersion, s.AsOfUtc, s.Source, s.Companies, s.Securities, s.ClassificationDeclarationDigest) != s.ContentDigest)
        {
            return SecurityMasterImportResult.Refused("ContentDigestMismatch");
        }

        if (s.Securities.Select(x => x.SecurityId).Distinct().Count() != s.Securities.Count)
        {
            return SecurityMasterImportResult.Refused("DuplicateSecurityId");
        }

        if (s.Companies.Select(x => x.CompanyId).Distinct().Count() != s.Companies.Count)
        {
            return SecurityMasterImportResult.Refused("DuplicateCompanyId");
        }

        var identifiers = s.Securities.SelectMany(x => x.Identifiers).ToList();

        if (identifiers.Select(i => i.IdentifierId).Distinct().Count() != identifiers.Count)
        {
            return SecurityMasterImportResult.Refused("DuplicateIdentifierId");
        }

        if (identifiers.Any(i => i.ValidTo is { } to && to < i.ValidFrom))
        {
            return SecurityMasterImportResult.Refused("InvalidTemporalRange");
        }

        if (s.Securities.Any(x => x.SecurityId == Guid.Empty || Domain.Execution.ControlledPaperInstrument.IsReservedIdentity(new SecurityId(x.SecurityId))
            || x.SecurityId.ToString("D").StartsWith(Domain.Execution.ControlledPaperInstrument.ReservedPrefix, StringComparison.Ordinal)))
        {
            return SecurityMasterImportResult.Refused("ReservedSyntheticIdentity");
        }

        var companies = s.Companies.Select(c => c.CompanyId).ToHashSet();

        if (s.Securities.Any(x => !companies.Contains(x.CompanyId)))
        {
            return SecurityMasterImportResult.Refused("CompanyMissingFromSnapshot");
        }

        return ValidateClassification(s);
    }

    /// <summary>
    /// INSTRUMENT-CLASS-FOUNDATION: historical @1 stays fail-closed (every class Unknown, no declaration); @2 must name a
    /// declaration digest, and every recorded class must be CommonEquity bound to exactly that declaration. Nothing else.
    /// </summary>
    public static SecurityMasterImportResult? ValidateClassification(SecurityMasterSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);

        if (s.SchemaVersion == SecurityMasterSnapshot.Schema)
        {
            return s.ClassificationDeclarationDigest is null && s.Securities.All(x => x.InstrumentClass == InstrumentClass.Unknown && x.InstrumentClassSource == InstrumentClassPolicy.NoAuthoritativeSource)
                ? null : SecurityMasterImportResult.Refused("Schema1CarriesClassification");
        }

        if (s.ClassificationDeclarationDigest is not { Length: 64 } d || !d.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            return SecurityMasterImportResult.Refused("ClassificationDeclarationDigestMissing");
        }

        var tag = InstrumentClassificationEngine.SourceTag(d);

        foreach (var x in s.Securities)
        {
            if (x.InstrumentClass is not (InstrumentClass.Unknown or InstrumentClass.CommonEquity))
            {
                return SecurityMasterImportResult.Refused("ClassificationOutsideContract");
            }

            if (x.InstrumentClass == InstrumentClass.CommonEquity ? x.InstrumentClassSource != tag : x.InstrumentClassSource != InstrumentClassPolicy.NoAuthoritativeSource && x.InstrumentClassSource != tag)
            {
                return SecurityMasterImportResult.Refused("ClassificationSourceUnbound");
            }
        }

        return null;
    }

    public static Task<SecurityMasterImportResult> ImportAsync(NpgsqlConnection paper, SecurityMasterSnapshot s, DateTime importedAtUtc, CancellationToken cancellationToken = default) =>
        ImportBoundAsync(paper, s, importedAtUtc, expectedPredecessorDigest: null, cancellationToken);

    /// <summary>The import bound to an expected predecessor snapshot (null: unbound, for disposable rehearsals).</summary>
    public static async Task<SecurityMasterImportResult> ImportBoundAsync(NpgsqlConnection paper, SecurityMasterSnapshot s, DateTime importedAtUtc, string? expectedPredecessorDigest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paper);

        if (Validate(s) is { } invalid)
        {
            return invalid;
        }

        await using var tx = await paper.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await Exec(paper, tx, "SELECT pg_advisory_xact_lock(hashtextextended('paper-reference-import', 0))", cancellationToken);

        var latestDigest = await Scalar(paper, tx, "SELECT coalesce((SELECT snapshot_digest FROM paper_reference_snapshots ORDER BY as_of_utc DESC, imported_at_utc DESC LIMIT 1), '')", cancellationToken);

        if (await Scalar(paper, tx, "SELECT count(*) FROM paper_reference_snapshots WHERE snapshot_digest = @d", cancellationToken, ("d", s.ContentDigest)) != "0")
        {
            // Idempotent completion is answered only with proof: when the held snapshot is the latest, every security's latest
            // version must equal this snapshot's record. A partial or diverged state is refused, never reported as done.
            if (latestDigest == s.ContentDigest && !await CompletedAsync(paper, tx, s, cancellationToken))
            {
                return SecurityMasterImportResult.Refused("ImportCompletionNotProven");
            }

            return new(SecurityMasterImportOutcome.AlreadyImported, "SameContentDigestAlreadyImported", 0, 0, 0, 0);
        }

        // SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION (F5): an authorised import is bound to the state it was authorised for.
        if (expectedPredecessorDigest is not null && latestDigest != expectedPredecessorDigest)
        {
            return SecurityMasterImportResult.Refused("PredecessorSnapshotMismatch");
        }

        var latest = await Scalar(paper, tx, "SELECT coalesce(max(as_of_utc)::text, '') FROM paper_reference_snapshots", cancellationToken);

        if (latest.Length > 0 && DateTime.Parse(latest, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal) is var latestAsOf)
        {
            if (latestAsOf > s.AsOfUtc)
            {
                return SecurityMasterImportResult.Refused("SnapshotOlderThanLatestImport");
            }

            // INSTRUMENT-CLASS-FOUNDATION point-in-time hardening: the same as-of with a different digest (the same digest
            // returned AlreadyImported above) would make two different states effective at one instant. Refused.
            if (latestAsOf == s.AsOfUtc)
            {
                return SecurityMasterImportResult.Refused("SnapshotAsOfEqualsLatestImport");
            }
        }

        // Identity checks against what Paper already holds - refused before anything is written.
        foreach (var security in s.Securities)
        {
            var heldCompany = await Scalar(paper, tx, "SELECT coalesce((SELECT company_id::text FROM securities WHERE id = @id), '')", cancellationToken, ("id", security.SecurityId));

            if (heldCompany.Length > 0 && heldCompany != security.CompanyId.ToString("D"))
            {
                return SecurityMasterImportResult.Refused("SecurityCompanyMutation");
            }

            if (await Scalar(paper, tx, "SELECT coalesce((SELECT instrument_kind FROM paper_instruments WHERE security_id = @id), '')", cancellationToken, ("id", security.SecurityId)) == "Synthetic")
            {
                return SecurityMasterImportResult.Refused("SyntheticIdentityCollision");
            }

            foreach (var i in security.Identifiers)
            {
                var held = await Scalar(paper, tx, "SELECT coalesce((SELECT concat_ws('|', security_id, kind, value, valid_from, coalesce(valid_to::text, '-')) FROM security_identifiers WHERE id = @id), '')",
                    cancellationToken, ("id", i.IdentifierId));
                var offered = string.Join('|', security.SecurityId.ToString("D"), i.Kind.ToString(CultureInfo.InvariantCulture), i.Value, i.ValidFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                // An identifier may only gain an end date (an interval closing); anything else about it is immutable.
                if (held.Length > 0 && !(held == offered + "|" + (i.ValidTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-") || (held == offered + "|-" && i.ValidTo is not null)))
                {
                    return SecurityMasterImportResult.Refused("IdentifierMutation");
                }
            }
        }

        await Exec(paper, tx, "INSERT INTO paper_reference_snapshots (snapshot_digest, schema_version, source_identity, as_of_utc, produced_at_utc, security_count, company_count, identifier_count, imported_at_utc) "
            + "VALUES (@d, @v, @src, @asOf, @produced, @sc, @cc, @ic, @at)", cancellationToken,
            ("d", s.ContentDigest), ("v", s.SchemaVersion), ("src", s.Source.Identity), ("asOf", s.AsOfUtc), ("produced", s.ProducedAtUtc),
            ("sc", s.Securities.Count), ("cc", s.Companies.Count), ("ic", s.IdentifierCount), ("at", importedAtUtc));

        foreach (var c in s.Companies)
        {
            await Exec(paper, tx, "INSERT INTO companies (id, name, cik, created_at_utc, updated_at_utc) VALUES (@id, @n, @cik, @c, @u) ON CONFLICT (id) DO NOTHING", cancellationToken,
                ("id", c.CompanyId), ("n", c.Name), ("cik", (object?)c.Cik ?? DBNull.Value), ("c", c.CreatedAtUtc), ("u", c.UpdatedAtUtc));
        }

        int securitiesAdded = 0, identifiersAdded = 0, versions = 0, registered = 0;

        foreach (var security in s.Securities)
        {
            securitiesAdded += await Exec(paper, tx, "INSERT INTO securities (id, company_id, created_at_utc) VALUES (@id, @c, @t) ON CONFLICT (id) DO NOTHING", cancellationToken,
                ("id", security.SecurityId), ("c", security.CompanyId), ("t", security.CreatedAtUtc));

            foreach (var i in security.Identifiers)
            {
                identifiersAdded += await Exec(paper, tx, "INSERT INTO security_identifiers (id, security_id, kind, value, valid_from, valid_to, source_id) VALUES (@id, @s, @k, @v, @f, @t, @src) ON CONFLICT (id) DO NOTHING",
                    cancellationToken, ("id", i.IdentifierId), ("s", security.SecurityId), ("k", i.Kind), ("v", i.Value), ("f", i.ValidFrom), ("t", (object?)i.ValidTo ?? DBNull.Value), ("src", i.SourceId));

                if (i.ValidTo is { } end)
                {
                    await Exec(paper, tx, "UPDATE security_identifiers SET valid_to = @t WHERE id = @id AND valid_to IS NULL", cancellationToken, ("id", i.IdentifierId), ("t", end));
                }
            }

            registered += await Exec(paper, tx, "INSERT INTO paper_instruments (security_id, instrument_kind, master_security_id, display_symbol, registered_at_utc, registered_by) "
                + "VALUES (@id, 'SecurityMaster', @id, @sym, @at, @by) ON CONFLICT (security_id) DO NOTHING", cancellationToken,
                ("id", security.SecurityId), ("sym", Display(security)), ("at", importedAtUtc), ("by", "SecurityMasterImporter: " + s.ContentDigest[..16]));

            versions += await AppendVersionAsync(paper, tx, security.SecurityId, s, true, security.InstrumentClass.ToString(), security.InstrumentClassSource, SecurityMasterSnapshot.RecordDigest(security), cancellationToken);
        }

        // A security that the snapshot no longer lists is ended - never deleted - so historical evidence stays resolvable.
        var listed = s.Securities.Select(x => x.SecurityId).ToHashSet();
        var endedIds = new List<Guid>();

        await using (var command = new NpgsqlCommand("SELECT DISTINCT ON (security_id) security_id, present FROM paper_security_reference_versions ORDER BY security_id, version DESC", paper, tx))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.GetBoolean(1) && !listed.Contains(reader.GetGuid(0)))
                {
                    endedIds.Add(reader.GetGuid(0));
                }
            }
        }

        foreach (var ended in endedIds)
        {
            versions += await AppendVersionAsync(paper, tx, ended, s, false, "Unknown", InstrumentClassPolicy.NoAuthoritativeSource, null, cancellationToken);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new(SecurityMasterImportOutcome.Imported, "Imported", securitiesAdded, identifiersAdded, versions, registered);
    }

    private static async Task<bool> CompletedAsync(NpgsqlConnection c, NpgsqlTransaction tx, SecurityMasterSnapshot s, CancellationToken cancellationToken)
    {
        var held = new Dictionary<Guid, string>();

        await using (var command = new NpgsqlCommand("SELECT DISTINCT ON (security_id) security_id, present, coalesce(record_digest, '-'), instrument_class FROM paper_security_reference_versions ORDER BY security_id, version DESC", c, tx))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                held[reader.GetGuid(0)] = (reader.GetBoolean(1) ? "t" : "f") + "|" + reader.GetString(2) + "|" + reader.GetString(3);
            }
        }

        return s.Securities.All(x => held.TryGetValue(x.SecurityId, out var h) && h == "t|" + SecurityMasterSnapshot.RecordDigest(x) + "|" + x.InstrumentClass);
    }

    /// <summary>The display label: the ticker valid at the snapshot's as-of date, else none. A label only.</summary>
    private static string Display(SnapshotSecurity s)
    {
        var ticker = s.Identifiers.Where(i => i.Kind == (int)SecurityIdentifierKind.Ticker).OrderByDescending(i => i.ValidFrom).FirstOrDefault();

        var value = ticker?.Value ?? string.Empty;

        return value.Length > 64 ? value[..64] : value;
    }

    private static async Task<int> AppendVersionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid securityId, SecurityMasterSnapshot s, bool present, string instrumentClass,
        string source, string? recordDigest, CancellationToken cancellationToken)
    {
        var last = await Scalar(c, tx, "SELECT coalesce((SELECT concat_ws('|', present, instrument_class, instrument_class_source, coalesce(record_digest, '-')) FROM paper_security_reference_versions WHERE security_id = @id ORDER BY version DESC LIMIT 1), '')",
            cancellationToken, ("id", securityId));

        if (last == string.Join('|', present ? "t" : "f", instrumentClass, source, recordDigest ?? "-"))
        {
            return 0; // unchanged: no new version
        }

        return await Exec(c, tx, "INSERT INTO paper_security_reference_versions (security_id, version, snapshot_digest, effective_from_as_of_utc, present, instrument_class, instrument_class_source, record_digest) "
            + "VALUES (@id, (SELECT coalesce(max(version), 0) + 1 FROM paper_security_reference_versions WHERE security_id = @id), @d, @asOf, @p, @cls, @src, @rd)", cancellationToken,
            ("id", securityId), ("d", s.ContentDigest), ("asOf", s.AsOfUtc), ("p", present), ("cls", instrumentClass), ("src", source), ("rd", (object?)recordDigest ?? DBNull.Value));
    }

    private static async Task<int> Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> Scalar(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
