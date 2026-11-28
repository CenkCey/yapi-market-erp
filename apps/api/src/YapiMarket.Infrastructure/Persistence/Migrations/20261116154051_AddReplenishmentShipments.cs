using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReplenishmentShipments : Migration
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

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_Quantities_Range",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_Shape",
                table: "ReplenishmentEvents");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PreparedAt",
                table: "ReplenishmentRequests",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PreparedByUserId",
                table: "ReplenishmentRequests",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReservedQuantity",
                table: "ReplenishmentRequests",
                type: "decimal(18,3)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ShippedQuantity",
                table: "ReplenishmentRequests",
                type: "decimal(18,3)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "ReplenishmentEvents",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ShipmentId",
                table: "ReplenishmentEvents",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReplenishmentShipments",
                columns: table => new
                {
                    ReplenishmentShipmentId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ReplenishmentRequestId = table.Column<long>(type: "bigint", nullable: false),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ShippedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ShippedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReplenishmentShipments", x => x.ReplenishmentShipmentId);
                    table.CheckConstraint("CK_ReplenishmentShipments_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
                    table.CheckConstraint("CK_ReplenishmentShipments_ShippedAt_Utc", "DATEPART(TZoffset, [ShippedAt]) = 0");
                    table.CheckConstraint("CK_ReplenishmentShipments_Status", "[Status] IN ('IN_TRANSIT')");
                    table.ForeignKey(
                        name: "FK_ReplenishmentShipments_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReplenishmentShipments_ReplenishmentRequests_ReplenishmentRequestId",
                        column: x => x.ReplenishmentRequestId,
                        principalTable: "ReplenishmentRequests",
                        principalColumn: "ReplenishmentRequestId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReplenishmentShipments_Users_ShippedByUserId",
                        column: x => x.ShippedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT', 'TRANSFER_DISPATCH')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE', 'STOCK_COUNT', 'REPLENISHMENT_SHIPMENT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_TransferDispatch_Shape",
                table: "StockMovements",
                sql: "([MovementType] <> 'TRANSFER_DISPATCH' OR ([FromLocationId] = 2 AND [ToLocationId] = 3 AND [ReferenceType] = 'REPLENISHMENT_SHIPMENT' AND [ReversalOfMovementId] IS NULL)) AND ([ReferenceType] <> 'REPLENISHMENT_SHIPMENT' OR [MovementType] = 'TRANSFER_DISPATCH')");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentRequests_PreparedByUserId",
                table: "ReplenishmentRequests",
                column: "PreparedByUserId",
                filter: "[PreparedByUserId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Prepared_Consistent",
                table: "ReplenishmentRequests",
                sql: "(([PreparedAt] IS NULL AND [PreparedByUserId] IS NULL) OR ([PreparedAt] IS NOT NULL AND [PreparedByUserId] IS NOT NULL)) AND ([Status] <> 'CREATED' OR [PreparedAt] IS NULL) AND ([Status] NOT IN ('PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED') OR ([PreparedAt] IS NOT NULL AND [PreparedAt] >= [CreatedAt]))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_PreparedAt_Utc",
                table: "ReplenishmentRequests",
                sql: "[PreparedAt] IS NULL OR DATEPART(TZoffset, [PreparedAt]) = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                table: "ReplenishmentRequests",
                sql: "[ReservedQuantity] >= 0 AND [ShippedQuantity] >= 0 AND [ReservedQuantity] + [ShippedQuantity] <= [Quantity] AND [ReservedQuantity] <= 999999999.999 AND [ShippedQuantity] <= 999999999.999");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Status_Quantities",
                table: "ReplenishmentRequests",
                sql: "([Status] <> 'CREATED' OR ([ReservedQuantity] = 0 AND [ShippedQuantity] = 0)) AND ([Status] NOT IN ('ON_HOLD', 'SHIPPED', 'COMPLETED', 'CANCELLED') OR [ReservedQuantity] = 0) AND ([Status] <> 'SHIPPED' OR [ShippedQuantity] = [Quantity]) AND ([Status] <> 'PREPARING' OR [ShippedQuantity] = 0) AND ([Status] <> 'PARTIALLY_SHIPPED' OR [ShippedQuantity] > 0)");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentEvents_ShipmentId",
                table: "ReplenishmentEvents",
                column: "ShipmentId",
                filter: "[ShipmentId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
                table: "ReplenishmentEvents",
                sql: "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'CANCELLED', 'PREPARATION_STARTED', 'RESERVATION_CHANGED', 'PUT_ON_HOLD', 'SHIPPED')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Quantities_Range",
                table: "ReplenishmentEvents",
                sql: "([OldQuantity] IS NULL OR ([OldQuantity] <= 999999999.999 AND ([OldQuantity] > 0 OR [EventType] IN ('PREPARATION_STARTED', 'RESERVATION_CHANGED', 'PUT_ON_HOLD')))) AND ([NewQuantity] IS NULL OR ([NewQuantity] <= 999999999.999 AND ([NewQuantity] > 0 OR [EventType] IN ('PREPARATION_STARTED', 'RESERVATION_CHANGED', 'PUT_ON_HOLD'))))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Reason",
                table: "ReplenishmentEvents",
                sql: "([EventType] = 'PUT_ON_HOLD' AND [Reason] IS NOT NULL AND LEN([Reason]) BETWEEN 1 AND 500) OR ([EventType] <> 'PUT_ON_HOLD' AND [Reason] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Shape",
                table: "ReplenishmentEvents",
                sql: "([EventType] = 'CREATED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL) OR ([EventType] = 'QUANTITY_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) OR ([EventType] = 'CANCELLED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL) OR [EventType] = 'PREPARATION_STARTED' OR ([EventType] = 'RESERVATION_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) OR [EventType] = 'PUT_ON_HOLD' OR ([EventType] = 'SHIPPED' AND [NewQuantity] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_ShipmentId",
                table: "ReplenishmentEvents",
                sql: "([EventType] = 'SHIPPED' AND [ShipmentId] IS NOT NULL) OR ([EventType] <> 'SHIPPED' AND [ShipmentId] IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentShipments_ReplenishmentRequestId_ReplenishmentShipmentId",
                table: "ReplenishmentShipments",
                columns: new[] { "ReplenishmentRequestId", "ReplenishmentShipmentId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentShipments_ShippedByUserId",
                table: "ReplenishmentShipments",
                column: "ShippedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentShipments_VariantId_ReplenishmentShipmentId",
                table: "ReplenishmentShipments",
                columns: new[] { "VariantId", "ReplenishmentShipmentId" });

            migrationBuilder.AddForeignKey(
                name: "FK_ReplenishmentEvents_ReplenishmentShipments_ShipmentId",
                table: "ReplenishmentEvents",
                column: "ShipmentId",
                principalTable: "ReplenishmentShipments",
                principalColumn: "ReplenishmentShipmentId",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ReplenishmentRequests_Users_PreparedByUserId",
                table: "ReplenishmentRequests",
                column: "PreparedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Hand-written parts (ADR-049 amendment 2). EF cannot model either: it only records that the trigger exists, and EF 10 cannot index a complex-property member.
            migrationBuilder.Sql(ShipmentsAppendOnlyTriggerSql);
            migrationBuilder.Sql(TransferDispatchIndexSql);
        }

        public const string ShipmentsAppendOnlyTriggerBody =
            "CREATE TRIGGER [dbo].[TR_ReplenishmentShipments_AppendOnly] ON [dbo].[ReplenishmentShipments]\n" +
            "AFTER UPDATE, DELETE\n" +
            "AS\n" +
            "BEGIN\n" +
            "    SET NOCOUNT ON;\n" +
            "    THROW 50906, N'ReplenishmentShipments is append-only: UPDATE and DELETE are rejected (ADR-049 amendment 2).', 1;\n" +
            "END";

        /// <summary>The trigger body wrapped in EXEC so it is legal in idempotent scripts (CREATE TRIGGER must otherwise start its batch).</summary>
        public static readonly string ShipmentsAppendOnlyTriggerSql = "EXEC(N'" + ShipmentsAppendOnlyTriggerBody.Replace("'", "''") + "')";

        /// <summary>One TRANSFER_DISPATCH movement per shipment (ReferenceId = ShipmentId): the idempotency backstop behind the shipment-first insert order.</summary>
        public const string TransferDispatchIndexSql =
            "CREATE UNIQUE INDEX [UX_StockMovements_TransferDispatch] ON [dbo].[StockMovements] ([ReferenceId]) WHERE [MovementType] = 'TRANSFER_DISPATCH'";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when S2 data exists: shipments, dispatch movements and reservations are business/audit records. Restore a backup instead.
            // Requests and events of S1 (CREATED/CANCELLED, quantities only) survive Down untouched.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [dbo].[ReplenishmentShipments]) " +
                "OR EXISTS (SELECT 1 FROM [dbo].[StockMovements] WHERE [MovementType] = 'TRANSFER_DISPATCH' OR [ReferenceType] = 'REPLENISHMENT_SHIPMENT') " +
                "OR EXISTS (SELECT 1 FROM [dbo].[ReplenishmentRequests] WHERE [ReservedQuantity] <> 0 OR [ShippedQuantity] <> 0 OR [PreparedAt] IS NOT NULL OR [Status] NOT IN ('CREATED', 'CANCELLED')) " +
                "OR EXISTS (SELECT 1 FROM [dbo].[ReplenishmentEvents] WHERE [EventType] NOT IN ('CREATED', 'QUANTITY_CHANGED', 'CANCELLED')) " +
                "THROW 50907, N'Down refused: replenishment shipments, dispatch movements, reservations or S2 events exist. Restore a backup instead.', 1;");

            migrationBuilder.Sql("DROP INDEX [UX_StockMovements_TransferDispatch] ON [dbo].[StockMovements]");

            migrationBuilder.DropForeignKey(
                name: "FK_ReplenishmentEvents_ReplenishmentShipments_ShipmentId",
                table: "ReplenishmentEvents");

            migrationBuilder.DropForeignKey(
                name: "FK_ReplenishmentRequests_Users_PreparedByUserId",
                table: "ReplenishmentRequests");

            migrationBuilder.DropTable(
                name: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_TransferDispatch_Shape",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_ReplenishmentRequests_PreparedByUserId",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Prepared_Consistent",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_PreparedAt_Utc",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Status_Quantities",
                table: "ReplenishmentRequests");

            migrationBuilder.DropIndex(
                name: "IX_ReplenishmentEvents_ShipmentId",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_Quantities_Range",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_Reason",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_Shape",
                table: "ReplenishmentEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_ShipmentId",
                table: "ReplenishmentEvents");

            migrationBuilder.DropColumn(
                name: "PreparedAt",
                table: "ReplenishmentRequests");

            migrationBuilder.DropColumn(
                name: "PreparedByUserId",
                table: "ReplenishmentRequests");

            migrationBuilder.DropColumn(
                name: "ReservedQuantity",
                table: "ReplenishmentRequests");

            migrationBuilder.DropColumn(
                name: "ShippedQuantity",
                table: "ReplenishmentRequests");

            migrationBuilder.DropColumn(
                name: "Reason",
                table: "ReplenishmentEvents");

            migrationBuilder.DropColumn(
                name: "ShipmentId",
                table: "ReplenishmentEvents");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE', 'STOCK_COUNT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
                table: "ReplenishmentEvents",
                sql: "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'CANCELLED')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Quantities_Range",
                table: "ReplenishmentEvents",
                sql: "([OldQuantity] IS NULL OR ([OldQuantity] > 0 AND [OldQuantity] <= 999999999.999)) AND ([NewQuantity] IS NULL OR ([NewQuantity] > 0 AND [NewQuantity] <= 999999999.999))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Shape",
                table: "ReplenishmentEvents",
                sql: "([EventType] = 'CREATED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL) OR ([EventType] = 'QUANTITY_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) OR ([EventType] = 'CANCELLED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL)");
        }
    }
}
