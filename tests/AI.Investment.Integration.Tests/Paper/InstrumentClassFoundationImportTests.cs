using System.Diagnostics;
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
/// INSTRUMENT-CLASS-FOUNDATION F3/F4/F5 on the disposable database: snapshot @2 import, append-only history, point-in-time
/// reads in knowledge time (cases 50-53), idempotency with proof (46), predecessor binding (45), concurrency (47),
/// interruption (48), tamper refusal (56), and the wall staying shut for a classified security (73).
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class InstrumentClassFoundationImportTests : IAsyncLifetime
{
    private static readonly DateTime T1 = new(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2 = T1.AddDays(5);
    private static readonly DateTime T3 = T1.AddDays(10);
    private static readonly SnapshotSource Source = new("7678349747360292516", "ai_investment", 15, "20260918135130_DOM5BCorporateActionSecurityFk");
    private static readonly Guid C1 = Guid.Parse("7e571000-0000-4000-8000-0000000000c1");
    private static readonly Guid S1 = Guid.Parse("7e571000-0000-4000-8000-0000000000a1");
    private static readonly Guid S2 = Guid.Parse("7e571000-0000-4000-8000-0000000000a2");

    private readonly PostgresFixture _fixture;

    public InstrumentClassFoundationImportTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    private static SecurityMasterSnapshot At(DateTime asOf) => SecurityMasterSnapshot.Create(asOf.AddMinutes(5), asOf, Source,
        [new SnapshotCompany(C1, "Company c1", "0000000091", T1.AddYears(-1), T1.AddYears(-1))],
        [new SnapshotSecurity(S1, C1, T1.AddYears(-1), InstrumentClass.Unknown, InstrumentClassPolicy.NoAuthoritativeSource, []),
         new SnapshotSecurity(S2, C1, T1.AddYears(-1), InstrumentClass.Unknown, InstrumentClassPolicy.NoAuthoritativeSource, [])]);

    private static IcfDecision Decision(Guid id, InstrumentClass persisted) =>
        new(id, persisted, null, null, IssuerStatus.Unknown, persisted, persisted == InstrumentClass.CommonEquity ? InstrumentClassificationEngine.StructureCommonEquity : "NoInIntervalEvidence",
            false, null, null, null, 1, 1);

    private static SecurityMasterSnapshot Classified(DateTime asOf, InstrumentClass s1, InstrumentClass s2) =>
        ClassificationOverlay.Apply(At(asOf), [Decision(S1, s1), Decision(S2, s2)], asOf.AddMinutes(-1));

    private async Task<SecurityMasterImportResult> Import(SecurityMasterSnapshot s, DateTime importedAt, string? predecessor = null, CancellationToken ct = default)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync(ct);
        return await SecurityMasterImporter.ImportBoundAsync(c, s, importedAt, predecessor, ct);
    }

    private async Task<string> Text(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString).Options, new ScopedWriteAuthorization());

    [SkippableFact]
    public async Task Snapshot2_appends_only_changed_versions_and_reads_are_point_in_time()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);
        var v1 = At(T1);
        Assert.Equal(SecurityMasterImportOutcome.Imported, (await Import(v1, T1.AddHours(1))).Outcome);

        var v2 = Classified(T2, InstrumentClass.CommonEquity, InstrumentClass.Unknown);
        Assert.Equal(SecurityMasterSnapshot.Schema2, v2.SchemaVersion);
        var r = await Import(v2, T2.AddHours(1), predecessor: v1.ContentDigest);
        Assert.Equal((SecurityMasterImportOutcome.Imported, 1), (r.Outcome, r.VersionsAppended)); // S2 unchanged: no version
        Assert.Equal("3", await Text("SELECT count(*) FROM paper_security_reference_versions"));

        await using var db = Db();
        Assert.Equal((null, null), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T1.AddMinutes(-1)));          // 50: before any version
        Assert.Equal((true, null), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T1.AddHours(2)));               // historical Unknown kept
        Assert.Equal((true, null), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T2.AddMinutes(30)));            // 51: as-of passed, not yet ingested
        Assert.Equal((true, true), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T2.AddHours(2)));               // later version once known
        Assert.Equal((true, null), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S2, T2.AddHours(2)));
        Assert.Equal((true, null), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T1.AddDays(1)));                // no future evidence

        // 52: a later snapshot that drops S1 ends it, and only from its own as-of on.
        var v3 = ClassificationOverlay.Apply(SecurityMasterSnapshot.Create(T3.AddMinutes(5), T3, Source, At(T3).Companies, [At(T3).Securities[1]]), [Decision(S2, InstrumentClass.Unknown)], T3.AddMinutes(-1));
        Assert.Equal(SecurityMasterImportOutcome.Imported, (await Import(v3, T3.AddHours(1), predecessor: v2.ContentDigest)).Outcome);
        Assert.Equal((false, null), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T3.AddHours(2)));
        Assert.Equal((true, true), await EfPaperReadinessSource.ReadReferenceAtAsync(db, S1, T2.AddHours(2)));
    }

    [SkippableFact]
    public async Task Replays_refusals_and_tamper()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);
        var v1 = At(T1);
        await Import(v1, T1.AddHours(1));
        var v2 = Classified(T2, InstrumentClass.CommonEquity, InstrumentClass.Unknown);

        // 45: bound to a predecessor that is not the latest -> refused, nothing written.
        Assert.Equal("PredecessorSnapshotMismatch", (await Import(v2, T2.AddHours(1), predecessor: new string('0', 64))).Reason);
        Assert.Equal("1", await Text("SELECT count(*) FROM paper_reference_snapshots"));

        Assert.Equal(SecurityMasterImportOutcome.Imported, (await Import(v2, T2.AddHours(1), predecessor: v1.ContentDigest)).Outcome);
        // 46: the same authorised import again is an idempotent no-op only with proof of completion.
        Assert.Equal(SecurityMasterImportOutcome.AlreadyImported, (await Import(v2, T2.AddHours(3), predecessor: v1.ContentDigest)).Outcome);
        // 53: equal as-of, different content (S2 classified too) -> refused.
        Assert.Equal("SnapshotAsOfEqualsLatestImport", (await Import(Classified(T2, InstrumentClass.CommonEquity, InstrumentClass.CommonEquity), T2.AddHours(4))).Reason);
        // 15: older -> refused.
        Assert.Equal("SnapshotOlderThanLatestImport", (await Import(Classified(T1.AddDays(1), InstrumentClass.CommonEquity, InstrumentClass.Unknown), T2.AddHours(4))).Reason);
        // 56: a tampered declaration digest no longer matches the content digest.
        Assert.Equal("ContentDigestMismatch", SecurityMasterImporter.Validate(v2 with { ClassificationDeclarationDigest = new string('a', 64) })!.Reason);
        // 66: historical @1 cannot carry a class.
        var forged = v1 with { Securities = [v1.Securities[0] with { InstrumentClass = InstrumentClass.CommonEquity }, v1.Securities[1]] };
        forged = forged with { ContentDigest = SecurityMasterSnapshot.Digest(forged.SchemaVersion, forged.AsOfUtc, forged.Source, forged.Companies, forged.Securities) };
        Assert.Equal("Schema1CarriesClassification", SecurityMasterImporter.Validate(forged)!.Reason);
        // @2 class not bound to its declaration, and a class outside the contract.
        var unbound = v2 with { Securities = [v2.Securities[0] with { InstrumentClassSource = "manual" }, v2.Securities[1]] };
        unbound = unbound with { ContentDigest = SecurityMasterSnapshot.Digest(unbound.SchemaVersion, unbound.AsOfUtc, unbound.Source, unbound.Companies, unbound.Securities, unbound.ClassificationDeclarationDigest) };
        Assert.Equal("ClassificationSourceUnbound", SecurityMasterImporter.Validate(unbound)!.Reason);
        var reit = v2 with { Securities = [v2.Securities[0] with { InstrumentClass = InstrumentClass.Reit }, v2.Securities[1]] };
        reit = reit with { ContentDigest = SecurityMasterSnapshot.Digest(reit.SchemaVersion, reit.AsOfUtc, reit.Source, reit.Companies, reit.Securities, reit.ClassificationDeclarationDigest) };
        Assert.Equal("ClassificationOutsideContract", SecurityMasterImporter.Validate(reit)!.Reason);
        // 57: the snapshot verified against a different declaration is refused.
        Assert.Equal("ClassificationDeclarationDigestMismatch", ClassificationOverlay.Verify(v2, [Decision(S1, InstrumentClass.Unknown), Decision(S2, InstrumentClass.Unknown)], T2.AddMinutes(-1)));
        Assert.Null(ClassificationOverlay.Verify(v2, [Decision(S1, InstrumentClass.CommonEquity), Decision(S2, InstrumentClass.Unknown)], T2.AddMinutes(-1)));
        // @1 snapshots still round-trip byte-identically (no new property).
        Assert.DoesNotContain("ClassificationDeclarationDigest", v1.ToJson(), StringComparison.Ordinal);
        Assert.Equal(v2, SecurityMasterSnapshot.Parse(v2.ToJson()) with { Companies = v2.Companies, Securities = v2.Securities });
    }

    [SkippableFact]
    public async Task Concurrent_and_interrupted_imports_write_exactly_once()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);
        var v1 = At(T1);
        await Import(v1, T1.AddHours(1));
        var v2 = Classified(T2, InstrumentClass.CommonEquity, InstrumentClass.Unknown);

        // 48: an import interrupted before commit (blocked on the lock, then cancelled) leaves nothing behind.
        await using (var holder = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await holder.OpenAsync();
            await using var tx = await holder.BeginTransactionAsync();
            await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('paper-reference-import', 0))", holder, tx)) { await lockCommand.ExecuteNonQueryAsync(); }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<Exception>(() => Import(v2, T2.AddHours(1), v1.ContentDigest, cts.Token));
            await tx.RollbackAsync();
        }

        Assert.Equal("1", await Text("SELECT count(*) FROM paper_reference_snapshots"));

        // 47: two concurrent authorised imports of the same snapshot -> exactly one write, the other a proven no-op.
        async Task<string> Attempt()
        {
            try { return (await Import(v2, T2.AddHours(1), v1.ContentDigest)).Outcome.ToString(); }
            catch (PostgresException e) when (e.SqlState is "40001" or "23505") { return "RefusedBySerialization"; }
        }

        var results = await Task.WhenAll(Attempt(), Attempt());
        Assert.Equal(1, results.Count(x => x == nameof(SecurityMasterImportOutcome.Imported)));
        Assert.Contains(results.Single(x => x != nameof(SecurityMasterImportOutcome.Imported)), new[] { nameof(SecurityMasterImportOutcome.AlreadyImported), "RefusedBySerialization" });
        Assert.Equal("2", await Text("SELECT count(*) FROM paper_reference_snapshots"));
        Assert.Equal("3", await Text("SELECT count(*) FROM paper_security_reference_versions"));
    }

    [SkippableFact]
    public async Task A_classified_CommonEquity_security_stays_non_executable()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);
        await Import(At(T1), T1.AddHours(1));
        await Import(Classified(T2, InstrumentClass.CommonEquity, InstrumentClass.Unknown), T2.AddHours(1));

        await using var db = Db();
        var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(),
            new ConfigurationBuilder().Build());
        var b = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(S1), KillSwitchState.Disengaged, T2.AddDays(1)));

        Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision);
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, "ListingStatusUnknown"), b.Gates.Where(g => g.Gate == RealSecurityGate.InstrumentEligibility).Select(g => (g.Status, g.Reason)).Single());
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, IssuerStatusPolicy.NotEvidenced), b.Gates.Where(g => g.Gate == RealSecurityGate.IssuerStatus).Select(g => (g.Status, g.Reason)).Single());
        Assert.Equal((RealSecurityGateStatus.Fail, "RealSecurityPaperDisabled"), b.Gates.Where(g => g.Gate == RealSecurityGate.RealSecurityPaperSwitch).Select(g => (g.Status, g.Reason)).Single());
    }
}

