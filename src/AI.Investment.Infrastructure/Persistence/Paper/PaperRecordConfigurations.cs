using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/*
    PAPER-PERSISTENCE-1 mappings. Index and constraint rationale, in one place:

      paper_accounts           PK account_id. sequence is the optimistic concurrency token: two writers saving from the
                               same base cannot both commit.
      paper_orders             PK order_intent_id (deterministic from account + idempotency key, so the same request
                               cannot mint a second row). UNIQUE (account_id, idempotency_key) - the database half of
                               order idempotency. security_id NOT NULL; no ticker column is a key.
      paper_order_transitions  PK (order_intent_id, sequence). Append-only. UNIQUE (account_id, sequence) - one sequence
                               number is one event in the account.
      paper_fills              PK fill_id - the database half of duplicate-fill protection. UNIQUE (order_intent_id,
                               fill_number). security_id NOT NULL; reference_price > 0 checked.
      paper_audit_entries      PK (account_id, sequence). Append-only.
      paper_reconciliation_items PK id; UNIQUE (account_id, sequence, ordinal). Append-only.
      risk_assessments         PK assessment_id (deterministic from the assessment's input digest). Index on
                               evaluated_at_utc for the bounded newest-first read.
      risk_limit_results       PK (assessment_id, ordinal). Append-only.

    No other indexes: every read is by account (covered by the composite keys) or by primary key.

    Every decimal is an unconstrained numeric: it stores the exact value and scale written, so a reload reproduces the
    amounts a digest was computed from. A fixed scale would silently round.
*/

internal static class PaperColumns
{
    public const int AccountIdLength = 100;
    public const int CodeLength = 40;
    public const int DigestLength = 64;
    public const int LabelLength = 64;
    public const int VersionLength = 120;
}

