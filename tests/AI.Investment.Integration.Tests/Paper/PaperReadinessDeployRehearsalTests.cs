using System.Globalization;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using AI.Investment.Infrastructure.ReferenceData;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: the data-foundation rehearsal, run only by scripts/rollout-paper-environment.ps1
/// (-Step ReferenceSnapshot, -Step RehearseReadinessDeploy). Phase "export" reads the Production Security Master in a
/// READ-ONLY session and writes the canonical snapshot. Phases "pre" / "post" run on two DISPOSABLE restores of the real
/// paper data: the script applies the reviewed 18 -> 19 -> 20 scripts and the policy-5 grants between them; "post" proves
/// the existing paper state unchanged, imports the real snapshot, proves every imported identity sound, runs the 55-security
/// wall (0 executable), provisions a TEST-ONLY candidate account, and proves the rollback rules. Never ai_investment_paper.
/// PAPER-REAL-READINESS-DEPLOY-1 adds two phases that may name ai_investment_paper: "import" (operator, with the token) and
/// "verify" (READ-ONLY sessions only, -Step ReadinessVerify).
/// </summary>
public sealed class PaperReadinessDeployRehearsalTests(ITestOutputHelper output)
{
    private static readonly string? Phase = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_PHASE");
    private static readonly string? Production = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_PRODUCTION_DB");
    private static readonly string? Runtime = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_RUNTIME_DB");
    private static readonly string? Operator = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_OPERATOR_DB");
    private static readonly string? Clean = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_CLEAN_DB");
    private static readonly string? SnapshotPath = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_SNAPSHOT");
    private static readonly string? Record = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_RECORD");
    private static readonly string? Down19 = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_DOWN19_SQL");
    private static readonly string? Down20 = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_DOWN20_SQL");
    private static readonly string? ExpectedMigrations = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_EXPECTED_MIGRATIONS");
    private static readonly string? RecordMode = Environment.GetEnvironmentVariable("AIINV_PAPER_RD_RECORD_MODE");

    public const string ImportToken = "AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19";

    /// <summary>
    /// PAPER-REAL-READINESS-DEPLOY-1: the read-only verification (-Step ReadinessVerify) may read ai_investment_paper or a disposable
    /// copy, but only through sessions the server itself keeps read-only.
    /// </summary>
    internal static string? VerifyRefusal(string? runtime, string? @operator)
    {
        if (string.IsNullOrWhiteSpace(runtime) || string.IsNullOrWhiteSpace(@operator))
        {
            return "connections missing";
        }

        var r = new NpgsqlConnectionStringBuilder(runtime);
        var o = new NpgsqlConnectionStringBuilder(@operator);

        if (r.Port != 5433 || o.Port != 5433 || r.Host is not ("127.0.0.1" or "localhost") || o.Host is not ("127.0.0.1" or "localhost"))
        {
            return "not the loopback paper cluster on 5433";
        }

        if (r.Username != "paper_runtime" || o.Username != "paper_migrator" || r.Database != o.Database)
        {
            return "roles or databases do not match paper_runtime / paper_migrator on one database";
        }

        if (r.Database != "ai_investment_paper" && !PaperDeploymentPreflight.IsDisposableName(r.Database ?? string.Empty))
        {
            return "neither ai_investment_paper nor a disposable paper-cluster copy: " + r.Database;
        }

        return !(r.Options ?? string.Empty).Contains("default_transaction_read_only=on", StringComparison.Ordinal)
            || !(o.Options ?? string.Empty).Contains("default_transaction_read_only=on", StringComparison.Ordinal)
            ? "the verification reads only through READ-ONLY sessions"
            : null;
    }

