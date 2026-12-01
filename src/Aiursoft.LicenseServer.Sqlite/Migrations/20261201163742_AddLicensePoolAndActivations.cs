using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddLicensePoolAndActivations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LicenseCodes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Hash64 = table.Column<long>(type: "INTEGER", nullable: false),
                    ProductEdition = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    Channel = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxActiveDevices = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxLifetimeDevices = table.Column<int>(type: "INTEGER", nullable: false),
                    OwnerUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    BoundAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IssuedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IssuedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    RecipientNote = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    ExternalOrderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    IssueReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    FirstActivatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    SupportStartAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    SupportExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LicenseCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LicenseCodes_AspNetUsers_IssuedByUserId",
                        column: x => x.IssuedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_LicenseCodes_AspNetUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "LicensePoolStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Initiated = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProductEdition = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    HashPrefix = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TotalCodes = table.Column<int>(type: "INTEGER", nullable: false),
                    SigningKeyId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SigningPublicKeyBase64 = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    SigningPrivateKeyProtected = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    ArchiveSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ArchiveSignatureBase64 = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    InitiatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LicensePoolStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LicenseActivations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LicenseCodeId = table.Column<int>(type: "INTEGER", nullable: false),
                    HardwareFingerprintHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    BoardModelHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    MotherboardModel = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Hostname = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Nickname = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    LastIpAddress = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    FirstActivatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastActivatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DeletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LicenseActivations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LicenseActivations_LicenseCodes_LicenseCodeId",
                        column: x => x.LicenseCodeId,
                        principalTable: "LicenseCodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "LicenseAuditLogs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LicenseCodeId = table.Column<int>(type: "INTEGER", nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ActorUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    IpAddress = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LicenseAuditLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LicenseAuditLogs_AspNetUsers_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_LicenseAuditLogs_LicenseCodes_LicenseCodeId",
                        column: x => x.LicenseCodeId,
                        principalTable: "LicenseCodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LicenseActivations_LicenseCodeId_HardwareFingerprintHash",
                table: "LicenseActivations",
                columns: new[] { "LicenseCodeId", "HardwareFingerprintHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LicenseActivations_LicenseCodeId_IsActive",
                table: "LicenseActivations",
                columns: new[] { "LicenseCodeId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_LicenseAuditLogs_ActorUserId",
                table: "LicenseAuditLogs",
                column: "ActorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_LicenseAuditLogs_LicenseCodeId_CreatedAtUtc",
                table: "LicenseAuditLogs",
                columns: new[] { "LicenseCodeId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_LicenseCodes_Code",
                table: "LicenseCodes",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LicenseCodes_ExternalOrderId",
                table: "LicenseCodes",
                column: "ExternalOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_LicenseCodes_IssuedByUserId",
                table: "LicenseCodes",
                column: "IssuedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_LicenseCodes_OwnerUserId",
                table: "LicenseCodes",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_LicenseCodes_Status",
                table: "LicenseCodes",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LicenseActivations");

            migrationBuilder.DropTable(
                name: "LicenseAuditLogs");

            migrationBuilder.DropTable(
                name: "LicensePoolStates");

            migrationBuilder.DropTable(
                name: "LicenseCodes");
        }
    }
}