public sealed class PaperAccountRecordConfiguration : IEntityTypeConfiguration<PaperAccountRecord>
{
    public void Configure(EntityTypeBuilder<PaperAccountRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // PAPER-HARDENING-1B: the @1 digests are required of an @1 account and frozen (or absent, for an @2-native account) on
        // an @2 one; the @2 heads are required exactly when digest_version = 2.
        builder.ToTable("paper_accounts", t =>
        {
            t.HasCheckConstraint("ck_paper_accounts_digest_version", "digest_version IN (1, 2)");
            t.HasCheckConstraint("ck_paper_accounts_v1_digests", "digest_version = 2 OR (state_digest IS NOT NULL AND audit_digest IS NOT NULL)");
            t.HasCheckConstraint("ck_paper_accounts_v2_heads",
                "digest_version = 1 OR (history_head IS NOT NULL AND ledger_head IS NOT NULL AND digest_v2_commitment IS NOT NULL AND state_digest_v2 IS NOT NULL)");
            t.HasCheckConstraint("ck_paper_accounts_last_snapshot", "last_snapshot_sequence >= 0 AND last_snapshot_sequence <= sequence");
        });
        builder.HasKey(a => a.AccountId);
        builder.Property(a => a.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength);
        builder.Property(a => a.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
        builder.Property(a => a.State).HasColumnName("state").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(a => a.ReconciliationRequired).HasColumnName("reconciliation_required").IsRequired();
        builder.Property(a => a.Sequence).HasColumnName("sequence").IsRequired().IsConcurrencyToken();
        builder.Property(a => a.LedgerEntryCount).HasColumnName("ledger_entry_count").IsRequired();
        builder.Property(a => a.StateDigest).HasColumnName("state_digest").HasMaxLength(PaperColumns.DigestLength);
        builder.Property(a => a.AuditDigest).HasColumnName("audit_digest").HasMaxLength(PaperColumns.DigestLength);
        builder.Property(a => a.DigestVersion).HasColumnName("digest_version").IsRequired().HasDefaultValue(1).IsConcurrencyToken();
        builder.Property(a => a.HistoryHead).HasColumnName("history_head").HasMaxLength(PaperColumns.DigestLength).IsFixedLength();
        builder.Property(a => a.LedgerHead).HasColumnName("ledger_head").HasMaxLength(PaperColumns.DigestLength).IsFixedLength();
        builder.Property(a => a.DigestV2Commitment).HasColumnName("digest_v2_commitment").HasMaxLength(PaperColumns.DigestLength).IsFixedLength();
        builder.Property(a => a.StateDigestV2).HasColumnName("state_digest_v2").HasMaxLength(PaperColumns.DigestLength).IsFixedLength();
        builder.Property(a => a.LastSnapshotSequence).HasColumnName("last_snapshot_sequence").IsRequired().HasDefaultValue(0L);
    }
}

/// <summary>
/// PAPER-HARDENING-1B: paper_account_snapshots. PK (account_id, snapshot_sequence) - the newest-first and next-older lookups
/// are PK range scans. The payload is bytea: the digests are over the application's canonical bytes, which a JSONB column
/// would not return unchanged.
/// </summary>
public sealed class PaperAccountSnapshotRecordConfiguration : IEntityTypeConfiguration<PaperAccountSnapshotRecord>
{
    public void Configure(EntityTypeBuilder<PaperAccountSnapshotRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_account_snapshots", t =>
        {
            t.HasCheckConstraint("ck_paper_account_snapshots_schema_version", "snapshot_schema_version = 1");
            t.HasCheckConstraint("ck_paper_account_snapshots_digest_version", "digest_version = 2");
            t.HasCheckConstraint("ck_paper_account_snapshots_sequence", "snapshot_sequence > 0 AND ledger_entry_count >= 0");
            t.HasCheckConstraint("ck_paper_account_snapshots_kind", "kind IN ('Transition', 'Threshold', 'Rebuild')");
            t.HasCheckConstraint("ck_paper_account_snapshots_payload", "octet_length(payload) > 0");
            t.HasCheckConstraint("ck_paper_account_snapshots_chain_version", "history_chain_version = 'paper-history-chain@2'");
        });
        builder.HasKey(s => new { s.AccountId, s.SnapshotSequence });
        builder.Property(s => s.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength);
        builder.Property(s => s.SnapshotSequence).HasColumnName("snapshot_sequence");
        builder.Property(s => s.SnapshotSchemaVersion).HasColumnName("snapshot_schema_version").IsRequired();
        builder.Property(s => s.DigestVersion).HasColumnName("digest_version").IsRequired();
        builder.Property(s => s.AccountingPolicyVersion).HasColumnName("accounting_policy_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(s => s.HistoryChainVersion).HasColumnName("history_chain_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(s => s.LedgerEntryCount).HasColumnName("ledger_entry_count").IsRequired();
        builder.Property(s => s.HistoryHead).HasColumnName("history_head").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(s => s.LedgerHead).HasColumnName("ledger_head").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(s => s.Commitment).HasColumnName("commitment").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(s => s.StateDigest).HasColumnName("state_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(s => s.SnapshotDigest).HasColumnName("snapshot_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(s => s.BoundaryOccurredAtUtc).HasColumnName("boundary_occurred_at_utc");
        builder.Property(s => s.BoundarySequence).HasColumnName("boundary_sequence");
        builder.Property(s => s.Payload).HasColumnName("payload").HasColumnType("bytea").IsRequired();
        builder.Property(s => s.Kind).HasColumnName("kind").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(s => s.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();

        builder.HasOne<PaperAccountRecord>().WithMany().HasForeignKey(s => s.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>
/// PAPER-HARDENING-1B: paper_account_digest_transitions - one row per transitioned account (PK account_id), transition_id
/// unique. Its first snapshot is referenced by (account_id, transition_sequence), so that snapshot can never be deleted.
/// </summary>
public sealed class PaperDigestTransitionRecordConfiguration : IEntityTypeConfiguration<PaperDigestTransitionRecord>
{
    public void Configure(EntityTypeBuilder<PaperDigestTransitionRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_account_digest_transitions", t =>
        {
            t.HasCheckConstraint("ck_paper_account_digest_transitions_version", "digest_version = 2");
            t.HasCheckConstraint("ck_paper_account_digest_transitions_sequence", "transition_sequence > 0");
            t.HasCheckConstraint("ck_paper_account_digest_transitions_counts",
                "v1_order_count >= 0 AND v1_transition_count >= 0 AND v1_fill_count >= 0 AND v1_audit_count >= 0 AND v1_ledger_count >= 0 AND v1_position_event_count >= 0 AND v1_reconciliation_count >= 0");
        });
        builder.HasKey(t => t.AccountId);
        builder.Property(t => t.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength);
        builder.Property(t => t.TransitionId).HasColumnName("transition_id").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.TransitionSequence).HasColumnName("transition_sequence").IsRequired();
        builder.Property(t => t.V1StateDigest).HasColumnName("v1_state_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.V1AuditDigest).HasColumnName("v1_audit_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.V1OrderCount).HasColumnName("v1_order_count").IsRequired();
        builder.Property(t => t.V1TransitionCount).HasColumnName("v1_transition_count").IsRequired();
        builder.Property(t => t.V1FillCount).HasColumnName("v1_fill_count").IsRequired();
        builder.Property(t => t.V1AuditCount).HasColumnName("v1_audit_count").IsRequired();
        builder.Property(t => t.V1LedgerCount).HasColumnName("v1_ledger_count").IsRequired();
        builder.Property(t => t.V1PositionEventCount).HasColumnName("v1_position_event_count").IsRequired();
        builder.Property(t => t.V1ReconciliationCount).HasColumnName("v1_reconciliation_count").IsRequired();
        builder.Property(t => t.V2HistoryHead).HasColumnName("v2_history_head").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.V2LedgerHead).HasColumnName("v2_ledger_head").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.V2Commitment).HasColumnName("v2_commitment").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.V2StateDigest).HasColumnName("v2_state_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.SnapshotDigest).HasColumnName("snapshot_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(t => t.AccountingPolicyVersion).HasColumnName("accounting_policy_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(t => t.DigestVersion).HasColumnName("digest_version").IsRequired();
        builder.Property(t => t.TransitionToolVersion).HasColumnName("transition_tool_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(t => t.TransitionedAtUtc).HasColumnName("transitioned_at_utc").IsRequired();
        builder.Property(t => t.OperatorReference).HasColumnName("operator_reference").HasMaxLength(200).IsRequired();

        builder.HasIndex(t => t.TransitionId).IsUnique().HasDatabaseName("ux_paper_account_digest_transitions_transition_id");

        // Supports the snapshot foreign key below (a snapshot delete checks it); one row per transitioned account.
        builder.HasIndex(t => new { t.AccountId, t.TransitionSequence }).HasDatabaseName("ix_paper_account_digest_transitions_snapshot");
        builder.HasOne<PaperAccountRecord>().WithMany().HasForeignKey(t => t.AccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PaperAccountSnapshotRecord>().WithMany().HasForeignKey(t => new { t.AccountId, t.TransitionSequence })
            .HasConstraintName("FK_paper_account_digest_transitions_snapshot").OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class PaperOrderRecordConfiguration : IEntityTypeConfiguration<PaperOrderRecord>
{
    public void Configure(EntityTypeBuilder<PaperOrderRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_orders", table =>
        {
            table.HasCheckConstraint("ck_paper_orders_quantity_positive", "quantity > 0");
            table.HasCheckConstraint("ck_paper_orders_execution_mode_paper", "execution_mode = 'Paper'");
        });

        builder.HasKey(o => o.OrderIntentId);
        builder.Property(o => o.OrderIntentId).HasColumnName("order_intent_id").ValueGeneratedNever();
        builder.Property(o => o.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength).IsRequired();
        builder.Property(o => o.ProposalId).HasColumnName("proposal_id").IsRequired();
        builder.Property(o => o.SecurityId).HasColumnName("security_id").IsRequired();
        builder.Property(o => o.DisplayInstrument).HasColumnName("display_instrument").HasMaxLength(PaperColumns.LabelLength).IsRequired();
        builder.Property(o => o.Side).HasColumnName("side").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(o => o.Quantity).HasColumnName("quantity").HasColumnType("numeric").IsRequired();
        builder.Property(o => o.OrderType).HasColumnName("order_type").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(o => o.LimitPrice).HasColumnName("limit_price").HasColumnType("numeric");
        builder.Property(o => o.TimeInForce).HasColumnName("time_in_force").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(o => o.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();
        builder.Property(o => o.RiskAssessmentId).HasColumnName("risk_assessment_id").IsRequired();
        builder.Property(o => o.PolicyDecisionId).HasColumnName("policy_decision_id").IsRequired();
        builder.Property(o => o.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(200).IsRequired();
        builder.Property(o => o.ExecutionMode).HasColumnName("execution_mode").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(o => o.OpportunityId).HasColumnName("opportunity_id").IsRequired();
        builder.Property(o => o.StrategyId).HasColumnName("strategy_id");
        builder.Property(o => o.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
        builder.Property(o => o.ReservationPrice).HasColumnName("reservation_price").HasColumnType("numeric").IsRequired();
        builder.Property(o => o.State).HasColumnName("state").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(o => o.FilledQuantity).HasColumnName("filled_quantity").HasColumnType("numeric").IsRequired();
        builder.Property(o => o.RemainingQuantity).HasColumnName("remaining_quantity").HasColumnType("numeric").IsRequired();
        builder.Property(o => o.NeedsReconciliation).HasColumnName("needs_reconciliation").IsRequired();
        builder.Property(o => o.LastTransitionSequence).HasColumnName("last_transition_sequence").IsRequired();

        builder.HasOne<PaperAccountRecord>().WithMany().HasForeignKey(o => o.AccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(o => new { o.AccountId, o.IdempotencyKey }).IsUnique().HasDatabaseName("ux_paper_orders_account_idempotency_key");

        // PAPER-HARDENING-1B (ADR §12). Tail load and reconciliation: orders changed after a snapshot or watermark.
        builder.HasIndex(o => new { o.AccountId, o.LastTransitionSequence }).HasDatabaseName("ix_paper_orders_account_last_transition");

        // The active-order load: a few rows per account, maintained only when an order's state changes.
        // PAPER-REAL-READINESS-1: one strategy's orders inside an account, for its exposure.
        builder.HasIndex(o => new { o.AccountId, o.StrategyId }).HasDatabaseName("ix_paper_orders_account_strategy");

        builder.HasIndex(o => o.AccountId).HasDatabaseName("ix_paper_orders_account_active")
            .HasFilter("state NOT IN ('Filled', 'Cancelled', 'Rejected', 'Expired', 'Resolved')");

        // The dashboard's latest 200 orders: a LIMIT scan in exactly the projection's order.
        builder.HasIndex(o => new { o.AccountId, o.CreatedAtUtc, o.OrderIntentId }).IsDescending(false, true, false)
            .HasDatabaseName("ix_paper_orders_account_created");
    }
}

public sealed class PaperOrderTransitionRecordConfiguration : IEntityTypeConfiguration<PaperOrderTransitionRecord>
{
    public void Configure(EntityTypeBuilder<PaperOrderTransitionRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_order_transitions");
        builder.HasKey(t => new { t.OrderIntentId, t.Sequence });
        builder.Property(t => t.OrderIntentId).HasColumnName("order_intent_id");
        builder.Property(t => t.Sequence).HasColumnName("sequence");
        builder.Property(t => t.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength).IsRequired();
        builder.Property(t => t.FromState).HasColumnName("from_state").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(t => t.ToState).HasColumnName("to_state").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(t => t.AtUtc).HasColumnName("at_utc").IsRequired();
        builder.Property(t => t.Reason).HasColumnName("reason").IsRequired();

        builder.HasOne<PaperOrderRecord>().WithMany().HasForeignKey(t => t.OrderIntentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(t => new { t.AccountId, t.Sequence }).IsUnique().HasDatabaseName("ux_paper_order_transitions_account_sequence");
    }
}

public sealed class PaperFillRecordConfiguration : IEntityTypeConfiguration<PaperFillRecord>
{
    public void Configure(EntityTypeBuilder<PaperFillRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_fills", table =>
        {
            table.HasCheckConstraint("ck_paper_fills_quantity_positive", "quantity > 0");
            table.HasCheckConstraint("ck_paper_fills_reference_price_positive", "reference_price > 0");
        });

        builder.HasKey(f => f.FillId);
        builder.Property(f => f.FillId).HasColumnName("fill_id").HasMaxLength(80);
        builder.Property(f => f.OrderIntentId).HasColumnName("order_intent_id").IsRequired();
        builder.Property(f => f.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength).IsRequired();
        builder.Property(f => f.SecurityId).HasColumnName("security_id").IsRequired();
        builder.Property(f => f.Side).HasColumnName("side").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(f => f.Quantity).HasColumnName("quantity").HasColumnType("numeric").IsRequired();
        builder.Property(f => f.ReferencePrice).HasColumnName("reference_price").HasColumnType("numeric").IsRequired();
        builder.Property(f => f.Price).HasColumnName("fill_price").HasColumnType("numeric").IsRequired();
        builder.Property(f => f.SlippagePerUnit).HasColumnName("slippage_per_unit").HasColumnType("numeric").IsRequired();
        builder.Property(f => f.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
        builder.Property(f => f.Fees).HasColumnName("fees").HasColumnType("numeric").IsRequired();
        builder.Property(f => f.FilledAtUtc).HasColumnName("filled_at_utc").IsRequired();
        builder.Property(f => f.FillNumber).HasColumnName("fill_number").IsRequired();
        builder.Property(f => f.FillPolicyVersion).HasColumnName("fill_policy_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(f => f.SlippageModel).HasColumnName("slippage_model").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(f => f.FeeModel).HasColumnName("fee_model").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(f => f.MarketSnapshotDigest).HasColumnName("market_snapshot_digest").HasMaxLength(PaperColumns.DigestLength).IsRequired();

        builder.HasOne<PaperOrderRecord>().WithMany().HasForeignKey(f => f.OrderIntentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(f => new { f.OrderIntentId, f.FillNumber }).IsUnique().HasDatabaseName("ux_paper_fills_order_fill_number");

        // PAPER-HARDENING-1B (ADR §12): the dashboard's latest 200 fills, a LIMIT scan in exactly the projection's order.
        builder.HasIndex(f => new { f.AccountId, f.FilledAtUtc, f.OrderIntentId, f.FillNumber }).IsDescending(false, true, false, true)
            .HasDatabaseName("ix_paper_fills_account_filled");
    }
}

public sealed class PaperAuditEntryRecordConfiguration : IEntityTypeConfiguration<PaperAuditEntryRecord>
{
    public void Configure(EntityTypeBuilder<PaperAuditEntryRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_audit_entries");
        builder.HasKey(a => new { a.AccountId, a.Sequence });
        builder.Property(a => a.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength);
        builder.Property(a => a.Sequence).HasColumnName("sequence");
        builder.Property(a => a.AtUtc).HasColumnName("at_utc").IsRequired();
        builder.Property(a => a.Kind).HasColumnName("kind").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(a => a.Subject).HasColumnName("subject").HasMaxLength(200).IsRequired();
        builder.Property(a => a.Detail).HasColumnName("detail").IsRequired();

        builder.HasOne<PaperAccountRecord>().WithMany().HasForeignKey(a => a.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class PaperReconciliationItemRecordConfiguration : IEntityTypeConfiguration<PaperReconciliationItemRecord>
{
    public void Configure(EntityTypeBuilder<PaperReconciliationItemRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_reconciliation_items");
        builder.HasKey(r => r.ReconciliationItemId);
        builder.Property(r => r.ReconciliationItemId).HasColumnName("id").ValueGeneratedNever();
        builder.Property(r => r.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength).IsRequired();
        builder.Property(r => r.Sequence).HasColumnName("sequence").IsRequired();
        builder.Property(r => r.Ordinal).HasColumnName("ordinal").IsRequired();
        builder.Property(r => r.OccurredAtUtc).HasColumnName("occurred_at_utc").IsRequired();
        builder.Property(r => r.Subject).HasColumnName("subject").HasMaxLength(200).IsRequired();
        builder.Property(r => r.OrderIntentId).HasColumnName("order_intent_id");
        builder.Property(r => r.Status).HasColumnName("status").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.Detail).HasColumnName("detail").IsRequired();

        builder.HasOne<PaperAccountRecord>().WithMany().HasForeignKey(r => r.AccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(r => new { r.AccountId, r.Sequence, r.Ordinal }).IsUnique().HasDatabaseName("ux_paper_reconciliation_items_account_sequence_ordinal");
    }
}

/// <summary>PAPER-HARDENING-1A: reconciliation-persistence@2 summaries (migration 17).</summary>
public sealed class PaperReconciliationSummaryRecordConfiguration : IEntityTypeConfiguration<PaperReconciliationSummaryRecord>
{
    public void Configure(EntityTypeBuilder<PaperReconciliationSummaryRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_reconciliations", t =>
        {
            t.HasCheckConstraint("ck_paper_reconciliations_version", "persistence_version = 2");
            t.HasCheckConstraint("ck_paper_reconciliations_compared_through", "compared_through_sequence = sequence");
            t.HasCheckConstraint("ck_paper_reconciliations_watermark_before",
                "previous_successful_watermark_sequence IS NULL OR previous_successful_watermark_sequence < sequence");
            t.HasCheckConstraint("ck_paper_reconciliations_counts", "relevant_order_count >= 0 AND matched_count >= 0 AND mismatch_count >= 0");
            t.HasCheckConstraint("ck_paper_reconciliations_status",
                "(status = 'Matched' AND mismatch_count = 0) OR (status = 'Mismatched' AND mismatch_count > 0)");
            t.HasCheckConstraint("ck_paper_reconciliations_kind", "kind IN ('Reconcile', 'Resolve')");
        });
        builder.HasKey(r => new { r.AccountId, r.Sequence });
        builder.Property(r => r.AccountId).HasColumnName("account_id").HasMaxLength(PaperColumns.AccountIdLength).IsRequired();
        builder.Property(r => r.Sequence).HasColumnName("sequence").IsRequired();
        builder.Property(r => r.PersistenceVersion).HasColumnName("persistence_version").IsRequired();
        builder.Property(r => r.Kind).HasColumnName("kind").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.OccurredAtUtc).HasColumnName("occurred_at_utc").IsRequired();
        builder.Property(r => r.PreviousSuccessfulWatermarkSequence).HasColumnName("previous_successful_watermark_sequence");
        builder.Property(r => r.ComparedThroughSequence).HasColumnName("compared_through_sequence").IsRequired();
        builder.Property(r => r.StatementDigest).HasColumnName("statement_digest").HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(r => r.InternalStateDigest).HasColumnName("internal_state_digest").HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(r => r.RelevantOrderCount).HasColumnName("relevant_order_count").IsRequired();
        builder.Property(r => r.MatchedCount).HasColumnName("matched_count").IsRequired();
        builder.Property(r => r.MismatchCount).HasColumnName("mismatch_count").IsRequired();
        builder.Property(r => r.Status).HasColumnName("status").HasMaxLength(PaperColumns.CodeLength).IsRequired();

        builder.HasOne<PaperAccountRecord>().WithMany().HasForeignKey(r => r.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class RiskAssessmentRecordConfiguration : IEntityTypeConfiguration<RiskAssessmentRecord>
{
    public void Configure(EntityTypeBuilder<RiskAssessmentRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("risk_assessments");
        builder.HasKey(r => r.AssessmentId);
        builder.Property(r => r.AssessmentId).HasColumnName("assessment_id").ValueGeneratedNever();
        builder.Property(r => r.ProposalId).HasColumnName("proposal_id").IsRequired();
        builder.Property(r => r.SecurityId).HasColumnName("security_id").IsRequired();
        builder.Property(r => r.EvaluatedAtUtc).HasColumnName("evaluated_at_utc").IsRequired();
        builder.Property(r => r.Decision).HasColumnName("decision").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.PolicyVersion).HasColumnName("policy_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(r => r.PolicyDigest).HasColumnName("policy_digest").HasMaxLength(PaperColumns.DigestLength).IsRequired();
        builder.Property(r => r.PortfolioDigest).HasColumnName("portfolio_digest").HasMaxLength(PaperColumns.DigestLength).IsRequired();
        builder.Property(r => r.MarketSnapshotDigest).HasColumnName("market_snapshot_digest").HasMaxLength(PaperColumns.DigestLength).IsRequired();
        builder.Property(r => r.InputDigest).HasColumnName("input_digest").HasMaxLength(PaperColumns.DigestLength).IsRequired();
        builder.Property(r => r.AssessmentDigest).HasColumnName("assessment_digest").HasMaxLength(PaperColumns.DigestLength).IsRequired();
        builder.Property(r => r.StrategyId).HasColumnName("strategy_id");
        builder.Property(r => r.SizingStatus).HasColumnName("sizing_status").HasMaxLength(PaperColumns.CodeLength);
        builder.Property(r => r.SizingMaximumQuantity).HasColumnName("sizing_maximum_quantity").HasColumnType("numeric");
        builder.Property(r => r.SizingMaximumNotional).HasColumnName("sizing_maximum_notional").HasColumnType("numeric");
        builder.Property(r => r.SizingCurrency).HasColumnName("sizing_currency").HasMaxLength(3);
        builder.Property(r => r.SizingBindingConstraint).HasColumnName("sizing_binding_constraint").HasMaxLength(PaperColumns.CodeLength);
        builder.Property(r => r.SizingReason).HasColumnName("sizing_reason").HasMaxLength(PaperColumns.CodeLength);

        builder.HasIndex(r => r.EvaluatedAtUtc).HasDatabaseName("ix_risk_assessments_evaluated_at_utc");
    }
}

public sealed class RiskLimitResultRecordConfiguration : IEntityTypeConfiguration<RiskLimitResultRecord>
{
    public void Configure(EntityTypeBuilder<RiskLimitResultRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("risk_limit_results");
        builder.HasKey(r => new { r.AssessmentId, r.Ordinal });
        builder.Property(r => r.AssessmentId).HasColumnName("assessment_id");
        builder.Property(r => r.Ordinal).HasColumnName("ordinal");
        builder.Property(r => r.Kind).HasColumnName("kind").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.Status).HasColumnName("status").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.ObservedValue).HasColumnName("observed_value").HasColumnType("numeric");
        builder.Property(r => r.LimitValue).HasColumnName("limit_value").HasColumnType("numeric");
        builder.Property(r => r.Unit).HasColumnName("unit").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.Reason).HasColumnName("reason").HasMaxLength(PaperColumns.CodeLength).IsRequired();
        builder.Property(r => r.Explanation).HasColumnName("explanation").IsRequired();

        builder.HasOne<RiskAssessmentRecord>().WithMany().HasForeignKey(r => r.AssessmentId).OnDelete(DeleteBehavior.Restrict);
    }
}
