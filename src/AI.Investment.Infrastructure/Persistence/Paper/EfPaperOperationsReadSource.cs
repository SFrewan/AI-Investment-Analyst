using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Execution;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-HARDENING-1B (ADR §15): the dashboard's paper view, built from bounded persisted queries - never by rebuilding the
/// account's full history.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>summary and positions: an @2 account's newest valid snapshot plus its tail (the same bounded fold the runtime uses);
/// an @1 account (read-only until its transition) folds its ledger and positions in keyset chunks - bounded memory, no
/// aggregate;</item>
/// <item>the latest 200 orders (<c>ix_paper_orders_account_created</c>) with their transitions; the latest 200 fills
/// (<c>ix_paper_fills_account_filled</c>); the latest 200 audit rows (primary key, descending);</item>
/// <item>the latest reconciliation (V1 or V2) with its exceptions, the successful watermark, and the orders awaiting
/// reconciliation (<c>ix_paper_orders_account_active</c>).</item>
/// </list>
/// One REPEATABLE READ snapshot, read only. No command exists here; the Dashboard project still has no DbContext.
/// </remarks>
public sealed class EfPaperOperationsReadSource : IPaperOperationsReadSource
{
    private readonly AppDbContext _db;
    private readonly IOptions<PaperPersistenceOptions> _options;
    private readonly ExecutionMode _mode;

