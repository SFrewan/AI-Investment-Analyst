using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Execution;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1A §23 on a disposable restore of the REAL paper environment's backup, after the reviewed 16 -> 17 script and
/// policy-2 grants, as paper_runtime. Gated: AIINV_PAPER_REHEARSAL_DB (paper_runtime) and AIINV_PAPER_REHEARSAL_EXPECTED
/// ("account=state/audit;..." measured by the script before the migration). Set by scripts/rollout-paper-environment.ps1
/// -Step Rehearse17; never ai_investment_paper itself.
/// </summary>
public sealed class PaperHardening1ARehearsalTests
{
    private static readonly string? Connection = Environment.GetEnvironmentVariable("AIINV_PAPER_REHEARSAL_DB");
    private static readonly string? Expected = Environment.GetEnvironmentVariable("AIINV_PAPER_REHEARSAL_EXPECTED");

    private readonly ITestOutputHelper _output;

    public PaperHardening1ARehearsalTests(ITestOutputHelper output) => _output = output;

    private static AppDbContext Context(IWriteAuthorization authorization) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Connection).Options, authorization);

    [SkippableFact]
    public async Task Every_account_loads_unchanged_at_seventeen_and_a_v2_reconciliation_continues_it()
    {
        Skip.If(string.IsNullOrWhiteSpace(Connection) || string.IsNullOrWhiteSpace(Expected), "AIINV_PAPER_REHEARSAL_DB / _EXPECTED are not set (scripts/rollout-paper-environment.ps1 -Step Rehearse17)");

        var target = new NpgsqlConnectionStringBuilder(Connection);
        Assert.Equal(("paper_runtime", 5433), (target.Username, target.Port));
        Assert.True(PaperDeploymentPreflight.IsDisposableName(target.Database!), "the rehearsal runs on a disposable copy only");

        var expected = Expected!.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => e.Split('=')).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
        Assert.NotEmpty(expected);

        await using (var db = Context(new ScopedWriteAuthorization()))
        {
            Assert.Equal(PaperPersistenceMigration.HardeningId, (await db.Database.GetAppliedMigrationsAsync()).Last());

            // Every existing account - V1 history only - reloads through this build's store with the digests it had at 16.
            foreach (var (id, digests) in expected)
            {
                var account = (await new EfPaperAccountStore(db).LoadAsync(id))!;
                Assert.Equal(digests, account.StateDigest() + "/" + account.AuditDigest());
                Assert.All(account.Reconciliations, r => Assert.Equal(1, r.PersistenceVersion));
                _output.WriteLine($"{id}: sequence {account.Sequence}, {account.Orders.Count} orders, {account.Reconciliations.Count} V1 reconciliations, watermark {account.ReconciliationWatermark}; digests unchanged");
            }

            // The existing risk projection is consistent - every audit-named assessment present and reproducing its digest.
            var risk = await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true);
            _output.WriteLine($"risk projection: {risk.State} authoritative {risk.AuthoritativeAssessmentCount} projection {risk.ProjectionAssessmentCount} missing {risk.MissingAssessmentRows} unexpected {risk.UnexpectedAssessmentRows} digest {risk.AssessmentDigestMismatches} limits {risk.MissingLimitResults}/{risk.UnexpectedLimitResults}");
            Assert.Equal(RiskProjectionConsistency.Healthy, risk.State);
            Assert.Equal(risk.AuthoritativeAssessmentCount, risk.ProjectionAssessmentCount);

            // The dashboard source reads it (17 deployed for this build); no V2 row exists yet.
            var paper = await new EfPaperExecutionStateSource(db, new EfPaperAccountStore(db), Options.Create(new PaperPersistenceOptions { ObservedAccountId = expected.Keys.First() })).ReadAsync();
            Assert.Equal(PaperPersistenceState.Persisted, paper.Persistence);
            Assert.Equal(0L, await db.PaperReconciliations.LongCountAsync());
        }

        // Continuation: a V2 reconciliation on the soak account, after its last successful V1 watermark - its settled history
        // is not re-listed - saved as paper_runtime under the policy-2 grants.
        var accountId = expected.Keys.Contains("controlled-paper-soak-2", StringComparer.Ordinal) ? "controlled-paper-soak-2" : expected.Keys.First();
        var authorization = new ScopedWriteAuthorization();

        await using (var db = Context(authorization))
        {
            var account = (await new EfPaperAccountStore(db).LoadAsync(accountId))!;
            var watermark = account.ReconciliationWatermark;
            var awaiting = account.Orders.Any(o => o.NeedsReconciliation);
            var relevant = account.ReconciliationRelevantOrders(watermark);
            var statement = new ExternalStatement([.. relevant.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                [.. account.Positions.Positions.Where(p => p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))], account.Cash);
            var result = account.Reconcile(statement, account.Audit[^1].AtUtc.AddMinutes(1));

            using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(account.Audit[^1].AtUtc)))
            {
                Assert.Equal(PaperSaveOutcome.Saved, (await new EfPaperAccountStore(db).SaveAsync(account)).Outcome);
            }

            _output.WriteLine($"continuation {accountId}: watermark {watermark}, {account.Orders.Count} orders, {relevant.Count} relevant compared, clean {result.Clean}; V1 would have compared {account.Orders.Count}");
            // An agreeing statement compares clean unless an order is still awaiting reconciliation (that compares Ambiguous).
            Assert.Equal(!awaiting, result.Clean);
            Assert.True(relevant.Count < account.Orders.Count, "settled history before the watermark is not re-listed");
        }

        await using (var db = Context(new ScopedWriteAuthorization()))
        {
            var reloaded = (await new EfPaperAccountStore(db).LoadAsync(accountId))!;
            Assert.Equal(2, reloaded.Reconciliations[^1].PersistenceVersion);
            Assert.Equal(1L, await db.PaperReconciliations.LongCountAsync());
            Assert.Equal(RiskProjectionConsistency.Healthy, (await new RiskProjectionConsistencyChecker(db).CheckAsync(null, verifyLimitDigests: true)).State);
        }
    }
}
