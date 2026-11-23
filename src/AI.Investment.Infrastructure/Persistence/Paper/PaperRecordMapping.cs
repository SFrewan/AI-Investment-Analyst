using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Opportunities;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using AI.Investment.Domain.Strategies;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// The one mapping between paper persistence records and domain records, shared by the @1 reload, the @2 tail load, the
/// historical lookup, the chunked scanner and the bounded dashboard read - so they can never read a row differently.
/// </summary>
internal static class PaperRecordMapping
{
    internal static PaperOrderSnapshot Order(PaperOrderRecord o, IEnumerable<PaperOrderTransitionRecord> transitions, IEnumerable<PaperFillRecord> fills)
    {
        var currency = Currency.Create(o.Currency);

        return new PaperOrderSnapshot(
            o.OrderIntentId, o.ProposalId, new SecurityId(o.SecurityId), o.DisplayInstrument, Enum.Parse<RiskSide>(o.Side), o.Quantity,
            Enum.Parse<PaperOrderType>(o.OrderType), o.LimitPrice is { } limit ? Money.Create(limit, currency) : null,
            Enum.Parse<PaperTimeInForce>(o.TimeInForce), o.CreatedAtUtc, o.RiskAssessmentId, o.PolicyDecisionId, o.IdempotencyKey,
            Enum.Parse<ExecutionMode>(o.ExecutionMode), new OpportunityId(o.OpportunityId), Money.Create(o.ReservationPrice, currency),
            [.. transitions.OrderBy(t => t.Sequence).Select(Transition)],
            [.. fills.OrderBy(f => f.FillNumber).Select(Fill)],
            o.StrategyId is { } strategy ? new StrategyId(strategy) : null);
    }

    internal static PaperOrderTransition Transition(PaperOrderTransitionRecord t) =>
        new(t.Sequence, Enum.Parse<PaperOrderState>(t.FromState), Enum.Parse<PaperOrderState>(t.ToState), t.AtUtc, t.Reason);

    internal static PaperFill Fill(PaperFillRecord f)
    {
        var currency = Currency.Create(f.Currency);

        return new PaperFill(
            f.FillId, f.OrderIntentId, new SecurityId(f.SecurityId), Enum.Parse<RiskSide>(f.Side), f.Quantity,
            Money.Create(f.Price, currency), Money.Create(f.Fees, currency), f.FilledAtUtc, f.FillNumber,
            f.FillPolicyVersion, f.SlippageModel, f.FeeModel, f.MarketSnapshotDigest, Money.Create(f.ReferencePrice, currency));
    }

    internal static PaperAuditEntry Audit(PaperAuditEntryRecord a) => new(a.Sequence, a.AtUtc, Enum.Parse<PaperAuditKind>(a.Kind), a.Subject, a.Detail);

    internal static ReconciliationResult Result(IEnumerable<PaperReconciliationItemRecord> items) =>
        new([.. items.OrderBy(r => r.Ordinal).Select(r => new ReconciliationItem(r.Subject, Enum.Parse<ReconciliationStatus>(r.Status), r.Detail))]);

