using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace APICenter.Identity.Migrations
{
    /// <inheritdoc />
    public partial class UserScopeGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "TargetUserId",
                table: "AdminApprovals",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<string>(
                name: "ClientId",
                table: "AdminApprovals",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ScopeGrantId",
                table: "AdminApprovals",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Scopes",
                table: "AdminApprovals",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "UserScopeGrants",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Scope = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ApprovedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ApprovedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    RevokedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserScopeGrants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UserScopeGrants_Users_ApprovedBy",
                        column: x => x.ApprovedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_UserScopeGrants_Users_RequestedBy",
                        column: x => x.RequestedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_UserScopeGrants_Users_RevokedBy",
                        column: x => x.RevokedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_UserScopeGrants_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_AdminApprovals_ScopeGrantId",
                table: "AdminApprovals",
                column: "ScopeGrantId");

            migrationBuilder.CreateIndex(
                name: "IX_UserScopeGrants_ApprovedBy",
                table: "UserScopeGrants",
                column: "ApprovedBy");

            migrationBuilder.CreateIndex(
                name: "IX_UserScopeGrants_RequestedBy",
                table: "UserScopeGrants",
                column: "RequestedBy");

            migrationBuilder.CreateIndex(
                name: "IX_UserScopeGrants_RevokedBy",
                table: "UserScopeGrants",
                column: "RevokedBy");

            migrationBuilder.CreateIndex(
                name: "IX_UserScopeGrants_UserId_Scope",
                table: "UserScopeGrants",
                columns: new[] { "UserId", "Scope" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AdminApprovals_UserScopeGrants_ScopeGrantId",
                table: "AdminApprovals",
                column: "ScopeGrantId",
                principalTable: "UserScopeGrants",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // rollback: the scope-grant and client-scope approval rows cannot exist without the new columns (TargetUserId goes back to NOT NULL)
            migrationBuilder.Sql("DELETE FROM [AdminApprovals] WHERE [TargetUserId] IS NULL OR [ScopeGrantId] IS NOT NULL;");

            migrationBuilder.DropForeignKey(
                name: "FK_AdminApprovals_UserScopeGrants_ScopeGrantId",
                table: "AdminApprovals");

            migrationBuilder.DropTable(
                name: "UserScopeGrants");

            migrationBuilder.DropIndex(
                name: "IX_AdminApprovals_ScopeGrantId",
                table: "AdminApprovals");

            migrationBuilder.DropColumn(
                name: "ClientId",
                table: "AdminApprovals");

            migrationBuilder.DropColumn(
                name: "ScopeGrantId",
                table: "AdminApprovals");

            migrationBuilder.DropColumn(
                name: "Scopes",
                table: "AdminApprovals");

            migrationBuilder.AlterColumn<Guid>(
                name: "TargetUserId",
                table: "AdminApprovals",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);
        }
    }
}
