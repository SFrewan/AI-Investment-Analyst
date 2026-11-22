namespace AI.Investment.Infrastructure.Persistence.Paper;

/*
    PAPER-PERSISTENCE-1: the persisted shape of a paper account.

    Persistence records, not domain types. The domain aggregate (PaperAccount) is rebuilt from these through
    PaperAccount.Rehydrate, which replays every intent, fill and transition through the same rules that made them
    and refuses a record that does not reproduce its stored digests.

    What is authoritative:
      - ledger_entries (the existing table, scoped by paper_account_id) - cash, fees, realised P&L are folded from it;
      - position_events (the existing table, now with security_id and sequence) - positions are replayed from it;
      - paper_order_transitions, paper_fills, paper_audit_entries, paper_reconciliation_items - append-only history.
    What is a header (progress columns only, never deleted):
      - paper_accounts (state, reconciliation flag, issued sequence, digests);
      - paper_orders (intent fields, immutable; state and filled quantity, progress).
    There is no balance column and no position table.
*/

/// <summary>A paper account's header. Its <see cref="Sequence"/> is the optimistic concurrency token.</summary>
public sealed class PaperAccountRecord
{
    public string AccountId { get; set; } = string.Empty;

    public string Currency { get; set; } = string.Empty;

    public string State { get; set; } = string.Empty;

    public bool ReconciliationRequired { get; set; }

    public long Sequence { get; set; }

    public int LedgerEntryCount { get; set; }

    public string StateDigest { get; set; } = string.Empty;

    public string AuditDigest { get; set; } = string.Empty;
}

/// <summary>A paper order: the immutable intent, plus its current state as progress.</summary>
public sealed class PaperOrderRecord
{
    public Guid OrderIntentId { get; set; }

    public string AccountId { get; set; } = string.Empty;

    public Guid ProposalId { get; set; }

    /// <summary>The authoritative identity. Never a ticker.</summary>
    public Guid SecurityId { get; set; }

    /// <summary>A non-authoritative label captured when the intent was made. Nothing joins on it.</summary>
    public string DisplayInstrument { get; set; } = string.Empty;

