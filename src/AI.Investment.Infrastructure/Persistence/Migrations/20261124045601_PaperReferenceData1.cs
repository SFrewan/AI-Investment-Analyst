using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PAPER-REAL-READINESS-DEPLOY-PLAN-1, migration 20: CREATED_NOT_DEPLOYED - see declarations/deployment/paper-reference-data-1-manifest.json.
    /// Additive only. Creates the Paper-side provenance of imported Security Master reference snapshots
    /// (paper_reference_snapshots) and the append-only point-in-time reference state per security
    /// (paper_security_reference_versions: present / ended, instrument class Unknown unless an authoritative source classified
    /// it). A version references the local Paper securities copy by foreign key; both tables refuse UPDATE and DELETE for every
    /// role. It imports nothing, registers nothing and makes nothing eligible.
    /// </summary>
    public partial class PaperReferenceData1 : Migration
    {
        // Hoisted out of the calls below (CA1861 under warnings-as-errors), as in the earlier paper migrations.
        private static readonly string[] SecuritySnapshot = ["security_id", "snapshot_digest"];

        /// <summary>A version names a security of the local Paper reference copy; and reference evidence is never rewritten.</summary>
        internal const string IntegritySql = """
            ALTER TABLE paper_security_reference_versions ADD CONSTRAINT fk_paper_security_reference_versions_securities FOREIGN KEY (security_id) REFERENCES securities (id) ON DELETE RESTRICT;
            CREATE FUNCTION paper_reference_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'PaperReferenceAppendOnly: % on % is refused; reference evidence is append-only (a later snapshot appends a version)', TG_OP, TG_TABLE_NAME
                    USING ERRCODE = 'check_violation';
            END $$;
            CREATE TRIGGER trg_paper_reference_snapshots_append_only BEFORE UPDATE OR DELETE ON paper_reference_snapshots FOR EACH ROW EXECUTE FUNCTION paper_reference_append_only();
            CREATE TRIGGER trg_paper_security_reference_versions_append_only BEFORE UPDATE OR DELETE ON paper_security_reference_versions FOR EACH ROW EXECUTE FUNCTION paper_reference_append_only();
            """;

        /// <summary>Refuses a downgrade once any reference snapshot was imported: the evidence would be discarded. Forward fix only.</summary>
        internal const string RollbackGuardSql = """
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM paper_reference_snapshots) THEN
                    RAISE EXCEPTION 'PaperReferenceData1RollbackRefused: % reference snapshot(s) and % reference version(s) exist; a downgrade would discard them. Forward fix only.',
                        (SELECT count(*) FROM paper_reference_snapshots), (SELECT count(*) FROM paper_security_reference_versions);
                END IF;
            END $$;
            """;

        internal const string DropIntegritySql = """
            DROP TRIGGER trg_paper_security_reference_versions_append_only ON paper_security_reference_versions;
            DROP TRIGGER trg_paper_reference_snapshots_append_only ON paper_reference_snapshots;
            DROP FUNCTION paper_reference_append_only();
            ALTER TABLE paper_security_reference_versions DROP CONSTRAINT fk_paper_security_reference_versions_securities;
            """;
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "paper_reference_snapshots",
                columns: table => new
                {
                    snapshot_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    schema_version = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    source_identity = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    as_of_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    produced_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    security_count = table.Column<int>(type: "integer", nullable: false),
                    company_count = table.Column<int>(type: "integer", nullable: false),
                    identifier_count = table.Column<int>(type: "integer", nullable: false),
                    imported_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_reference_snapshots", x => x.snapshot_digest);
                    table.CheckConstraint("ck_paper_reference_snapshots_counts", "security_count >= 0 AND company_count >= 0 AND identifier_count >= 0");
                    table.CheckConstraint("ck_paper_reference_snapshots_digest", "snapshot_digest ~ '^[0-9a-f]{64}$'");
                });

            migrationBuilder.CreateTable(
                name: "paper_security_reference_versions",
                columns: table => new
                {
                    security_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    snapshot_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    effective_from_as_of_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    present = table.Column<bool>(type: "boolean", nullable: false),
                    instrument_class = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    instrument_class_source = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    record_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paper_security_reference_versions", x => new { x.security_id, x.version });
                    table.CheckConstraint("ck_paper_security_reference_versions_class", "instrument_class IN ('Unknown', 'CommonEquity', 'PreferredEquity', 'Etf', 'Fund', 'Adr', 'Reit', 'Bond', 'Option', 'Other')");
                    table.CheckConstraint("ck_paper_security_reference_versions_not_reserved", "security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%'");
                    table.CheckConstraint("ck_paper_security_reference_versions_present_digest", "(present AND record_digest IS NOT NULL) OR (NOT present AND record_digest IS NULL)");
                    table.CheckConstraint("ck_paper_security_reference_versions_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_paper_security_reference_versions_paper_reference_snapshots~",
                        column: x => x.snapshot_digest,
                        principalTable: "paper_reference_snapshots",
                        principalColumn: "snapshot_digest",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_paper_reference_snapshots_as_of",
                table: "paper_reference_snapshots",
                column: "as_of_utc");

            migrationBuilder.CreateIndex(
                name: "IX_paper_security_reference_versions_snapshot_digest",
                table: "paper_security_reference_versions",
                column: "snapshot_digest");

            migrationBuilder.CreateIndex(
                name: "ux_paper_security_reference_versions_snapshot",
                table: "paper_security_reference_versions",
                columns: SecuritySnapshot,
                unique: true);

            migrationBuilder.Sql(IntegritySql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RollbackGuardSql);
            migrationBuilder.Sql(DropIntegritySql);

            migrationBuilder.DropTable(
                name: "paper_security_reference_versions");

            migrationBuilder.DropTable(
                name: "paper_reference_snapshots");
        }
    }
}
