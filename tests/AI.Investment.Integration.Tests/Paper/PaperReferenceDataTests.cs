using AI.Investment.Application.Execution;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Infrastructure.ReferenceData;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: the Security Master reference snapshot (canonical, digest-pinned) and its one-way
/// import into Paper at migration 20 - append-only, point-in-time, identity-preserving, and never a source of eligibility.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperReferenceDataTests : IAsyncLifetime
{
    private static readonly DateTime AsOf = new(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);
    private static readonly SnapshotSource Source = new("7678349747360292516", "ai_investment", 15, "20260918135130_DOM5BCorporateActionSecurityFk");
    private static readonly Guid C1 = Guid.Parse("7e570000-0000-4000-8000-0000000000c1");
    private static readonly Guid C2 = Guid.Parse("7e570000-0000-4000-8000-0000000000c2");
    private static readonly Guid S1 = Guid.Parse("7e570000-0000-4000-8000-0000000000a1");
    private static readonly Guid S2 = Guid.Parse("7e570000-0000-4000-8000-0000000000a2");
    private static readonly Guid I1 = Guid.Parse("7e570000-0000-4000-8000-0000000000d1");
    private static readonly Guid I2 = Guid.Parse("7e570000-0000-4000-8000-0000000000d2");

    private readonly PostgresFixture _fixture;

    public PaperReferenceDataTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    private static SnapshotCompany Company(Guid id) => new(id, "Company " + id.ToString("N")[^2..], (id == C2 ? "0000000092" : "0000000091"), AsOf.AddYears(-1), AsOf.AddYears(-1));

    private static SnapshotSecurity Security(Guid id, Guid company, params SnapshotIdentifier[] identifiers) =>
        new(id, company, AsOf.AddYears(-1), InstrumentClass.Unknown, InstrumentClassPolicy.NoAuthoritativeSource, identifiers);

    private static SnapshotIdentifier Ticker(Guid id, string value, DateOnly? to = null) => new(id, (int)SecurityIdentifierKind.Ticker, value, new DateOnly(2024, 1, 1), to, "sec-edgar");

    private static SecurityMasterSnapshot Snapshot(DateTime asOf, IEnumerable<SnapshotSecurity> securities, IEnumerable<SnapshotCompany>? companies = null) =>
        SecurityMasterSnapshot.Create(asOf.AddMinutes(5), asOf, Source, companies ?? [Company(C1), Company(C2)], securities);

    private async Task<SecurityMasterImportResult> ImportAsync(SecurityMasterSnapshot s)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();

        return await SecurityMasterImporter.ImportAsync(c, s, AsOf.AddHours(1));
    }

    private async Task<string> TextAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    // ---- canonical snapshot ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_snapshot_is_canonical_and_its_digest_covers_content_but_not_production_time()
    {
        var a = Snapshot(AsOf, [Security(S2, C2), Security(S1, C1, Ticker(I1, "AAA"))]);
        var b = SecurityMasterSnapshot.Create(AsOf.AddDays(3), AsOf, Source, [Company(C2), Company(C1)], [Security(S1, C1, Ticker(I1, "AAA")), Security(S2, C2)]);

        // Order of input and production time do not change the content digest; records are ordered by id.
        Assert.Equal(a.ContentDigest, b.ContentDigest);
        Assert.Equal([S1, S2], a.Securities.Select(s => s.SecurityId));
        Assert.Matches("^[0-9a-f]{64}$", a.ContentDigest);

        // Any content change changes it: a ticker, an as-of, a class.
        Assert.NotEqual(a.ContentDigest, Snapshot(AsOf, [Security(S2, C2), Security(S1, C1, Ticker(I1, "AAB"))]).ContentDigest);
        Assert.NotEqual(a.ContentDigest, Snapshot(AsOf.AddDays(1), a.Securities).ContentDigest);
        Assert.NotEqual(a.ContentDigest, Snapshot(AsOf, [a.Securities[0] with { InstrumentClass = InstrumentClass.CommonEquity }, a.Securities[1]]).ContentDigest);

        // The JSON round-trips exactly, and carries no credential.
        var json = a.ToJson();
        var parsed = SecurityMasterSnapshot.Parse(json);
        Assert.Equal(a.ContentDigest, parsed.ContentDigest);
        Assert.Equal(json, parsed.ToJson());
        Assert.Null(SecurityMasterImporter.Validate(parsed));
        Assert.DoesNotContain("Password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Username", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_malformed_snapshot_is_refused_before_anything_is_written()
    {
        var good = Snapshot(AsOf, [Security(S1, C1, Ticker(I1, "AAA"))]);

        Assert.Equal("ContentDigestMismatch", SecurityMasterImporter.Validate(good with { ContentDigest = new string('0', 64) })!.Reason);
        Assert.Equal("SchemaVersionUnsupported", SecurityMasterImporter.Validate(good with { SchemaVersion = "security-master-snapshot@0" })!.Reason);
        Assert.Equal("DuplicateSecurityId", SecurityMasterImporter.Validate(Snapshot(AsOf, [Security(S1, C1), Security(S1, C1)]))!.Reason);
        Assert.Equal("DuplicateIdentifierId", SecurityMasterImporter.Validate(Snapshot(AsOf, [Security(S1, C1, Ticker(I1, "A")), Security(S2, C2, Ticker(I1, "B"))]))!.Reason);
        Assert.Equal("InvalidTemporalRange", SecurityMasterImporter.Validate(Snapshot(AsOf, [Security(S1, C1, Ticker(I1, "A", new DateOnly(2023, 1, 1)))]))!.Reason);
        Assert.Equal("ReservedSyntheticIdentity", SecurityMasterImporter.Validate(Snapshot(AsOf, [Security(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001"), C1)]))!.Reason);
        Assert.Equal("CompanyMissingFromSnapshot", SecurityMasterImporter.Validate(Snapshot(AsOf, [Security(S1, Guid.NewGuid())]))!.Reason);
    }

    // ---- the import ------------------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task The_import_is_one_way_append_only_point_in_time_and_identity_preserving()
    {
        Skip.IfNot(_fixture.Available, "AIINV_TEST_POSTGRES is not set");
        var first = Snapshot(AsOf, [Security(S1, C1, Ticker(I1, "AAA")), Security(S2, C2, Ticker(I2, "BBB"))]);

        var imported = await ImportAsync(first);
        Assert.Equal((SecurityMasterImportOutcome.Imported, 2, 2, 2, 2), (imported.Outcome, imported.SecuritiesAdded, imported.IdentifiersAdded, imported.VersionsAppended, imported.InstrumentsRegistered));
        Assert.Equal("2", await TextAsync($"SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'SecurityMaster' AND master_security_id IN ('{S1}', '{S2}')"));
        Assert.Equal("Unknown", await TextAsync($"SELECT string_agg(DISTINCT instrument_class, ',') FROM paper_security_reference_versions"));

        // The same content again: nothing changes.
        Assert.Equal(SecurityMasterImportOutcome.AlreadyImported, (await ImportAsync(first)).Outcome);
        Assert.Equal("2", await TextAsync("SELECT count(*) FROM paper_security_reference_versions"));

        // A later snapshot: S1's ticker interval closes and a new ticker begins (both kept); S2 disappears and is ENDED, never deleted.
        var later = Snapshot(AsOf.AddDays(7), [Security(S1, C1, Ticker(I1, "AAA", new DateOnly(2026, 11, 26)), new SnapshotIdentifier(Guid.Parse("7e570000-0000-4000-8000-0000000000d3"), 1, "AAX", new DateOnly(2026, 11, 27), null, "sec-edgar"))]);
        var second = await ImportAsync(later);
        Assert.Equal(SecurityMasterImportOutcome.Imported, second.Outcome);
        Assert.Equal("2026-11-26", await TextAsync($"SELECT valid_to::text FROM security_identifiers WHERE id = '{I1}'"));
        Assert.Equal("1", await TextAsync($"SELECT count(*) FROM securities WHERE id = '{S2}'"));
        Assert.Equal("false", await TextAsync($"SELECT present FROM paper_security_reference_versions WHERE security_id = '{S2}' ORDER BY version DESC LIMIT 1").ContinueWith(t => t.Result.ToLowerInvariant()));
        Assert.Equal("2", await TextAsync($"SELECT count(*) FROM paper_security_reference_versions WHERE security_id = '{S2}'"));

        // Identity mutations are refused - and refuse the whole import.
        Assert.Equal("SecurityCompanyMutation", (await ImportAsync(Snapshot(AsOf.AddDays(8), [Security(S1, C2)]))).Reason);
        Assert.Equal("IdentifierMutation", (await ImportAsync(Snapshot(AsOf.AddDays(8), [Security(S1, C1, new SnapshotIdentifier(I1, 1, "ZZZ", new DateOnly(2024, 1, 1), null, "sec-edgar"))]))).Reason);
        Assert.Equal("SnapshotOlderThanLatestImport", (await ImportAsync(Snapshot(AsOf.AddDays(-1), [Security(S1, C1)]))).Reason);
        Assert.Equal("SyntheticIdentityCollision", (await ImportAsync(SecurityMasterSnapshot.Create(AsOf.AddDays(9), AsOf.AddDays(9), Source, [Company(C1)],
            [Security(Guid.Parse("a1a1a1a1-0000-4000-8000-00000000000a"), C1)]))).Reason);

        // Reference evidence is append-only for every role.
        Assert.Contains("PaperReferenceAppendOnly", await RefusalAsync("UPDATE paper_security_reference_versions SET instrument_class = 'CommonEquity'"), StringComparison.Ordinal);
        Assert.Contains("PaperReferenceAppendOnly", await RefusalAsync("DELETE FROM paper_reference_snapshots"), StringComparison.Ordinal);
    }

    private async Task<string> RefusalAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        try
        {
            await command.ExecuteNonQueryAsync();

            return "OK";
        }
        catch (PostgresException e)
        {
            return e.MessageText;
        }
    }

    [SkippableFact]
    public async Task An_imported_security_is_registered_but_never_eligible_and_an_ended_one_fails_identity()
    {
        Skip.IfNot(_fixture.Available, "AIINV_TEST_POSTGRES is not set");
        await ImportAsync(Snapshot(AsOf, [Security(S1, C1, Ticker(I1, "AAA")), Security(S2, C2)]));
        await ImportAsync(Snapshot(AsOf.AddDays(1), [Security(S1, C1, Ticker(I1, "AAA"))]));

        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString).Options, new ScopedWriteAuthorization());
        var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(),
            new ConfigurationBuilder().Build());

        var listed = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(S1), KillSwitchState.Disengaged, AsOf.AddDays(2)));
        Assert.Equal(RealSecurityEligibilityDecision.Refused, listed.Decision);
        Assert.Equal((RealSecurityGateStatus.Pass, "SecurityMasterIdentityRegistered"), Gate(listed, RealSecurityGate.SecurityMasterIntegrity));
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"), Gate(listed, RealSecurityGate.InstrumentEligibility));
        Assert.Equal((RealSecurityGateStatus.Fail, "QualifiedExternalShariahApprovalPending"), Gate(listed, RealSecurityGate.Shariah));
        Assert.Equal((RealSecurityGateStatus.Fail, "RealSecurityPaperDisabled"), Gate(listed, RealSecurityGate.RealSecurityPaperSwitch));

        var ended = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(S2), KillSwitchState.Disengaged, AsOf.AddDays(2)));
        Assert.Equal((RealSecurityGateStatus.Fail, "EndedInLatestReferenceSnapshot"), Gate(ended, RealSecurityGate.SecurityMasterIntegrity));

        var arbitrary = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(Guid.NewGuid()), KillSwitchState.Disengaged, AsOf.AddDays(2)));
        Assert.Equal((RealSecurityGateStatus.Fail, "NotInSecurityMaster"), Gate(arbitrary, RealSecurityGate.SecurityMasterIntegrity));
    }

    private static (RealSecurityGateStatus, string) Gate(RealSecurityEligibilityBreakdown b, RealSecurityGate gate) =>
        b.Gates.Single(g => g.Gate == gate) is var r ? (r.Status, r.Reason) : default;
}
