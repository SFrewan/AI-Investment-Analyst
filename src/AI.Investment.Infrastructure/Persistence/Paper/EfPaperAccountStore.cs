using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Observability;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-PERSISTENCE-1: persists and reloads a paper account. See <see cref="IPaperAccountStore"/> for the contract.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One save, one transaction.</strong> Every new record and the header advance are added to the context and
/// committed by a single <c>SaveChangesAsync</c>, which PostgreSQL runs as one transaction: a fill's row, its ledger
/// entries, its position event and its order transition commit together or not at all.
/// </para>
/// <para>
/// <strong>Incremental by sequence.</strong> The header stores the account's issued sequence. A save appends exactly the
/// records whose sequence is above it, and advances the header with an optimistic check on the old value - so two writers
/// saving from the same base cannot both commit, and the loser commits nothing.
/// </para>
/// <para>
/// <strong>Defence in depth.</strong> The fill id is a primary key and (account, idempotency key) is unique, in addition to
/// the aggregate's own idempotency.
/// </para>
/// <para>
/// <strong>No silent rounding.</strong> The ledger and position tables predate paper and have fixed scales; a value they
/// would round, or a time finer than a microsecond, is refused before anything is written, because the reload would not
/// reproduce it.
/// </para>
/// </remarks>
public sealed class EfPaperAccountStore : IPaperAccountStore
{
    /// <summary>The largest account history a load will rebuild. Larger is refused, never truncated.</summary>
    public const long MaxRehydrationSequence = 20_000;

    private const string UniqueViolation = "23505";
    private const string IdempotencyIndex = "ux_paper_orders_account_idempotency_key";
    private const string OrderPrimaryKey = "PK_paper_orders";

    private readonly AppDbContext _db;

