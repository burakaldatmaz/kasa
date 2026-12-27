using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kasa.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddRentientReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RentientFleets",
                columns: table => new
                {
                    FleetSnapshotId = table.Column<int>(type: "INTEGER", nullable: false),
                    TenantId = table.Column<int>(type: "INTEGER", nullable: false),
                    BranchId = table.Column<int>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentientFleets", x => x.FleetSnapshotId);
                    table.ForeignKey(
                        name: "FK_RentientFleets_FleetSnapshots_FleetSnapshotId",
                        column: x => x.FleetSnapshotId,
                        principalTable: "FleetSnapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentientLines",
                columns: table => new
                {
                    TransactionId = table.Column<int>(type: "INTEGER", nullable: false),
                    TenantId = table.Column<int>(type: "INTEGER", nullable: false),
                    BranchId = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceKey = table.Column<string>(type: "TEXT", nullable: false),
                    LineNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    OccurredUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentientLines", x => x.TransactionId);
                    table.ForeignKey(
                        name: "FK_RentientLines_Transactions_TransactionId",
                        column: x => x.TransactionId,
                        principalTable: "Transactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentientReceipts",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    Digest = table.Column<string>(type: "TEXT", nullable: false),
                    Payload = table.Column<string>(type: "TEXT", nullable: false),
                    ReceivedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentientReceipts", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RentientLines_SourceKey_LineNumber",
                table: "RentientLines",
                columns: new[] { "SourceKey", "LineNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RentientFleets");

            migrationBuilder.DropTable(
                name: "RentientLines");

            migrationBuilder.DropTable(
                name: "RentientReceipts");
        }
    }
}
