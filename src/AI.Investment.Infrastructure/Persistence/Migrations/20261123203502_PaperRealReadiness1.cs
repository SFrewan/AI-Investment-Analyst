using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PAPER-REAL-READINESS-1, migration 19: CREATED_NOT_DEPLOYED - see declarations/deployment/paper-real-readiness-1-manifest.json.
    /// Additive only.
    /// <list type="bullet">
    /// <item>Creates the paper instrument registry paper_instruments: every SecurityId is exactly one of Synthetic (a controlled
    /// instrument, never a Security Master security - a trigger refuses a Synthetic row whose id is in securities) or
    /// SecurityMaster (master_security_id = security_id, a foreign key to securities; never the reserved controlled namespace).</item>
    /// <item>Registers, from evidence only, the reserved-namespace synthetic instruments the existing paper rows already carry
    /// (the identities the controlled declaration made executable); nothing else is registered.</item>
    /// <item>Adds foreign keys from paper_orders, paper_fills and risk_assessments to the registry, and a guard trigger for paper
    /// position events, so no arbitrary GUID can enter a new paper row. The foreign keys are added NOT VALID - every new row is
    /// checked, no existing row is rewritten - and validated in the same migration wherever every existing row is registered.</item>
    /// <item>Adds nullable strategy_id to paper_orders and risk_assessments, with an index; existing rows keep null (no strategy
    /// is fabricated for history).</item>
    /// </list>
    /// It updates or deletes no economic row, transitions nothing and writes no snapshot.
    /// </summary>
    public partial class PaperRealReadiness1 : Migration
    {
        // Hoisted out of the calls below (CA1861 under warnings-as-errors), as in the earlier paper migrations.
        private static readonly string[] AccountStrategy = ["account_id", "strategy_id"];

        /// <summary>Synthetic and SecurityMaster stay disjoint: a Security Master id can never be registered as synthetic.</summary>
        internal const string KindGuardSql = """
            CREATE FUNCTION paper_instrument_kind_guard() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.instrument_kind = 'Synthetic' AND EXISTS (SELECT 1 FROM securities WHERE id = NEW.security_id) THEN
                    RAISE EXCEPTION 'PaperInstrumentSyntheticIsSecurityMaster: % is a Security Master security and cannot be registered as synthetic', NEW.security_id
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER trg_paper_instruments_kind_guard BEFORE INSERT OR UPDATE ON paper_instruments FOR EACH ROW EXECUTE FUNCTION paper_instrument_kind_guard();
            ALTER TABLE paper_instruments ADD CONSTRAINT fk_paper_instruments_securities FOREIGN KEY (master_security_id) REFERENCES securities (id) ON DELETE RESTRICT;
            """;

        /// <summary>
        /// Evidence-only registration: the reserved controlled-namespace identities existing paper rows carry, and only those.
        /// A non-reserved identity is never classified here; its legacy rows stay as they are, outside the validated keys.
        /// </summary>
        internal const string BackfillSql = """
            INSERT INTO paper_instruments (security_id, instrument_kind, master_security_id, display_symbol, registered_at_utc, registered_by)
            SELECT ids.security_id, 'Synthetic', NULL,
                   coalesce((SELECT max(o.display_instrument) FROM paper_orders o WHERE o.security_id = ids.security_id), ''),
                   now(), 'PaperRealReadiness1: reserved controlled-paper identity already carried by paper rows'
            FROM (SELECT security_id FROM paper_orders
                  UNION SELECT security_id FROM paper_fills
                  UNION SELECT security_id FROM risk_assessments
                  UNION SELECT security_id FROM position_events WHERE paper_account_id IS NOT NULL AND security_id IS NOT NULL) ids
            WHERE ids.security_id::text LIKE 'c0a7ed00-0000-0000-0000-%'
              AND ids.security_id::text <> 'c0a7ed00-0000-0000-0000-000000000000'
              AND NOT EXISTS (SELECT 1 FROM securities s WHERE s.id = ids.security_id);
            """;

        /// <summary>No new paper row may carry an unregistered SecurityId. NOT VALID: existing rows are not rewritten or re-judged here.</summary>
        internal const string ForeignKeysSql = """
            ALTER TABLE paper_orders ADD CONSTRAINT fk_paper_orders_paper_instruments FOREIGN KEY (security_id) REFERENCES paper_instruments (security_id) ON DELETE RESTRICT NOT VALID;
            ALTER TABLE paper_fills ADD CONSTRAINT fk_paper_fills_paper_instruments FOREIGN KEY (security_id) REFERENCES paper_instruments (security_id) ON DELETE RESTRICT NOT VALID;
            ALTER TABLE risk_assessments ADD CONSTRAINT fk_risk_assessments_paper_instruments FOREIGN KEY (security_id) REFERENCES paper_instruments (security_id) ON DELETE RESTRICT NOT VALID;
            CREATE FUNCTION paper_position_instrument_guard() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = public AS $$
            BEGIN
                -- A null identity is left to ck_position_events_paper_identity, which reports it as what it is.
                IF NEW.paper_account_id IS NOT NULL AND NEW.security_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM paper_instruments WHERE security_id = NEW.security_id) THEN
                    RAISE EXCEPTION 'PaperInstrumentNotRegistered: a paper position event names SecurityId %, which is not in the paper instrument registry', NEW.security_id
                        USING ERRCODE = 'foreign_key_violation';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER trg_position_events_paper_instrument_guard BEFORE INSERT OR UPDATE ON position_events FOR EACH ROW EXECUTE FUNCTION paper_position_instrument_guard();
            """;

        /// <summary>Validates each key where every existing row is registered - in the real paper environment, all of them.</summary>
        internal const string ValidateSql = """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM paper_orders o WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = o.security_id)) THEN
                    ALTER TABLE paper_orders VALIDATE CONSTRAINT fk_paper_orders_paper_instruments;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM paper_fills f WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = f.security_id)) THEN
                    ALTER TABLE paper_fills VALIDATE CONSTRAINT fk_paper_fills_paper_instruments;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM risk_assessments r WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = r.security_id)) THEN
                    ALTER TABLE risk_assessments VALIDATE CONSTRAINT fk_risk_assessments_paper_instruments;
                END IF;
            END $$;
            """;

        /// <summary>
        /// Refuses a downgrade once anything only this migration can hold exists: an order or assessment with a strategy, or any
        /// instrument registration other than this migration's own evidence backfill (an operator's registration, SecurityMaster
        /// or synthetic). Dropping them would erase strategy attribution or the registry's proof of identity. Forward fix only.
        /// Before that, the backfilled registrations are derivable again and the downgrade is clean.
        /// </summary>
        internal const string RollbackGuardSql = """
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM paper_orders WHERE strategy_id IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM risk_assessments WHERE strategy_id IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM paper_instruments WHERE instrument_kind = 'SecurityMaster' OR registered_by NOT LIKE 'PaperRealReadiness1:%') THEN
                    RAISE EXCEPTION 'PaperRealReadiness1RollbackRefused: % order(s) and % assessment(s) carry a strategy and % instrument registration(s) are not this migration''s backfill; a downgrade would erase them. Forward fix only.',
                        (SELECT count(*) FROM paper_orders WHERE strategy_id IS NOT NULL), (SELECT count(*) FROM risk_assessments WHERE strategy_id IS NOT NULL),
                        (SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'SecurityMaster' OR registered_by NOT LIKE 'PaperRealReadiness1:%');
                END IF;
            END $$;
            """;

        internal const string DropIntegritySql = """
            DROP TRIGGER trg_position_events_paper_instrument_guard ON position_events;
            DROP FUNCTION paper_position_instrument_guard();
            ALTER TABLE risk_assessments DROP CONSTRAINT fk_risk_assessments_paper_instruments;
            ALTER TABLE paper_fills DROP CONSTRAINT fk_paper_fills_paper_instruments;
            ALTER TABLE paper_orders DROP CONSTRAINT fk_paper_orders_paper_instruments;
            DROP TRIGGER trg_paper_instruments_kind_guard ON paper_instruments;
            DROP FUNCTION paper_instrument_kind_guard();
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "strategy_id",
                table: "risk_assessments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "strategy_id",
                table: "paper_orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "paper_instruments",
                columns: table => new
                {
                    security_id = table.Column<Guid>(type: "uuid", nullable: false),
                    instrument_kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    master_security_id = table.Column<Guid>(type: "uuid", nullable: true),
                    display_symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    registered_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    registered_by = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_instruments", x => x.security_id);
                    table.CheckConstraint("ck_paper_instruments_kind", "instrument_kind IN ('Synthetic', 'SecurityMaster')");
                    table.CheckConstraint("ck_paper_instruments_master_not_reserved", "instrument_kind <> 'SecurityMaster' OR security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%'");
                    table.CheckConstraint("ck_paper_instruments_reference", "(instrument_kind = 'SecurityMaster' AND master_security_id IS NOT NULL AND master_security_id = security_id) OR (instrument_kind = 'Synthetic' AND master_security_id IS NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "ix_paper_orders_account_strategy",
                table: "paper_orders",
                columns: AccountStrategy);

            migrationBuilder.CreateIndex(
                name: "ux_paper_instruments_master_security_id",
                table: "paper_instruments",
                column: "master_security_id",
                unique: true,
                filter: "master_security_id IS NOT NULL");

            migrationBuilder.Sql(KindGuardSql);
            migrationBuilder.Sql(BackfillSql);
            migrationBuilder.Sql(ForeignKeysSql);
            migrationBuilder.Sql(ValidateSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RollbackGuardSql);
            migrationBuilder.Sql(DropIntegritySql);

            migrationBuilder.DropTable(
                name: "paper_instruments");

            migrationBuilder.DropIndex(
                name: "ix_paper_orders_account_strategy",
                table: "paper_orders");

            migrationBuilder.DropColumn(
                name: "strategy_id",
                table: "risk_assessments");

            migrationBuilder.DropColumn(
                name: "strategy_id",
                table: "paper_orders");
        }
    }
}