    /// <summary>
    /// reconciliation-persistence@1 and @2 side by side: a sequence with a summary row is V2 (its items are the exceptions
    /// only); a sequence with items and no summary is V1 (its items are every comparison). Nothing is rewritten.
    /// </summary>
    internal static List<PaperReconciliationRecord> Reconciliations(IEnumerable<PaperReconciliationSummaryRecord> summaries, IEnumerable<PaperReconciliationItemRecord> items)
    {
        var byItems = items.ToLookup(r => r.Sequence);
        var rows = summaries.ToList();
        var summarised = rows.Select(r => r.Sequence).ToHashSet();

        return [.. rows.Select(r => new PaperReconciliationRecord(r.Sequence, r.OccurredAtUtc, Result(byItems[r.Sequence]))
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
            .Concat(byItems.Where(g => !summarised.Contains(g.Key)).Select(g => new PaperReconciliationRecord(g.Key, g.First().OccurredAtUtc, Result(g))))
            .OrderBy(r => r.Sequence)];
    }

    // ---- staging (append-only) ------------------------------------------------------------------------------------

    /// <summary>
    /// Adds every record of <paramref name="s"/> above the stored cursors - ledger ordinals from <paramref name="baseLedger"/>,
    /// sequences above <paramref name="baseSequence"/> - and the progress of every order that changed. Nothing existing is
    /// rewritten except an order's progress columns.
    /// </summary>
    internal static void StageRecords(AppDbContext db, PaperAccountRecords s, long baseSequence, long baseLedger)
    {
        var id = s.AccountId;

        for (var ordinal = baseLedger; ordinal < s.LedgerEntryCount; ordinal++)
        {
            // A value copy: the aggregate's own instances may share an owned Money (a fee is also the position event's fee),
            // and one owned instance with two owners in one save is written as null.
            var e = s.Ledger[checked((int)(ordinal - s.LedgerOffset))];
            var copy = LedgerEntry.Post(
                LedgerAccount.Create(e.Debit.Name, e.Debit.Kind), LedgerAccount.Create(e.Credit.Name, e.Credit.Kind),
                Money.Create(e.Amount.Amount, e.Amount.Currency), e.OccurredAtUtc, e.Description, e.OpportunityId, e.ExecutionId);

            db.LedgerEntries.Add(copy);
            db.Entry(copy).Property(PaperShadow.AccountId).CurrentValue = id;
            db.Entry(copy).Property(PaperShadow.Ordinal).CurrentValue = checked((int)ordinal);
        }

        foreach (var e in s.PositionEvents.Where(e => e.Sequence > baseSequence))
        {
            var copy = PositionEvent.RecordForSecurity(
                e.SecurityId!.Value, e.Instrument, e.Change, e.Quantity, Money.Create(e.Price.Amount, e.Price.Currency),
                Money.Create(e.Fees.Amount, e.Fees.Currency), e.VenueReference, e.OpportunityId, e.OccurredAtUtc, e.Sequence!.Value);

            db.PositionEvents.Add(copy);
            db.Entry(copy).Property(PaperShadow.AccountId).CurrentValue = id;
        }

        foreach (var o in s.Orders)
        {
            if (!o.Transitions.Any(t => t.Sequence > baseSequence))
            {
                continue;
            }

            var firstSequence = o.Transitions.Min(t => t.Sequence);
            var state = o.Transitions.MaxBy(t => t.Sequence)!.To;
            var filled = o.Fills.Sum(f => f.Quantity);

            if (firstSequence > baseSequence)
            {
                db.PaperOrders.Add(new PaperOrderRecord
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
                    StrategyId = o.StrategyId?.Value,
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

                db.PaperOrders.Attach(record);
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
                    db.Entry(record).Property(property).IsModified = true;
                }
            }

            foreach (var t in o.Transitions.Where(t => t.Sequence > baseSequence))
            {
                db.PaperOrderTransitions.Add(new PaperOrderTransitionRecord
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
            db.PaperFills.Add(new PaperFillRecord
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
            db.PaperAuditEntries.Add(new PaperAuditEntryRecord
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
                db.PaperReconciliations.Add(new PaperReconciliationSummaryRecord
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

                db.PaperReconciliationItems.Add(new PaperReconciliationItemRecord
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
    internal static Guid ItemId(string accountId, long sequence, int ordinal) => new(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"paper-reconciliation|{accountId}|{sequence}|{ordinal}"))).AsSpan(0, 16));

    /// <summary>The first value the existing fixed-scale tables would round, or a time finer than PostgreSQL keeps.</summary>
    internal static string? PrecisionProblem(PaperAccountRecords s)
    {
        // PAPER-PRECISION-1: the declared representable ranges of AccountingPrecisionPolicyV1 - scale AND magnitude of
        // numeric(18,4) amounts and numeric(18,8) quantities. Anything outside is refused here; nothing is ever left for
        // PostgreSQL to round or to overflow.
        static bool Amount(decimal value) => AccountingPrecisionPolicyV1.IsRepresentableAmount(value);
        static bool Quantity(decimal value) => AccountingPrecisionPolicyV1.IsRepresentableQuantity(value);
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
