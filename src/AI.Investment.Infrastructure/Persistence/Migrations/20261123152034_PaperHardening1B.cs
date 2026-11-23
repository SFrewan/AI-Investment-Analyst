using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PAPER-HARDENING-1B, migration 18: CREATED_NOT_DEPLOYED - see declarations/deployment/paper-hardening-1b-manifest.json.
    /// Additive only. Creates paper_account_snapshots (non-authoritative running-state snapshots, bytea canonical payload) and
    /// paper_account_digest_transitions (the immutable @1 -> @2 transition anchors); adds to paper_accounts digest_version
    /// (default 1, so every existing account stays @1), the @2 heads, commitment and state digest (null until an account is
    /// on @2) and last_snapshot_sequence (default 0); relaxes state_digest / audit_digest to nullable for accounts born on @2
    /// (guarded by ck_paper_accounts_v1_digests); and adds the four bounded-read indexes. It transitions no account, writes
    /// no snapshot, and reads, updates or deletes no economic row.
    /// </summary>
    public partial class PaperHardening1B : Migration
    {
        // Hoisted out of the calls below (CA1861 under warnings-as-errors), as in PaperPersistence1. Unchanged lists.
        private static readonly string[] SnapshotKey = ["account_id", "snapshot_sequence"];

        private static readonly string[] AccountCreated = ["account_id", "created_at_utc", "order_intent_id"];

        private static readonly bool[] AccountCreatedDescending = [false, true, false];

        private static readonly string[] AccountLastTransition = ["account_id", "last_transition_sequence"];

        private static readonly string[] AccountFilled = ["account_id", "filled_at_utc", "order_intent_id", "fill_number"];

        private static readonly bool[] AccountFilledDescending = [false, true, false, true];

        private static readonly string[] AnchorSnapshot = ["account_id", "transition_sequence"];

        /// <summary>
        /// Refuses a downgrade once anything @2 exists: a transitioned or @2-native account, a transition anchor or a snapshot.
        /// A pre-1B binary would read an @2 account's frozen (or absent) @1 digests as current and must never run against it.
        /// Forward fix only. Before any @2 data the migration rolls back cleanly and no pre-existing row has changed.
        /// </summary>
        internal const string RollbackGuardSql = """
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM paper_accounts WHERE digest_version <> 1)
                    OR EXISTS (SELECT 1 FROM paper_account_digest_transitions)
                    OR EXISTS (SELECT 1 FROM paper_account_snapshots) THEN
                    RAISE EXCEPTION 'PaperHardening1BRollbackRefusedAfterV2Transition: % @2 account(s), % transition anchor(s) and % snapshot(s) exist; a downgrade would leave pre-1B binaries reading @2 accounts. Forward fix only.',
                        (SELECT count(*) FROM paper_accounts WHERE digest_version <> 1), (SELECT count(*) FROM paper_account_digest_transitions), (SELECT count(*) FROM paper_account_snapshots);
                END IF;
            END $$;
            """;
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "state_digest",
                table: "paper_accounts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);

            migrationBuilder.AlterColumn<string>(
                name: "audit_digest",
                table: "paper_accounts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);

            migrationBuilder.AddColumn<string>(
                name: "digest_v2_commitment",
                table: "paper_accounts",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "digest_version",
                table: "paper_accounts",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "history_head",
                table: "paper_accounts",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "last_snapshot_sequence",
                table: "paper_accounts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "ledger_head",
                table: "paper_accounts",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "state_digest_v2",
                table: "paper_accounts",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "paper_account_snapshots",
                columns: table => new
                {
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    snapshot_sequence = table.Column<long>(type: "bigint", nullable: false),
                    snapshot_schema_version = table.Column<int>(type: "integer", nullable: false),
                    digest_version = table.Column<int>(type: "integer", nullable: false),
                    accounting_policy_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    history_chain_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    ledger_entry_count = table.Column<long>(type: "bigint", nullable: false),
                    history_head = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    ledger_head = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    commitment = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    state_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    snapshot_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    boundary_occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    boundary_sequence = table.Column<long>(type: "bigint", nullable: true),
                    payload = table.Column<byte[]>(type: "bytea", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_account_snapshots", x => new { x.account_id, x.snapshot_sequence });
                    table.CheckConstraint("ck_paper_account_snapshots_chain_version", "history_chain_version = 'paper-history-chain@2'");
                    table.CheckConstraint("ck_paper_account_snapshots_digest_version", "digest_version = 2");
                    table.CheckConstraint("ck_paper_account_snapshots_kind", "kind IN ('Transition', 'Threshold', 'Rebuild')");
                    table.CheckConstraint("ck_paper_account_snapshots_payload", "octet_length(payload) > 0");
                    table.CheckConstraint("ck_paper_account_snapshots_schema_version", "snapshot_schema_version = 1");
                    table.CheckConstraint("ck_paper_account_snapshots_sequence", "snapshot_sequence > 0 AND ledger_entry_count >= 0");
                    table.ForeignKey(
                        name: "FK_paper_account_snapshots_paper_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "paper_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "paper_account_digest_transitions",
                columns: table => new
                {
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    transition_id = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    transition_sequence = table.Column<long>(type: "bigint", nullable: false),
                    v1_state_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    v1_audit_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    v1_order_count = table.Column<long>(type: "bigint", nullable: false),
                    v1_transition_count = table.Column<long>(type: "bigint", nullable: false),
                    v1_fill_count = table.Column<long>(type: "bigint", nullable: false),
                    v1_audit_count = table.Column<long>(type: "bigint", nullable: false),
                    v1_ledger_count = table.Column<long>(type: "bigint", nullable: false),
                    v1_position_event_count = table.Column<long>(type: "bigint", nullable: false),
                    v1_reconciliation_count = table.Column<long>(type: "bigint", nullable: false),
                    v2_history_head = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    v2_ledger_head = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    v2_commitment = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    v2_state_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    snapshot_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    accounting_policy_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    digest_version = table.Column<int>(type: "integer", nullable: false),
                    transition_tool_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    transitioned_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    operator_reference = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_account_digest_transitions", x => x.account_id);
                    table.CheckConstraint("ck_paper_account_digest_transitions_counts", "v1_order_count >= 0 AND v1_transition_count >= 0 AND v1_fill_count >= 0 AND v1_audit_count >= 0 AND v1_ledger_count >= 0 AND v1_position_event_count >= 0 AND v1_reconciliation_count >= 0");
                    table.CheckConstraint("ck_paper_account_digest_transitions_sequence", "transition_sequence > 0");
                    table.CheckConstraint("ck_paper_account_digest_transitions_version", "digest_version = 2");
                    table.ForeignKey(
                        name: "FK_paper_account_digest_transitions_paper_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "paper_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_paper_account_digest_transitions_snapshot",
                        columns: x => new { x.account_id, x.transition_sequence },
                        principalTable: "paper_account_snapshots",
                        principalColumns: SnapshotKey,
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_paper_orders_account_active",
                table: "paper_orders",
                column: "account_id",
                filter: "state NOT IN ('Filled', 'Cancelled', 'Rejected', 'Expired', 'Resolved')");

            migrationBuilder.CreateIndex(
                name: "ix_paper_orders_account_created",
                table: "paper_orders",
                columns: AccountCreated,
                descending: AccountCreatedDescending);

            migrationBuilder.CreateIndex(
                name: "ix_paper_orders_account_last_transition",
                table: "paper_orders",
                columns: AccountLastTransition);

            migrationBuilder.CreateIndex(
                name: "ix_paper_fills_account_filled",
                table: "paper_fills",
                columns: AccountFilled,
                descending: AccountFilledDescending);

            migrationBuilder.AddCheckConstraint(
                name: "ck_paper_accounts_digest_version",
                table: "paper_accounts",
                sql: "digest_version IN (1, 2)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_paper_accounts_last_snapshot",
                table: "paper_accounts",
                sql: "last_snapshot_sequence >= 0 AND last_snapshot_sequence <= sequence");

            migrationBuilder.AddCheckConstraint(
                name: "ck_paper_accounts_v1_digests",
                table: "paper_accounts",
                sql: "digest_version = 2 OR (state_digest IS NOT NULL AND audit_digest IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_paper_accounts_v2_heads",
                table: "paper_accounts",
                sql: "digest_version = 1 OR (history_head IS NOT NULL AND ledger_head IS NOT NULL AND digest_v2_commitment IS NOT NULL AND state_digest_v2 IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "ix_paper_account_digest_transitions_snapshot",
                table: "paper_account_digest_transitions",
                columns: AnchorSnapshot);

            migrationBuilder.CreateIndex(
                name: "ux_paper_account_digest_transitions_transition_id",
                table: "paper_account_digest_transitions",
                column: "transition_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RollbackGuardSql);

            migrationBuilder.DropTable(
                name: "paper_account_digest_transitions");

            migrationBuilder.DropTable(
                name: "paper_account_snapshots");

            migrationBuilder.DropIndex(
                name: "ix_paper_orders_account_active",
                table: "paper_orders");

            migrationBuilder.DropIndex(
                name: "ix_paper_orders_account_created",
                table: "paper_orders");

            migrationBuilder.DropIndex(
                name: "ix_paper_orders_account_last_transition",
                table: "paper_orders");

            migrationBuilder.DropIndex(
                name: "ix_paper_fills_account_filled",
                table: "paper_fills");

            migrationBuilder.DropCheckConstraint(
                name: "ck_paper_accounts_digest_version",
                table: "paper_accounts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_paper_accounts_last_snapshot",
                table: "paper_accounts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_paper_accounts_v1_digests",
                table: "paper_accounts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_paper_accounts_v2_heads",
                table: "paper_accounts");

            migrationBuilder.DropColumn(
                name: "digest_v2_commitment",
                table: "paper_accounts");

            migrationBuilder.DropColumn(
                name: "digest_version",
                table: "paper_accounts");

            migrationBuilder.DropColumn(
                name: "history_head",
                table: "paper_accounts");

            migrationBuilder.DropColumn(
                name: "last_snapshot_sequence",
                table: "paper_accounts");

            migrationBuilder.DropColumn(
                name: "ledger_head",
                table: "paper_accounts");

            migrationBuilder.DropColumn(
                name: "state_digest_v2",
                table: "paper_accounts");

            // Exactly migration 17's columns again: NOT NULL with no default. The guard above has proven no @2 account exists,
            // and ck_paper_accounts_v1_digests means every @1 account has both digests, so no NULL can be present.
            migrationBuilder.Sql("ALTER TABLE paper_accounts ALTER COLUMN state_digest SET NOT NULL;");
            migrationBuilder.Sql("ALTER TABLE paper_accounts ALTER COLUMN audit_digest SET NOT NULL;");
        }
    }
}
