using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DOM1CorporateActions : Migration
    {
        /// <summary>The security plus the effective date - the point-in-time read path.</summary>
        private static readonly string[] SecurityEffectiveColumns = ["security_id", "effective_date"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "corporate_actions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    security_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    split_new_shares = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    split_old_shares = table.Column<decimal>(type: "numeric(28,10)", precision: 28, scale: 10, nullable: true),
                    effective_date = table.Column<DateOnly>(type: "date", nullable: false),
                    published_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    recorded_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    announced_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ex_date = table.Column<DateOnly>(type: "date", nullable: true),
                    record_date = table.Column<DateOnly>(type: "date", nullable: true),
                    payable_date = table.Column<DateOnly>(type: "date", nullable: true),
                    source_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    source_record_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    evidence_content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    normalization_rule = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    supersedes_id = table.Column<Guid>(type: "uuid", nullable: true),
                    supersession_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    supersession_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    deduplication_fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_corporate_actions", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_corporate_actions_evidence_content_hash",
                table: "corporate_actions",
                column: "evidence_content_hash");

            migrationBuilder.CreateIndex(
                name: "ix_corporate_actions_published_at_utc",
                table: "corporate_actions",
                column: "published_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_corporate_actions_security_effective",
                table: "corporate_actions",
                columns: SecurityEffectiveColumns);

            migrationBuilder.CreateIndex(
                name: "ix_corporate_actions_supersedes",
                table: "corporate_actions",
                column: "supersedes_id");

            migrationBuilder.CreateIndex(
                name: "ux_corporate_actions_fingerprint",
                table: "corporate_actions",
                column: "deduplication_fingerprint",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "corporate_actions");
        }
    }
}