/// <summary>F5 cases 40, 43, 44, 70-72: owner-signed, operation-bound authorisation (no database).</summary>
public sealed class PaperMutationAuthorizationTests
{
    private const string Keygen = @"C:\Windows\System32\OpenSSH\ssh-keygen.exe";
    private static readonly PaperMutationTarget Live = new("ControlledPaperEnvironment", "7703897153962947100", "ai_investment_paper", 20, "20261124045601_PaperReferenceData1",
        PaperMutationAuthorization.HistoricalReadinessSnapshotDigest, 55);

    private static PaperMutationAuthorization Record(SecurityMasterSnapshot s) => new(PaperMutationAuthorization.SchemaId, Guid.Parse("5a5a5a5a-0000-4000-8000-000000000001"), "owner@test",
        "TEST", PaperMutationAuthorization.ReferenceImport, Live.Environment, Live.ClusterSystemIdentifier, Live.Database, 20, Live.LastMigration,
        Live.LatestSnapshotDigest, 55, s.ContentDigest, s.ClassificationDeclarationDigest ?? "-", "append 1 snapshot row and <= 55 versions", null);

    private static SecurityMasterSnapshot Offered() => SecurityMasterSnapshot.Create(DateTime.UtcNow, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        new SnapshotSource("7678349747360292516", "ai_investment", 15, "x"), [], []);

