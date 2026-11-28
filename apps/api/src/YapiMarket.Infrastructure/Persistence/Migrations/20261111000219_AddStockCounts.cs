using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStockCounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements");

            migrationBuilder.CreateTable(
                name: "StockCounts",
                columns: table => new
                {
                    StockCountId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ClosedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockCounts", x => x.StockCountId);
                    table.CheckConstraint("CK_StockCounts_ClosedAt_Utc", "[ClosedAt] IS NULL OR DATEPART(TZoffset, [ClosedAt]) = 0");
                    table.CheckConstraint("CK_StockCounts_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
                    table.CheckConstraint("CK_StockCounts_Revision_Positive", "[Revision] >= 1");
                    table.CheckConstraint("CK_StockCounts_Status", "[Status] IN ('SUBMITTED', 'APPROVED', 'REJECTED', 'CANCELLED')");
                    table.CheckConstraint("CK_StockCounts_Status_Audit_Consistent", "([Status] = 'SUBMITTED' AND [ClosedAt] IS NULL AND [ClosedByUserId] IS NULL) OR ([Status] <> 'SUBMITTED' AND [ClosedAt] IS NOT NULL AND [ClosedByUserId] IS NOT NULL AND [ClosedAt] >= [CreatedAt])");
                    table.ForeignKey(
                        name: "FK_StockCounts_Users_ClosedByUserId",
                        column: x => x.ClosedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockCounts_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StockCountLines",
                columns: table => new
                {
                    LineId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    LocationId = table.Column<byte>(type: "tinyint", nullable: false),
                    SystemQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    CountedQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    Reason = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    IsOpen = table.Column<bool>(type: "bit", nullable: false),
                    StockCountId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockCountLines", x => x.LineId);
                    table.CheckConstraint("CK_StockCountLines_CountedQuantity_Range", "[CountedQuantity] >= 0 AND [CountedQuantity] <= 999999999.999");
                    table.CheckConstraint("CK_StockCountLines_Location", "[LocationId] IN (1, 2)");
                    table.CheckConstraint("CK_StockCountLines_Note_Length", "[Note] IS NULL OR LEN([Note]) BETWEEN 1 AND 500");
                    table.CheckConstraint("CK_StockCountLines_Note_Required_For_Other", "[Reason] <> 'OTHER' OR [Note] IS NOT NULL");
                    table.CheckConstraint("CK_StockCountLines_Reason", "[Reason] IN ('COUNT', 'DAMAGE', 'LOSS', 'ENTRY_ERROR', 'OTHER')");
                    table.CheckConstraint("CK_StockCountLines_SystemQuantity_Range", "[SystemQuantity] >= 0");
                    table.ForeignKey(
                        name: "FK_StockCountLines_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockCountLines_StockCounts_StockCountId",
                        column: x => x.StockCountId,
                        principalTable: "StockCounts",
                        principalColumn: "StockCountId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockCountLines_StockLocations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "StockLocations",
                        principalColumn: "LocationId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_Adjustment_Shape",
                table: "StockMovements",
                sql: "[MovementType] <> 'ADJUSTMENT' OR ((([FromLocationId] = 8 AND [ToLocationId] IN (1, 2)) OR ([ToLocationId] = 8 AND [FromLocationId] IN (1, 2))) AND [ReferenceType] = 'STOCK_COUNT' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE', 'STOCK_COUNT')");

            migrationBuilder.CreateIndex(
                name: "IX_StockCountLines_LocationId",
                table: "StockCountLines",
                column: "LocationId");

            migrationBuilder.CreateIndex(
                name: "IX_StockCountLines_StockCountId",
                table: "StockCountLines",
                column: "StockCountId");

            migrationBuilder.CreateIndex(
                name: "IX_StockCountLines_VariantId",
                table: "StockCountLines",
                column: "VariantId");

            migrationBuilder.CreateIndex(
                name: "UX_StockCountLines_Open_Variant_Location",
                table: "StockCountLines",
                columns: new[] { "VariantId", "LocationId" },
                unique: true,
                filter: "[IsOpen] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_StockCounts_ClosedByUserId",
                table: "StockCounts",
                column: "ClosedByUserId",
                filter: "[ClosedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StockCounts_CreatedAt_StockCountId",
                table: "StockCounts",
                columns: new[] { "CreatedAt", "StockCountId" });

            migrationBuilder.CreateIndex(
                name: "IX_StockCounts_CreatedByUserId",
                table: "StockCounts",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_StockCounts_Status_CreatedAt",
                table: "StockCounts",
                columns: new[] { "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when counts or ADJUSTMENT movements exist: the ledger is append-only and counts are audit records (ADR-048). Restore a backup instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [dbo].[StockCounts]) OR EXISTS (SELECT 1 FROM [dbo].[StockMovements] WHERE [MovementType] = 'ADJUSTMENT') " +
                "THROW 50903, N'Down refused: stock counts or ADJUSTMENT movements exist. Restore a backup instead.', 1;");

            migrationBuilder.DropTable(
                name: "StockCountLines");

            migrationBuilder.DropTable(
                name: "StockCounts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_Adjustment_Shape",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE')");
        }
    }
}
