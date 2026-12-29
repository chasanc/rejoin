using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rejoin.Data.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChangeLog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ReplayId = table.Column<byte[]>(type: "varbinary(128)", maxLength: 128, nullable: false),
                    RecordId = table.Column<string>(type: "char(18)", nullable: false),
                    Entity = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    ChangeType = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ChangedFields = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CommittedAt = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false),
                    AppliedAt = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChangeLog", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Members",
                columns: table => new
                {
                    SalesforceId = table.Column<string>(type: "char(18)", nullable: false),
                    FirstName = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    LastName = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    Country = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    SalesforceModifiedAt = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Members", x => x.SalesforceId);
                });

            migrationBuilder.CreateTable(
                name: "StreamState",
                columns: table => new
                {
                    Topic = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    ReplayId = table.Column<byte[]>(type: "varbinary(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StreamState", x => x.Topic);
                });

            migrationBuilder.CreateTable(
                name: "Certifications",
                columns: table => new
                {
                    SalesforceId = table.Column<string>(type: "char(18)", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    MemberId = table.Column<string>(type: "char(18)", nullable: false),
                    CertificateType = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    IssuedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    CreditHours = table.Column<decimal>(type: "decimal(5,1)", precision: 5, scale: 1, nullable: true),
                    ExpiresOn = table.Column<DateOnly>(type: "date", nullable: true),
                    SalesforceModifiedAt = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Certifications", x => x.SalesforceId);
                    table.ForeignKey(
                        name: "FK_Certifications_Members_MemberId",
                        column: x => x.MemberId,
                        principalTable: "Members",
                        principalColumn: "SalesforceId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Certifications_MemberId",
                table: "Certifications",
                column: "MemberId");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLog_ReplayId_RecordId",
                table: "ChangeLog",
                columns: new[] { "ReplayId", "RecordId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Certifications");

            migrationBuilder.DropTable(
                name: "ChangeLog");

            migrationBuilder.DropTable(
                name: "StreamState");

            migrationBuilder.DropTable(
                name: "Members");
        }
    }
}