    internal static string? ProductionRefusal(string? production)
    {
        if (string.IsNullOrWhiteSpace(production))
        {
            return "no Production connection";
        }

        var b = new NpgsqlConnectionStringBuilder(production);

        return b.Port != 5432 || b.Database != "ai_investment" || !(b.Options ?? string.Empty).Contains("default_transaction_read_only=on", StringComparison.Ordinal)
            ? "only a READ-ONLY session on the Production database ai_investment (5432) is read"
            : null;
    }

    internal static string? PaperRefusal(params (string? Cs, string Role)[] connections)
    {
        foreach (var (cs, role) in connections)
        {
            if (string.IsNullOrWhiteSpace(cs))
            {
                return "connections missing";
            }

            var b = new NpgsqlConnectionStringBuilder(cs);

            if (b.Port != 5433 || b.Host is not ("127.0.0.1" or "localhost") || b.Username != role || !PaperDeploymentPreflight.IsDisposableName(b.Database ?? string.Empty))
            {
                return "only a disposable paper-cluster copy is rehearsed: " + b.Database;
            }
        }

        return null;
    }

    [Fact]
    public void The_rehearsal_reads_production_only_read_only_and_writes_only_disposable_copies()
    {
        Assert.Null(ProductionRefusal("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u;Options=-c default_transaction_read_only=on"));
        Assert.NotNull(ProductionRefusal("Host=127.0.0.1;Port=5432;Database=ai_investment;Username=u"));
        Assert.NotNull(ProductionRefusal("Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=u;Options=-c default_transaction_read_only=on"));
        Assert.Null(PaperRefusal(("Host=127.0.0.1;Port=5433;Database=ai_investment_penv1_0123456789ab_disposable;Username=paper_migrator", "paper_migrator")));
        Assert.NotNull(PaperRefusal(("Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_migrator", "paper_migrator")));
        Assert.NotNull(PaperRefusal(("Host=127.0.0.1;Port=5432;Database=ai_investment_penv1_0123456789ab_disposable;Username=paper_migrator", "paper_migrator")));

        const string Ro = ";Options=-c default_transaction_read_only=on";
        const string R = "Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_runtime";
        const string O = "Host=127.0.0.1;Port=5433;Database=ai_investment_paper;Username=paper_migrator";
        Assert.Null(VerifyRefusal(R + Ro, O + Ro));
        Assert.NotNull(VerifyRefusal(R, O + Ro));
        Assert.NotNull(VerifyRefusal(R + Ro, O));
        Assert.NotNull(VerifyRefusal(R.Replace("5433", "5432", StringComparison.Ordinal) + Ro, O + Ro));
        Assert.NotNull(VerifyRefusal(R.Replace("ai_investment_paper", "ai_investment", StringComparison.Ordinal) + Ro, O.Replace("ai_investment_paper", "ai_investment", StringComparison.Ordinal) + Ro));
        Assert.NotNull(VerifyRefusal(R.Replace("paper_runtime", "postgres", StringComparison.Ordinal) + Ro, O + Ro));
    }

