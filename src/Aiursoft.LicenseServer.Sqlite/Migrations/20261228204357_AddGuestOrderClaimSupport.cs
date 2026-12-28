using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestOrderClaimSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EmailClaimTokenHash",
                table: "CommerceOrders",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayerEmail",
                table: "CommerceOrders",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrderClaimChallenges",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CommerceOrderId = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    TargetEmail = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    CodeSalt = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    CodeHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderClaimChallenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrderClaimChallenges_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OrderClaimChallenges_CommerceOrders_CommerceOrderId",
                        column: x => x.CommerceOrderId,
                        principalTable: "CommerceOrders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserDismissedOrderClaims",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    CommerceOrderId = table.Column<int>(type: "INTEGER", nullable: false),
                    DismissedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserDismissedOrderClaims", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UserDismissedOrderClaims_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_UserDismissedOrderClaims_CommerceOrders_CommerceOrderId",
                        column: x => x.CommerceOrderId,
                        principalTable: "CommerceOrders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CommerceOrders_CustomerEmail",
                table: "CommerceOrders",
                column: "CustomerEmail");

            migrationBuilder.CreateIndex(
                name: "IX_CommerceOrders_PayerEmail",
                table: "CommerceOrders",
                column: "PayerEmail");

            migrationBuilder.CreateIndex(
                name: "IX_OrderClaimChallenges_CommerceOrderId_UserId_CreatedAtUtc",
                table: "OrderClaimChallenges",
                columns: new[] { "CommerceOrderId", "UserId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderClaimChallenges_UserId_CreatedAtUtc",
                table: "OrderClaimChallenges",
                columns: new[] { "UserId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_UserDismissedOrderClaims_CommerceOrderId",
                table: "UserDismissedOrderClaims",
                column: "CommerceOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_UserDismissedOrderClaims_UserId_CommerceOrderId",
                table: "UserDismissedOrderClaims",
                columns: new[] { "UserId", "CommerceOrderId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrderClaimChallenges");

            migrationBuilder.DropTable(
                name: "UserDismissedOrderClaims");

            migrationBuilder.DropIndex(
                name: "IX_CommerceOrders_CustomerEmail",
                table: "CommerceOrders");

            migrationBuilder.DropIndex(
                name: "IX_CommerceOrders_PayerEmail",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "EmailClaimTokenHash",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "PayerEmail",
                table: "CommerceOrders");
        }
    }
}
