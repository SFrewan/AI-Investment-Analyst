using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Execution.History;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>What one full scan recomputed, from genesis, over the authoritative rows.</summary>
public sealed record PaperHistoryScan(
    string AccountId,
    long Sequence,
    long LedgerEntryCount,
    string HistoryHead,
    string LedgerHead,
    IReadOnlyDictionary<long, string> HistoryHeads,
    IReadOnlyDictionary<long, string> LedgerHeads,
    PaperRunningState? State,
    string? V1StateDigest,
    string? V1AuditDigest,
    PaperV1RecordCounts Counts)
{
    public string Commitment => PaperDigestV2.Commitment(HistoryHead, Sequence, LedgerHead, LedgerEntryCount);
}

/// <summary>The authoritative record counts at a scan (the transition anchor keeps them as evidence).</summary>
public sealed record PaperV1RecordCounts(long Orders, long Transitions, long Fills, long Audit, long Ledger, long PositionEvents, long Reconciliations);

/// <summary>What a scan computes besides the two chains.</summary>
public sealed record PaperScanOptions(bool BuildState, bool VerifyV1, IReadOnlySet<long> HistoryCheckpoints, IReadOnlySet<long> LedgerCheckpoints)
{
    public static PaperScanOptions ChainsOnly { get; } = new(false, false, new HashSet<long>(), new HashSet<long>());
}

/// <summary>
/// PAPER-HARDENING-1B: the operator-side full-history scan (transition, deep verifier, rebuild). It reads the authoritative
/// rows in keyset-paginated chunks - by sequence, by ledger ordinal, by position replay order and by order creation - and
/// never materialises the history in one list, nor uses OFFSET.
/// </summary>
/// <remarks>
/// It recomputes the @2 history and ledger chains from genesis, optionally the running state, and optionally every @1
/// rehydration check and the <c>paper-account-state@1</c>/<c>-audit@1</c> digests (line by line, through the same line
/// definitions the aggregate uses). It runs inside the caller's transaction and writes nothing.
/// </remarks>
public sealed class PaperHistoryScanner
{
    public const int DefaultChunkSize = 2_000;

    private readonly AppDbContext _db;
    private readonly int _chunk;
    private readonly Func<string, Task>? _progress;

    public PaperHistoryScanner(AppDbContext db, int chunkSize = DefaultChunkSize, Func<string, Task>? progress = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _chunk = chunkSize > 0 ? chunkSize : throw new ArgumentOutOfRangeException(nameof(chunkSize));
        _progress = progress;
    }

    /// <summary>The largest single chunk read by any pass (instrumentation for the bounded-memory proof).</summary>
    public int LargestChunk { get; private set; }

