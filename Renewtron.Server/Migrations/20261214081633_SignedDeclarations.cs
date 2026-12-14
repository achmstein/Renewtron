using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Renewtron.Migrations
{
    /// <inheritdoc />
    public partial class SignedDeclarations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SignedDeclarations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SignedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    LeadId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OntraportContactId = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    FullName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Abn = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    BusinessNames = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    Declaration = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    SignaturePng = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    IpAddress = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    UserAgent = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignedDeclarations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SignedDeclarations_Email",
                table: "SignedDeclarations",
                column: "Email");

            migrationBuilder.CreateIndex(
                name: "IX_SignedDeclarations_LeadId",
                table: "SignedDeclarations",
                column: "LeadId");

            migrationBuilder.CreateIndex(
                name: "IX_SignedDeclarations_OntraportContactId",
                table: "SignedDeclarations",
                column: "OntraportContactId");

            migrationBuilder.CreateIndex(
                name: "IX_SignedDeclarations_SignedAt",
                table: "SignedDeclarations",
                column: "SignedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SignedDeclarations");
        }
    }
}
