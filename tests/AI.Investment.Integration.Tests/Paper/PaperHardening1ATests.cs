using System.Globalization;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Limits;
using AI.Investment.Domain.Risk;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AI.Investment.Integration.Tests.Paper.PaperScenario;

namespace AI.Investment.Integration.Tests.Paper;

/// <summary>
/// PAPER-HARDENING-1A, reconciliation-persistence@2 - the sequence-watermark model, in the domain (no database).
/// </summary>
public sealed class ReconciliationWatermarkTests
{
    private static ExternalStatement Agreeing(PaperAccount account, IEnumerable<PaperOrder> orders) => new(
        [.. orders.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
        [.. account.Positions.Positions.Where(p => p.SecurityId is not null && p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
        account.Cash);

    private static ExternalStatement Relevant(PaperAccount account) => Agreeing(account, account.ReconciliationRelevantOrders(account.ReconciliationWatermark));

    private static (PaperAccount Account, PaperOrder A) FilledA()
    {
        var account = new PaperAccount("v2", Usd);
        account.Fund(M(100_000m), T0);
        var a = Admit(account, Intent("v2", A, "AAA", RiskSide.Buy, 10m, "k-a", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, a, 100m, 100m, T0.AddMinutes(2));

        return (account, a);
    }

    private static PaperOrder Buy(PaperAccount account, string key, int minute)
    {
        var order = Admit(account, Intent(account.AccountId, B, "BBB", RiskSide.Buy, 5m, key, T0.AddMinutes(minute)), 100.1m, T0.AddMinutes(minute));
        FillFrom(account, order, 100m, 100m, T0.AddMinutes(minute + 1));

        return order;
    }

    private static List<string> Compared(PaperAccount account) =>
        [.. account.Audit.Last(a => a.Kind == PaperAuditKind.Reconciled).Detail.Split(';').Select(p => p[..p.LastIndexOf('=')])];

    /// <summary>§9: only a clean explicit reconciliation is a watermark; a mismatch, an ambiguity and a failed resolution never are.</summary>
    [Fact]
    public void The_successful_watermark_advances_only_on_a_clean_reconciliation()
    {
        var (account, _) = FilledA();
        Assert.Null(account.ReconciliationWatermark);

        // A mismatch: no watermark.
        account.Reconcile(Relevant(account) with { Cash = account.Cash.Add(M(1m)) }, T0.AddMinutes(10));
        Assert.Null(account.ReconciliationWatermark);
        Assert.False(account.Reconciliations[^1].Successful);
        Assert.Equal(2, account.Reconciliations[^1].PersistenceVersion);

        // A failed resolution (still disagreeing): no watermark.
        account.ResolveReconciliation(Relevant(account) with { Cash = account.Cash.Add(M(2m)) }, T0.AddMinutes(11), "re-check");
        Assert.Null(account.ReconciliationWatermark);

        // The agreeing resolution: the watermark is its compared-through sequence.
        account.ResolveReconciliation(Relevant(account), T0.AddMinutes(12), "agrees");
        var resolved = account.Reconciliations[^1];
        Assert.True(resolved.Successful);
        Assert.Equal(resolved.Sequence, account.ReconciliationWatermark);
        Assert.Equal(resolved.Sequence, resolved.ComparedThroughSequence);
        Assert.Equal(PaperReconciliationKind.Resolve, resolved.Kind);
        Assert.Null(resolved.PreviousSuccessfulWatermark);

        // A later clean reconcile compares after it and becomes the new watermark.
        account.Reconcile(Relevant(account), T0.AddMinutes(13));
        Assert.Equal(resolved.Sequence, account.Reconciliations[^1].PreviousSuccessfulWatermark);
        Assert.Equal(account.Reconciliations[^1].Sequence, account.ReconciliationWatermark);

        // An ambiguity: an order whose venue outcome is unknown compares as Ambiguous - no advance.
        var w = account.ReconciliationWatermark;
        var ambiguous = Admit(account, Intent("v2", B, "BBB", RiskSide.Buy, 1m, "k-amb", T0.AddMinutes(14)), 100.1m, T0.AddMinutes(14));
        account.MarkAmbiguous(ambiguous, T0.AddMinutes(14), "venue timeout");
        account.Reconcile(Relevant(account), T0.AddMinutes(15));
        Assert.False(account.Reconciliations[^1].Successful);
        Assert.Equal(w, account.ReconciliationWatermark);
    }

    /// <summary>§10: a settled order at or before the watermark need not be re-listed; the statement without it reconciles clean.</summary>
    [Fact]
    public void A_settled_order_before_the_watermark_is_not_required_in_later_statements()
    {
        var (account, a) = FilledA();
        Assert.True(account.Reconcile(Relevant(account), T0.AddMinutes(10)).Clean);
        var w1 = account.ReconciliationWatermark!.Value;

        var b = Buy(account, "k-b", 20);
        var statement = Relevant(account);

        Assert.DoesNotContain(statement.Orders, o => o.OrderIntentId == a.Intent.OrderIntentId);
        Assert.Contains(statement.Orders, o => o.OrderIntentId == b.Intent.OrderIntentId);

        var result = account.Reconcile(statement, T0.AddMinutes(30));

        Assert.True(result.Clean);
        Assert.DoesNotContain("order:" + a.Intent.OrderIntentId.ToString("D"), Compared(account));
        Assert.Equal(w1, account.Reconciliations[^1].PreviousSuccessfulWatermark);
        Assert.Equal(1, account.Reconciliations[^1].RelevantOrderCount);

        // A's evidence is its immutable history and the earlier reconciliation's record and digests.
        Assert.Contains("order:" + a.Intent.OrderIntentId.ToString("D"), account.Audit.First(x => x.Kind == PaperAuditKind.Reconciled).Detail, StringComparison.Ordinal);
        Assert.Equal(64, account.Reconciliations[0].StatementDigest!.Length);
    }

    /// <summary>§11: relevance is by sequence - a settled order that changes after the watermark is compared again.</summary>
    [Fact]
    public void A_settled_order_that_changes_after_the_watermark_becomes_relevant_again()
    {
        var (account, a) = FilledA();
        account.Reconcile(Relevant(account), T0.AddMinutes(10));

        // The statement misreports A: compared (the statement names it), mismatched, and A moves to ReconciliationRequired.
        account.Reconcile(Agreeing(account, [a]) with { Orders = [new ExternalOrderRecord(a.Intent.OrderIntentId, 9m)] }, T0.AddMinutes(11));
        Assert.Equal(PaperOrderState.ReconciliationRequired, a.State);
        Assert.Contains(account.ReconciliationRelevantOrders(account.ReconciliationWatermark), o => o.Intent.OrderIntentId == a.Intent.OrderIntentId);

        // A statement that now omits A is not clean: A changed after the watermark, so it is required.
        var omitting = Agreeing(account, []);
        var result = account.ResolveReconciliation(omitting, T0.AddMinutes(12), "omits A");
        Assert.Contains(result.Items, i => i.Subject == "order:" + a.Intent.OrderIntentId.ToString("D") && i.Status == ReconciliationStatus.MissingExternal);

        // Including A resolves it; A is then relevant once more (its Resolved transition follows the watermark), then settles.
        Assert.True(account.ResolveReconciliation(Agreeing(account, [a]), T0.AddMinutes(13), "agrees").Clean);
        Assert.Equal(PaperOrderState.Resolved, a.State);
        Assert.Contains(account.ReconciliationRelevantOrders(account.ReconciliationWatermark), o => o.Intent.OrderIntentId == a.Intent.OrderIntentId);
        Assert.True(account.Reconcile(Relevant(account), T0.AddMinutes(14)).Clean);
        Assert.DoesNotContain(account.ReconciliationRelevantOrders(account.ReconciliationWatermark), o => o.Intent.OrderIntentId == a.Intent.OrderIntentId);
    }

    /// <summary>§8 / C: unsettled orders are always relevant; an external claim about a settled order is still compared; MissingInternal still found.</summary>
    [Fact]
    public void No_unresolved_order_or_external_claim_can_be_hidden_by_the_watermark()
    {
        var (account, a) = FilledA();
        var open = Admit(account, Intent("v2", B, "BBB", RiskSide.Buy, 50m, "k-open", T0.AddMinutes(3)), 100.1m, T0.AddMinutes(3));
        FillFrom(account, open, 100m, 20m, T0.AddMinutes(4)); // partially filled
        account.Reconcile(Relevant(account), T0.AddMinutes(10));

        // Unchanged since the watermark, but not settled: still relevant, and a statement omitting it is a mismatch.
        Assert.Equal(PaperOrderState.PartiallyFilled, open.State);
        Assert.Contains(account.ReconciliationRelevantOrders(account.ReconciliationWatermark), o => o == open);
        Assert.Contains(account.Reconcile(Agreeing(account, []), T0.AddMinutes(11)).Items, i => i.Status == ReconciliationStatus.MissingExternal);

        var (clean, settled) = FilledA();
        clean.Reconcile(Relevant(clean), T0.AddMinutes(10));

        var claim = clean.Reconcile(Agreeing(clean, []) with { Orders = [new ExternalOrderRecord(settled.Intent.OrderIntentId, 3m)] }, T0.AddMinutes(11));
        Assert.Contains(claim.Items, i => i.Status == ReconciliationStatus.QuantityMismatch);

        var (other, _) = FilledA();
        other.Reconcile(Relevant(other), T0.AddMinutes(10));
        var unknown = other.Reconcile(Agreeing(other, []) with { Orders = [new ExternalOrderRecord(Guid.Parse("5a5a5a5a-0000-0000-0000-000000000009"), 1m)] }, T0.AddMinutes(11));
        Assert.Contains(unknown.Items, i => i.Status == ReconciliationStatus.MissingInternal);
    }

    /// <summary>A reload refuses a V2 record that disagrees with its audit entry, and any record not matched one-to-one.</summary>
    [Fact]
    public void A_v2_record_that_disagrees_with_the_audit_cannot_load()
    {
        var (account, _) = FilledA();
        account.Reconcile(Relevant(account), T0.AddMinutes(10));
        account.Reconcile(Relevant(account) with { Cash = account.Cash.Add(M(1m)) }, T0.AddMinutes(11));
        var s = account.Snapshot();

        Assert.Equal(account.StateDigest(), PaperAccount.Rehydrate(s).StateDigest());

        PaperAccountSnapshot With(Func<PaperReconciliationRecord, PaperReconciliationRecord> change, int index) =>
            s with { Reconciliations = [.. s.Reconciliations.Select((r, i) => i == index ? change(r) : r)] };

        foreach (var tampered in new[]
        {
            With(r => r with { MatchedCount = r.MatchedCount + 1 }, 0),
            With(r => r with { MismatchCount = 0, Result = new ReconciliationResult([]) }, 1),
            With(r => r with { PreviousSuccessfulWatermark = 1 }, 1),
            With(r => r with { RelevantOrderCount = 7 }, 0),
            With(r => r with { PersistenceVersion = 3 }, 0),
            s with { Reconciliations = [s.Reconciliations[0]] },
            With(r => r with { PersistenceVersion = 1 }, 1),
        })
        {
            var refused = Assert.Throws<DomainRuleViolationException>(() => PaperAccount.Rehydrate(tampered));
            Assert.Equal("PaperAccount.RehydrationMismatch", refused.Rule);
        }
    }
}

/// <summary>PAPER-HARDENING-1A on a migration-17 database: atomic account + risk, V2 persistence, V1 compatibility, growth, the checker.</summary>
[Collection(nameof(SharedPostgresDatabase))]
public sealed class PaperHardening1ATests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PaperHardening1ATests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _fixture.ResetAsync();

    private AppDbContext Context(IWriteAuthorization authorization, TransactionFault? fault = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_fixture.ConnectionString, o => o.MaxBatchSize(1));

        if (fault is not null)
        {
            builder.AddInterceptors(fault);
        }

        return new AppDbContext(builder.Options, authorization);
    }

    private async Task<PaperSaveResult> SaveAsync(PaperAccount account, RecordedRiskAssessment? risk = null, TransactionFault? fault = null)
    {
        var authorization = new ScopedWriteAuthorization();
        await using var db = Context(authorization, fault);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(T0)))
        {
            return await new EfPaperAccountStore(db).SaveAsync(account, risk);
        }
    }

