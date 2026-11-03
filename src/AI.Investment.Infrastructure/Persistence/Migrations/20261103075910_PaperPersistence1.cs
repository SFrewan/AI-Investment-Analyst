using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PAPER-PERSISTENCE-1, migration 16: governed paper execution persistence. CREATED_NOT_DEPLOYED - see
    /// declarations/paper-persistence-1-deployment-manifest.json. Adds security_id, sequence and paper_account_id to
    /// position_events; paper_account_id and paper_ordinal to ledger_entries; and creates paper_accounts, paper_orders,
    /// paper_order_transitions, paper_fills, paper_audit_entries, paper_reconciliation_items, risk_assessments and
    /// risk_limit_results. No existing column or row is changed.
    /// </summary>
    public partial class PaperPersistence1 : Migration
    {
        // Hoisted out of the index calls below (CA1861 under warnings-as-errors), as in Phase8BoundedAutonomy. Unchanged lists.
        private static readonly string[] PaperAccountSequence = ["paper_account_id", "sequence"];

        private static readonly string[] PaperAccountOrdinal = ["paper_account_id", "paper_ordinal"];

        private static readonly string[] OrderFillNumber = ["order_intent_id", "fill_number"];

        private static readonly string[] AccountSequence = ["account_id", "sequence"];

        private static readonly string[] AccountIdempotencyKey = ["account_id", "idempotency_key"];

        private static readonly string[] AccountSequenceOrdinal = ["account_id", "sequence", "ordinal"];

        /// <summary>
        /// Refuses the upgrade when position events already exist. None of them can carry an authoritative SecurityId (the
        /// column does not exist before this migration), and a SecurityId is never inferred from a ticker or instrument
        /// label. Such rows need their own governed identity stage first.
        /// </summary>
        internal const string LegacyIdentityGuardSql = """
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM position_events) THEN
                    RAISE EXCEPTION 'LegacyPositionIdentityMigrationRequired: % position_events row(s) exist without an authoritative SecurityId; no ticker is mapped to a SecurityId. Resolve them under a separate governed stage before applying this migration.', (SELECT count(*) FROM position_events);
                END IF;
            END $$;
            """;

        /// <summary>Refuses a rollback that would discard persisted paper or risk records. An empty schema rolls back cleanly.</summary>
        internal const string RollbackGuardSql = """
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM paper_accounts) OR EXISTS (SELECT 1 FROM risk_assessments)
                   OR EXISTS (SELECT 1 FROM position_events WHERE paper_account_id IS NOT NULL)
                   OR EXISTS (SELECT 1 FROM ledger_entries WHERE paper_account_id IS NOT NULL) THEN
                    RAISE EXCEPTION 'PaperPersistenceRollbackRefused: persisted paper or risk records exist; a rollback would discard them.';
                END IF;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LegacyIdentityGuardSql);

            migrationBuilder.AddColumn<string>(
                name: "paper_account_id",
                table: "position_events",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "security_id",
                table: "position_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "sequence",
                table: "position_events",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "paper_account_id",
                table: "ledger_entries",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paper_ordinal",
                table: "ledger_entries",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "paper_accounts",
                columns: table => new
                {
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    state = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    reconciliation_required = table.Column<bool>(type: "boolean", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    ledger_entry_count = table.Column<int>(type: "integer", nullable: false),
                    state_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    audit_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_accounts", x => x.account_id);
                });

            migrationBuilder.CreateTable(
                name: "risk_assessments",
                columns: table => new
                {
                    assessment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    proposal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    security_id = table.Column<Guid>(type: "uuid", nullable: false),
                    evaluated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    decision = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    policy_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    policy_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    portfolio_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    market_snapshot_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    input_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    assessment_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    sizing_status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    sizing_maximum_quantity = table.Column<decimal>(type: "numeric", nullable: true),
                    sizing_maximum_notional = table.Column<decimal>(type: "numeric", nullable: true),
                    sizing_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    sizing_binding_constraint = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    sizing_reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_risk_assessments", x => x.assessment_id);
                });

            migrationBuilder.CreateTable(
                name: "paper_audit_entries",
                columns: table => new
                {
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    subject = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    detail = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_audit_entries", x => new { x.account_id, x.sequence });
                    table.ForeignKey(
                        name: "FK_paper_audit_entries_paper_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "paper_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "paper_orders",
                columns: table => new
                {
                    order_intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    proposal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    security_id = table.Column<Guid>(type: "uuid", nullable: false),
                    display_instrument = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    side = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    order_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    limit_price = table.Column<decimal>(type: "numeric", nullable: true),
                    time_in_force = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    risk_assessment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    policy_decision_id = table.Column<Guid>(type: "uuid", nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    execution_mode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    opportunity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    reservation_price = table.Column<decimal>(type: "numeric", nullable: false),
                    state = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    filled_quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    remaining_quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    needs_reconciliation = table.Column<bool>(type: "boolean", nullable: false),
                    last_transition_sequence = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_orders", x => x.order_intent_id);
                    table.CheckConstraint("ck_paper_orders_execution_mode_paper", "execution_mode = 'Paper'");
                    table.CheckConstraint("ck_paper_orders_quantity_positive", "quantity > 0");
                    table.ForeignKey(
                        name: "FK_paper_orders_paper_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "paper_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "paper_reconciliation_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    ordinal = table.Column<int>(type: "integer", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    subject = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    order_intent_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    detail = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_reconciliation_items", x => x.id);
                    table.ForeignKey(
                        name: "FK_paper_reconciliation_items_paper_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "paper_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "risk_limit_results",
                columns: table => new
                {
                    assessment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ordinal = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    observed_value = table.Column<decimal>(type: "numeric", nullable: true),
                    limit_value = table.Column<decimal>(type: "numeric", nullable: true),
                    unit = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    explanation = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_risk_limit_results", x => new { x.assessment_id, x.ordinal });
                    table.ForeignKey(
                        name: "FK_risk_limit_results_risk_assessments_assessment_id",
                        column: x => x.assessment_id,
                        principalTable: "risk_assessments",
                        principalColumn: "assessment_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "paper_fills",
                columns: table => new
                {
                    fill_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    order_intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    security_id = table.Column<Guid>(type: "uuid", nullable: false),
                    side = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    reference_price = table.Column<decimal>(type: "numeric", nullable: false),
                    fill_price = table.Column<decimal>(type: "numeric", nullable: false),
                    slippage_per_unit = table.Column<decimal>(type: "numeric", nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    fees = table.Column<decimal>(type: "numeric", nullable: false),
                    filled_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    fill_number = table.Column<int>(type: "integer", nullable: false),
                    fill_policy_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    slippage_model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    fee_model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    market_snapshot_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_fills", x => x.fill_id);
                    table.CheckConstraint("ck_paper_fills_quantity_positive", "quantity > 0");
                    table.CheckConstraint("ck_paper_fills_reference_price_positive", "reference_price > 0");
                    table.ForeignKey(
                        name: "FK_paper_fills_paper_orders_order_intent_id",
                        column: x => x.order_intent_id,
                        principalTable: "paper_orders",
                        principalColumn: "order_intent_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "paper_order_transitions",
                columns: table => new
                {
                    order_intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    from_state = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    to_state = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_order_transitions", x => new { x.order_intent_id, x.sequence });
                    table.ForeignKey(
                        name: "FK_paper_order_transitions_paper_orders_order_intent_id",
                        column: x => x.order_intent_id,
                        principalTable: "paper_orders",
                        principalColumn: "order_intent_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_position_events_paper_account_sequence",
                table: "position_events",
                columns: PaperAccountSequence,
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_position_events_paper_identity",
                table: "position_events",
                sql: "paper_account_id IS NULL OR (security_id IS NOT NULL AND sequence IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "ux_ledger_entries_paper_account_ordinal",
                table: "ledger_entries",
                columns: PaperAccountOrdinal,
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_ledger_entries_paper_scope",
                table: "ledger_entries",
                sql: "(paper_account_id IS NULL) = (paper_ordinal IS NULL)");

            migrationBuilder.CreateIndex(
                name: "ux_paper_fills_order_fill_number",
                table: "paper_fills",
                columns: OrderFillNumber,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_paper_order_transitions_account_sequence",
                table: "paper_order_transitions",
                columns: AccountSequence,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_paper_orders_account_idempotency_key",
                table: "paper_orders",
                columns: AccountIdempotencyKey,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_paper_reconciliation_items_account_sequence_ordinal",
                table: "paper_reconciliation_items",
                columns: AccountSequenceOrdinal,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_risk_assessments_evaluated_at_utc",
                table: "risk_assessments",
                column: "evaluated_at_utc");

            migrationBuilder.AddForeignKey(
                name: "FK_ledger_entries_paper_accounts_paper_account_id",
                table: "ledger_entries",
                column: "paper_account_id",
                principalTable: "paper_accounts",
                principalColumn: "account_id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_position_events_paper_accounts_paper_account_id",
                table: "position_events",
                column: "paper_account_id",
                principalTable: "paper_accounts",
                principalColumn: "account_id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RollbackGuardSql);

            migrationBuilder.DropForeignKey(
                name: "FK_ledger_entries_paper_accounts_paper_account_id",
                table: "ledger_entries");

            migrationBuilder.DropForeignKey(
                name: "FK_position_events_paper_accounts_paper_account_id",
                table: "position_events");

            migrationBuilder.DropTable(
                name: "paper_audit_entries");

            migrationBuilder.DropTable(
                name: "paper_fills");

            migrationBuilder.DropTable(
                name: "paper_order_transitions");

            migrationBuilder.DropTable(
                name: "paper_reconciliation_items");

            migrationBuilder.DropTable(
                name: "risk_limit_results");

            migrationBuilder.DropTable(
                name: "paper_orders");

            migrationBuilder.DropTable(
                name: "risk_assessments");

            migrationBuilder.DropTable(
                name: "paper_accounts");

            migrationBuilder.DropIndex(
                name: "ux_position_events_paper_account_sequence",
                table: "position_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_position_events_paper_identity",
                table: "position_events");

            migrationBuilder.DropIndex(
                name: "ux_ledger_entries_paper_account_ordinal",
                table: "ledger_entries");

            migrationBuilder.DropCheckConstraint(
                name: "ck_ledger_entries_paper_scope",
                table: "ledger_entries");

            migrationBuilder.DropColumn(
                name: "paper_account_id",
                table: "position_events");

            migrationBuilder.DropColumn(
                name: "security_id",
                table: "position_events");

            migrationBuilder.DropColumn(
                name: "sequence",
                table: "position_events");

            migrationBuilder.DropColumn(
                name: "paper_account_id",
                table: "ledger_entries");

            migrationBuilder.DropColumn(
                name: "paper_ordinal",
                table: "ledger_entries");
        }
    }
}
