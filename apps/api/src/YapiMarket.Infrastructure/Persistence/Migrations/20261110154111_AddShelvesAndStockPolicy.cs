using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddShelvesAndStockPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ShelfMinimum",
                table: "ProductVariants",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ShelfRequestQuantity",
                table: "ProductVariants",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TargetStock",
                table: "ProductVariants",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "WarehouseMinimum",
                table: "ProductVariants",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Shelves",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Code = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false, collation: "Latin1_General_100_CI_AS"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false, collation: "Turkish_100_CI_AS"),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Shelves", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VariantShelfAssignments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    ShelfId = table.Column<int>(type: "int", nullable: false),
                    AssignedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VariantShelfAssignments", x => x.Id);
                    table.CheckConstraint("CK_VariantShelfAssignments_Period", "[EndedAt] IS NULL OR [EndedAt] >= [AssignedAt]");
                    table.ForeignKey(
                        name: "FK_VariantShelfAssignments_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VariantShelfAssignments_Shelves_ShelfId",
                        column: x => x.ShelfId,
                        principalTable: "Shelves",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProductVariants_ShelfRequestQuantity_Positive",
                table: "ProductVariants",
                sql: "[ShelfRequestQuantity] IS NULL OR [ShelfRequestQuantity] > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProductVariants_StockPolicy_NonNegative",
                table: "ProductVariants",
                sql: "([ShelfMinimum] IS NULL OR [ShelfMinimum] >= 0) AND ([WarehouseMinimum] IS NULL OR [WarehouseMinimum] >= 0) AND ([TargetStock] IS NULL OR [TargetStock] >= 0)");

            migrationBuilder.CreateIndex(
                name: "IX_Shelves_Code",
                table: "Shelves",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VariantShelfAssignments_ShelfId_Current",
                table: "VariantShelfAssignments",
                column: "ShelfId",
                filter: "[EndedAt] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_VariantShelfAssignments_VariantId_AssignedAt",
                table: "VariantShelfAssignments",
                columns: new[] { "VariantId", "AssignedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_VariantShelfAssignments_Current",
                table: "VariantShelfAssignments",
                column: "VariantId",
                unique: true,
                filter: "[EndedAt] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VariantShelfAssignments");

            migrationBuilder.DropTable(
                name: "Shelves");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProductVariants_ShelfRequestQuantity_Positive",
                table: "ProductVariants");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProductVariants_StockPolicy_NonNegative",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "ShelfMinimum",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "ShelfRequestQuantity",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "TargetStock",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "WarehouseMinimum",
                table: "ProductVariants");
        }
    }
}
