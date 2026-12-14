using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace APICenter.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AdminApprovalPayload : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PayloadEnc",
                table: "AdminApprovals",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // the previous build cannot apply these kinds: close them instead of leaving them approvable with no effect
            migrationBuilder.Sql("UPDATE [AdminApprovals] SET [Status] = 'rejected' WHERE [Status] = 'pending' AND [Kind] IN ('change_email', 'disable_admin');");
            migrationBuilder.DropColumn(
                name: "PayloadEnc",
                table: "AdminApprovals");
        }
    }
}
