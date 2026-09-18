using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.Investment.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Gives <c>corporate_actions.security_id</c> the foreign key DOM-1 declined. DOM-5B.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Additive, and deliberately separate from DOM1CorporateActions.</strong> That migration
    /// is committed and has been applied to disposable databases; editing it would make the same
    /// migration id mean two different things depending on when a database was built. This one only
    /// adds a constraint, so it can be applied to a database that already holds the table and the
    /// rows - which is exactly the production case, where the table does not exist yet and both
    /// migrations will be applied in order.
    /// </para>
    /// <para>
    /// <strong>Restrict, never cascade.</strong> A corporate action is immutable evidence that
    /// explains a step in a price series. Cascade would delete that evidence around the append-only
    /// guard, as a side effect of removing a reference row, and leave nothing to say it had happened.
    /// Restrict refuses the delete instead, which states the intended precedence: the evidence
    /// outranks the reference row.
    /// </para>
    /// <para>
    /// No index is created. <c>ix_corporate_actions_security_effective</c> already leads with
    /// <c>security_id</c>, so the constraint's lookups are served and a second index would be one
    /// more thing to keep correct for no gain.
    /// </para>
    /// </remarks>
    public partial class DOM5BCorporateActionSecurityFk : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddForeignKey(
                name: "FK_corporate_actions_securities_security_id",
                table: "corporate_actions",
                column: "security_id",
                principalTable: "securities",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_corporate_actions_securities_security_id",
                table: "corporate_actions");
        }
    }
}