    public async Task<PaperHistoryScan> ScanAsync(PaperAccountRecord header, PaperScanOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(options);

        var id = header.AccountId;
        var currency = Currency.Create(header.Currency);
        var counts = await CountsAsync(id, cancellationToken).ConfigureAwait(false);

        await CheckBoundsAsync(header, cancellationToken).ConfigureAwait(false);

        // ---- pass 1: the history chain by sequence; audit@1; reconciliation records and the watermark -----------------
        using var audit = options.VerifyV1 ? new SemanticDigestAccumulator(PaperV1Digests.AuditSchema, counts.Audit) : null;
        var history = new PaperHistoryChain(id);
        var historyHeads = new Dictionary<long, string>();
        long? watermark = null;
        long reconciliations = 0;

        if (options.HistoryCheckpoints.Contains(0))
        {
            historyHeads[0] = history.HeadHex;
        }

        for (var after = 0L; after < header.Sequence; after += _chunk)
        {
            var through = Math.Min(after + _chunk, header.Sequence);
            var chunk = await SequenceChunkAsync(id, after, through, cancellationToken).ConfigureAwait(false);

            foreach (var (sequence, record, entry, reconciliation) in chunk)
            {
                history.Append(sequence, record);

                if (options.HistoryCheckpoints.Contains(sequence))
                {
                    historyHeads[sequence] = history.HeadHex;
                }

                if (entry is not null)
                {
                    audit?.Add(PaperV1Digests.AuditLine(entry));
                }

                if (reconciliation is not null)
                {
                    reconciliations++;
                    watermark = PaperAccount.VerifyReconciliationRecord(entry!, reconciliation, watermark);
                }
            }

            await Progress($"sequence {through}/{header.Sequence}").ConfigureAwait(false);
        }

        if (history.Sequence != header.Sequence)
        {
            throw Inconsistent(id, $"the history chain ends at {history.Sequence}, the header at {header.Sequence}");
        }

        // ---- pass 2: the ledger chain by ordinal; balances; realised losses ----------------------------------------------
        var ledger = new PaperLedgerChain(id);
        var ledgerHeads = new Dictionary<long, string>();
        var balances = new Dictionary<LedgerAccount, Money>();
        var losses = new DayTotal();
        DateTime? lastLoss = null;

        if (options.LedgerCheckpoints.Contains(0))
        {
            ledgerHeads[0] = ledger.HeadHex;
        }

        await LedgerAsync(id, header.LedgerEntryCount, (ordinal, e) =>
        {
            ledger.Append(ordinal, PaperHistoryEncoding.Ledger(id, ordinal, e));

            if (options.LedgerCheckpoints.Contains(ordinal + 1))
            {
                ledgerHeads[ordinal + 1] = ledger.HeadHex;
            }

            Accumulate(balances, e.Debit, e.EffectOn(e.Debit));
            Accumulate(balances, e.Credit, e.EffectOn(e.Credit));

            if (e.Debit == LedgerAccount.RealisedLosses)
            {
                losses.Add(e.OccurredAtUtc, e.Amount.Amount);
                lastLoss = lastLoss is null || e.OccurredAtUtc > lastLoss ? e.OccurredAtUtc : lastLoss;
            }
        }, cancellationToken).ConfigureAwait(false);

        if (ledger.Count != header.LedgerEntryCount)
        {
            throw Inconsistent(id, $"the ledger chain ends at {ledger.Count}, the header at {header.LedgerEntryCount}");
        }

        if (!options.BuildState && !options.VerifyV1)
        {
            return new PaperHistoryScan(id, header.Sequence, header.LedgerEntryCount, history.HeadHex, ledger.HeadHex, historyHeads, ledgerHeads, null, null, null, counts);
        }

        // ---- pass 3: positions in replay order (time, then sequence), exactly PositionCalculator's fold ------------------
        var positions = new List<Position>();
        PositionOrderBoundary? boundary = null;
        var notional = new DayTotal();

        await PositionsInReplayOrderAsync(id, header.Sequence, events =>
        {
            positions = [.. PositionCalculator.ResumeBySecurity(positions, boundary, events).Positions];
            boundary = PositionCalculator.LastInReplayOrder(events, boundary);

            foreach (var e in events)
            {
                notional.Add(e.OccurredAtUtc, e.Notional.Amount);
            }
        }, cancellationToken).ConfigureAwait(false);

        var cash = Balance(balances, LedgerAccount.Cash, currency);
        var atCost = Balance(balances, LedgerAccount.Positions, currency);
        var fees = Balance(balances, LedgerAccount.Fees, currency);
        var realised = positions.Aggregate(Money.Zero(currency), (sum, p) => sum.Add(p.RealisedPnL));

        // ---- pass 4: orders - active ones for the running state; every one, twice, for the @1 digest --------------------
        var active = new List<PaperActiveOrderState>();
        string? v1State = null;

        if (options.VerifyV1)
        {
            using var state = new SemanticDigestAccumulator(PaperV1Digests.StateSchema, 7 + positions.Count + counts.Orders + counts.Fills + counts.Ledger);

            foreach (var line in PaperV1Digests.HeaderLines(id, Enum.Parse<AccountExecutionState>(header.State), header.ReconciliationRequired, cash, atCost, fees, realised))
            {
                state.Add(line);
            }

            foreach (var p in positions)
            {
                state.Add(PaperV1Digests.PositionLine(p));
            }

            await OrdersAsync(id, order =>
            {
                var restored = PaperAccount.VerifyStoredOrder(id, order);
                state.Add(PaperV1Digests.OrderLine(order.OrderIntentId, restored.State, restored.FilledQuantity));

                if (!restored.IsSettled)
                {
                    active.Add(Active(restored));
                }
            }, cancellationToken).ConfigureAwait(false);

            await OrdersAsync(id, order =>
            {
                foreach (var f in order.Fills)
                {
                    state.Add(PaperV1Digests.FillLine(f));
                }
            }, cancellationToken).ConfigureAwait(false);

            await LedgerAsync(id, header.LedgerEntryCount, (_, e) => state.Add(PaperV1Digests.LedgerLine(e)), cancellationToken).ConfigureAwait(false);

            v1State = state.Finish();
        }
        else
        {
            active.AddRange(await ActiveOrdersAsync(id, cancellationToken).ConfigureAwait(false));
        }

        PaperRunningState? running = null;

        if (options.BuildState)
        {
            var day = Max(losses.Day, notional.Day);

            running = new PaperRunningState(
                id,
                currency.Code,
                Enum.Parse<AccountExecutionState>(header.State),
                header.ReconciliationRequired,
                header.Sequence,
                header.LedgerEntryCount,
                [.. balances.Select(b => new PaperRunningBalance(b.Key.Name, b.Key.Kind, b.Value.Amount)).OrderBy(b => b.Name + "\u0000" + b.Kind, StringComparer.Ordinal)],
                [.. positions.Select(p => new PaperRunningPosition(p.SecurityId!.Value.Value, p.Instrument, p.Quantity, p.CostBasis.Amount, p.RealisedPnL.Amount, p.CostBasis.Currency.Code))
                    .OrderBy(p => p.SecurityId.ToString("D"), StringComparer.Ordinal)],
                boundary,
                [.. active.OrderBy(o => o.OrderIntentId.ToString("D"), StringComparer.Ordinal)],
                watermark,
                day is { } d ? new PaperRiskDay(d, losses.Day == d ? losses.Total : 0m, notional.Day == d ? notional.Total : 0m) : null,
                lastLoss,
                history.HeadHex,
                ledger.HeadHex,
                AccountingPrecisionPolicyV1.Version);
        }

        return new PaperHistoryScan(id, header.Sequence, header.LedgerEntryCount, history.HeadHex, ledger.HeadHex, historyHeads, ledgerHeads, running, v1State,
            audit?.Finish(), counts with { Reconciliations = reconciliations });
    }