    private static async Task<string> TextAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static async Task ExecuteAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The existing paper state: @2 headers, snapshots, anchors and every economic row (18's columns only).</summary>
    private static async Task<Dictionary<string, string>> StateAsync(string cs) => new(StringComparer.Ordinal)
    {
        ["headers"] = await TextAsync(cs, "SELECT string_agg(concat_ws('|', account_id, sequence, digest_version, history_head, ledger_head, state_digest_v2, last_snapshot_sequence), E'\\n' ORDER BY account_id) FROM paper_accounts"),
        ["snapshots"] = await TextAsync(cs, "SELECT string_agg(concat_ws('|', account_id, snapshot_sequence, md5(payload)), E'\\n' ORDER BY account_id, snapshot_sequence) FROM paper_account_snapshots"),
        ["anchors"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.account_id)) FROM paper_account_digest_transitions t"),
        ["fills"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.fill_id)) FROM paper_fills t"),
        ["ledger"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.id)) FROM ledger_entries t"),
        ["positions"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.id)) FROM position_events t"),
        ["audit"] = await TextAsync(cs, "SELECT md5(string_agg(t::text, E'\\n' ORDER BY t.account_id, t.sequence)) FROM paper_audit_entries t"),
        ["orders"] = await TextAsync(cs, "SELECT md5(string_agg(concat_ws('|', order_intent_id, security_id, side, quantity, state, filled_quantity, reservation_price, idempotency_key), E'\\n' ORDER BY order_intent_id)) FROM paper_orders"),
        ["assessments"] = await TextAsync(cs, "SELECT md5(string_agg(concat_ws('|', assessment_id, security_id, decision, assessment_digest), E'\\n' ORDER BY assessment_id)) FROM risk_assessments"),
    };

    [SkippableFact]
    public async Task Readiness_deploy_rehearsal()
    {
        Skip.If(string.IsNullOrWhiteSpace(Phase), "AIINV_PAPER_RD_PHASE is not set (scripts/rollout-paper-environment.ps1 -Step ReferenceSnapshot | RehearseReadinessDeploy)");

        if (Phase == "export")
        {
            Assert.True(ProductionRefusal(Production) is null, "REFUSED: " + ProductionRefusal(Production));
            await using var production = new NpgsqlConnection(Production);
            await production.OpenAsync();
            var census = await TextAsync(Production!, "SELECT (SELECT count(*) FROM \"__EFMigrationsHistory\")||'|'||(SELECT count(*) FROM securities)");
            var exported = await SecurityMasterExporter.ExportAsync(production, DateTime.UtcNow, DateTime.UtcNow);
            await File.WriteAllTextAsync(SnapshotPath!, exported.ToJson());
            Assert.Equal(census, await TextAsync(Production!, "SELECT (SELECT count(*) FROM \"__EFMigrationsHistory\")||'|'||(SELECT count(*) FROM securities)"));
            Assert.Equal(55, exported.Securities.Count);
            Assert.All(exported.Securities, s => Assert.Equal(InstrumentClass.Unknown, s.InstrumentClass));
            output.WriteLine($"exported {exported.Securities.Count} securities, {exported.Companies.Count} companies, {exported.IdentifierCount} identifiers; digest {exported.ContentDigest}");

            return;
        }

        // The operator import (-Step ReadinessImportReference): a disposable copy, or ai_investment_paper only with the token.
        if (Phase == "import")
        {
            var target = new NpgsqlConnectionStringBuilder(Operator ?? string.Empty);
            var isReal = target.Database == "ai_investment_paper";
            Assert.True(target.Port == 5433 && target.Username == "paper_migrator" && target.Host is "127.0.0.1" or "localhost", "REFUSED: not the paper cluster's migrator");
            Assert.True(isReal ? Environment.GetEnvironmentVariable("AIINV_PAPER_RD_TOKEN") == ImportToken : PaperDeploymentPreflight.IsDisposableName(target.Database ?? string.Empty),
                "REFUSED: ai_investment_paper requires " + ImportToken + "; anything else must be a disposable copy");
            Assert.Equal("20", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
            var offered = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(SnapshotPath!));
            // SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION (case 41/42): the consumed readiness token covers only the historical
            // snapshot. Any other snapshot on real Paper needs an owner-signed paper-mutation-authorization@2 - none is issued.
            Assert.True(!isReal || offered.ContentDigest == PaperMutationAuthorization.HistoricalReadinessSnapshotDigest,
                "REFUSED: " + ImportToken + " is consumed; it covers only snapshot " + PaperMutationAuthorization.HistoricalReadinessSnapshotDigest);
            await using var c = new NpgsqlConnection(Operator);
            await c.OpenAsync();
            var result = await SecurityMasterImporter.ImportAsync(c, offered, DateTime.UtcNow);
            output.WriteLine($"import {offered.ContentDigest}: {result.Outcome} {result.Reason} securities={result.SecuritiesAdded} registered={result.InstrumentsRegistered}");
            Assert.NotEqual(SecurityMasterImportOutcome.Refused, result.Outcome);

            return;
        }

        // PAPER-REAL-READINESS-DEPLOY-1: read-only verification of the target (-Step ReadinessVerify), before and after the deploy.
        if (Phase == "verify")
        {
            await VerifyTargetAsync();

            return;
        }

        var refusal = PaperRefusal((Runtime, "paper_runtime"), (Operator, "paper_migrator"), (Clean, "paper_migrator"));
        Assert.True(refusal is null, "REFUSED: " + refusal);

        if (Phase == "pre")
        {
            Assert.Equal("18", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
            await File.WriteAllTextAsync(Record!, JsonSerializer.Serialize(await StateAsync(Operator!)));

            return;
        }

        Assert.Equal("post", Phase);

        // 1. Migrations 19 and 20 applied; nothing that existed changed; the synthetic registry is intact.
        Assert.Equal("20", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
        var before = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(Record!))!;
        var after = await StateAsync(Operator!);
        Assert.All(before, kv => Assert.True(kv.Value == after[kv.Key], kv.Key + " changed"));
        Assert.Equal("3", await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'Synthetic'"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'SecurityMaster'"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM securities"));

        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, new ScopedWriteAuthorization()))
        {
            Assert.Equal(RiskProjectionConsistencyState(), (await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true)).State);

            foreach (var id in (await TextAsync(Runtime!, "SELECT string_agg(account_id, ',' ORDER BY account_id) FROM paper_accounts")).Split(','))
            {
                Assert.True((await new PaperHistoryVerifier(db).VerifyAsync(id)).Green, id);
            }
        }

        // 2. Import the real Production snapshot (operator), and again (idempotent).
        var snapshot = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(SnapshotPath!));
        Assert.Null(SecurityMasterImporter.Validate(snapshot));
        SecurityMasterImportResult imported;

        await using (var c = new NpgsqlConnection(Operator))
        {
            await c.OpenAsync();
            imported = await SecurityMasterImporter.ImportAsync(c, snapshot, DateTime.UtcNow);
            Assert.Equal(SecurityMasterImportOutcome.AlreadyImported, (await SecurityMasterImporter.ImportAsync(c, snapshot, DateTime.UtcNow)).Outcome);
        }

        output.WriteLine($"import: {imported.Outcome} securities={imported.SecuritiesAdded} identifiers={imported.IdentifiersAdded} versions={imported.VersionsAppended} registered={imported.InstrumentsRegistered}");
        Assert.Equal((SecurityMasterImportOutcome.Imported, 55, 55), (imported.Outcome, imported.SecuritiesAdded, imported.InstrumentsRegistered));

        // 3. Every imported identity is sound: a SecurityMaster registration referencing its local security, no reserved id,
        //    no orphan, no synthetic collision, every key validated, and the existing paper state still unchanged.
        Assert.Equal("55", await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments i JOIN securities s ON s.id = i.master_security_id WHERE i.instrument_kind = 'SecurityMaster' AND i.security_id = i.master_security_id"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM securities WHERE id::text LIKE 'c0a7ed00-0000-0000-0000-%'"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM securities s WHERE NOT EXISTS (SELECT 1 FROM companies c WHERE c.id = s.company_id)"));
        Assert.Equal("55", await TextAsync(Operator!, "SELECT count(DISTINCT security_id) FROM paper_security_reference_versions WHERE present AND instrument_class = 'Unknown'"));
        Assert.Equal(snapshot.IdentifierCount.ToString(CultureInfo.InvariantCulture), await TextAsync(Operator!, "SELECT count(*) FROM security_identifiers"));
        Assert.Equal("4", await TextAsync(Operator!, "SELECT count(*) FROM pg_constraint WHERE conname IN ('fk_paper_orders_paper_instruments', 'fk_paper_fills_paper_instruments', 'fk_risk_assessments_paper_instruments', 'fk_paper_instruments_securities') AND convalidated"));
        var afterImport = await StateAsync(Operator!);
        Assert.All(before, kv => Assert.True(kv.Value == afterImport[kv.Key], kv.Key + " changed by the import"));

        // 4. The 55-security wall after import, read as paper_runtime: 0 executable; Shari'ah pending; switch false; class unknown.
        var executable = 0;

        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, new ScopedWriteAuthorization()))
        {
            var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(),
                new ConfigurationBuilder().Build());

            foreach (var security in snapshot.Securities)
            {
                var b = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(security.SecurityId), KillSwitchState.Disengaged, DateTime.UtcNow));
                executable += b.Decision == RealSecurityEligibilityDecision.Eligible ? 1 : 0;
                Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision);
                Assert.Equal("QualifiedExternalShariahApprovalPending", b.Gates.Single(g => g.Gate == RealSecurityGate.Shariah).Reason);
                Assert.Equal("RealSecurityPaperDisabled", b.Gates.Single(g => g.Gate == RealSecurityGate.RealSecurityPaperSwitch).Reason);
                Assert.Equal((RealSecurityGateStatus.NotEvaluable, "InstrumentClassNotRecorded"), b.Gates.Single(g => g.Gate == RealSecurityGate.InstrumentEligibility) is var g ? (g.Status, g.Reason) : default);
                Assert.Equal(RealSecurityGateStatus.Pass, b.Gates.Single(g => g.Gate == RealSecurityGate.SecurityMasterIntegrity).Status);
            }
        }

        output.WriteLine($"wall after import: {snapshot.Securities.Count} checked, {executable} executable");
        Assert.Equal(0, executable);
        Assert.False(PaperEnvironmentGuard.Bind(new ConfigurationBuilder().Build()).RealSecurityPaperEnabled);

        // 5. A TEST-ONLY candidate dedicated account with explicitly test-labelled capital and a TEST-ONLY strategy, on the copy.
        //    The real dedicated id needs owner capital and is not used; nothing about it makes a security executable.
        Assert.Equal(RealSecurityAccountProvisioning.CapitalOwnerDecisionRequired,
            new RealSecurityPaperAccountPolicy("USD", null, []).Provisioning(RealSecurityPaperAccountPolicy.DedicatedAccountId));
        const string TestAccount = "rehearsal-test-only-real-security-paper";
        const decimal TestOnlyCapital = 1_000m;
        var testStrategy = StrategyDefinition.Create(StrategyId.Create(Guid.Parse("5a7e6100-7e57-4000-8000-0000000000f1")), "test-only-real-security", 1, "strategy.test-only",
            true, true, false, "TEST-ONLY-NOT-OWNER-APPROVED", Currency.Create("USD"), new StrategyLimits(100m, 100m, 1, 100m, 100m, 0.01m));
        var bootstrap = await BootstrapAsync(TestAccount, TestOnlyCapital, PaperStrategyRegistry.Create([testStrategy]));
        output.WriteLine($"test-only account bootstrap: {bootstrap.Outcome} {bootstrap.Refusal} {bootstrap.Detail}");
        Assert.Equal(ControlledPaperOutcome.Persisted, bootstrap.Outcome);

        // The candidate account and the test strategy change no eligibility.
        var real = snapshot.Securities[0].SecurityId;
        var refused = await SubmitRealAsync(TestAccount, TestOnlyCapital, PaperStrategyRegistry.Create([testStrategy]), new SecurityId(real), testStrategy.StrategyId);
        output.WriteLine($"real-security order on the test account: {refused.Outcome} {refused.Refusal}");
        Assert.NotEqual(ControlledPaperOutcome.Persisted, refused.Outcome);
        Assert.Equal("0", await TextAsync(Operator!, $"SELECT count(*) FROM paper_orders WHERE account_id = '{TestAccount}'"));

        // 6. Rollback: 20 refuses after the import (evidence), forward fix only. On the clean copy (no import) 20 -> 19 -> 18 is clean.
        var down20 = await File.ReadAllTextAsync(Down20!);
        var refusedDown = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Operator!, down20));
        Assert.Contains("PaperReferenceData1RollbackRefused", refusedDown.MessageText, StringComparison.Ordinal);
        Assert.Equal("20", await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));

        await ExecuteAsync(Clean!, down20);
        await ExecuteAsync(Clean!, await File.ReadAllTextAsync(Down19!));
        Assert.Equal("18", await TextAsync(Clean!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
        var restored = await StateAsync(Clean!);
        Assert.All(before, kv => Assert.True(kv.Value == restored[kv.Key], kv.Key + " differs after the clean downgrade"));
    }

    /// <summary>
    /// PAPER-REAL-READINESS-DEPLOY-1 (-Step ReadinessVerify): reads the target only through server-enforced READ-ONLY sessions.
    /// At 18 it records the existing paper state only; at 20 it proves that state unchanged, the history and risk projection GREEN,
    /// the registry and every imported identity sound, and the wall (0 executable) over every SecurityMaster registration.
    /// </summary>
    private async Task VerifyTargetAsync()
    {
        var refusal = VerifyRefusal(Runtime, Operator);
        Assert.True(refusal is null, "REFUSED: " + refusal);
        Assert.Equal("on", await TextAsync(Operator!, "SHOW transaction_read_only"));
        Assert.Equal("on", await TextAsync(Runtime!, "SHOW transaction_read_only"));
        Assert.True(ExpectedMigrations is "18" or "20", "AIINV_PAPER_RD_EXPECTED_MIGRATIONS must be 18 or 20");
        Assert.Equal(ExpectedMigrations, await TextAsync(Operator!, "SELECT count(*) FROM \"__EFMigrationsHistory\""));

        // 1. The existing paper state (18's columns only): recorded before the deploy, identical after it.
        var state = await StateAsync(Operator!);

        if (RecordMode == "write")
        {
            Assert.False(File.Exists(Record), "a state record is never overwritten");
            await File.WriteAllTextAsync(Record!, JsonSerializer.Serialize(state));
        }
        else
        {
            Assert.Equal("compare", RecordMode);
            var before = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(Record!))!;
            Assert.Equal(before.Keys.Order(StringComparer.Ordinal), state.Keys.Order(StringComparer.Ordinal));
            Assert.All(before, kv => Assert.True(kv.Value == state[kv.Key], kv.Key + " changed"));
        }

        output.WriteLine($"state {RecordMode}: {string.Join(", ", state.Keys.Order(StringComparer.Ordinal))} {(RecordMode == "write" ? "recorded" : "unchanged")}");

        // This build reads schema 19 and later (the shipping build requires 19), so at 18 its EF readers cannot evaluate risk or
        // history; at 18 the risk projection is proved by -Step HardeningPreflight's build-independent SQL census instead.
        if (ExpectedMigrations == "18")
        {
            return;
        }

        // 2. Risk projection healthy and every account's history GREEN, read as paper_runtime.
        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, new ScopedWriteAuthorization()))
        {
            Assert.Equal(RiskProjectionConsistencyState(), (await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true)).State);
            var accounts = (await TextAsync(Runtime!, "SELECT string_agg(account_id, ',' ORDER BY account_id) FROM paper_accounts")).Split(',');
            Assert.NotEmpty(accounts);

            foreach (var id in accounts)
            {
                var deep = await new PaperHistoryVerifier(db).VerifyAsync(id);
                Assert.True(deep.Green, id + ": " + string.Join("; ", deep.Findings));
            }

            output.WriteLine($"risk projection Healthy; history GREEN for {accounts.Length} accounts: {string.Join(", ", accounts)}");
        }

        // 3. The registry and every imported identity, against the snapshot that was imported.
        Assert.False(string.IsNullOrWhiteSpace(SnapshotPath), "the verification at 20 names the imported snapshot");
        var snapshot = SecurityMasterSnapshot.Parse(await File.ReadAllTextAsync(SnapshotPath!));
        var count = snapshot.Securities.Count.ToString(CultureInfo.InvariantCulture);
        Assert.Equal("3", await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'Synthetic'"));
        Assert.Equal(count, await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'SecurityMaster'"));
        Assert.Equal(count, await TextAsync(Operator!, "SELECT count(*) FROM securities"));
        Assert.Equal(count, await TextAsync(Operator!, "SELECT count(*) FROM paper_instruments i JOIN securities s ON s.id = i.master_security_id WHERE i.instrument_kind = 'SecurityMaster' AND i.security_id = i.master_security_id"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM securities WHERE id::text LIKE 'c0a7ed00-0000-0000-0000-%'"));
        Assert.Equal("0", await TextAsync(Operator!, "SELECT count(*) FROM securities s WHERE NOT EXISTS (SELECT 1 FROM companies c WHERE c.id = s.company_id)"));
        Assert.Equal(count, await TextAsync(Operator!, "SELECT count(DISTINCT security_id) FROM paper_security_reference_versions WHERE present AND instrument_class = 'Unknown'"));
        Assert.Equal(snapshot.IdentifierCount.ToString(CultureInfo.InvariantCulture), await TextAsync(Operator!, "SELECT count(*) FROM security_identifiers"));
        Assert.Equal("4", await TextAsync(Operator!, "SELECT count(*) FROM pg_constraint WHERE conname IN ('fk_paper_orders_paper_instruments', 'fk_paper_fills_paper_instruments', 'fk_risk_assessments_paper_instruments', 'fk_paper_instruments_securities') AND convalidated"));
        var registered = (await TextAsync(Operator!, "SELECT string_agg(security_id::text, ',' ORDER BY security_id::text COLLATE \"C\") FROM paper_instruments WHERE instrument_kind = 'SecurityMaster'")).Split(',');
        Assert.Equal(snapshot.Securities.Select(s => s.SecurityId.ToString()).Order(StringComparer.Ordinal), registered);
        output.WriteLine($"registry: 3 Synthetic + {count} SecurityMaster; identities sound; snapshot {snapshot.ContentDigest}");

        // PAPER-REAL-READINESS-DEPLOY-CLOSE: the reference evidence and the @2 transition state, counted read only.
        Assert.Equal("1", await TextAsync(Operator!, $"SELECT count(*) FROM paper_reference_snapshots WHERE snapshot_digest = '{snapshot.ContentDigest}'"));
        output.WriteLine("reference: " + await TextAsync(Operator!,
            "SELECT 'snapshots=' || (SELECT count(*) FROM paper_reference_snapshots) || ' versions=' || (SELECT count(*) FROM paper_security_reference_versions)"
            + " || ' companies=' || (SELECT count(*) FROM companies) || ' identifiers=' || (SELECT count(*) FROM security_identifiers)"
            + " || '; transitions: anchors=' || (SELECT count(*) FROM paper_account_digest_transitions) || ' account-snapshots=' || (SELECT count(*) FROM paper_account_snapshots)"
            + " || ' accounts@2=' || (SELECT count(*) FROM paper_accounts WHERE digest_version = 2) || '/' || (SELECT count(*) FROM paper_accounts)"));

        // 4. The wall over every SecurityMaster registration, read as paper_runtime: 0 executable.
        var executable = 0;

        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, new ScopedWriteAuthorization()))
        {
            var source = new EfPaperReadinessSource(db, Options.Create(new PaperPersistenceOptions()), new ControlledPaperRuntimeOptions(), new FinalShariahExecutionEligibilityGate(),
                new ConfigurationBuilder().Build());

            foreach (var id in registered)
            {
                var b = RealSecurityEligibilityEvaluator.Evaluate(await source.ReadFactsAsync(new SecurityId(Guid.Parse(id)), KillSwitchState.Disengaged, DateTime.UtcNow));
                executable += b.Decision == RealSecurityEligibilityDecision.Eligible ? 1 : 0;
                Assert.Equal(RealSecurityEligibilityDecision.Refused, b.Decision);
                Assert.Equal("QualifiedExternalShariahApprovalPending", b.Gates.Single(g => g.Gate == RealSecurityGate.Shariah).Reason);
                Assert.Equal("RealSecurityPaperDisabled", b.Gates.Single(g => g.Gate == RealSecurityGate.RealSecurityPaperSwitch).Reason);
                Assert.Equal(RealSecurityGateStatus.Pass, b.Gates.Single(g => g.Gate == RealSecurityGate.SecurityMasterIntegrity).Status);
            }
        }

        output.WriteLine($"wall: {registered.Length} checked, {executable} executable");
        Assert.Equal(0, executable);
        Assert.False(PaperEnvironmentGuard.Bind(new ConfigurationBuilder().Build()).RealSecurityPaperEnabled);
    }

    private static string RiskProjectionConsistencyState() => AI.Investment.Application.Observability.RiskProjectionConsistency.Healthy;

    private sealed class PolicyContextFixed : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(PolicyContext.Create(
            "PaperReadinessDeployRehearsal", KillSwitchState.Disengaged, [CapabilityPolicy.Create(Capability.SimulatedExecution, enabled: true, RiskTier.Medium)]));
    }

    private sealed class Disengaged : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(KillSwitchState.Disengaged);
    }

    private sealed class Clock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    /// <summary>The database stores microseconds; the store refuses a finer timestamp (PrecisionExceeded), so the clock is truncated.</summary>
    private static DateTime Now() => new(DateTime.UtcNow.Ticks / 10 * 10, DateTimeKind.Utc);

    private static ControlledPaperRuntime Runtime_(AppDbContext db, ScopedWriteAuthorization authorization, AppDbContext exposure, string accountId, decimal capital, PaperStrategyRegistry strategies)
    {
        var declaration = ControlledPaperDeclaration.Load(ControlledPaperScenarioTests.DeclarationPath());
        var options = new ControlledPaperRuntimeOptions
        {
            Mode = ExecutionMode.Paper, AccountId = accountId, Currency = declaration.Currency, InitialFunding = capital,
            RiskPolicy = declaration.RiskPolicy, FillPolicy = declaration.FillPolicy, Strategies = strategies,
        };

        // The shipping eligibility source: declared controlled instruments only - every real security is blocked.
        return new ControlledPaperRuntime(options, new EfPaperAccountStore(db), authorization, new PolicyEngine(), new PolicyContextFixed(), new Disengaged(),
            new ControlledPaperInstrumentEligibility(declaration), new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), new Clock(Now())),
            new ControlledPaperMarketData(declaration), new EfPaperStrategyExposureSource(exposure));
    }

    private static async Task<ControlledPaperResult> BootstrapAsync(string accountId, decimal capital, PaperStrategyRegistry strategies)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, authorization);
        await using var exposure = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, new ScopedWriteAuthorization());

        return await Runtime_(db, authorization, exposure, accountId, capital, strategies).BootstrapAsync(Now());
    }

    private static async Task<ControlledPaperResult> SubmitRealAsync(string accountId, decimal capital, PaperStrategyRegistry strategies, SecurityId security, StrategyId strategy)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, authorization);
        await using var exposure = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Runtime!).Options, new ScopedWriteAuthorization());

        return await Runtime_(db, authorization, exposure, accountId, capital, strategies)
            .SubmitAsync(new ControlledPaperOrderCommand("rehearsal-real-1", security, "REAL", RiskSide.Buy, 1m, 1, Now(), strategy));
    }
}