    public string Side { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    public string OrderType { get; set; } = string.Empty;

    public decimal? LimitPrice { get; set; }

    public string TimeInForce { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    public Guid RiskAssessmentId { get; set; }

    public Guid PolicyDecisionId { get; set; }

    public string IdempotencyKey { get; set; } = string.Empty;

    public string ExecutionMode { get; set; } = string.Empty;

    public Guid OpportunityId { get; set; }

    public string Currency { get; set; } = string.Empty;

    public decimal ReservationPrice { get; set; }

    public string State { get; set; } = string.Empty;

    public decimal FilledQuantity { get; set; }

    public decimal RemainingQuantity { get; set; }

    public bool NeedsReconciliation { get; set; }

    public long LastTransitionSequence { get; set; }
}

/// <summary>One recorded order transition. Append-only.</summary>
public sealed class PaperOrderTransitionRecord
{
    public Guid OrderIntentId { get; set; }

    public long Sequence { get; set; }

    public string AccountId { get; set; } = string.Empty;

    public string FromState { get; set; } = string.Empty;

    public string ToState { get; set; } = string.Empty;

    public DateTime AtUtc { get; set; }

    public string Reason { get; set; } = string.Empty;
}

/// <summary>One fill. Append-only; the FillId is the primary key, so a fill can be stored once.</summary>
public sealed class PaperFillRecord
{
    public string FillId { get; set; } = string.Empty;

    public Guid OrderIntentId { get; set; }

    public string AccountId { get; set; } = string.Empty;

    public Guid SecurityId { get; set; }

    public string Side { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    /// <summary>The exact reference input the fill policy priced from, before slippage.</summary>
    public decimal ReferencePrice { get; set; }

    public decimal Price { get; set; }

    /// <summary>Price minus reference price, per unit. Stored for analysis; never used to derive either.</summary>
    public decimal SlippagePerUnit { get; set; }

    public string Currency { get; set; } = string.Empty;

    public decimal Fees { get; set; }

    public DateTime FilledAtUtc { get; set; }

    public int FillNumber { get; set; }

    public string FillPolicyVersion { get; set; } = string.Empty;

    public string SlippageModel { get; set; } = string.Empty;

    public string FeeModel { get; set; } = string.Empty;

    public string MarketSnapshotDigest { get; set; } = string.Empty;
}

/// <summary>One audit record of a paper account. Append-only, in explicit sequence.</summary>
public sealed class PaperAuditEntryRecord
{
    public string AccountId { get; set; } = string.Empty;

    public long Sequence { get; set; }

    public DateTime AtUtc { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Subject { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;
}

/// <summary>One comparison made by one reconciliation. Append-only; nothing in it is ever corrected.</summary>
public sealed class PaperReconciliationItemRecord
{
    public Guid ReconciliationItemId { get; set; }

    public string AccountId { get; set; } = string.Empty;

    /// <summary>The audit sequence the reconciliation was recorded under; groups the items of one reconciliation.</summary>
    public long Sequence { get; set; }

    public int Ordinal { get; set; }

    public DateTime OccurredAtUtc { get; set; }

    public string Subject { get; set; } = string.Empty;

    public Guid? OrderIntentId { get; set; }

    public string Status { get; set; } = string.Empty;

    /// <summary>The observed internal and external values, as the reconciliation stated them.</summary>
    public string Detail { get; set; } = string.Empty;
}

/// <summary>
/// PAPER-HARDENING-1A, reconciliation-persistence@2: one reconciliation's summary. Only the comparisons that did not match
/// are stored as items beside it; the matched ones are counted. A reconciliation with no such row is a V1 record, whose
/// items are every comparison. Append-only.
/// </summary>
public sealed class PaperReconciliationSummaryRecord
{
    public string AccountId { get; set; } = string.Empty;

    /// <summary>The audit sequence the reconciliation was recorded under - also the sequence it compared through.</summary>
    public long Sequence { get; set; }

    public int PersistenceVersion { get; set; }

    public string Kind { get; set; } = string.Empty;

    public DateTime OccurredAtUtc { get; set; }

    /// <summary>The successful watermark this reconciliation compared after; null when there was none.</summary>
    public long? PreviousSuccessfulWatermarkSequence { get; set; }

    public long ComparedThroughSequence { get; set; }

    public string StatementDigest { get; set; } = string.Empty;

    public string InternalStateDigest { get; set; } = string.Empty;

    public int RelevantOrderCount { get; set; }

    public int MatchedCount { get; set; }

    public int MismatchCount { get; set; }

    /// <summary>Matched (a successful reconciliation, which is a watermark) or Mismatched.</summary>
    public string Status { get; set; } = string.Empty;
}

/// <summary>One RK-1 risk assessment, with its sizing analysis when one was made. Append-only.</summary>
public sealed class RiskAssessmentRecord
{
    public Guid AssessmentId { get; set; }

    public Guid ProposalId { get; set; }

    public Guid SecurityId { get; set; }

    public DateTime EvaluatedAtUtc { get; set; }

    public string Decision { get; set; } = string.Empty;

    public string PolicyVersion { get; set; } = string.Empty;

    public string PolicyDigest { get; set; } = string.Empty;

    public string PortfolioDigest { get; set; } = string.Empty;

    public string MarketSnapshotDigest { get; set; } = string.Empty;

    public string InputDigest { get; set; } = string.Empty;

    public string AssessmentDigest { get; set; } = string.Empty;

    public string? SizingStatus { get; set; }

    public decimal? SizingMaximumQuantity { get; set; }

    public decimal? SizingMaximumNotional { get; set; }

    public string? SizingCurrency { get; set; }

    public string? SizingBindingConstraint { get; set; }

    public string? SizingReason { get; set; }
}

/// <summary>One limit result of one assessment. Append-only.</summary>
public sealed class RiskLimitResultRecord
{
    public Guid AssessmentId { get; set; }

    public int Ordinal { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public decimal? ObservedValue { get; set; }

    public decimal? LimitValue { get; set; }

    public string Unit { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public string Explanation { get; set; } = string.Empty;
}
