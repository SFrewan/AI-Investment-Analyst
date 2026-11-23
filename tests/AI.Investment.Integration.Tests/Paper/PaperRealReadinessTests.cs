using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Strategies;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Execution;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-REAL-READINESS-1 against PostgreSQL at migration 19: the instrument registry the database enforces (no arbitrary
/// GUID, synthetic and Security Master disjoint), and the strategy path through the real runtime - required, resolved by
/// StrategyId, persisted on the order and the assessment, measured from every persisted order, and limited per strategy in
/// addition to the account. Legacy rows keep no strategy.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperRealReadinessTests : IAsyncLifetime
{
    private static readonly SecurityId Cpa = new(Guid.Parse("c0a7ed00-0000-0000-0000-000000000001"));
    private static readonly SecurityId Unregistered = new(Guid.Parse("c0a7ed00-0000-0000-0000-0000000000ee"));
    private static readonly DateTime At = new(2026, 11, 23, 14, 5, 0, DateTimeKind.Utc);
    private static readonly StrategyId Synthetic = StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-000000000001"));
    private static readonly StrategyId Tiny = StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-0000000000a1"));
    private static readonly StrategyId Disabled = StrategyId.Create(Guid.Parse("5a7e6100-c0a7-4ed0-8000-0000000000d0"));

    private readonly PostgresFixture _fixture;

    public PaperRealReadinessTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    private AppDbContext Context(ScopedWriteAuthorization? authorization = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString).Options, authorization ?? new ScopedWriteAuthorization());

    private async Task<string> SqlStateAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();

            return "OK";
        }
        catch (PostgresException e)
        {
            return e.SqlState;
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---- the registry the database enforces -------------------------------------------------------------------------

    [SkippableFact]
    public async Task The_database_refuses_an_unregistered_SecurityId_and_keeps_synthetic_and_security_master_disjoint()
    {
        Skip.IfNot(_fixture.Available, "AIINV_TEST_POSTGRES is not set");
        const string Order = "INSERT INTO paper_accounts (account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, digest_version, history_head, ledger_head, digest_v2_commitment, state_digest_v2, last_snapshot_sequence) "
            + "VALUES ('pr1-db', 'USD', 'Normal', false, 0, 0, 2, repeat('0', 64), repeat('0', 64), repeat('0', 64), repeat('0', 64), 0); "
            + "INSERT INTO paper_orders (order_intent_id, account_id, proposal_id, security_id, display_instrument, side, quantity, order_type, limit_price, time_in_force, created_at_utc, risk_assessment_id, policy_decision_id, idempotency_key, execution_mode, opportunity_id, currency, reservation_price, state, filled_quantity, remaining_quantity, needs_reconciliation, last_transition_sequence) "
            + "VALUES (gen_random_uuid(), 'pr1-db', gen_random_uuid(), '{0}', 'X', 'Buy', 1, 'Market', NULL, 'Day', now(), gen_random_uuid(), gen_random_uuid(), 'k', 'Paper', gen_random_uuid(), 'USD', 1, 'Submitted', 0, 1, false, 1);";

        // A registered synthetic instrument is accepted; the same row naming an unregistered GUID is refused by the foreign key.
        Assert.Equal("OK", await SqlStateAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Order, Cpa.Value)));
        Assert.Equal("23503", await SqlStateAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Order, Unregistered.Value)));

        // A paper position event for an unregistered GUID is refused by the guard trigger.
        Assert.Equal("23503", await SqlStateAsync(
            "INSERT INTO paper_accounts (account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, digest_version, history_head, ledger_head, digest_v2_commitment, state_digest_v2, last_snapshot_sequence) "
            + "VALUES ('pr1-pe', 'USD', 'Normal', false, 0, 0, 2, repeat('0', 64), repeat('0', 64), repeat('0', 64), repeat('0', 64), 0); "
            + "INSERT INTO position_events (id, instrument, change, quantity, price, price_currency, fees, fees_currency, venue_reference, opportunity_id, occurred_at_utc, paper_account_id, security_id, sequence) "
            + $"VALUES (gen_random_uuid(), 'X', 'Acquired', 1, 1, 'USD', 0, 'USD', 'v', gen_random_uuid(), now(), 'pr1-pe', '{Unregistered.Value}', 1);"));

        // SecurityMaster: must exist in securities (foreign key), must reference itself, and may never use the reserved namespace.
        var real = Guid.NewGuid();
        Assert.Equal("23503", await SqlStateAsync(
            $"INSERT INTO paper_instruments VALUES ('{real}', 'SecurityMaster', '{real}', 'R', now(), 'test')"));
        Assert.Equal("23514", await SqlStateAsync(
            $"INSERT INTO paper_instruments VALUES ('{real}', 'SecurityMaster', NULL, 'R', now(), 'test')"));
        Assert.Equal("23514", await SqlStateAsync(
            $"INSERT INTO paper_instruments VALUES ('{Unregistered.Value}', 'SecurityMaster', '{Unregistered.Value}', 'R', now(), 'test')"));
        Assert.Equal("23514", await SqlStateAsync(
            $"INSERT INTO paper_instruments VALUES ('{real}', 'Synthetic', '{real}', 'R', now(), 'test')"));
        Assert.Equal("23514", await SqlStateAsync(
            $"INSERT INTO paper_instruments VALUES ('{real}', 'Other', NULL, 'R', now(), 'test')"));

        // A Security Master security can never be registered as synthetic (the kind guard), and is accepted as SecurityMaster.
        var company = Guid.NewGuid();
        var security = Guid.NewGuid();
        var master = $"INSERT INTO companies (id, name, created_at_utc, updated_at_utc) VALUES ('{company}', 'pr1 company', now(), now()); INSERT INTO securities (id, company_id, created_at_utc) VALUES ('{security}', '{company}', now()); ";
        Assert.Equal("23514", await SqlStateAsync(master + $"INSERT INTO paper_instruments VALUES ('{security}', 'Synthetic', NULL, 'R', now(), 'test')"));
        Assert.Equal("OK", await SqlStateAsync(master + $"INSERT INTO paper_instruments VALUES ('{security}', 'SecurityMaster', '{security}', 'R', now(), 'test')"));
    }

    // ---- the strategy path through the real runtime ------------------------------------------------------------------

    private sealed class Policy : IPolicyContextProvider
    {
        public Task<PolicyContext> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(PolicyContext.Create(
            "PaperRealReadiness", KillSwitchState.Disengaged, [CapabilityPolicy.Create(Capability.SimulatedExecution, enabled: true, RiskTier.Medium)]));
    }

    private sealed class Switch : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(KillSwitchState.Disengaged);
    }

    private sealed class Clock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private async Task<ControlledPaperResult> RunAsync(string accountId, Func<ControlledPaperRuntime, Task<ControlledPaperResult>> action, bool registry = true, decimal accountCap = 200_000m)
    {
        var declaration = ControlledPaperDeclaration.Load(ControlledPaperScenarioTests.DeclarationPath());
        var shipping = declaration.Strategies.Find(Synthetic)!;
        var strategies = PaperStrategyRegistry.Create(
        [
            shipping,
            StrategyDefinition.Create(Tiny, "tiny-test", 1, "strategy.tiny", true, true, false, "test", declaration.Currency, new StrategyLimits(1_000m, null, 2, 500m, 1_000m, null)),
            StrategyDefinition.Create(Disabled, "disabled-test", 1, "strategy.disabled", false, true, false, "test", declaration.Currency, shipping.Limits),
        ]);
        var authorization = new ScopedWriteAuthorization();
        await using var db = Context(authorization);
        await using var exposureDb = Context();
        var options = new ControlledPaperRuntimeOptions
        {
            Mode = ExecutionMode.Paper, AccountId = accountId, Currency = declaration.Currency, InitialFunding = declaration.InitialFunding,
            RiskPolicy = RiskPolicy.Create("pr1@1", declaration.Currency,
                LimitSet.Create([Limit.OfMoney(LimitKind.MaxPositionSize, Money.Create(accountCap, declaration.Currency)), Limit.OfDuration(LimitKind.MaxMarketDataAge, TimeSpan.FromMinutes(15))]),
                [LimitKind.MaxPositionSize, LimitKind.MaxMarketDataAge], 1m),
            FillPolicy = declaration.FillPolicy,
            Strategies = registry ? strategies : null,
        };
        var runtime = new ControlledPaperRuntime(options, new EfPaperAccountStore(db), authorization, new PolicyEngine(), new Policy(), new Switch(),
            new ControlledPaperInstrumentEligibility(declaration), new SimulatedVenue(Options.Create(new SimulatedVenueOptions()), new Clock(At)),
            new ControlledPaperMarketData(declaration), new EfPaperStrategyExposureSource(exposureDb));

        return await action(runtime);
    }

    private static ControlledPaperOrderCommand Buy(string key, decimal quantity, StrategyId? strategy, long snapshot = 1) =>
        new(key, Cpa, "CPA", RiskSide.Buy, quantity, snapshot, At, strategy);

    [SkippableFact]
    public async Task A_new_order_needs_a_registered_enabled_strategy_and_carries_it_into_every_persisted_record()
    {
        Skip.IfNot(_fixture.Available, "AIINV_TEST_POSTGRES is not set");
        const string Account = "pr1-strategy";
        Assert.Equal(ControlledPaperOutcome.Persisted, (await RunAsync(Account, r => r.BootstrapAsync(At))).Outcome);
        var writes = await ScalarAsync("SELECT count(*) FROM paper_audit_entries");

        // Refused before anything is written: no strategy, an unknown one, a disabled one.
        Assert.Equal(PaperRefusalCode.StrategyRequired, (await RunAsync(Account, r => r.SubmitAsync(Buy("none", 1m, null)))).Refusal);
        Assert.Equal(PaperRefusalCode.StrategyUnknown, (await RunAsync(Account, r => r.SubmitAsync(Buy("unknown", 1m, StrategyId.Create(Guid.NewGuid()))))).Refusal);
        Assert.Equal(PaperRefusalCode.StrategyDisabled, (await RunAsync(Account, r => r.SubmitAsync(Buy("disabled", 1m, Disabled)))).Refusal);
        Assert.Equal(writes, await ScalarAsync("SELECT count(*) FROM paper_audit_entries"));

        // Accepted: the order and its RK-1 assessment both carry the strategy; a reload keeps it on the intent.
        var placed = await RunAsync(Account, r => r.SubmitAsync(Buy("k-1", 2m, Synthetic)));
        Assert.Equal(ControlledPaperOutcome.Persisted, placed.Outcome);
        Assert.Equal(Synthetic, placed.Order!.Intent.StrategyId);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{Account}' AND strategy_id = '{Synthetic}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM risk_assessments WHERE strategy_id = '{Synthetic}'"));
        Assert.Contains(LimitKind.StrategyMaxGrossNotional, placed.Risk!.LimitResults.Select(l => l.Kind));

        await using (var db = Context())
        {
            var reloaded = (await new EfPaperAccountStore(db).LoadAsync(Account))!;
            Assert.Equal(Synthetic, reloaded.FindByIdempotencyKey("k-1")!.Intent.StrategyId);
            Assert.True((await new PaperHistoryVerifier(db).VerifyAsync(Account)).Green);
            var recorded = Assert.Single((await new EfRiskAssessmentSource(db).RecentAsync(5)).Assessments, a => a.Assessment.StrategyId == Synthetic);
            Assert.Equal(RiskDecision.Accepted, recorded.Assessment.Decision);
        }

        // The same request again: nothing is repeated. The same key under another strategy: a conflict, never a second order.
        Assert.Equal(ControlledPaperOutcome.NoChange, (await RunAsync(Account, r => r.SubmitAsync(Buy("k-1", 2m, Synthetic)))).Outcome);
        Assert.Equal(PaperRefusalCode.IdempotencyConflict, (await RunAsync(Account, r => r.SubmitAsync(Buy("k-1", 2m, Tiny)))).Refusal);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{Account}'"));

        // A registry is required for a strategy to mean anything: a host without one cannot resolve it.
        Assert.Equal(PaperRefusalCode.StrategyUnknown, (await RunAsync(Account, r => r.SubmitAsync(Buy("k-2", 1m, Synthetic)), registry: false)).Refusal);
    }

    [SkippableFact]
    public async Task Strategy_limits_bind_on_top_of_account_limits_and_exposure_is_measured_from_every_persisted_order()
    {
        Skip.IfNot(_fixture.Available, "AIINV_TEST_POSTGRES is not set");
        const string Account = "pr1-limits";
        await RunAsync(Account, r => r.BootstrapAsync(At));

        // Tiny: single-security ceiling 500 at ~100 a share: 4 shares pass, a 6th share would not.
        Assert.Equal(ControlledPaperOutcome.Persisted, (await RunAsync(Account, r => r.SubmitAsync(Buy("t-1", 4m, Tiny)))).Outcome);
        var refused = await RunAsync(Account, r => r.SubmitAsync(Buy("t-2", 2m, Tiny)));
        Assert.Equal(PaperRefusalCode.RiskRefused, refused.Refusal);
        Assert.Contains(refused.Risk!.LimitResults, l => l.Kind == LimitKind.StrategyMaxSingleSecurityExposure && l.Status == LimitCheckStatus.Fail);

        // Another strategy's exposure is its own: the synthetic strategy is not limited by Tiny's holding.
        Assert.Equal(ControlledPaperOutcome.Persisted, (await RunAsync(Account, r => r.SubmitAsync(Buy("s-1", 2m, Synthetic)))).Outcome);

        // The account cap still binds a strategy that would pass its own limits.
        var account = await RunAsync(Account, r => r.SubmitAsync(Buy("s-2", 3m, Synthetic)), accountCap: 100m);
        Assert.Equal(PaperRefusalCode.RiskRefused, account.Refusal);
        Assert.Contains(account.Risk!.LimitResults, l => l.Kind == LimitKind.MaxPositionSize && l.Status == LimitCheckStatus.Fail);
        Assert.DoesNotContain(account.Risk.LimitResults, l => l.Kind.ToString().StartsWith("Strategy", StringComparison.Ordinal) && l.Status == LimitCheckStatus.Fail);

        // A strategy never sells what it did not buy: Synthetic cannot sell Tiny's shares.
        var sell = await RunAsync(Account, r => r.SubmitAsync(new ControlledPaperOrderCommand("s-3", Cpa, "CPA", RiskSide.Sell, 3m, 1, At, Synthetic)));
        Assert.Equal(PaperRefusalCode.RiskRefused, sell.Refusal);
        Assert.Contains(sell.Risk!.LimitResults, l => l.Reason == RiskReasonCode.StrategySellExceedsStrategyHolding);

        // The database measurement equals the in-memory one over the same (full-history) orders, for each strategy.
        await using var db = Context();
        var loaded = (await new EfPaperAccountStore(db).LoadAsync(Account))!;

        foreach (var strategy in new[] { Tiny, Synthetic })
        {
            var fromDatabase = await new EfPaperStrategyExposureSource(db).ReadAsync(Account, strategy, loaded.Currency, At);
            var inMemory = PaperStrategyExposure.FromOrders(loaded.Orders, strategy, loaded.Currency, At);
            Assert.Equal(inMemory.Digest(), fromDatabase.Digest());
            Assert.NotEmpty(fromDatabase.Positions);
        }
    }

    [SkippableFact]
    public async Task Legacy_orders_keep_no_strategy_and_are_never_attributed_to_one()
    {
        Skip.IfNot(_fixture.Available, "AIINV_TEST_POSTGRES is not set");
        const string Account = "pr1-legacy";

        // A host composed without a registry (the legacy path) places a strategy-less order, as every pre-readiness order was.
        await RunAsync(Account, r => r.BootstrapAsync(At), registry: false);
        Assert.Equal(ControlledPaperOutcome.Persisted, (await RunAsync(Account, r => r.SubmitAsync(Buy("legacy-1", 5m, null)), registry: false)).Outcome);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM paper_orders WHERE account_id = '{Account}' AND strategy_id IS NULL"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM risk_assessments WHERE strategy_id IS NOT NULL"));

        // No strategy is fabricated for it: the synthetic strategy's exposure is empty, and it cannot sell the legacy shares.
        await using (var db = Context())
        {
            Assert.Empty((await new EfPaperStrategyExposureSource(db).ReadAsync(Account, Synthetic, Currency.Create("USD"), At)).Positions);
        }

        var sell = await RunAsync(Account, r => r.SubmitAsync(new ControlledPaperOrderCommand("legacy-sell", Cpa, "CPA", RiskSide.Sell, 1m, 1, At, Synthetic)));
        Assert.Equal(PaperRefusalCode.RiskRefused, sell.Refusal);
        Assert.Contains(sell.Risk!.LimitResults, l => l.Reason == RiskReasonCode.StrategySellExceedsStrategyHolding);
    }
}