    public EfPaperAccountStore(AppDbContext db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<PaperSaveResult> SaveAsync(PaperAccount account, CancellationToken cancellationToken = default) => SaveAsync(account, null, cancellationToken);

    /// <summary>
    /// PAPER-HARDENING-1A: the account's new records AND the RK-1 assessment (with its limit results) of the same operation,
    /// staged in one context and committed by one <c>SaveChangesAsync</c> - one PostgreSQL transaction. Either both are
    /// durable or neither is: a failure before the commit, a refused save, or a constraint on the risk rows leaves nothing.
    /// </summary>
    public async Task<PaperSaveResult> SaveAsync(PaperAccount account, RecordedRiskAssessment? risk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        var s = account.Snapshot();

        if (s.PositionEvents.Any(e => e.SecurityId is null || e.Sequence is null))
        {
            return new(PaperSaveOutcome.LegacyPositionIdentity,
                "LegacyPositionIdentityMigrationRequired: a position event without a SecurityId cannot be persisted; no ticker is mapped to a SecurityId.");
        }

        if (PrecisionProblem(s) is { } problem)
        {
            return new(PaperSaveOutcome.PrecisionExceeded, problem);
        }

        var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == s.AccountId, cancellationToken).ConfigureAwait(false);
        var baseSequence = header?.Sequence ?? 0L;
        var baseLedger = header?.LedgerEntryCount ?? 0;

        if (header is not null)
        {
            if (s.Sequence == baseSequence)
            {
                return header.StateDigest == s.StateDigest && header.AuditDigest == s.AuditDigest
                    ? new(PaperSaveOutcome.NothingToSave, "the stored account is identical")
                    : new(PaperSaveOutcome.ConcurrentWriteRejected, "the stored account has this sequence with different content");
            }

            if (s.Sequence < baseSequence || s.Ledger.Count < baseLedger)
            {
                return new(PaperSaveOutcome.ConcurrentWriteRejected, "the account is behind the stored one");
            }

            // Continuity: the account must be the stored history plus new records, not a different history that happens to
            // be longer. Its audit through the stored sequence must reproduce the stored audit digest exactly.
            if (account.AuditDigest(baseSequence) != header.AuditDigest)
            {
                return new(PaperSaveOutcome.ConcurrentWriteRejected, "the account diverges from the stored history; nothing was written");
            }
        }

        try
        {
            StageHeader(s, header);
            StageRecords(s, baseSequence, baseLedger);

            if (risk is not null)
            {
                RiskAssessmentStaging.Stage(_db, risk);
            }

            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return new(PaperSaveOutcome.Saved, $"saved through sequence {s.Sequence}");
        }
        catch (DbUpdateConcurrencyException)
        {
            return new(PaperSaveOutcome.ConcurrentWriteRejected, "another writer advanced the account first; nothing was written");
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: UniqueViolation } unique)
        {
            return unique.ConstraintName is IdempotencyIndex or OrderPrimaryKey
                ? new(PaperSaveOutcome.IdempotencyConflict, "the idempotency key is already bound to a stored order; nothing was written")
                : new(PaperSaveOutcome.ConcurrentWriteRejected, "a record with the same identity was committed first (" + unique.ConstraintName + "); nothing was written");
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    public async Task<PaperAccount?> LoadAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        // PAPER-SOAK-1: one snapshot for the header and every child table. At READ COMMITTED each statement sees its own
        // snapshot, so a writer committing between them produced children newer than the header and the reload refused
        // (RehydrationMismatch) - observed on the dashboard under concurrent writes. REPEATABLE READ fixes the snapshot at the
        // first statement; nothing is written, so it never conflicts. An ambient transaction is joined, never nested.
        if (_db.Database.CurrentTransaction is not null)
        {
            return await LoadConsistentAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var account = await LoadConsistentAsync(accountId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return account;
    }

    private async Task<PaperAccount?> LoadConsistentAsync(string accountId, CancellationToken cancellationToken)
    {
        var id = accountId.Trim();
        var header = await _db.PaperAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == id, cancellationToken).ConfigureAwait(false);

        if (header is null)
        {
            return null;
        }

        if (header.Sequence > MaxRehydrationSequence)
        {
            throw new PaperHistoryTooLargeException(id, header.Sequence);
        }

        var currency = Currency.Create(header.Currency);

        var ledger = await _db.LedgerEntries.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id)
            .OrderBy(e => EF.Property<int?>(e, PaperShadow.Ordinal))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var positions = await _db.PositionEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => EF.Property<string?>(e, PaperShadow.AccountId) == id)
            .OrderBy(e => e.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var orders = await _db.PaperOrders.AsNoTracking().Where(o => o.AccountId == id).OrderBy(o => o.CreatedAtUtc).ThenBy(o => o.OrderIntentId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var transitions = (await _db.PaperOrderTransitions.AsNoTracking().Where(t => t.AccountId == id).OrderBy(t => t.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(t => t.OrderIntentId);

        var fills = (await _db.PaperFills.AsNoTracking().Where(f => f.AccountId == id).OrderBy(f => f.OrderIntentId).ThenBy(f => f.FillNumber)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(f => f.OrderIntentId);

        var audit = await _db.PaperAuditEntries.AsNoTracking().Where(a => a.AccountId == id).OrderBy(a => a.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var items = (await _db.PaperReconciliationItems.AsNoTracking().Where(r => r.AccountId == id).OrderBy(r => r.Sequence).ThenBy(r => r.Ordinal)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(r => r.Sequence);

        var summaries = await _db.PaperReconciliations.AsNoTracking().Where(r => r.AccountId == id).OrderBy(r => r.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // reconciliation-persistence@1 and @2 side by side: a sequence with a summary row is V2 (its items are the
        // exceptions only); a sequence with items and no summary is V1 (its items are every comparison). Nothing is rewritten.
        var summarised = summaries.Select(r => r.Sequence).ToHashSet();
        var reconciliations = summaries.Select(r => new PaperReconciliationRecord(r.Sequence, r.OccurredAtUtc, Result(items[r.Sequence]))
            {
                PersistenceVersion = r.PersistenceVersion,
                PreviousSuccessfulWatermark = r.PreviousSuccessfulWatermarkSequence,
                StatementDigest = r.StatementDigest,
                InternalStateDigest = r.InternalStateDigest,
                RelevantOrderCount = r.RelevantOrderCount,
                MatchedCount = r.MatchedCount,
                MismatchCount = r.MismatchCount,
                Kind = Enum.Parse<PaperReconciliationKind>(r.Kind),
            })
            .Concat(items.Where(g => !summarised.Contains(g.Key)).Select(g => new PaperReconciliationRecord(g.Key, g.First().OccurredAtUtc, Result(g))))
            .OrderBy(r => r.Sequence)
            .ToList();

        var snapshot = new PaperAccountSnapshot(
            header.AccountId,
            currency,
            Enum.Parse<AccountExecutionState>(header.State),
            header.ReconciliationRequired,
            header.Sequence,
            ledger,
            positions,
            [.. orders.Select(o => new PaperOrderSnapshot(
                o.OrderIntentId, o.ProposalId, new SecurityId(o.SecurityId), o.DisplayInstrument, Enum.Parse<RiskSide>(o.Side), o.Quantity,
                Enum.Parse<PaperOrderType>(o.OrderType), o.LimitPrice is { } limit ? Money.Create(limit, currency) : null,
                Enum.Parse<PaperTimeInForce>(o.TimeInForce), o.CreatedAtUtc, o.RiskAssessmentId, o.PolicyDecisionId, o.IdempotencyKey,
                Enum.Parse<ExecutionMode>(o.ExecutionMode), new OpportunityId(o.OpportunityId), Money.Create(o.ReservationPrice, Currency.Create(o.Currency)),
                [.. transitions[o.OrderIntentId].Select(t => new PaperOrderTransition(
                    t.Sequence, Enum.Parse<PaperOrderState>(t.FromState), Enum.Parse<PaperOrderState>(t.ToState), t.AtUtc, t.Reason))],
                [.. fills[o.OrderIntentId].Select(f => new PaperFill(
                    f.FillId, f.OrderIntentId, new SecurityId(f.SecurityId), Enum.Parse<RiskSide>(f.Side), f.Quantity,
                    Money.Create(f.Price, Currency.Create(f.Currency)), Money.Create(f.Fees, Currency.Create(f.Currency)), f.FilledAtUtc, f.FillNumber,
                    f.FillPolicyVersion, f.SlippageModel, f.FeeModel, f.MarketSnapshotDigest, Money.Create(f.ReferencePrice, Currency.Create(f.Currency))))]))],
            [.. audit.Select(a => new PaperAuditEntry(a.Sequence, a.AtUtc, Enum.Parse<PaperAuditKind>(a.Kind), a.Subject, a.Detail))],
            reconciliations,
            header.StateDigest,
            header.AuditDigest);

        return PaperAccount.Rehydrate(snapshot);
    }

    private static ReconciliationResult Result(IEnumerable<PaperReconciliationItemRecord> items) =>
        new([.. items.OrderBy(r => r.Ordinal).Select(r => new ReconciliationItem(r.Subject, Enum.Parse<ReconciliationStatus>(r.Status), r.Detail))]);

    // ---- staging ----------------------------------------------------------------------------------------------

    private void StageHeader(PaperAccountSnapshot s, PaperAccountRecord? stored)
    {
        if (stored is null)
        {
            _db.PaperAccounts.Add(new PaperAccountRecord
            {
                AccountId = s.AccountId,
                Currency = s.Currency.Code,
                State = s.State.ToString(),
                ReconciliationRequired = s.ReconciliationRequired,
                Sequence = s.Sequence,
                LedgerEntryCount = s.Ledger.Count,
                StateDigest = s.StateDigest,
                AuditDigest = s.AuditDigest,
            });

            return;
        }

        // Attached at the stored values, then advanced: the UPDATE carries WHERE sequence = <stored>, so a concurrent writer
        // that advanced first leaves this one updating no row, and the whole save fails.
        var header = new PaperAccountRecord
        {
            AccountId = stored.AccountId,
            Currency = stored.Currency,
            State = stored.State,
            ReconciliationRequired = stored.ReconciliationRequired,
            Sequence = stored.Sequence,
            LedgerEntryCount = stored.LedgerEntryCount,
            StateDigest = stored.StateDigest,
            AuditDigest = stored.AuditDigest,
        };

        _db.PaperAccounts.Attach(header);
        header.State = s.State.ToString();
        header.ReconciliationRequired = s.ReconciliationRequired;
        header.Sequence = s.Sequence;
        header.LedgerEntryCount = s.Ledger.Count;
        header.StateDigest = s.StateDigest;
        header.AuditDigest = s.AuditDigest;
    }

    private void StageRecords(PaperAccountSnapshot s, long baseSequence, int baseLedger)
    {
        var id = s.AccountId;

        for (var ordinal = baseLedger; ordinal < s.Ledger.Count; ordinal++)
        {
            // A value copy: the aggregate's own instances may share an owned Money (a fee is also the position event's fee),
            // and one owned instance with two owners in one save is written as null.
            var e = s.Ledger[ordinal];
            var copy = LedgerEntry.Post(
                LedgerAccount.Create(e.Debit.Name, e.Debit.Kind), LedgerAccount.Create(e.Credit.Name, e.Credit.Kind),
                Money.Create(e.Amount.Amount, e.Amount.Currency), e.OccurredAtUtc, e.Description, e.OpportunityId, e.ExecutionId);

            _db.LedgerEntries.Add(copy);
            _db.Entry(copy).Property(PaperShadow.AccountId).CurrentValue = id;
            _db.Entry(copy).Property(PaperShadow.Ordinal).CurrentValue = ordinal;
        }

        foreach (var e in s.PositionEvents.Where(e => e.Sequence > baseSequence))
        {
            var copy = PositionEvent.RecordForSecurity(
                e.SecurityId!.Value, e.Instrument, e.Change, e.Quantity, Money.Create(e.Price.Amount, e.Price.Currency),
                Money.Create(e.Fees.Amount, e.Fees.Currency), e.VenueReference, e.OpportunityId, e.OccurredAtUtc, e.Sequence!.Value);

            _db.PositionEvents.Add(copy);
            _db.Entry(copy).Property(PaperShadow.AccountId).CurrentValue = id;
        }

        foreach (var o in s.Orders)
        {
            var firstSequence = o.Transitions.Count > 0 ? o.Transitions.Min(t => t.Sequence) : long.MaxValue;
            var changed = o.Transitions.Any(t => t.Sequence > baseSequence);

            if (!changed)
            {
                continue;
            }

            var state = o.Transitions.MaxBy(t => t.Sequence)!.To;
            var filled = o.Fills.Sum(f => f.Quantity);

            if (firstSequence > baseSequence)
            {
                _db.PaperOrders.Add(new PaperOrderRecord
                {
                    OrderIntentId = o.OrderIntentId,
                    AccountId = id,
                    ProposalId = o.ProposalId,
                    SecurityId = o.SecurityId.Value,
                    DisplayInstrument = o.DisplayInstrument,
                    Side = o.Side.ToString(),
                    Quantity = o.Quantity,
                    OrderType = o.OrderType.ToString(),
                    LimitPrice = o.LimitPrice?.Amount,
                    TimeInForce = o.TimeInForce.ToString(),
                    CreatedAtUtc = o.CreatedAtUtc,
                    RiskAssessmentId = o.RiskAssessmentId,
                    PolicyDecisionId = o.PolicyDecisionId,
                    IdempotencyKey = o.IdempotencyKey,
                    ExecutionMode = o.ExecutionMode.ToString(),
                    OpportunityId = o.OpportunityId.Value,
                    Currency = o.ReservationPrice.Currency.Code,
                    ReservationPrice = o.ReservationPrice.Amount,
                    State = state.ToString(),
                    FilledQuantity = filled,
                    RemainingQuantity = o.Quantity - filled,
                    NeedsReconciliation = state is PaperOrderState.Ambiguous or PaperOrderState.ReconciliationRequired,
                    LastTransitionSequence = o.Transitions.Max(t => t.Sequence),
                });
            }
            else
            {
                var record = new PaperOrderRecord { OrderIntentId = o.OrderIntentId };

                _db.PaperOrders.Attach(record);
                record.State = state.ToString();
                record.FilledQuantity = filled;
                record.RemainingQuantity = o.Quantity - filled;
                record.NeedsReconciliation = state is PaperOrderState.Ambiguous or PaperOrderState.ReconciliationRequired;
                record.LastTransitionSequence = o.Transitions.Max(t => t.Sequence);

                foreach (var property in new[]
                {
                    nameof(PaperOrderRecord.State), nameof(PaperOrderRecord.FilledQuantity), nameof(PaperOrderRecord.RemainingQuantity),
                    nameof(PaperOrderRecord.NeedsReconciliation), nameof(PaperOrderRecord.LastTransitionSequence),
                })
                {
                    _db.Entry(record).Property(property).IsModified = true;
                }
            }

            foreach (var t in o.Transitions.Where(t => t.Sequence > baseSequence))
            {
                _db.PaperOrderTransitions.Add(new PaperOrderTransitionRecord
                {
                    OrderIntentId = o.OrderIntentId,
                    Sequence = t.Sequence,
                    AccountId = id,
                    FromState = t.From.ToString(),
                    ToState = t.To.ToString(),
                    AtUtc = t.AtUtc,
                    Reason = t.Reason,
                });
            }
        }

        var newFills = s.Audit.Where(a => a.Sequence > baseSequence && a.Kind == PaperAuditKind.FillApplied).Select(a => a.Subject).ToHashSet(StringComparer.Ordinal);

        foreach (var f in s.Orders.SelectMany(o => o.Fills).Where(f => newFills.Contains(f.FillId)))
        {
            _db.PaperFills.Add(new PaperFillRecord
            {
                FillId = f.FillId,
                OrderIntentId = f.OrderIntentId,
                AccountId = id,
                SecurityId = f.SecurityId.Value,
                Side = f.Side.ToString(),
                Quantity = f.Quantity,
                ReferencePrice = f.ReferencePrice.Amount,
                Price = f.Price.Amount,
                SlippagePerUnit = f.Price.Amount - f.ReferencePrice.Amount,
                Currency = f.Price.Currency.Code,
                Fees = f.Fees.Amount,
                FilledAtUtc = f.FilledAtUtc,
                FillNumber = f.FillNumber,
                FillPolicyVersion = f.FillPolicyVersion,
                SlippageModel = f.SlippageModel,
                FeeModel = f.FeeModel,
                MarketSnapshotDigest = f.MarketSnapshotDigest,
            });
        }

        foreach (var a in s.Audit.Where(a => a.Sequence > baseSequence))
        {
            _db.PaperAuditEntries.Add(new PaperAuditEntryRecord
            {
                AccountId = id,
                Sequence = a.Sequence,
                AtUtc = a.AtUtc,
                Kind = a.Kind.ToString(),
                Subject = a.Subject,
                Detail = a.Detail,
            });
        }

        foreach (var r in s.Reconciliations.Where(r => r.Sequence > baseSequence))
        {
            if (r.PersistenceVersion == 2)
            {
                _db.PaperReconciliations.Add(new PaperReconciliationSummaryRecord
                {
                    AccountId = id,
                    Sequence = r.Sequence,
                    PersistenceVersion = 2,
                    Kind = r.Kind.ToString(),
                    OccurredAtUtc = r.AtUtc,
                    PreviousSuccessfulWatermarkSequence = r.PreviousSuccessfulWatermark,
                    ComparedThroughSequence = r.ComparedThroughSequence,
                    StatementDigest = r.StatementDigest ?? throw new InvalidOperationException("A reconciliation-persistence@2 record carries its statement digest."),
                    InternalStateDigest = r.InternalStateDigest ?? throw new InvalidOperationException("A reconciliation-persistence@2 record carries its state digest."),
                    RelevantOrderCount = r.RelevantOrderCount,
                    MatchedCount = r.MatchedCount,
                    MismatchCount = r.MismatchCount,
                    Status = r.Successful ? "Matched" : "Mismatched",
                });
            }

            // V1: every comparison. V2: the record's items are already only the comparisons that did not match.
            for (var ordinal = 0; ordinal < r.Result.Items.Count; ordinal++)
            {
                var item = r.Result.Items[ordinal];

                _db.PaperReconciliationItems.Add(new PaperReconciliationItemRecord
                {
                    ReconciliationItemId = ItemId(id, r.Sequence, ordinal),
                    AccountId = id,
                    Sequence = r.Sequence,
                    Ordinal = ordinal,
                    OccurredAtUtc = r.AtUtc,
                    Subject = item.Subject,
                    OrderIntentId = item.Subject.StartsWith("order:", StringComparison.Ordinal) && Guid.TryParse(item.Subject["order:".Length..], out var order) ? order : null,
                    Status = item.Status.ToString(),
                    Detail = item.Detail,
                });
            }
        }
    }

    /// <summary>A deterministic id for one reconciliation comparison: the account, the reconciliation's sequence and the ordinal.</summary>
    private static Guid ItemId(string accountId, long sequence, int ordinal) => new(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"paper-reconciliation|{accountId}|{sequence}|{ordinal}"))).AsSpan(0, 16));

    /// <summary>The first value the existing fixed-scale tables would round, or a time finer than PostgreSQL keeps.</summary>
    internal static string? PrecisionProblem(PaperAccountSnapshot s)
    {
        // PAPER-PRECISION-1: the declared representable ranges of AccountingPrecisionPolicyV1 - scale AND magnitude of
        // numeric(18,4) amounts and numeric(18,8) quantities. Anything outside is refused here; nothing is ever left for
        // PostgreSQL to round or to overflow.
        static bool Amount(decimal value) => Domain.Portfolio.AccountingPrecisionPolicyV1.IsRepresentableAmount(value);
        static bool Quantity(decimal value) => Domain.Portfolio.AccountingPrecisionPolicyV1.IsRepresentableQuantity(value);
        static bool Microsecond(DateTime value) => value.Ticks % 10 == 0;

        if (s.Ledger.FirstOrDefault(e => !Amount(e.Amount.Amount)) is { } entry)
        {
            return $"ledger amount {entry.Amount} exceeds the ledger's 4 decimal places or numeric(18,4) range";
        }

        if (s.PositionEvents.FirstOrDefault(e => !Quantity(e.Quantity) || !Amount(e.Price.Amount) || !Amount(e.Fees.Amount)) is { } position)
        {
            return $"position event {position.VenueReference} exceeds the position table's precision or range";
        }

        var times = s.Ledger.Select(e => e.OccurredAtUtc)
            .Concat(s.PositionEvents.Select(e => e.OccurredAtUtc))
            .Concat(s.Audit.Select(a => a.AtUtc))
            .Concat(s.Reconciliations.Select(r => r.AtUtc))
            .Concat(s.Orders.Select(o => o.CreatedAtUtc))
            .Concat(s.Orders.SelectMany(o => o.Transitions).Select(t => t.AtUtc))
            .Concat(s.Orders.SelectMany(o => o.Fills).Select(f => f.FilledAtUtc));

        return times.Any(t => !Microsecond(t)) ? "a timestamp is finer than the database's microsecond resolution" : null;
    }
}

/// <summary>A persisted paper history larger than a load may rebuild. Refused, never truncated.</summary>
public sealed class PaperHistoryTooLargeException(string accountId, long sequence)
    : InvalidOperationException($"Paper account {accountId} has {sequence} sequenced records; the most a load rebuilds is {EfPaperAccountStore.MaxRehydrationSequence}.");