    public EfPaperOperationsReadSource(AppDbContext db, IOptions<PaperPersistenceOptions> options, ControlledPaperRuntimeOptions runtime)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(runtime);
        _mode = runtime.Mode == ExecutionMode.Paper ? ExecutionMode.Paper : ExecutionMode.Disabled;
    }

    public async Task<PaperOperationsRead> ReadAsync(KillSwitchState killSwitch, DateTime projectedAtUtc, CancellationToken cancellationToken = default)
    {
        var accountId = _options.Value.ObservedAccountId;

        if (string.IsNullOrWhiteSpace(accountId))
        {
            return PaperOperationsRead.NotConfigured;
        }

        if (!await PaperPersistenceMigration.IsDeployedAsync(_db, cancellationToken).ConfigureAwait(false))
        {
            return new(PaperPersistenceState.SchemaNotDeployed, null);
        }

        var owned = _db.Database.CurrentTransaction is null;
        await using var transaction = owned ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false) : null;

        try
        {
            var view = await ReadConsistentAsync(accountId.Trim(), killSwitch, projectedAtUtc, cancellationToken).ConfigureAwait(false);

            return view is null ? new(PaperPersistenceState.NoAccount, null) : new(PaperPersistenceState.Persisted, view);
        }
        catch (PaperAccountUnavailableException)
        {
            return new(PaperPersistenceState.HistoryUnavailable, null);
        }
        catch (PaperHistoryTooLargeException)
        {
            return new(PaperPersistenceState.TooLargeToProject, null);
        }
    }

    private async Task<PaperOperationsView?> ReadConsistentAsync(string id, KillSwitchState killSwitch, DateTime projectedAtUtc, CancellationToken cancellationToken)
    {
        var max = OperationsObservatory.MaxRows;
        var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);

        if (header is null)
        {
            return null;
        }

        // ---- the summary: bounded fold ------------------------------------------------------------------------------
        PaperRunningState state;

        if (header.DigestVersion == PaperDigestV2.DigestVersion)
        {
            var account = await new EfPaperAccountStore(_db).LoadAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("the account vanished inside one snapshot");
            state = account.RunningState();
        }
        else
        {
            if (header.Sequence > EfPaperAccountStore.MaxV1RehydrationSequence)
            {
                throw new PaperHistoryTooLargeException(id, header.Sequence);
            }

            state = (await new PaperHistoryScanner(_db).ScanAsync(header, new PaperScanOptions(true, false, new HashSet<long>(), new HashSet<long>()), cancellationToken)
                .ConfigureAwait(false)).State!;
        }

        var currency = Currency.Create(header.Currency);
        var cash = state.Balance(LedgerAccount.Cash).Amount;
        var atCost = state.Balance(LedgerAccount.Positions).Amount;
        var fees = state.Balance(LedgerAccount.Fees).Amount;
        var realised = state.Positions.Sum(p => p.RealisedPnL);

        // ---- active orders: reservation and awaiting reconciliation (the active index) ----------------------------------
        var active = await _db.PaperOrders.AsNoTracking()
            .Where(o => o.AccountId == id && o.State != "Filled" && o.State != "Cancelled" && o.State != "Rejected" && o.State != "Expired" && o.State != "Resolved")
            .Select(o => new { o.Side, o.State, o.ReservationPrice, o.RemainingQuantity, o.NeedsReconciliation })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var reserved = active.Where(o => o.Side == nameof(Domain.Risk.RiskSide.Buy) && o.State is nameof(PaperOrderState.Submitted) or nameof(PaperOrderState.PartiallyFilled))
            .Aggregate(Money.Zero(currency), (sum, o) => sum.Add(Money.Create(o.ReservationPrice, currency).MultiplyBy(o.RemainingQuantity))).Amount;
        var awaiting = active.Count(o => o.NeedsReconciliation);

        // ---- the latest orders, fills and audit rows ----------------------------------------------------------------------
        var orders = await _db.PaperOrders.AsNoTracking().Where(o => o.AccountId == id)
            .OrderByDescending(o => o.CreatedAtUtc).ThenBy(o => o.OrderIntentId).Take(max)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var orderIds = orders.Select(o => o.OrderIntentId).ToList();
        var transitions = (await _db.PaperOrderTransitions.AsNoTracking().Where(t => orderIds.Contains(t.OrderIntentId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(t => t.OrderIntentId);
        var fillCounts = (await _db.PaperFills.AsNoTracking().Where(f => orderIds.Contains(f.OrderIntentId)).GroupBy(f => f.OrderIntentId)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(g => g.Key, g => g.Count);

        var fills = await _db.PaperFills.AsNoTracking().Where(f => f.AccountId == id)
            .OrderByDescending(f => f.FilledAtUtc).ThenBy(f => f.OrderIntentId).ThenByDescending(f => f.FillNumber).Take(max)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var audit = (await _db.PaperAuditEntries.AsNoTracking().Where(a => a.AccountId == id).OrderByDescending(a => a.Sequence).Take(max)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).OrderBy(a => a.Sequence).ToList();

        // ---- the latest reconciliation ------------------------------------------------------------------------------------
        var lastSummary = await _db.PaperReconciliations.AsNoTracking().Where(r => r.AccountId == id).OrderByDescending(r => r.Sequence)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var lastItemSequence = await _db.PaperReconciliationItems.AsNoTracking().Where(r => r.AccountId == id)
            .MaxAsync(r => (long?)r.Sequence, cancellationToken).ConfigureAwait(false);
        var lastSequence = new[] { lastSummary?.Sequence, lastItemSequence }.Max();

        PaperReconciliationRecord? last = null;
        IReadOnlyList<ReconciliationItemView> reconciled = [];

        if (lastSequence is { } ls)
        {
            var items = await _db.PaperReconciliationItems.AsNoTracking().Where(r => r.AccountId == id && r.Sequence == ls)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            last = PaperRecordMapping.Reconciliations(lastSummary?.Sequence == ls ? [lastSummary] : [], items).Single();

            if (last.PersistenceVersion == 2)
            {
                var entry = await _db.PaperAuditEntries.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id && a.Sequence == ls, cancellationToken).ConfigureAwait(false);
                reconciled = OperationsObservatory.ParseReconciliation(entry?.Detail ?? string.Empty);
            }
            else
            {
                reconciled = [.. last.Result.Items.Select(i => new ReconciliationItemView(i.Subject, i.Status.ToString()))];
            }
        }

        var byOrder = OperationsObservatory.OrderStatuses(reconciled);
        var accountState = Enum.Parse<AccountExecutionState>(header.State);

        return new PaperOperationsView(
            projectedAtUtc,
            nameof(PaperPersistenceState.Persisted),
            Configured: true,
            _mode.ToString(),
            accountState.ToString(),
            killSwitch.ToString(),
            new PaperAccountView(id, currency.ToString(), cash, reserved, atCost, cash + atCost, realised, fees, realised - fees, accountState.ToString(), header.ReconciliationRequired),
            [.. orders.Select(o => new PaperOrderView(
                o.OrderIntentId, o.ProposalId, o.SecurityId, o.DisplayInstrument, o.Side, o.Quantity, o.FilledQuantity, o.RemainingQuantity, o.OrderType, o.LimitPrice,
                o.TimeInForce, o.State, o.CreatedAtUtc, o.RiskAssessmentId, o.PolicyDecisionId, o.ExecutionMode, OperationsObservatory.KeyDigest(o.IdempotencyKey),
                o.State switch
                {
                    nameof(PaperOrderState.Ambiguous) => "Ambiguous",
                    nameof(PaperOrderState.ReconciliationRequired) => "ReconciliationRequired",
                    _ => byOrder.GetValueOrDefault(o.OrderIntentId.ToString("D"), "NotReconciled"),
                },
                fillCounts.GetValueOrDefault(o.OrderIntentId),
                [.. transitions[o.OrderIntentId].OrderBy(t => t.Sequence).Select(t => new PaperTransitionView(t.Sequence, t.FromState, t.ToState, t.AtUtc, t.Reason))]))],
            [.. state.Positions.Where(p => p.Quantity > 0m).Select(p =>
            {
                var position = p.Restore();

                return new PaperPositionView(p.SecurityId, p.Instrument, p.Quantity, position.AverageCost?.Amount, p.CostBasis, p.RealisedPnL, null, "Resolved");
            })],
            [],
            [.. fills.Select(f => new PaperFillView(f.FillId, f.OrderIntentId, f.SecurityId, f.Side, f.Quantity, f.ReferencePrice, f.Price, f.SlippageModel, f.Fees, f.FeeModel,
                f.FilledAtUtc, f.FillNumber, f.FillPolicyVersion, f.MarketSnapshotDigest))],
            new PaperReconciliationView(
                header.ReconciliationRequired || awaiting > 0 ? "ReconciliationRequired"
                    : last is null ? "NotReconciled"
                    : reconciled.All(i => i.Status == nameof(ReconciliationStatus.Matched)) ? "Matched"
                    : "ReconciliationRequired",
                header.ReconciliationRequired,
                awaiting,
                last?.AtUtc,
                reconciled)
            {
                Summary = last is null ? null : new PaperReconciliationSummaryView(
                    last.PersistenceVersion,
                    last.Kind.ToString(),
                    last.Successful ? "Matched" : "Mismatched",
                    state.ReconciliationWatermark,
                    last.PreviousSuccessfulWatermark,
                    last.ComparedThroughSequence,
                    last.PersistenceVersion == 2 ? last.RelevantOrderCount : reconciled.Count(i => i.Subject.StartsWith("order:", StringComparison.Ordinal)),
                    last.PersistenceVersion == 2 ? last.MatchedCount : reconciled.Count(i => i.Status == nameof(ReconciliationStatus.Matched)),
                    last.PersistenceVersion == 2 ? last.MismatchCount : reconciled.Count(i => i.Status != nameof(ReconciliationStatus.Matched)),
                    last.StatementDigest),
                Exceptions = last is null ? [] : [.. last.Result.Items.Where(i => i.Status != ReconciliationStatus.Matched).Take(max)
                    .Select(i => new ReconciliationExceptionView(i.Subject, i.Status.ToString(), i.Detail))],
            },
            [.. audit.Select(e => new PaperAuditView(e.Sequence, e.AtUtc, e.Kind, e.Subject, e.Detail))],
            header.DigestVersion == PaperDigestV2.DigestVersion ? header.StateDigestV2 : header.StateDigest,
            header.DigestVersion == PaperDigestV2.DigestVersion ? header.DigestV2Commitment : header.AuditDigest);
    }
}