    private async Task<PaperAccount?> LoadAsync(string id)
    {
        await using var db = Context(new ScopedWriteAuthorization());

        return await new EfPaperAccountStore(db).LoadAsync(id);
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    private static readonly string[] Durable =
    [
        "paper_accounts", "paper_orders", "paper_order_transitions", "paper_fills", "paper_audit_entries", "paper_reconciliation_items", "paper_reconciliations",
        "risk_assessments", "risk_limit_results", "ledger_entries", "position_events",
    ];

    /// <summary>Every durable paper and risk table: row count and an order-independent content hash, plus the header.</summary>
    private async Task<string> DurableAsync()
    {
        var parts = new List<string>();

        foreach (var table in Durable)
        {
            await using var c = new NpgsqlConnection(_fixture.ConnectionString);
            await c.OpenAsync();
            await using var command = new NpgsqlCommand($"SELECT count(*)::text || ':' || md5(coalesce(string_agg(t::text, E'\\n' ORDER BY t::text), '')) FROM {table} t", c);
            parts.Add(table + "=" + await command.ExecuteScalarAsync());
        }

        return string.Join(';', parts);
    }

    /// <summary>An RK-1 assessment and the account audit entry that names it - the shape ControlledPaperRuntime produces.</summary>
    private static RecordedRiskAssessment Assess(PaperAccount account, string subject, DateTime at)
    {
        var assessment = new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), A, at, RiskDecision.Accepted,
        [
            new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 1001m, 50_000m, "USD", RiskReasonCode.None, "within"),
            new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 1001m, 60_000m, "USD", RiskReasonCode.None, "within the second"),
        ], "hardening@1", "p", "o", "m", "i");
        account.RecordDecision(PaperAuditKind.RiskAssessed, at, subject, "Accepted|assessment=" + assessment.AssessmentId.ToString("D") + "|policyDigest=p|digest=" + assessment.Digest());

        return new RecordedRiskAssessment(assessment, null);
    }

    /// <summary>A persisted funded account, then an uncommitted next step: an assessment, an admitted buy and a fill.</summary>
    private async Task<(PaperAccount Account, RecordedRiskAssessment Risk)> PendingAsync(string id)
    {
        var account = new PaperAccount(id, Usd);
        account.Fund(M(100_000m), T0);
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        var risk = Assess(account, "k-buy", T0.AddMinutes(1));
        var order = Admit(account, Intent(id, A, "AAA", RiskSide.Buy, 10m, "k-buy", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(account, order, 100m, 100m, T0.AddMinutes(2));

        return (account, risk);
    }

    public static TheoryData<string> FaultPoints() => new()
    {
        "before first SQL", "after account header SQL", "after order SQL", "after fill SQL", "after ledger SQL", "after position SQL",
        "before risk SQL", "after risk_assessment SQL", "after risk_limit_results SQL", "before COMMIT",
    };

    private static TransactionFault Fault(string point) => point switch
    {
        "before first SQL" => TransactionFault.BeforeFirstWrite(),
        "after account header SQL" => TransactionFault.After("paper_accounts"),
        "after order SQL" => TransactionFault.After("paper_orders"),
        "after fill SQL" => TransactionFault.After("paper_fills"),
        "after ledger SQL" => TransactionFault.After("ledger_entries"),
        "after position SQL" => TransactionFault.After("position_events"),
        "before risk SQL" => TransactionFault.Before("risk_assessments"),
        "after risk_assessment SQL" => TransactionFault.After("risk_assessments"),
        "after risk_limit_results SQL" => TransactionFault.After("risk_limit_results"),
        "before COMMIT" => TransactionFault.BeforeCommit(),
        _ => throw new ArgumentOutOfRangeException(nameof(point)),
    };

    /// <summary>§2-§3: a failure anywhere before COMMIT leaves nothing durable - neither the account step nor its assessment; the retry commits both once.</summary>
    [SkippableTheory]
    [MemberData(nameof(FaultPoints))]
    public async Task A_failure_before_commit_leaves_no_partial_effect_and_the_retry_commits_both_once(string point)
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (account, risk) = await PendingAsync("atomic");
        var before = await DurableAsync();
        var fault = Fault(point);

        await Assert.ThrowsAnyAsync<Exception>(() => SaveAsync(account, risk, fault));

        Assert.Equal(1, fault.Fired);
        Assert.Equal(before, await DurableAsync());
        Assert.Equal(0L, await CountAsync($"SELECT count(*) FROM risk_assessments WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'"));

        // The caller retries the identical unit: it commits once, with its assessment and both limit results.
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, risk)).Outcome);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM risk_assessments WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'"));
        Assert.Equal(2L, await CountAsync($"SELECT count(*) FROM risk_limit_results WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'"));
        Assert.Equal(account.StateDigestV2(), (await LoadAsync("atomic"))!.StateDigestV2());
        _output.WriteLine($"{point}: fired {fault.Describe()}, nothing durable, retry committed once");
    }

    /// <summary>§3 D / E: committed but the acknowledgement lost - both exist once, and the retry changes nothing.</summary>
    [SkippableFact]
    public async Task A_lost_acknowledgement_leaves_exactly_one_durable_effect_and_the_retry_is_idempotent()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (account, risk) = await PendingAsync("lost-ack");
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, risk)).Outcome);
        var committed = await DurableAsync();

        // The caller never saw the result and retries the same unit.
        Assert.Equal(PaperSaveOutcome.NothingToSave, (await SaveAsync(account, risk)).Outcome);
        Assert.Equal(committed, await DurableAsync());

        // A reloaded account retrying (as the runtime does) also changes nothing.
        Assert.Equal(PaperSaveOutcome.NothingToSave, (await SaveAsync((await LoadAsync("lost-ack"))!, risk)).Outcome);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM risk_assessments WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'"));
    }

    /// <summary>§3 F: a risk persistence constraint failure (the assessment id already stored) commits no part of the account step.</summary>
    [SkippableFact]
    public async Task A_risk_constraint_failure_commits_no_part_of_the_account()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (account, risk) = await PendingAsync("risk-constraint");

        await using (var db = Context(new ScopedWriteAuthorization()))
        {
            Assert.True(await new EfRiskAssessmentStore(db).AppendAsync(risk));
        }

        var before = await DurableAsync();
        var refused = await SaveAsync(account, risk);

        Assert.Equal(PaperSaveOutcome.ConcurrentWriteRejected, refused.Outcome);
        Assert.Contains("PK_risk_assessments", refused.Detail, StringComparison.Ordinal);
        Assert.Equal(before, await DurableAsync());
    }

    /// <summary>§25 on the runtime: the soak's BeforeRisk pattern (24 gaps in PAPER-SOAK-1 Layer B) now leaves 0 gaps after recovery.</summary>
    [SkippableFact]
    public async Task The_soak_fault_patterns_that_produced_risk_gaps_now_leave_none()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var latency = new AI.Investment.Tests.PaperSoak.SoakLatency();
        var workload = AI.Investment.Tests.PaperSoak.SoakWorkload.Generate("soak-hardening-gaps", 400, accountIndex: 300);
        var engine = new AI.Investment.Tests.PaperSoak.PaperSoakEngine(new DatabaseSoakHost(workload, latency, _fixture.ConnectionString!), workload, latency, _output.WriteLine);

        await engine.RunAsync(0, 400, AI.Investment.Tests.PaperSoak.SoakWorkload.Start.AddMinutes(-1));

        await using var db = Context(new ScopedWriteAuthorization());
        var report = await new RiskProjectionConsistencyChecker(db).CheckAsync(workload.AccountId, verifyLimitDigests: true);

        _output.WriteLine($"faults {engine.Counters.InjectedFaults} recovered {engine.Counters.FaultRecoveries} gaps {engine.Counters.RiskReadModelGaps} checker {report.State} {report.AuthoritativeAssessmentCount}/{report.ProjectionAssessmentCount}");
        Assert.Empty(engine.Counters.Unexpected);
        Assert.Empty(engine.Counters.InvariantFailures);
        Assert.True(engine.Counters.InjectedFaults > 0);
        Assert.Equal(engine.Counters.InjectedFaults, engine.Counters.FaultRecoveries);
        Assert.Equal(0, engine.Counters.RiskReadModelGaps);
        Assert.Equal((RiskProjectionConsistency.Healthy, 0L, 0L, 0L), (report.State, report.MissingAssessmentRows, report.AssessmentDigestMismatches, report.MissingLimitResults));
        Assert.Equal(report.AuthoritativeAssessmentCount, report.ProjectionAssessmentCount);
    }

    /// <summary>§4-§5: the checker finds each kind of gap, repairs nothing, and the dashboard surfaces it read-only.</summary>
    [SkippableFact]
    public async Task The_checker_detects_every_gap_kind_repairs_nothing_and_the_dashboard_surfaces_it()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (account, risk) = await PendingAsync("checker");
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, risk)).Outcome);
        var second = Assess(account, "k-second", T0.AddMinutes(5));
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, second)).Outcome);

        async Task<RiskProjectionConsistency> CheckAsync(string? id, bool verify = true)
        {
            await using var db = Context(new ScopedWriteAuthorization());

            return await new RiskProjectionConsistencyChecker(db).CheckAsync(id, verify);
        }

        Assert.Equal((RiskProjectionConsistency.Healthy, 2L, 2L), ((await CheckAsync("checker")).State, (await CheckAsync("checker")).AuthoritativeAssessmentCount, (await CheckAsync(null)).ProjectionAssessmentCount));

        // A limit result altered: found only by the digest rebuild.
        await ExecuteAsync($"UPDATE risk_limit_results SET limit_value = 1 WHERE assessment_id = '{second.Assessment.AssessmentId:D}' AND ordinal = 1");
        Assert.Equal(1L, (await CheckAsync("checker")).MissingLimitResults);
        Assert.Equal(0L, (await CheckAsync("checker", verify: false)).MissingLimitResults);

        // Its limit results gone: found by both.
        await ExecuteAsync($"DELETE FROM risk_limit_results WHERE assessment_id = '{second.Assessment.AssessmentId:D}'");
        Assert.Equal(1L, (await CheckAsync("checker", verify: false)).MissingLimitResults);

        // A stored digest that is not the audit's.
        await ExecuteAsync($"UPDATE risk_assessments SET assessment_digest = repeat('0', 64) WHERE assessment_id = '{second.Assessment.AssessmentId:D}'");
        Assert.Equal(1L, (await CheckAsync("checker")).AssessmentDigestMismatches);

        // A missing assessment: detected and named, never rebuilt (its limit results are not in the audit).
        var durable = await DurableAsync();
        await ExecuteAsync($"DELETE FROM risk_limit_results WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'; DELETE FROM risk_assessments WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'");
        var missing = await CheckAsync("checker");
        Assert.Equal((RiskProjectionConsistency.GapDetected, 1L, RiskProjectionConsistency.RepairRequiresSourceEvidence), (missing.State, missing.MissingAssessmentRows, missing.RepairStatus));
        Assert.Equal([risk.Assessment.AssessmentId], missing.MissingAssessmentIds);

        // An unexpected row (named by no audit) and an orphan limit row: global scope.
        await using (var db = Context(new ScopedWriteAuthorization()))
        {
            Assert.True(await new EfRiskAssessmentStore(db).AppendAsync(new RecordedRiskAssessment(new RiskAssessment(Guid.NewGuid(), Guid.NewGuid(), A, T0, RiskDecision.Accepted,
                [new LimitCheckResult(LimitKind.MaxPositionSize, LimitCheckStatus.Pass, 1m, 2m, "USD", RiskReasonCode.None, "x")], "stray@1", "p", "o", "m", "i"), null)));
        }

        var global = await CheckAsync(null);
        Assert.Equal(1L, global.UnexpectedAssessmentRows);
        Assert.Equal(0L, (await CheckAsync("checker")).UnexpectedAssessmentRows);

        // The checker changed nothing it read.
        var afterChecks = await DurableAsync();
        await CheckAsync(null);
        Assert.Equal(afterChecks, await DurableAsync());
        Assert.NotEqual(durable, afterChecks);
    }

    /// <summary>§26 / §28: an assessment the audit names but the read model lacks is surfaced on the dashboard - GapDetected and a blocker - and nothing is written.</summary>
    [SkippableFact]
    public async Task The_dashboard_surfaces_a_missing_assessment_read_only()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var (account, risk) = await PendingAsync("checker");
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, risk)).Outcome);
        var second = Assess(account, "k-second", T0.AddMinutes(5));
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, second)).Outcome);

        async Task<(RiskPanelView Panel, OperationalStatusView Status)> DashboardAsync()
        {
            await using var reader = Context(new ScopedWriteAuthorization());
            var observatory = new OperationsObservatory(new Disengaged(), new EfPaperExecutionStateSource(reader, new EfPaperAccountStore(reader),
                    Options.Create(new PaperPersistenceOptions { ObservedAccountId = "checker" })),
                new EfRiskAssessmentSource(reader), new FixedClock(T0), new RuntimeEnvironmentNotDeclared());

            return (await observatory.ReadRiskAsync(), await observatory.ReadStatusAsync());
        }

        var healthy = await DashboardAsync();
        Assert.Equal(RiskProjectionConsistency.Healthy, healthy.Panel.Consistency.State);
        Assert.DoesNotContain(healthy.Status.Blockers, b => b.Code == "RiskProjectionGapDetected");

        await ExecuteAsync($"DELETE FROM risk_limit_results WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'; DELETE FROM risk_assessments WHERE assessment_id = '{risk.Assessment.AssessmentId:D}'");
        var afterChecks = await DurableAsync();
        var (panel, status) = await DashboardAsync();

        Assert.Equal(RiskProjectionConsistency.GapDetected, panel.Consistency.State);
        Assert.Equal(1L, panel.Consistency.MissingAssessmentRows);
        Assert.Contains(status.Blockers, b => b.Code == "RiskProjectionGapDetected" && b.Detail.Contains(RiskProjectionConsistency.RepairRequiresSourceEvidence, StringComparison.Ordinal));
        Assert.Equal(afterChecks, await DurableAsync());
    }

    /// <summary>§7, §12, §13: V2 records persist and reload exactly; V1 records stay readable beside them; tampering a summary row refuses the load.</summary>
    [SkippableFact]
    public async Task V2_records_round_trip_beside_v1_records_and_a_tampered_summary_cannot_load()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        // A legacy-shaped account: its first reconciliation is a V1 record (every comparison), as before this stage.
        var live = new PaperAccount("v1v2", Usd);
        live.Fund(M(100_000m), T0);
        var a = Admit(live, Intent("v1v2", A, "AAA", RiskSide.Buy, 10m, "k-a", T0.AddMinutes(1)), 100.1m, T0.AddMinutes(1));
        FillFrom(live, a, 100m, 100m, T0.AddMinutes(2));
        var full = live.Reconcile(new ExternalStatement([new ExternalOrderRecord(a.Intent.OrderIntentId, 10m)], [new ExternalPositionRecord(A, 10m)], live.Cash), T0.AddMinutes(3));
        var s = live.Snapshot();
        // PAPER-HARDENING-1B: a full-history @2 account carrying the legacy-shaped (V1) reconciliation record.
        var legacy = PaperTestHistory.ReloadV2(s with { Reconciliations = [new PaperReconciliationRecord(s.Reconciliations[0].Sequence, s.Reconciliations[0].AtUtc, full)] });

        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(legacy)).Outcome);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM paper_reconciliations"));
        Assert.Equal(3L, await CountAsync("SELECT count(*) FROM paper_reconciliation_items WHERE account_id = 'v1v2'"));

        var reloaded = (await LoadAsync("v1v2"))!;
        Assert.Equal(1, Assert.Single(reloaded.Reconciliations).PersistenceVersion);

        // The V1 clean record is the watermark: a settled A need not be listed in the next (V2) statement.
        var b = Admit(reloaded, Intent("v1v2", B, "BBB", RiskSide.Buy, 5m, "k-b", T0.AddMinutes(4)), 100.1m, T0.AddMinutes(4));
        FillFrom(reloaded, b, 100m, 100m, T0.AddMinutes(5));
        Assert.True(reloaded.Reconcile(new ExternalStatement([new ExternalOrderRecord(b.Intent.OrderIntentId, 5m)],
            [new ExternalPositionRecord(A, 10m), new ExternalPositionRecord(B, 5m)], reloaded.Cash), T0.AddMinutes(6)).Clean);
        reloaded.Reconcile(new ExternalStatement([], [new ExternalPositionRecord(A, 10m), new ExternalPositionRecord(B, 5m)], reloaded.Cash.Add(M(1m))), T0.AddMinutes(7));
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(reloaded)).Outcome);

        // V2: one summary per reconciliation; items only for exceptions (the cash mismatch); the V1 items untouched.
        Assert.Equal(2L, await CountAsync("SELECT count(*) FROM paper_reconciliations"));
        Assert.Equal(3L + 1L, await CountAsync("SELECT count(*) FROM paper_reconciliation_items WHERE account_id = 'v1v2'"));

        var again = (await LoadAsync("v1v2"))!;
        Assert.Equal([1, 2, 2], again.Reconciliations.Select(r => r.PersistenceVersion));
        Assert.Equal(reloaded.Reconciliations, again.Reconciliations, new RecordComparer());
        Assert.Equal(reloaded.StateDigestV2(), again.StateDigestV2());
        Assert.Equal(again.Reconciliations[1].Sequence, again.ReconciliationWatermark);

        // Tampering with a summary (or deleting it, so the exception items would read as a V1 record) refuses the load.
        foreach (var tamper in new[]
        {
            "UPDATE paper_reconciliations SET matched_count = matched_count + 1 WHERE account_id = 'v1v2' AND status = 'Matched'",
            "DELETE FROM paper_reconciliations WHERE account_id = 'v1v2' AND status = 'Mismatched'",
        })
        {
            await using var c = new NpgsqlConnection(_fixture.ConnectionString);
            await c.OpenAsync();
            await using var transaction = await c.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(tamper, c, transaction))
            {
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(c).Options, new ScopedWriteAuthorization()))
            {
                await db.Database.UseTransactionAsync(transaction);
                // PAPER-HARDENING-1B: the @2 load fails closed - the tail does not reproduce the header (PaperAccountTailInconsistent).
                var refused = await Assert.ThrowsAsync<PaperAccountUnavailableException>(() => new EfPaperAccountStore(db).LoadAsync("v1v2"));
                Assert.Equal(PaperAccountUnavailableException.TailInconsistent, refused.Status);
            }

            await transaction.RollbackAsync();
        }
    }

    /// <summary>§14: measured growth - V1 would store orders x cycles; V2 stores one summary per cycle plus only the exceptions.</summary>
    [SkippableFact]
    public async Task Reconciliation_growth_is_bounded_by_cycles_and_exceptions_not_orders_times_cycles()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        const int Orders = 120;
        const int MismatchEvery = 10;
        var account = new PaperAccount("growth", Usd);
        account.Fund(M(1_000_000m), T0);
        var v1Items = 0L;
        var mismatches = 0;

        for (var i = 0; i < Orders; i++)
        {
            var at = T0.AddMinutes(1 + (i * 3));
            var order = Admit(account, Intent("growth", i % 2 == 0 ? A : B, "X", RiskSide.Buy, 1m, "g-" + i, at), 100.1m, at);
            FillFrom(account, order, 100m, 100m, at.AddMinutes(1));

            var relevant = account.ReconciliationRelevantOrders(account.ReconciliationWatermark);
            var statement = new ExternalStatement([.. relevant.Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                [.. account.Positions.Positions.Where(p => p.Quantity > 0m).Select(p => new ExternalPositionRecord(p.SecurityId!.Value, p.Quantity))],
                i % MismatchEvery == MismatchEvery - 1 ? account.Cash.Add(M(1m)) : account.Cash);

            // What V1 would have stored: one item per order the account has ever held, per position, and cash.
            v1Items += account.Orders.Count + account.Positions.Positions.Count(p => p.Quantity > 0m) + 1;
            var result = account.Reconcile(statement, at.AddMinutes(2));

            if (!result.Clean)
            {
                mismatches++;
                account.ResolveReconciliation(statement with { Cash = account.Cash }, at.AddMinutes(2).AddSeconds(30), "agrees");
                v1Items += account.Orders.Count + account.Positions.Positions.Count(p => p.Quantity > 0m) + 1;
            }

            if (i % 20 == 19)
            {
                Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);
            }
        }

        var cycles = await CountAsync("SELECT count(*) FROM paper_reconciliations WHERE account_id = 'growth'");
        var items = await CountAsync("SELECT count(*) FROM paper_reconciliation_items WHERE account_id = 'growth'");
        var maxRelevant = await CountAsync("SELECT max(relevant_order_count) FROM paper_reconciliations WHERE account_id = 'growth'");

        _output.WriteLine($"orders {Orders}; reconciliation records {cycles}; mismatches {mismatches}; V1 items (theoretical) {v1Items}; V2 summary rows {cycles} + exception items {items} = {cycles + items}; max relevant orders per cycle {maxRelevant}");

        Assert.Equal(Orders + mismatches, cycles);
        Assert.Equal(mismatches, items);
        Assert.True(maxRelevant <= 2, "the relevant set stays the orders changed since the watermark");
        Assert.True(cycles + items < v1Items / 20, $"V2 rows {cycles + items} vs V1 {v1Items}");
        Assert.Equal(account.StateDigestV2(), (await LoadAsync("growth"))!.StateDigestV2());
    }

    /// <summary>§27: the PAPER-SOAK-1 REPEATABLE READ load still holds with V2 records and atomic risk.</summary>
    [SkippableFact]
    public async Task A_reader_never_sees_a_torn_account_while_atomic_v2_writes_commit()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        var account = new PaperAccount("torn-v2", Usd);
        account.Fund(M(1_000_000m), T0);
        Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account)).Outcome);

        using var stop = new CancellationTokenSource();
        var loads = 0;
        var failures = new List<string>();
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Assert.NotNull(await LoadAsync("torn-v2"));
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

        for (var i = 0; i < 80; i++)
        {
            var at = T0.AddMinutes(1 + (i * 2));
            var risk = Assess(account, "t-" + i, at);
            var order = Admit(account, Intent("torn-v2", A, "AAA", RiskSide.Buy, 3m, "t-" + i, at), 100.1m, at);
            FillFrom(account, order, 100m, 3m, at);
            account.Reconcile(new ExternalStatement([.. account.ReconciliationRelevantOrders(account.ReconciliationWatermark).Select(o => new ExternalOrderRecord(o.Intent.OrderIntentId, o.FilledQuantity))],
                [new ExternalPositionRecord(A, account.Held(A))], account.Cash), at.AddSeconds(30));
            Assert.Equal(PaperSaveOutcome.Saved, (await SaveAsync(account, risk)).Outcome);
        }

        await stop.CancelAsync();
        await reader;

        Assert.True(loads > 20, "the reader ran " + loads + " loads");
        Assert.Empty(failures);
    }

    private sealed class RecordComparer : IEqualityComparer<PaperReconciliationRecord>
    {
        public bool Equals(PaperReconciliationRecord? x, PaperReconciliationRecord? y) =>
            x is not null && y is not null && x with { Result = new ReconciliationResult([]) } == y with { Result = new ReconciliationResult([]) }
            && x.Result.Items.SequenceEqual(y.Result.Items);

        public int GetHashCode(PaperReconciliationRecord obj) => obj.Sequence.GetHashCode();
    }

    private sealed class Disengaged : IKillSwitch
    {
        public Task<KillSwitchState> ReadAsync(Capability? capability = null, CancellationToken cancellationToken = default) => Task.FromResult(KillSwitchState.Disengaged);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }
}
