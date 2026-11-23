using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-DEPLOY-REVIEW-1: the controlled deployment rehearsal of migration 16, on disposable clones only.
/// </summary>
/// <remarks>
/// <para>
/// The source is a disposable clone at migration 15 seeded with representative compatible rows, or - when
/// <c>AIINV_REHEARSAL_SOURCE_DB</c> names one - an existing *_tests database at migration 15 (a Production-shaped copy),
/// which is only ever read by pg_dump. Every database this test writes is minted by <see cref="DisposableDatabase"/> and
/// dropped afterwards. ai_investment is refused by name before any process starts.
/// </para>
/// </remarks>
public sealed class PaperDeployRehearsalTests
{
    private const string Fifteen = PaperDeploymentPreflight.ExpectedPriorMigration;

    private const string Manifest = "declarations/paper-persistence-1-deployment-manifest.json";

    private const string Runbook = "declarations/deployment/paper-persistence-1-runbook.json";

    private const string ScriptFile = "declarations/deployment/paper-persistence-1-migration-15-to-16.sql";

    private static readonly DateTime T0 = new(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);

    private static readonly Currency Usd = Currency.Create("USD");

    private static readonly SecurityId S1 = RehearsalComplianceFixture.Security(1);

    private static readonly string[] NewPositionColumns = ["paper_account_id", "security_id", "sequence"];

    private static readonly string[] NewLedgerColumns = ["paper_account_id", "paper_ordinal"];

