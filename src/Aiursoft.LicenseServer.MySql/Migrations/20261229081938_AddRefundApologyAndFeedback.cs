using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundApologyAndFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RefundApologyEmailError",
                table: "CommerceOrders",
                type: "varchar(500)",
                maxLength: 500,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundApologyEmailSentAtUtc",
                table: "CommerceOrders",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundFeedbackSubmittedAtUtc",
                table: "CommerceOrders",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundFeedbackTokenExpiresAtUtc",
                table: "CommerceOrders",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundFeedbackTokenHash",
                table: "CommerceOrders",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "RefundFeedbacks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    SubmittedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Locale = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ReasonTags = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Comment = table.Column<string>(type: "varchar(5000)", maxLength: 5000, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    OptionalContactEmail = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundFeedbacks", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_CommerceOrders_RefundFeedbackTokenHash",
                table: "CommerceOrders",
                column: "RefundFeedbackTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_RefundFeedbacks_SubmittedAtUtc",
                table: "RefundFeedbacks",
                column: "SubmittedAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RefundFeedbacks");

            migrationBuilder.DropIndex(
                name: "IX_CommerceOrders_RefundFeedbackTokenHash",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "RefundApologyEmailError",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "RefundApologyEmailSentAtUtc",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "RefundFeedbackSubmittedAtUtc",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "RefundFeedbackTokenExpiresAtUtc",
                table: "CommerceOrders");

            migrationBuilder.DropColumn(
                name: "RefundFeedbackTokenHash",
                table: "CommerceOrders");
        }
    }
}
