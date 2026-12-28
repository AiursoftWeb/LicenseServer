using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddSupportTicketCategoryAndBillingFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Category",
                table: "SupportTickets",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CheckoutEmail",
                table: "SupportTickets",
                type: "varchar(256)",
                maxLength: 256,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "DeviceOrCodeHint",
                table: "SupportTickets",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "OrderTransactionId",
                table: "SupportTickets",
                type: "varchar(128)",
                maxLength: 128,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_SupportTickets_UserId_Category_CreatedAtUtc",
                table: "SupportTickets",
                columns: new[] { "UserId", "Category", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SupportTickets_UserId_Category_Status",
                table: "SupportTickets",
                columns: new[] { "UserId", "Category", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SupportTickets_UserId_Category_CreatedAtUtc",
                table: "SupportTickets");

            migrationBuilder.DropIndex(
                name: "IX_SupportTickets_UserId_Category_Status",
                table: "SupportTickets");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "SupportTickets");

            migrationBuilder.DropColumn(
                name: "CheckoutEmail",
                table: "SupportTickets");

            migrationBuilder.DropColumn(
                name: "DeviceOrCodeHint",
                table: "SupportTickets");

            migrationBuilder.DropColumn(
                name: "OrderTransactionId",
                table: "SupportTickets");
        }
    }
}
