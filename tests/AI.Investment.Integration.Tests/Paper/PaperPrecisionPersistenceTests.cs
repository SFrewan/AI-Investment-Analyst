using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-PRECISION-1 against the migrated test database: every partial disposal under AccountingPrecisionPolicyV1 saves,
/// reloads in a fresh context unchanged, and conserves cost; the persistence guard still refuses what the policy cannot
/// represent - finer scale or a magnitude beyond numeric(18,4)/(18,8) - and writes nothing.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperPrecisionPersistenceTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;

    public PaperPrecisionPersistenceTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    private async Task<PaperSaveResult> SaveAsync(PaperAccount account)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = _fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new EfPaperAccountStore(db).SaveAsync(account);
        }
    }

    private async Task<PaperAccount> ReloadAsync(string id)
    {
        await using var db = _fixture.CreateContext(new ScopedWriteAuthorization());

        return (await new EfPaperAccountStore(db).LoadAsync(id))!;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Sell(PaperAccount account, string key, decimal quantity, decimal reference, int minute)
    {
        var order = Admit(account, Intent(account.AccountId, A, "AAA", RiskSide.Sell, quantity, key, T0.AddMinutes(minute)), reference * 0.999m, T0.AddMinutes(minute));
        FillFrom(account, order, reference, quantity, T0.AddMinutes(minute));
    }

    [SkippableFact]
    public async Task Ten_of_seventy_saves_and_reloads_exactly()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("precision-10-of-70", Usd);
        account.Fund(M(100_000m), T0);
        var buy = Admit(account, Intent(account.AccountId, A, "AAA", RiskSide.Buy, 70m, "k-buy", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, buy, 100m, 70m, T0.AddMinutes(1));
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        Sell(account, "k-sell-10", 10m, 108m, 2);
        var saved = await SaveAsync(account);
        Assert.Equal(PaperSaveOutcome.Saved, saved.Outcome);

        var reloaded = await ReloadAsync(account.AccountId);
        var position = reloaded.Positions.For(A, Usd);

        Assert.Equal((60m, M(6006m), M(77.92m)), (position.Quantity, position.CostBasis, position.RealisedPnL));
        Assert.Equal(M(100_000m - 7007m + 1078.92m), reloaded.Cash);
        Assert.Equal(account.StateDigest(), reloaded.StateDigest());
        Assert.Equal(account.AuditDigest(), reloaded.AuditDigest());
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM ledger_entries WHERE description LIKE 'Realised gain%' AND amount = 77.92"));
    }

    [SkippableFact]
    public async Task Repeating_allocations_save_and_reload_after_every_sale_and_conserve_cost()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("precision-repeating", Usd);
        account.Fund(M(100_000m), T0);
        var buy = Admit(account, Intent(account.AccountId, A, "AAA", RiskSide.Buy, 7m, "k-buy", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, buy, 100m, 7m, T0.AddMinutes(1));
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var acquired = account.Positions.For(A, Usd).CostBasis;
        var relievedTotal = M(0m);
        var minute = 2;

        foreach (var quantity in new[] { 1m, 2m, 3m, 1m })
        {
            var before = account.Positions.For(A, Usd);
            var expected = AccountingPrecisionPolicyV1.RelievedCost(before.CostBasis, before.Quantity, quantity);
            Sell(account, "k-sell-" + minute, quantity, 101m, minute++);
            Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

            // Restart: a fresh context and a full rehydration, which itself refuses any replay that differs.
            account = await ReloadAsync(account.AccountId);
            var after = account.Positions.For(A, Usd);

            Assert.Equal(before.CostBasis, expected.Add(after.CostBasis));
            Assert.Equal(before.Quantity - quantity, after.Quantity);
            relievedTotal = relievedTotal.Add(expected);
        }

        var closed = account.Positions.For(A, Usd);
        Assert.Equal((0m, 0m), (closed.Quantity, closed.CostBasis.Amount));
        Assert.Equal(acquired, relievedTotal);
        Assert.Equal(M(7m * 100.899m - 700.7m), closed.RealisedPnL);
        Assert.Equal(0m, account.PositionsAtCost.Amount);
    }

    [SkippableFact]
    public async Task The_guard_still_refuses_finer_scale_and_out_of_range_magnitudes_and_writes_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // Scale: a fractional quantity whose notional has more than 4 decimals.
        var fine = new PaperAccount("precision-fine-scale", Usd);
        fine.Fund(M(1_000m), T0);
        var order = Admit(fine, Intent(fine.AccountId, A, "AAA", RiskSide.Buy, 0.00001m, "k-fine", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(fine, order, 100m, 0.00001m, T0.AddMinutes(1));
        Assert.Equal(PaperSaveOutcome.PrecisionExceeded, (await SaveAsync(fine)).Outcome);

        // Magnitude: an amount beyond numeric(18,4). Refused here, never left for PostgreSQL to overflow or round.
        var huge = new PaperAccount("precision-huge", Usd);
        huge.Fund(M(AccountingPrecisionPolicyV1.MaxAmount + 1m), T0);
        var refused = await SaveAsync(huge);
        Assert.Equal(PaperSaveOutcome.PrecisionExceeded, refused.Outcome);
        Assert.Contains("numeric(18,4)", refused.Detail, StringComparison.Ordinal);

        Assert.Equal(0L, await CountAsync("SELECT (SELECT count(*) FROM paper_accounts) + (SELECT count(*) FROM ledger_entries) + (SELECT count(*) FROM position_events)"));
    }
}
