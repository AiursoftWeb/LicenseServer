using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddCommerceOrdersAndWebhooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CommerceOrderId",
                table: "LicenseCodes",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CommerceOrders",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Environment = table.Column<int>(type: "INTEGER", nullable: false),
                    Channel = table.Column<int>(type: "INTEGER", nullable: false),
                    ChannelAccount = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SalesOfferCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SellerParty = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    OurLegalEntity = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProviderTransactionId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProviderCustomerId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ProviderPriceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ProviderInvoiceNumber = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ProductEdition = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Quantity = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    CustomerEmail = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    BillingCountry = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    CurrencyCode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    SubtotalMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    DiscountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    TaxMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    TotalMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    FeeMinor = table.Column<long>(type: "INTEGER", nullable: true),
                    EarningsMinor = table.Column<long>(type: "INTEGER", nullable: true),
                    RefundedMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    LastAdjustmentId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    LastEventId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ClaimTokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    DeliveryEmailSentAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DeliveryEmailError = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    FulfillmentError = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PaidAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FulfilledAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RefundedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommerceOrders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CommerceOrders_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "CommerceWebhookEvents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Environment = table.Column<int>(type: "INTEGER", nullable: false),
                    Channel = table.Column<int>(type: "INTEGER", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    NotificationId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ProviderTransactionId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ProviderAdjustmentId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ReceivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    ProcessingNote = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    RawPayload = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommerceWebhookEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LicenseCodes_CommerceOrderId",
                table: "LicenseCodes",
                column: "CommerceOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_CommerceOrders_Environment_Channel_ProviderTransactionId",
                table: "CommerceOrders",
                columns: new[] { "Environment", "Channel", "ProviderTransactionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommerceOrders_Environment_Status_CreatedAtUtc",
                table: "CommerceOrders",
                columns: new[] { "Environment", "Status", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CommerceOrders_UserId",
                table: "CommerceOrders",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_CommerceWebhookEvents_Environment_Channel_EventId",
                table: "CommerceWebhookEvents",
                columns: new[] { "Environment", "Channel", "EventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommerceWebhookEvents_Environment_Status_ReceivedAtUtc",
                table: "CommerceWebhookEvents",
                columns: new[] { "Environment", "Status", "ReceivedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CommerceWebhookEvents_ProviderTransactionId",
                table: "CommerceWebhookEvents",
                column: "ProviderTransactionId");

            migrationBuilder.AddForeignKey(
                name: "FK_LicenseCodes_CommerceOrders_CommerceOrderId",
                table: "LicenseCodes",
                column: "CommerceOrderId",
                principalTable: "CommerceOrders",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LicenseCodes_CommerceOrders_CommerceOrderId",
                table: "LicenseCodes");

            migrationBuilder.DropTable(
                name: "CommerceOrders");

            migrationBuilder.DropTable(
                name: "CommerceWebhookEvents");

            migrationBuilder.DropIndex(
                name: "IX_LicenseCodes_CommerceOrderId",
                table: "LicenseCodes");

            migrationBuilder.DropColumn(
                name: "CommerceOrderId",
                table: "LicenseCodes");
        }
    }
}