    // ---- chunk readers ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The canonical records with a sequence in (after, through], each from its one owner, with its attachments: the intent of
    /// an IntentAdmitted entry, the fill of a FillApplied entry, the reconciliation record of a Reconciled entry.
    /// </summary>
    private async Task<List<(long Sequence, byte[] Record, PaperAuditEntry? Entry, PaperReconciliationRecord? Reconciliation)>> SequenceChunkAsync(
        string id, long after, long through, CancellationToken cancellationToken)
    {
        var audit = (await _db.PaperAuditEntries.AsNoTracking().Where(a => a.AccountId == id && a.Sequence > after && a.Sequence <= through)
            .OrderBy(a => a.Sequence).ToListAsync(cancellationToken).ConfigureAwait(false)).Select(PaperRecordMapping.Audit).ToList();
        var transitions = await _db.PaperOrderTransitions.AsNoTracking().Where(t => t.AccountId == id && t.Sequence > after && t.Sequence <= through)
            .OrderBy(t => t.Sequence).ToListAsync(cancellationToken).ConfigureAwait(false);
        var positions = await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && e.Sequence > after && e.Sequence <= through)
            .OrderBy(e => e.Sequence).ToListAsync(cancellationToken).ConfigureAwait(false);

        var intentIds = audit.Where(a => a.Kind == PaperAuditKind.IntentAdmitted).Select(a => Guid.TryParse(a.Subject, out var g) ? g : Guid.Empty).ToList();
        var intents = (await _db.PaperOrders.AsNoTracking().Where(o => o.AccountId == id && intentIds.Contains(o.OrderIntentId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(o => o.OrderIntentId);

        var fillIds = audit.Where(a => a.Kind == PaperAuditKind.FillApplied).Select(a => a.Subject).ToList();
        var fills = (await _db.PaperFills.AsNoTracking().Where(f => f.AccountId == id && fillIds.Contains(f.FillId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(f => f.FillId, StringComparer.Ordinal);

        var summaries = await _db.PaperReconciliations.AsNoTracking().Where(r => r.AccountId == id && r.Sequence > after && r.Sequence <= through)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = await _db.PaperReconciliationItems.AsNoTracking().Where(r => r.AccountId == id && r.Sequence > after && r.Sequence <= through)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var reconciliations = PaperRecordMapping.Reconciliations(summaries, items).ToDictionary(r => r.Sequence);

        LargestChunk = Math.Max(LargestChunk, audit.Count + transitions.Count + positions.Count);

        var reconciledEntries = audit.Where(a => a.Kind == PaperAuditKind.Reconciled).Select(a => a.Sequence).ToHashSet();

        if (reconciliations.Keys.Any(s => !reconciledEntries.Contains(s)) || reconciledEntries.Any(s => !reconciliations.ContainsKey(s)))
        {
            throw Inconsistent(id, $"the reconciliation records in ({after}, {through}] do not correspond one-to-one with the Reconciled audit entries");
        }

        var result = new List<(long, byte[], PaperAuditEntry?, PaperReconciliationRecord?)>((int)(through - after));
        int a = 0, t = 0, p = 0;

        for (var sequence = after + 1; sequence <= through; sequence++)
        {
            var hasAudit = a < audit.Count && audit[a].Sequence == sequence;
            var hasTransition = t < transitions.Count && transitions[t].Sequence == sequence;
            var hasPosition = p < positions.Count && positions[p].Sequence == sequence;
            var owners = (hasAudit ? 1 : 0) + (hasTransition ? 1 : 0) + (hasPosition ? 1 : 0);

            if (owners != 1)
            {
                throw Inconsistent(id, $"sequence {sequence} has {owners} owners; exactly one is required");
            }

            if (hasAudit)
            {
                var entry = audit[a++];
                var intent = entry.Kind == PaperAuditKind.IntentAdmitted && Guid.TryParse(entry.Subject, out var g) && intents.TryGetValue(g, out var o)
                    ? PaperRecordMapping.Order(o, [], [])
                    : null;
                var fill = entry.Kind == PaperAuditKind.FillApplied && fills.TryGetValue(entry.Subject, out var f) ? PaperRecordMapping.Fill(f) : null;
                var reconciliation = entry.Kind == PaperAuditKind.Reconciled ? reconciliations[sequence] : null;

                result.Add((sequence, PaperHistoryEncoding.Audit(id, entry, intent, fill, reconciliation), entry, reconciliation));
            }
            else if (hasTransition)
            {
                var r = transitions[t++];
                result.Add((sequence, PaperHistoryEncoding.Transition(id, r.OrderIntentId, PaperRecordMapping.Transition(r)), null, null));
            }
            else
            {
                result.Add((sequence, PaperHistoryEncoding.Position(id, positions[p++]), null, null));
            }
        }

        return result;
    }

    private async Task LedgerAsync(string id, long count, Action<long, LedgerEntry> visit, CancellationToken cancellationToken)
    {
        for (var from = 0L; from < count; from += _chunk)
        {
            var low = checked((int)from);
            var high = checked((int)Math.Min(from + _chunk, count));
            var rows = await _db.LedgerEntries.IgnoreQueryFilters().AsNoTracking()
                .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && EF.Property<int?>(e, PaperShadow.Ordinal) >= low && EF.Property<int?>(e, PaperShadow.Ordinal) < high)
                .OrderBy(e => EF.Property<int?>(e, PaperShadow.Ordinal))
                .Select(e => new { Entry = e, Ordinal = EF.Property<int?>(e, PaperShadow.Ordinal) })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            LargestChunk = Math.Max(LargestChunk, rows.Count);

            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Ordinal != low + i)
                {
                    throw Inconsistent(id, $"ledger ordinal {low + i} is missing (found {rows[i].Ordinal})");
                }

                visit(low + i, rows[i].Entry);
            }

            if (rows.Count != high - low)
            {
                throw Inconsistent(id, $"the ledger has {low + rows.Count} entries through ordinal {high - 1}; the header says {count}");
            }
        }
    }

    private async Task PositionsInReplayOrderAsync(string id, long through, Action<List<PositionEvent>> visit, CancellationToken cancellationToken)
    {
        var lastTime = DateTime.MinValue;
        var lastSequence = long.MinValue;
        var first = true;

        while (true)
        {
            var t = lastTime;
            var s = lastSequence;
            var query = _db.PositionEvents.IgnoreQueryFilters().AsNoTracking()
                .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && e.Sequence <= through);

            if (!first)
            {
                query = query.Where(e => e.OccurredAtUtc > t || (e.OccurredAtUtc == t && e.Sequence > s));
            }

            var rows = await query.OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Sequence).Take(_chunk).ToListAsync(cancellationToken).ConfigureAwait(false);

            if (rows.Count == 0)
            {
                return;
            }

            LargestChunk = Math.Max(LargestChunk, rows.Count);
            visit(rows);
            first = false;
            lastTime = rows[^1].OccurredAtUtc;
            lastSequence = rows[^1].Sequence!.Value;
        }
    }

