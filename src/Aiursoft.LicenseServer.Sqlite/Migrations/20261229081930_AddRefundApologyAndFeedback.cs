using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.Sqlite.Migrations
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
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundApologyEmailSentAtUtc",
                table: "CommerceOrders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundFeedbackSubmittedAtUtc",
                table: "CommerceOrders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundFeedbackTokenExpiresAtUtc",
                table: "CommerceOrders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundFeedbackTokenHash",
                table: "CommerceOrders",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RefundFeedbacks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SubmittedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Locale = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    ReasonTags = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Comment = table.Column<string>(type: "TEXT", maxLength: 5000, nullable: false),
                    OptionalContactEmail = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundFeedbacks", x => x.Id);
                });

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
