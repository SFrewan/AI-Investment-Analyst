using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PAPER-HARDENING-1A, migration 17: CREATED_NOT_DEPLOYED - see declarations/deployment/paper-hardening-1a-manifest.json.
    /// Additive and enforcement only: creates paper_reconciliations (reconciliation-persistence@2 summaries) and installs the
    /// database-level paper marker guard - BEFORE INSERT OR UPDATE row triggers on ledger_entries and position_events that
    /// refuse an unmarked row written by the paper_runtime role. No existing row is read for rewriting, updated or deleted;
    /// existing V1 reconciliation items stay as they are.
    /// </summary>
    public partial class PaperHardening1A : Migration
    {
        /// <summary>The stable SQLSTATE and constraint name the guard raises with: check_violation / paper_marker_guard.</summary>
        public const string GuardConstraint = "paper_marker_guard";

        /// <summary>
        /// The marker guard. Scoped to the paper_runtime role by PostgreSQL's own identity - session_user (fixed at login; only
        /// a superuser can change it) or current_user (the effective role) - never by anything the application says. Other
        /// writers (paper_migrator, the test and bootstrap roles, the platform's own book) are untouched: their NULL-marker
        /// rows keep their meaning. paper_runtime cannot disable, alter or drop a trigger (owner only), cannot SET ROLE (it is a
        /// member of no role) and cannot set session_replication_role (superuser only). Row triggers fire for every INSERT
        /// shape - VALUES, multi-row, INSERT ... SELECT, prepared, COPY, writable CTE - and for UPDATE.
        /// </summary>
        internal const string MarkerGuardSql = """
            CREATE FUNCTION paper_ledger_marker_guard() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF session_user = 'paper_runtime' OR current_user = 'paper_runtime' THEN
                    IF NEW.paper_account_id IS NULL OR NEW.paper_ordinal IS NULL THEN
                        RAISE EXCEPTION USING ERRCODE = 'check_violation', CONSTRAINT = 'paper_marker_guard', TABLE = 'ledger_entries',
                            MESSAGE = 'PaperMarkerRequired: paper_runtime may not write a ledger_entries row without paper_account_id and paper_ordinal.';
                    END IF;
                END IF;
                RETURN NEW;
            END $$;

            CREATE FUNCTION paper_position_marker_guard() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF session_user = 'paper_runtime' OR current_user = 'paper_runtime' THEN
                    IF NEW.paper_account_id IS NULL OR NEW.security_id IS NULL OR NEW.sequence IS NULL THEN
                        RAISE EXCEPTION USING ERRCODE = 'check_violation', CONSTRAINT = 'paper_marker_guard', TABLE = 'position_events',
                            MESSAGE = 'PaperMarkerRequired: paper_runtime may not write a position_events row without paper_account_id, security_id and sequence.';
                    END IF;
                END IF;
                RETURN NEW;
            END $$;

            CREATE TRIGGER trg_ledger_entries_paper_marker_guard BEFORE INSERT OR UPDATE ON ledger_entries
                FOR EACH ROW EXECUTE FUNCTION paper_ledger_marker_guard();

            CREATE TRIGGER trg_position_events_paper_marker_guard BEFORE INSERT OR UPDATE ON position_events
                FOR EACH ROW EXECUTE FUNCTION paper_position_marker_guard();
            """;

        internal const string DropMarkerGuardSql = """
            DROP TRIGGER trg_position_events_paper_marker_guard ON position_events;
            DROP TRIGGER trg_ledger_entries_paper_marker_guard ON ledger_entries;
            DROP FUNCTION paper_position_marker_guard();
            DROP FUNCTION paper_ledger_marker_guard();
            """;

        /// <summary>
        /// Refuses a downgrade that would discard reconciliation-persistence@2 evidence: once a V2 summary exists, the items
        /// beside it are only its exceptions, and without the summary they would read as a complete V1 record. A forward fix is
        /// required instead. An unused table rolls back cleanly.
        /// </summary>
        internal const string RollbackGuardSql = """
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM paper_reconciliations) THEN
                    RAISE EXCEPTION 'PaperHardening1ARollbackRefused: % reconciliation-persistence@2 record(s) exist; a downgrade would discard their summaries and misread their exception items as complete V1 records. Forward fix only.', (SELECT count(*) FROM paper_reconciliations);
                END IF;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "paper_reconciliations",
                columns: table => new
                {
                    account_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    persistence_version = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    previous_successful_watermark_sequence = table.Column<long>(type: "bigint", nullable: true),
                    compared_through_sequence = table.Column<long>(type: "bigint", nullable: false),
                    statement_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    internal_state_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    relevant_order_count = table.Column<int>(type: "integer", nullable: false),
                    matched_count = table.Column<int>(type: "integer", nullable: false),
                    mismatch_count = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_reconciliations", x => new { x.account_id, x.sequence });
                    table.CheckConstraint("ck_paper_reconciliations_compared_through", "compared_through_sequence = sequence");
                    table.CheckConstraint("ck_paper_reconciliations_counts", "relevant_order_count >= 0 AND matched_count >= 0 AND mismatch_count >= 0");
                    table.CheckConstraint("ck_paper_reconciliations_kind", "kind IN ('Reconcile', 'Resolve')");
                    table.CheckConstraint("ck_paper_reconciliations_status", "(status = 'Matched' AND mismatch_count = 0) OR (status = 'Mismatched' AND mismatch_count > 0)");
                    table.CheckConstraint("ck_paper_reconciliations_version", "persistence_version = 2");
                    table.CheckConstraint("ck_paper_reconciliations_watermark_before", "previous_successful_watermark_sequence IS NULL OR previous_successful_watermark_sequence < sequence");
                    table.ForeignKey(
                        name: "FK_paper_reconciliations_paper_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "paper_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql(MarkerGuardSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RollbackGuardSql);
            migrationBuilder.Sql(DropMarkerGuardSql);

            migrationBuilder.DropTable(
                name: "paper_reconciliations");
        }
    }
}