    /// <summary>Every order in (created, id) order - the aggregate's own order - with its transitions and fills, in chunks.</summary>
    private async Task OrdersAsync(string id, Action<PaperOrderSnapshot> visit, CancellationToken cancellationToken)
    {
        DateTime? lastCreated = null;
        var lastId = Guid.Empty;

        while (true)
        {
            var c = lastCreated;
            var g = lastId;
            var query = _db.PaperOrders.AsNoTracking().Where(o => o.AccountId == id);

            if (c is { } created)
            {
                query = query.Where(o => EF.Functions.GreaterThan(ValueTuple.Create(o.CreatedAtUtc, o.OrderIntentId), ValueTuple.Create(created, g)));
            }

            var orders = await query.OrderBy(o => o.CreatedAtUtc).ThenBy(o => o.OrderIntentId).Take(_chunk).ToListAsync(cancellationToken).ConfigureAwait(false);

            if (orders.Count == 0)
            {
                return;
            }

            var ids = orders.Select(o => o.OrderIntentId).ToList();
            var transitions = (await _db.PaperOrderTransitions.AsNoTracking().Where(t => ids.Contains(t.OrderIntentId))
                .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(t => t.OrderIntentId);
            var fills = (await _db.PaperFills.AsNoTracking().Where(f => ids.Contains(f.OrderIntentId))
                .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(f => f.OrderIntentId);

            LargestChunk = Math.Max(LargestChunk, orders.Count);

            foreach (var o in orders)
            {
                if (fills[o.OrderIntentId].Any(f => f.AccountId != id) || transitions[o.OrderIntentId].Any(t => t.AccountId != id))
                {
                    throw Inconsistent(id, $"order {o.OrderIntentId:D} has a fill or transition recorded under another account");
                }

                visit(PaperRecordMapping.Order(o, transitions[o.OrderIntentId], fills[o.OrderIntentId]));
            }

            lastCreated = orders[^1].CreatedAtUtc;
            lastId = orders[^1].OrderIntentId;
        }
    }

    /// <summary>The account's unsettled orders (the active index), each restored from its authoritative transitions and fills.</summary>
    internal async Task<List<PaperActiveOrderState>> ActiveOrdersAsync(string id, CancellationToken cancellationToken)
    {
        var orders = await _db.PaperOrders.AsNoTracking()
            .Where(o => o.AccountId == id && o.State != "Filled" && o.State != "Cancelled" && o.State != "Rejected" && o.State != "Expired" && o.State != "Resolved")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = orders.Select(o => o.OrderIntentId).ToList();
        var transitions = (await _db.PaperOrderTransitions.AsNoTracking().Where(t => ids.Contains(t.OrderIntentId)).ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(t => t.OrderIntentId);
        var fills = (await _db.PaperFills.AsNoTracking().Where(f => ids.Contains(f.OrderIntentId)).ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(f => f.OrderIntentId);

        var active = new List<PaperActiveOrderState>();

        foreach (var o in orders)
        {
            var restored = PaperAccount.VerifyStoredOrder(id, PaperRecordMapping.Order(o, transitions[o.OrderIntentId], fills[o.OrderIntentId]));

            if (restored.IsSettled)
            {
                throw Inconsistent(id, $"order {o.OrderIntentId:D}'s progress row says {o.State} but its transitions settle it");
            }

            active.Add(Active(restored));
        }

        return active;
    }

    private async Task<PaperV1RecordCounts> CountsAsync(string id, CancellationToken cancellationToken) => new(
        await _db.PaperOrders.AsNoTracking().LongCountAsync(o => o.AccountId == id, cancellationToken).ConfigureAwait(false),
        await _db.PaperOrderTransitions.AsNoTracking().LongCountAsync(t => t.AccountId == id, cancellationToken).ConfigureAwait(false),
        await _db.PaperFills.AsNoTracking().LongCountAsync(f => f.AccountId == id, cancellationToken).ConfigureAwait(false),
        await _db.PaperAuditEntries.AsNoTracking().LongCountAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false),
        await _db.LedgerEntries.IgnoreQueryFilters().AsNoTracking().LongCountAsync(e => EF.Property<string?>(e, PaperShadow.AccountId) == id, cancellationToken).ConfigureAwait(false),
        await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking().LongCountAsync(e => EF.Property<string?>(e, PaperShadow.AccountId) == id, cancellationToken).ConfigureAwait(false),
        0);

    /// <summary>No record above the header's sequence or ledger count, and no position event without its identity.</summary>
    private async Task CheckBoundsAsync(PaperAccountRecord header, CancellationToken cancellationToken)
    {
        var id = header.AccountId;
        var above = await _db.PaperAuditEntries.AsNoTracking().AnyAsync(a => a.AccountId == id && a.Sequence > header.Sequence, cancellationToken).ConfigureAwait(false)
            || await _db.PaperOrderTransitions.AsNoTracking().AnyAsync(t => t.AccountId == id && t.Sequence > header.Sequence, cancellationToken).ConfigureAwait(false)
            || await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking().AnyAsync(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && e.Sequence > header.Sequence, cancellationToken).ConfigureAwait(false)
            || await _db.LedgerEntries.IgnoreQueryFilters().AsNoTracking().AnyAsync(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && EF.Property<int?>(e, PaperShadow.Ordinal) >= header.LedgerEntryCount, cancellationToken).ConfigureAwait(false);

        if (above)
        {
            throw Inconsistent(id, "a recorded sequence or ledger ordinal is above the account's header");
        }

        if (await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking().AnyAsync(e => EF.Property<string?>(e, PaperShadow.AccountId) == id && (e.SecurityId == null || e.Sequence == null), cancellationToken).ConfigureAwait(false))
        {
            throw new DomainRuleViolationException("PaperAccount.LegacyPositionIdentity", $"Paper account {id} holds a position event without a SecurityId or sequence.");
        }
    }

    private static PaperActiveOrderState Active(PaperOrder o) => new(o.Intent.OrderIntentId, o.State, o.FilledQuantity, o.Transitions.Max(t => t.Sequence));

    private static void Accumulate(Dictionary<LedgerAccount, Money> balances, LedgerAccount account, Money effect) =>
        balances[account] = balances.TryGetValue(account, out var current) ? current.Add(effect) : effect;

    private static Money Balance(Dictionary<LedgerAccount, Money> balances, LedgerAccount account, Currency currency) =>
        balances.TryGetValue(account, out var value) ? value : Money.Zero(currency);

    private static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null || a > b ? a : b;

    private Task Progress(string message) => _progress?.Invoke(message) ?? Task.CompletedTask;

    private static DomainRuleViolationException Inconsistent(string id, string detail) =>
        new("PaperAccount.TailInconsistent", $"PaperAccountTailInconsistent: paper account {id}: {detail}.");

    /// <summary>The latest UTC day seen and that day's total.</summary>
    private sealed class DayTotal
    {
        public DateTime? Day { get; private set; }

        public decimal Total { get; private set; }

        public void Add(DateTime at, decimal amount)
        {
            var day = at.Date;

            if (Day is null || day > Day)
            {
                Day = day;
                Total = amount;
            }
            else if (day == Day)
            {
                Total += amount;
            }
        }
    }
}
