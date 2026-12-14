using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddPreviewActivations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PreviewActivations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    HardwareFingerprintHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    BoardModelHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    MotherboardModel = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Hostname = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    LastIpAddress = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ActivationCount = table.Column<int>(type: "INTEGER", nullable: false),
                    FirstActivatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastActivatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PreviewActivations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PreviewActivations_FirstActivatedAtUtc",
                table: "PreviewActivations",
                column: "FirstActivatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PreviewActivations_HardwareFingerprintHash",
                table: "PreviewActivations",
                column: "HardwareFingerprintHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PreviewActivations");
        }
    }
}
