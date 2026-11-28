using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesAndSaleMovementRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_ReversalOfMovementId",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements");

            migrationBuilder.CreateTable(
                name: "Sales",
                columns: table => new
                {
                    SaleId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CancelledByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CancelledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sales", x => x.SaleId);
                    table.CheckConstraint("CK_Sales_CancelledAt_Utc", "[CancelledAt] IS NULL OR DATEPART(TZoffset, [CancelledAt]) = 0");
                    table.CheckConstraint("CK_Sales_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
                    table.CheckConstraint("CK_Sales_Revision_Positive", "[Revision] >= 1");
                    table.CheckConstraint("CK_Sales_Status", "[Status] IN ('COMPLETED', 'CANCELLED')");
                    table.CheckConstraint("CK_Sales_Status_Audit_Consistent", "([Status] = 'COMPLETED' AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL AND [CancelReason] IS NULL) OR ([Status] = 'CANCELLED' AND [CancelledAt] IS NOT NULL AND [CancelledByUserId] IS NOT NULL AND [CancelReason] IS NOT NULL AND LEN([CancelReason]) BETWEEN 1 AND 500 AND [CancelledAt] >= [CreatedAt])");
                    table.ForeignKey(
                        name: "FK_Sales_Users_CancelledByUserId",
                        column: x => x.CancelledByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Sales_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SaleLines",
                columns: table => new
                {
                    LineId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    SaleId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SaleLines", x => x.LineId);
                    table.CheckConstraint("CK_SaleLines_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
                    table.CheckConstraint("CK_SaleLines_UnitPrice_NonNegative", "[UnitPrice] >= 0");
                    table.ForeignKey(
                        name: "FK_SaleLines_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SaleLines_Sales_SaleId",
                        column: x => x.SaleId,
                        principalTable: "Sales",
                        principalColumn: "SaleId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_StockMovements_ReversalOf",
                table: "StockMovements",
                column: "ReversalOfMovementId",
                unique: true,
                filter: "[ReversalOfMovementId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_Sale_Shape",
                table: "StockMovements",
                sql: "[MovementType] <> 'SALE' OR ([FromLocationId] = 1 AND [ToLocationId] = 6 AND [ReferenceType] = 'SALE' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_SaleReversal_Shape",
                table: "StockMovements",
                sql: "[MovementType] <> 'SALE_REVERSAL' OR ([FromLocationId] = 6 AND [ToLocationId] = 1 AND [ReferenceType] = 'SALE' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_SaleLines_VariantId",
                table: "SaleLines",
                column: "VariantId");

            migrationBuilder.CreateIndex(
                name: "UX_SaleLines_Sale_Variant",
                table: "SaleLines",
                columns: new[] { "SaleId", "VariantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Sales_CancelledByUserId",
                table: "Sales",
                column: "CancelledByUserId",
                filter: "[CancelledByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Sales_CreatedAt_SaleId",
                table: "Sales",
                columns: new[] { "CreatedAt", "SaleId" });

            migrationBuilder.CreateIndex(
                name: "IX_Sales_CreatedByUserId",
                table: "Sales",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Sales_Status_CreatedAt",
                table: "Sales",
                columns: new[] { "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when sales or SALE movements exist: the ledger is append-only and sales are business records (ADR-048). Restore a backup instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [dbo].[Sales]) OR EXISTS (SELECT 1 FROM [dbo].[StockMovements] WHERE [MovementType] IN ('SALE', 'SALE_REVERSAL')) " +
                "THROW 50902, N'Down refused: sales or SALE movements exist. Restore a backup instead.', 1;");

            migrationBuilder.DropTable(
                name: "SaleLines");

            migrationBuilder.DropTable(
                name: "Sales");

            migrationBuilder.DropIndex(
                name: "UX_StockMovements_ReversalOf",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_Sale_Shape",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_SaleReversal_Shape",
                table: "StockMovements");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_ReversalOfMovementId",
                table: "StockMovements",
                column: "ReversalOfMovementId",
                filter: "[ReversalOfMovementId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE')");
        }
    }
}