    private static int Run(string args, string? stdin = null, string? workDir = null)
    {
        var psi = new ProcessStartInfo(Keygen, args) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = workDir ?? Path.GetTempPath() };
        using var p = Process.Start(psi)!;
        if (stdin is not null) { p.StandardInput.Write(stdin); }
        p.StandardInput.Close(); p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit();
        return p.ExitCode;
    }

    [Fact] // 70: the tracked allowed-signers file enrols nobody, so no record (agent-written or otherwise) authorises anything
    public void Unenrolled_owner_refuses_every_record()
    {
        var root = FindRepo();
        var signers = Path.Combine(root, "declarations", "deployment", "authorizations", "allowed_signers");
        Assert.True(File.Exists(signers));
        var offered = Offered();
        Assert.Equal("OwnerSignerNotEnrolled", PaperMutationAuthorizationVerifier.Verify(Record(offered), "none.sig", new SshOwnerSignatureVerifier(signers), Live, offered, DateTime.UtcNow));
    }

    [SkippableFact] // 40, 43, 44, 71, 72 with a throwaway key generated here (never the owner's)
    public void Signed_record_binds_one_operation_and_any_change_refuses()
    {
        Skip.IfNot(File.Exists(Keygen), "OpenSSH ssh-keygen not present");
        var dir = Directory.CreateTempSubdirectory("aiinv-auth-").FullName;
        try
        {
            Assert.Equal(0, Run($"-q -t ed25519 -N \"\" -C owner@test -f \"{Path.Combine(dir, "k")}\""));
            File.WriteAllText(Path.Combine(dir, "allowed_signers"), "owner@test namespaces=\"" + PaperMutationAuthorization.SignatureNamespace + "\" " + File.ReadAllText(Path.Combine(dir, "k.pub")).Trim() + "\n");
            var offered = Offered();
            var record = Record(offered);
            var data = Path.Combine(dir, "record.txt");
            File.WriteAllText(data, record.CanonicalText());
            Assert.Equal(0, Run($"-Y sign -f \"{Path.Combine(dir, "k")}\" -n {PaperMutationAuthorization.SignatureNamespace} \"{data}\""));
            var verifier = new SshOwnerSignatureVerifier(Path.Combine(dir, "allowed_signers"), Keygen);
            var sig = data + ".sig";

            Assert.Null(PaperMutationAuthorizationVerifier.Verify(record, sig, verifier, Live, offered, DateTime.UtcNow));
            // 71: any modification of the signed record breaks the owner signature.
            Assert.Equal("OwnerSignatureInvalid", PaperMutationAuthorizationVerifier.Verify(record with { TargetDatabase = "ai_investment_paper_x" }, sig, verifier, Live with { Database = "ai_investment_paper_x" }, offered, DateTime.UtcNow));
            Assert.Equal("OwnerSignatureInvalid", PaperMutationAuthorizationVerifier.Verify(record with { OwnerIdentity = "agent" }, sig, verifier, Live, offered, DateTime.UtcNow));
            // 72 / 44: the same signed record against another database or cluster refuses.
            Assert.Equal("AuthorizationDatabaseMismatch", PaperMutationAuthorizationVerifier.Verify(record, sig, verifier, Live with { Database = "ai_investment_penv1_0123456789ab_disposable" }, offered, DateTime.UtcNow));
            Assert.Equal("AuthorizationClusterMismatch", PaperMutationAuthorizationVerifier.Verify(record, sig, verifier, Live with { ClusterSystemIdentifier = "1" }, offered, DateTime.UtcNow));
            // 43: bound to snapshot X, snapshot Y offered.
            var other = SecurityMasterSnapshot.Create(DateTime.UtcNow, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), offered.Source, [], []);
            Assert.Equal("AuthorizationSnapshotMismatch", PaperMutationAuthorizationVerifier.Verify(record, sig, verifier, Live, other, DateTime.UtcNow));
            // 45: the state moved on since the authorisation (different predecessor) -> refused.
            Assert.Equal("AuthorizationPredecessorMismatch", PaperMutationAuthorizationVerifier.Verify(record, sig, verifier, Live with { LatestSnapshotDigest = new string('b', 64) }, offered, DateTime.UtcNow));
            // A signature over the record made with a different namespace (e.g. a git-commit signature) is not accepted.
            var gitData = Path.Combine(dir, "record-git.txt");
            File.WriteAllText(gitData, record.CanonicalText());
            Assert.Equal(0, Run($"-Y sign -f \"{Path.Combine(dir, "k")}\" -n git \"{gitData}\""));
            Assert.Equal("OwnerSignatureInvalid", PaperMutationAuthorizationVerifier.Verify(record, gitData + ".sig", verifier, Live, offered, DateTime.UtcNow));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact] // 41/42: the consumed readiness token is pinned to the historical snapshot
    public void Historical_token_digest_is_pinned() =>
        Assert.Equal("a4363de16c6c0177ff63fdacc3f50f80d6ab4bf89826ab253719576d5d690c02", PaperMutationAuthorization.HistoricalReadinessSnapshotDigest);

    private static string FindRepo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AI-Investment-Analyst.sln"))) { d = d.Parent; }
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
