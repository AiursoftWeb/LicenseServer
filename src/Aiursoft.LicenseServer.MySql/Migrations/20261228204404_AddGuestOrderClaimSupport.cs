using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.MySql.Migrations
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
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "PayerEmail",
                table: "CommerceOrders",
                type: "varchar(256)",
                maxLength: 256,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "OrderClaimChallenges",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    CommerceOrderId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<string>(type: "varchar(450)", maxLength: 450, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    TargetEmail = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CodeSalt = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CodeHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    AttemptCount = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true)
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
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "UserDismissedOrderClaims",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    UserId = table.Column<string>(type: "varchar(450)", maxLength: 450, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CommerceOrderId = table.Column<int>(type: "int", nullable: false),
                    DismissedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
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
                })
                .Annotation("MySql:CharSet", "utf8mb4");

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
