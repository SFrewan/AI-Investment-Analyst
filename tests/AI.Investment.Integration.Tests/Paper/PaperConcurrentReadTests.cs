using AI.Investment.Application.Abstractions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence.Paper;
using Xunit;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-SOAK-1 finding, pinned: a reader loading a paper account while a writer commits must see ONE consistent snapshot.
/// Before the fix LoadAsync read the header and the child tables in separate READ COMMITTED statements, so a commit between
/// them produced children newer than the header and rehydration refused (RehydrationMismatch) - observed on the dashboard
/// during the Layer C soak.
/// </summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperConcurrentReadTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;

    public PaperConcurrentReadTests(PostgresFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    [SkippableFact]
    public async Task A_reader_never_sees_a_torn_account_while_a_writer_commits()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        const string Id = "concurrent-read";
        var account = new PaperAccount(Id, Usd);
        account.Fund(M(1_000_000m), T0);
        await SaveAsync(account);

        using var stop = new CancellationTokenSource();
        var loads = 0;
        var failures = new List<string>();

        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var db = _fixture.CreateContext(new ScopedWriteAuthorization());
                    var loaded = await new EfPaperAccountStore(db).LoadAsync(Id);
                    Assert.NotNull(loaded);
                    Interlocked.Increment(ref loads);
                }
#pragma warning disable CA1031 // The test counts every failure the reader sees.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    lock (failures)
                    {
                        failures.Add(e.GetType().Name + ": " + e.Message);
                    }
                }
            }
        });

        for (var i = 0; i < 150; i++)
        {
            var at = T0.AddMinutes(1 + i);
            var order = Admit(account, Intent(Id, A, "AAA", RiskSide.Buy, 3m, "k-" + i, at), 100.1m, at);
            FillFrom(account, order, 100m, 3m, at);
            Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);
        }

        await stop.CancelAsync();
        await reader;

        Assert.True(loads > 50, "the reader ran " + loads + " loads");
        Assert.Empty(failures);
    }

    private async Task<PaperSaveResult> SaveAsync(PaperAccount account)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = _fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new EfPaperAccountStore(db).SaveAsync(account);
        }
    }
}
