using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.LicenseServer.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddCommerceOrderCustomerLocale : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomerLocale",
                table: "CommerceOrders",
                type: "varchar(16)",
                maxLength: 16,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CustomerLocale",
                table: "CommerceOrders");
        }
    }
}