    private static readonly string? Base = Environment.GetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable);

    private readonly ITestOutputHelper _output;

    public PaperDeployRehearsalTests(ITestOutputHelper output) => _output = output;

    private static Money M(decimal amount) => Money.Create(amount, Usd);

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Normalised(string relative) =>
        Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Root(), relative))).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>The 15 → 16 script, generated from the migrations themselves; no database is touched.</summary>
    internal static string GenerateScript()
    {
        using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=script_generation_only").Options, new ScopedWriteAuthorization());

        return context.GetService<IMigrator>().GenerateScript(Fifteen, PaperPersistenceMigration.Id).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    // ---- §1 / §27 / D / H: manifest, script and review -------------------------------------------------------

    [Fact]
    public void D_the_manifest_digests_match_the_migration_files_and_the_reviewed_script_matches_the_migration()
    {
        using var manifest = JsonDocument.Parse(Normalised(Manifest));
        var migration = manifest.RootElement.GetProperty("Migration");

        Assert.Equal(Sha256(Normalised(migration.GetProperty("File").GetString()!)), migration.GetProperty("FileSha256").GetString());
        Assert.Equal(Sha256(Normalised(migration.GetProperty("DesignerFile").GetString()!)), migration.GetProperty("DesignerFileSha256").GetString());

        var generated = GenerateScript();

        Assert.Equal(Normalised(ScriptFile), generated);

        using var runbook = JsonDocument.Parse(Normalised(Runbook));
        Assert.Equal(Sha256(generated), runbook.RootElement.GetProperty("MigrationScript").GetProperty("Sha256").GetString());
        Assert.Empty(MigrationSqlReview.Findings(generated));

        // D: a digest that differs refuses at preflight.
        Assert.Contains(PaperDeploymentPreflight.MigrationDigestMismatch, PaperDeploymentPreflight.Refusals(Evidence() with { ActualMigrationSha256 = new string('0', 64) }));
    }

    [Theory]
    [InlineData("UPDATE position_events SET security_id = (SELECT id FROM securities LIMIT 1);", "UPDATE")]
    [InlineData("DELETE FROM ledger_entries;", "DELETE")]
    [InlineData("TRUNCATE observations;", "TRUNCATE")]
    [InlineData("DROP TABLE corporate_actions;", "DROP TABLE")]
    [InlineData("ALTER TABLE observations ADD x integer;", "ALTER TABLE outside scope: observations")]
    [InlineData("ALTER TABLE position_events ALTER COLUMN instrument TYPE text;", "ALTER COLUMN")]
    public void H_G_a_destructive_or_identity_fabricating_statement_fails_the_review(string injected, string expected)
    {
        Assert.Contains(MigrationSqlReview.Findings(GenerateScript() + "\n" + injected), f => f.StartsWith(expected, StringComparison.Ordinal));
    }

    // ---- §2 / §17 / A-F: target classes and preflight ---------------------------------------------------------

    private static PaperDeploymentEvidence Evidence() => new(
        DeploymentTargetClass.DisposableClone, "ai_investment_pdr1_0123456789ab_disposable", ProductionApplyAuthorized: false, ControlledEnvironmentRolloutAuthorized: false,
        "a", "a", "b", "b", 15, Fifteen, 0, LedgerConsistent: true, "c0ffee", BackupRestoreVerified: true);

    [Fact]
    public void The_preflight_passes_only_a_complete_disposable_rehearsal()
    {
        Assert.Empty(PaperDeploymentPreflight.Refusals(Evidence()));
    }

    [Theory]
    [InlineData("A-production", PaperDeploymentPreflight.ProductionNotAuthorized)]
    [InlineData("A-name", PaperDeploymentPreflight.TargetNameContradictsClass)]
    [InlineData("A-test-db", PaperDeploymentPreflight.TestDatabaseIsNotADeploymentTarget)]
    [InlineData("A-unknown", PaperDeploymentPreflight.TargetClassUnknown)]
    [InlineData("A-controlled", PaperDeploymentPreflight.ControlledEnvironmentRolloutNotAuthorized)]
    [InlineData("B", PaperDeploymentPreflight.NoBackup)]
    [InlineData("C", PaperDeploymentPreflight.BackupNotRestoreVerified)]
    [InlineData("D", PaperDeploymentPreflight.MigrationDigestMismatch)]
    [InlineData("E", PaperDeploymentPreflight.PreMigrationCountNotFifteen)]
    [InlineData("E-last", PaperDeploymentPreflight.UnexpectedPriorMigration)]
    [InlineData("F", PaperDeploymentPreflight.LegacyPositionIdentityMigrationRequired)]
    [InlineData("ledger", PaperDeploymentPreflight.LedgerInconsistent)]
    public void A_F_each_unmet_precondition_refuses(string injection, string refusal)
    {
        var evidence = injection switch
        {
            "A-production" => Evidence() with { TargetClass = DeploymentTargetClass.Production, DatabaseName = "ai_investment" },
            "A-name" => Evidence() with { DatabaseName = "ai_investment" },
            "A-test-db" => Evidence() with { TargetClass = DeploymentTargetClass.TestDatabase, DatabaseName = "ai_investment_tests" },
            "A-unknown" => Evidence() with { TargetClass = DeploymentTargetClass.Unknown },
            "A-controlled" => Evidence() with { TargetClass = DeploymentTargetClass.ControlledPaperEnvironment, DatabaseName = "ai_investment_paper" },
            "B" => Evidence() with { BackupSha256 = null, BackupRestoreVerified = false },
            "C" => Evidence() with { BackupRestoreVerified = false },
            "D" => Evidence() with { ActualDesignerSha256 = "different" },
            "E" => Evidence() with { AppliedMigrations = 16 },
            "E-last" => Evidence() with { LastAppliedMigration = PaperPersistenceMigration.Id },
            "F" => Evidence() with { PositionEventRows = 1 },
            _ => Evidence() with { LedgerConsistent = false },
        };

        Assert.Contains(refusal, PaperDeploymentPreflight.Refusals(evidence));
    }

    [Fact]
    public void A_no_rehearsal_tool_can_read_or_write_production()
    {
        Assert.Throws<InvalidOperationException>(() => PgTools.EnsureRehearsalSource("ai_investment"));
        Assert.Throws<InvalidOperationException>(() => PgTools.EnsureRehearsalSource("postgres"));
        Assert.Throws<InvalidOperationException>(() => DisposableDatabase.EnsureDisposable("ai_investment"));
        Assert.Throws<InvalidOperationException>(() => DisposableDatabase.EnsureDisposable("ai_investment_int1c_crossenv_tests"));
        PgTools.EnsureRehearsalSource("ai_investment_int1c_crossenv_tests");
        DisposableDatabase.EnsureDisposable("ai_investment_pdr1_0123456789ab_disposable");
    }

    // ---- the rehearsal --------------------------------------------------------------------------------------

    private sealed class Clock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; set; } = now;
    }

    private sealed class Disengaged : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(KillSwitchState.Disengaged);
    }

    private sealed record Parameters : IActionParameters
    {
        public string Describe() => "deployment rehearsal";
    }

    private static readonly PaperFillPolicyV1 Fill = PaperFillPolicyV1.Create(10m, 4, TimeSpan.FromHours(1));

    private static RiskPolicy Risk() => RiskPolicy.Create(
        "rehearsal@1", Usd, LimitSet.Create([Limit.OfMoney(LimitKind.MaxPositionSize, M(50_000m)), Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromHours(1))]),
        [LimitKind.MaxPositionSize, LimitKind.MaxMarketDataAge], 1m);

    /// <summary>§12: the representative scenario, through the real paper service and RK-1, with the test-only compliance fixture.</summary>
    private static async Task<(PaperAccount Account, List<RiskAssessment> Risk)> ScenarioAsync()
    {
        var clock = new Clock(T0);
        var service = new PaperExecutionService(new PaperExecutionOptions { Mode = ExecutionMode.Paper }, new Disengaged(), new RehearsalComplianceFixture(),
            new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), clock), clock);
        var account = new PaperAccount("pdr1-rehearsal", Usd);
        var assessments = new List<RiskAssessment>();

        account.Fund(M(100_000m), T0.AddHours(-1));

        async Task<PaperSubmission> Submit(RiskSide side, decimal quantity, string key, decimal available)
        {
            var proposal = ActionProposal.Create(
                CorrelationId.New(), Capability.SimulatedExecution, ActionType.Create("execution.paper-order"),
                ActionTarget.Create("Security", RiskPortfolioSnapshot.Key(S1)), new Parameters(),
                ActionEconomics.Create(M(0m), M(quantity * 100m), ReversibilityClass.ReversibleWithCost),
                ProposedBy.Service("deploy-rehearsal", "1.0"), Guid.NewGuid().ToString("n"), clock.UtcNow);

            var submission = await service.SubmitAsync(account, new PaperOrderRequest(
                    proposal, PolicyDecision.Execute(proposal, "rehearsal permit", ["rehearsal"], clock.UtcNow), S1, "SYN1", side, quantity, PaperOrderType.Market, null,
                    PaperTimeInForce.Day, key, OpportunityId.New(), new PaperMarketSnapshot(S1, M(100m), clock.UtcNow.AddMinutes(-5), available), null, null),
                Risk(), Fill);

            assessments.Add(submission.Risk!);

            return submission;
        }

        var buy = await Submit(RiskSide.Buy, 100m, "k-buy", 40m);

        Assert.Equal(PaperOrderState.PartiallyFilled, buy.Order!.State);

        clock.UtcNow = T0.AddMinutes(1);
        service.OnSnapshot(account, buy.Order, new PaperMarketSnapshot(S1, M(100m), T0, 100m), Fill);

        Assert.Equal(PaperOrderState.Filled, buy.Order.State);

        clock.UtcNow = T0.AddMinutes(2);
        var sell = await Submit(RiskSide.Sell, 50m, "k-sell", 50m);

        Assert.Equal(PaperOrderState.Filled, sell.Order!.State);

        account.Reconcile(new ExternalStatement([.. account.Orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
            [new ExternalPositionRecord(S1, account.Held(S1))], account.Cash), T0.AddMinutes(3));

        return (account, assessments);
    }

    private static SortedDictionary<string, (long Rows, string Fingerprint)> WithoutHistory(SortedDictionary<string, (long Rows, string Fingerprint)> measured) =>
        new(measured.Where(p => p.Key != "__EFMigrationsHistory").ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal);

    private static async Task<long> LongAsync(DisposableDatabase db, string sql) => Convert.ToInt64(await db.ScalarAsync(sql), CultureInfo.InvariantCulture);

    private static async Task<int> SchemaObjectsAsync(DisposableDatabase db) => (int)await LongAsync(db,
        "SELECT (SELECT count(*) FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = 'public') + (SELECT count(*) FROM pg_indexes WHERE schemaname = 'public')");

    private static async Task SeedFifteenAsync(DisposableDatabase db)
    {
        // Representative compatible rows at the migration-15 schema: an opportunity-path ledger entry and the governed
        // action bookkeeping Production holds thousands of. No position event - that is the legacy-identity case.
        await db.ExecuteAsync(
            "INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description, opportunity_id, execution_id) VALUES " +
            "('7a7a7a7a-0000-4000-8000-000000000001', 'cash', 'Asset', 'contributed-capital', 'Equity', 1000.0000, 'USD', '2026-09-01T00:00:00Z', 'pre-existing funding', NULL, NULL)," +
            "('7a7a7a7a-0000-4000-8000-000000000002', 'fees', 'Expense', 'cash', 'Asset', 1.2500, 'USD', '2026-09-02T00:00:00Z', 'pre-existing fee', NULL, NULL)");

        for (var i = 1; i <= 3; i++)
        {
            await db.ExecuteAsync(
                "INSERT INTO action_executions (id, proposal_id, decision_id, correlation_id, action_type, capability, idempotency_key, started_at_utc, completed_at_utc, status, failure_reason) VALUES " +
                $"('8b8b8b8b-0000-4000-8000-00000000000{i}', '9c9c9c9c-0000-4000-8000-00000000000{i}', '9d9d9d9d-0000-4000-8000-00000000000{i}', 'corr-{i}', 'ingestion.fetch', 'DataIngestion', 'key-{i}', '2026-09-0{i}T00:00:00Z', '2026-09-0{i}T00:00:01Z', 'Succeeded', NULL)");
            await db.ExecuteAsync($"INSERT INTO processed_actions (idempotency_key, proposal_id, claimed_at_utc) VALUES ('key-{i}', '9c9c9c9c-0000-4000-8000-00000000000{i}', '2026-09-0{i}T00:00:00Z')");
        }
    }

    [SkippableFact]
    public async Task The_controlled_rehearsal_backs_up_restores_migrates_rolls_back_and_restores_again()
    {
        Skip.If(string.IsNullOrWhiteSpace(Base), "AIINV_TEST_POSTGRES is not set");
        Skip.IfNot(PgTools.Available, "pg_dump / pg_restore not found");

        var work = Directory.CreateTempSubdirectory("pdr1-");
        var sourceName = Environment.GetEnvironmentVariable("AIINV_REHEARSAL_SOURCE_DB");
        DisposableDatabase? seeded = null;

        await using var restored = await DisposableDatabase.CreateAsync(Base!, "pdr1");
        await using var final = await DisposableDatabase.CreateAsync(Base!, "pdr1");

        try
        {
            // ---- §3 backup of the migration-15 source ------------------------------------------------------
            string source;

            if (string.IsNullOrWhiteSpace(sourceName))
            {
                seeded = await DisposableDatabase.CreateAsync(Base!, "pdr1");
                await seeded.MigrateToAsync(Fifteen);
                await SeedFifteenAsync(seeded);
                source = seeded.ConnectionString;
            }
            else
            {
                PgTools.EnsureRehearsalSource(sourceName);
                source = new NpgsqlConnectionStringBuilder(Base!) { Database = sourceName, Pooling = false }.ConnectionString;
            }

            var sourceColumns = await TableFingerprint.ColumnsAsync(source);
            var sourceMeasure = await TableFingerprint.MeasureAsync(source, sourceColumns);
            var dump15 = Path.Combine(work.FullName, "rehearsal-15.dump");
            var timer = Stopwatch.StartNew();
            var dump15Sha = await PgTools.DumpAsync(source, dump15);
            var dumpTime = timer.Elapsed;

            _output.WriteLine($"source: {(seeded is null ? sourceName : "seeded disposable clone")}; tables {sourceColumns.Count}; rows {sourceMeasure.Values.Sum(v => v.Rows)}; fingerprint {TableFingerprint.Digest(sourceMeasure)}");
            _output.WriteLine($"backup-15: sha256 {dump15Sha}; bytes {new FileInfo(dump15).Length}; pg_dump {dumpTime.TotalSeconds:F1}s");

            // ---- §4 restore and verify before migration ----------------------------------------------------
            timer.Restart();
            await PgTools.RestoreAsync(restored.ConnectionString, dump15);
            _output.WriteLine($"restore-15: pg_restore {timer.Elapsed.TotalSeconds:F1}s");

            var restoredMeasure = await TableFingerprint.MeasureAsync(restored.ConnectionString, sourceColumns);
            var applied15 = await restored.AppliedAsync();

            Assert.Equal(sourceMeasure, restoredMeasure);
            Assert.Equal(15, applied15.Count);
            Assert.Equal(Fifteen, applied15[^1]);
            Assert.Equal(33, (await TableFingerprint.ColumnsAsync(restored.ConnectionString)).Count);
            Assert.DoesNotContain(MigrationSqlReview.CreatedTables, t => sourceColumns.ContainsKey(t));

            // ---- §5 pre-migration consistency, through the preflight policy --------------------------------
            using var manifest = JsonDocument.Parse(Normalised(Manifest));
            var migration = manifest.RootElement.GetProperty("Migration");

            var evidence = new PaperDeploymentEvidence(
                DeploymentTargetClass.DisposableClone, restored.Name, manifest.RootElement.GetProperty("ProductionApplyAuthorized").GetBoolean(), false,
                migration.GetProperty("FileSha256").GetString()!, Sha256(Normalised(migration.GetProperty("File").GetString()!)),
                migration.GetProperty("DesignerFileSha256").GetString()!, Sha256(Normalised(migration.GetProperty("DesignerFile").GetString()!)),
                applied15.Count, applied15[^1],
                await LongAsync(restored, "SELECT count(*) FROM position_events"),
                await LongAsync(restored, "SELECT count(*) FROM ledger_entries WHERE amount <= 0 OR debit_account = credit_account OR length(currency) <> 3") == 0,
                dump15Sha, BackupRestoreVerified: true);

            Assert.Empty(PaperDeploymentPreflight.Refusals(evidence));
            Assert.Contains(PaperDeploymentPreflight.BackupNotRestoreVerified, PaperDeploymentPreflight.Refusals(evidence with { BackupRestoreVerified = false }));

            // ---- §6 migration 15 → 16, timed --------------------------------------------------------------
            var size = await LongAsync(restored, "SELECT pg_database_size(current_database())");
            timer.Restart();
            await restored.MigrateToAsync(PaperPersistenceMigration.Id);
            var migrationTime = timer.Elapsed;

            var applied16 = await restored.AppliedAsync();

            Assert.Equal([.. applied15, PaperPersistenceMigration.Id], applied16);
            _output.WriteLine($"migrate 15->16: {migrationTime.TotalMilliseconds:F0} ms; database bytes before {size}");

            // ---- §7 schema; §8 preservation -----------------------------------------------------------------
            var columns16 = await TableFingerprint.ColumnsAsync(restored.ConnectionString);

            Assert.Equal(41, columns16.Count);
            Assert.All(MigrationSqlReview.CreatedTables, t => Assert.True(columns16.ContainsKey(t), t));
            Assert.Equal(NewPositionColumns, columns16["position_events"].Except(sourceColumns["position_events"]).Order(StringComparer.Ordinal));
            Assert.Equal(NewLedgerColumns, columns16["ledger_entries"].Except(sourceColumns["ledger_entries"]).Order(StringComparer.Ordinal));
            Assert.All(sourceColumns, p => Assert.Equal(p.Value, columns16[p.Key].Take(p.Value.Length)));

            Assert.Equal(0, await LongAsync(restored,
                "SELECT count(*) FROM pg_constraint c JOIN pg_class r ON r.oid = c.conrelid JOIN pg_class f ON f.oid = c.confrelid " +
                "WHERE c.contype = 'f' AND f.relname = 'securities' AND r.relname IN ('paper_orders', 'paper_fills', 'position_events', 'risk_assessments')"));
            Assert.Equal(8, await LongAsync(restored, "SELECT count(*) FROM pg_constraint WHERE contype = 'f' AND (conname LIKE 'FK_paper_%' OR conname LIKE 'FK_risk_%' OR conname LIKE '%paper_accounts_paper_account_id')"));
            Assert.Equal(6, await LongAsync(restored, "SELECT count(*) FROM pg_constraint WHERE contype = 'c' AND conname IN ('ck_position_events_paper_identity','ck_ledger_entries_paper_scope','ck_paper_orders_quantity_positive','ck_paper_orders_execution_mode_paper','ck_paper_fills_quantity_positive','ck_paper_fills_reference_price_positive')"));
            Assert.Equal(6, await LongAsync(restored, "SELECT count(*) FROM pg_indexes WHERE indexname IN ('ux_position_events_paper_account_sequence','ux_ledger_entries_paper_account_ordinal','ux_paper_orders_account_idempotency_key','ux_paper_order_transitions_account_sequence','ux_paper_fills_order_fill_number','ux_paper_reconciliation_items_account_sequence_ordinal')"));
            Assert.Equal(8, await LongAsync(restored, "SELECT count(*) FROM pg_constraint c JOIN pg_class r ON r.oid = c.conrelid WHERE c.contype = 'p' AND r.relname IN ('paper_accounts','paper_orders','paper_order_transitions','paper_fills','paper_audit_entries','paper_reconciliation_items','risk_assessments','risk_limit_results')"));

            var after16 = await TableFingerprint.MeasureAsync(restored.ConnectionString, sourceColumns);

            // Every pre-existing table is unchanged, except the history table, which gains exactly migration 16 (asserted above).
            Assert.Equal(WithoutHistory(sourceMeasure), WithoutHistory(after16));
            Assert.Equal(sourceMeasure["__EFMigrationsHistory"].Rows + 1, after16["__EFMigrationsHistory"].Rows);
            Assert.All(MigrationSqlReview.CreatedTables, t => Assert.Equal(0, LongAsync(restored, $"SELECT count(*) FROM {t}").GetAwaiter().GetResult()));
            Assert.Equal(0, await LongAsync(restored, "SELECT count(*) FROM position_events WHERE security_id IS NOT NULL OR paper_account_id IS NOT NULL"));
            Assert.Equal(0, await LongAsync(restored, "SELECT count(*) FROM ledger_entries WHERE paper_account_id IS NOT NULL"));

            // ---- §28 idempotent apply --------------------------------------------------------------------------
            var objects = await SchemaObjectsAsync(restored);
            await restored.MigrateToAsync(null);
            await restored.MigrateToAsync(PaperPersistenceMigration.Id);
            Assert.Equal(applied16, await restored.AppliedAsync());
            Assert.Equal(objects, await SchemaObjectsAsync(restored));

            // ---- §10 / L rollback without paper data, then re-apply -------------------------------------------
            await restored.MigrateToAsync(Fifteen);
            Assert.Equal(applied15, await restored.AppliedAsync());
            Assert.Equal(33, (await TableFingerprint.ColumnsAsync(restored.ConnectionString)).Count);
            Assert.Equal(sourceMeasure, await TableFingerprint.MeasureAsync(restored.ConnectionString, sourceColumns));
            await restored.MigrateToAsync(PaperPersistenceMigration.Id);
            Assert.Equal(objects, await SchemaObjectsAsync(restored));

            // ---- PAPER-HARDENING-1A: this build's store reads and writes migration 17's paper_reconciliations ----------
            // PAPER-HARDENING-1B: and migration 18 (the @2 header columns, snapshots and anchors) - its store needs both.
            // PAPER-REAL-READINESS-1: and migration 19 (the instrument registry and strategy columns).
            await restored.MigrateToAsync(PaperPersistenceMigration.RealReadiness1Id);
            var applied17 = await restored.AppliedAsync();
            Assert.Equal([.. applied16, PaperPersistenceMigration.HardeningId, PaperPersistenceMigration.Hardening1BId, PaperPersistenceMigration.RealReadiness1Id], applied17);
            var columns17 = await TableFingerprint.ColumnsAsync(restored.ConnectionString);

            // ---- §12 representative paper state through the real service ---------------------------------------
            // PAPER-REAL-READINESS-1: the operator registers the instruments first; an unregistered SecurityId is refused.
            await using (var registration = new NpgsqlConnection(restored.ConnectionString))
            {
                await registration.OpenAsync();
                await using var register = new NpgsqlCommand(PostgresFixture.RegisterFixtureInstrumentsStatement, registration);
                await register.ExecuteNonQueryAsync();
            }

            var (account, assessments) = await ScenarioAsync();
            var authorization = new ScopedWriteAuthorization();

            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(restored.ConnectionString).Options, authorization))
            {
                using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
                {
                    Assert.Equal(PaperSaveOutcome.Saved, (await new EfPaperAccountStore(db).SaveAsync(account)).Outcome);
                }

                foreach (var assessment in assessments)
                {
                    Assert.True(await new EfRiskAssessmentStore(db).AppendAsync(new RecordedRiskAssessment(assessment, null)));
                }
            }

            // ---- §10 / M rollback with paper and risk data refuses, and loses nothing -------------------------
            // The scenario's reconciliation is a reconciliation-persistence@2 record, so migration 17's own guard refuses first
            // (before 16's would): evidence is never discarded by a downgrade.
            var withData = await TableFingerprint.MeasureAsync(restored.ConnectionString, columns17);
            var refusal = await Assert.ThrowsAsync<PostgresException>(() => restored.MigrateToAsync(Fifteen));

            // PAPER-REAL-READINESS-1: the instruments are operator-registered, so migration 19's own guard refuses first: the
            // registry's proof of identity is never discarded by a downgrade. (Behind it, 18's guard would refuse the @2 account.)
            Assert.Contains("PaperRealReadiness1RollbackRefused", refusal.MessageText, StringComparison.Ordinal);
            Assert.Equal(applied17, await restored.AppliedAsync());
            Assert.Equal(withData, await TableFingerprint.MeasureAsync(restored.ConnectionString, columns17));

            // ---- §11 backup at 16 and restore to a second clone ----------------------------------------------
            var dump16 = Path.Combine(work.FullName, "rehearsal-16.dump");
            var dump16Sha = await PgTools.DumpAsync(restored.ConnectionString, dump16);
            await PgTools.RestoreAsync(final.ConnectionString, dump16);

            Assert.Equal(applied17, await final.AppliedAsync());
            Assert.Equal(withData, await TableFingerprint.MeasureAsync(final.ConnectionString, columns17));
            _output.WriteLine($"backup-16: sha256 {dump16Sha}; bytes {new FileInfo(dump16).Length}; restored fingerprint {TableFingerprint.Digest(withData)}");

            await using (var reader = final.Context())
            {
                // N / Q: the account reloads with the same digests, reference prices and reconciliation.
                var reloaded = (await new EfPaperAccountStore(reader).LoadAsync("pdr1-rehearsal"))!;

                Assert.Equal(account.StateDigest(), reloaded.StateDigest());
                Assert.Equal(account.AuditDigest(), reloaded.AuditDigest());
                Assert.Equal(account.Cash, reloaded.Cash);
                Assert.Equal(account.RealisedPnL, reloaded.RealisedPnL);
                Assert.Equal(account.Held(S1), reloaded.Held(S1));
                Assert.Equal(3, reloaded.Orders.Sum(o => o.Fills.Count));
                Assert.All(reloaded.Orders.SelectMany(o => o.Fills), f => Assert.Equal(M(100m), f.ReferencePrice));
                Assert.All(reloaded.Orders, o => Assert.Equal(PaperOrderState.Filled, o.State));
                Assert.True(Assert.Single(reloaded.Reconciliations).Result.Clean);

                var risk = await new EfRiskAssessmentSource(reader).RecentAsync(10);
                Assert.Equal(assessments.Select(a => a.Digest()).Order(StringComparer.Ordinal), risk.Assessments.Select(r => r.Assessment.Digest()).Order(StringComparer.Ordinal));

                // Persisted paper enables nothing: the read source still reports Disabled.
                var source16 = await new EfPaperExecutionStateSource(reader, new EfPaperAccountStore(reader),
                    Options.Create(new PaperPersistenceOptions { ObservedAccountId = "pdr1-rehearsal" })).ReadAsync();
                Assert.Equal(PaperPersistenceState.Persisted, source16.Persistence);
                Assert.Equal(ExecutionMode.Disabled, source16.State!.Mode);
            }

            // ---- §13 / O / P protection on the restored clone ------------------------------------------------
            var dupFill = await Assert.ThrowsAsync<PostgresException>(() => final.ExecuteAsync(
                "INSERT INTO paper_fills SELECT fill_id, order_intent_id, account_id, security_id, side, quantity, reference_price, fill_price, slippage_per_unit, currency, fees, filled_at_utc, 99, fill_policy_version, slippage_model, fee_model, market_snapshot_digest FROM paper_fills LIMIT 1"));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, dupFill.SqlState);

            var dupKey = await Assert.ThrowsAsync<PostgresException>(() => final.ExecuteAsync(
                "INSERT INTO paper_orders SELECT gen_random_uuid(), account_id, proposal_id, security_id, display_instrument, side, quantity, order_type, limit_price, time_in_force, created_at_utc, risk_assessment_id, policy_decision_id, idempotency_key, execution_mode, opportunity_id, currency, reservation_price, state, filled_quantity, remaining_quantity, needs_reconciliation, last_transition_sequence FROM paper_orders LIMIT 1"));
            Assert.Equal("ux_paper_orders_account_idempotency_key", dupKey.ConstraintName);

            var guardAuthorization = new ScopedWriteAuthorization();
            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(final.ConnectionString).Options, guardAuthorization))
            {
                using (guardAuthorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
                {
                    var fill = await db.PaperFills.FirstAsync();
                    fill.ReferencePrice = 1m;
                    await Assert.ThrowsAsync<UnauthorizedWriteException>(() => db.SaveChangesAsync());
                }
            }

            // Atomicity holds on the restored clone: a failure part way commits nothing.
            PaperAccount continued;

            await using (var loader = final.Context())
            {
                continued = (await new EfPaperAccountStore(loader).LoadAsync("pdr1-rehearsal"))!;
            }

            continued.Fund(M(1m), T0.AddMinutes(10));
            var before = await TableFingerprint.MeasureAsync(final.ConnectionString, columns17);
            var failAuthorization = new ScopedWriteAuthorization();

            await using (var failing = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(final.ConnectionString).AddInterceptors(new FailOnAuditInsert()).Options, failAuthorization))
            {
                using (failAuthorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => new EfPaperAccountStore(failing).SaveAsync(continued));
                }
            }

            Assert.Equal(before, await TableFingerprint.MeasureAsync(final.ConnectionString, columns17));
        }
        finally
        {
            if (seeded is not null)
            {
                await seeded.DisposeAsync();
            }

            work.Delete(recursive: true);
        }
    }

    private sealed class FailOnAuditInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO paper_audit_entries", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected failure while writing an audit record")
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO paper_audit_entries", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected failure while writing an audit record")
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
