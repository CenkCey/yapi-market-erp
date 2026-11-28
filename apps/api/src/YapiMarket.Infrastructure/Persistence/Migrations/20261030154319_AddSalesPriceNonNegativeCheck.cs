using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesPriceNonNegativeCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "CK_ProductVariants_SalesPrice_NonNegative",
                table: "ProductVariants",
                sql: "[SalesPrice] >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ProductVariants_SalesPrice_NonNegative",
                table: "ProductVariants");
        }
    }
}
