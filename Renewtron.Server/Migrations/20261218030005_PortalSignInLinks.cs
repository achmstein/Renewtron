using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Renewtron.Migrations
{
    /// <inheritdoc />
    public partial class PortalSignInLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PortalSignInLinks",
                columns: table => new
                {
                    Jti = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    LeadId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OntraportContactId = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    IssuedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    FirstTriedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastTriedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastOutcome = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: true),
                    SignedInAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PortalSignInLinks", x => x.Jti);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PortalSignInLinks_FirstTriedAt",
                table: "PortalSignInLinks",
                column: "FirstTriedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PortalSignInLinks_IssuedAt",
                table: "PortalSignInLinks",
                column: "IssuedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PortalSignInLinks_LeadId",
                table: "PortalSignInLinks",
                column: "LeadId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PortalSignInLinks");
        }
    }
}
