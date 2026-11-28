using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReplenishmentReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_TransferDispatch_Shape",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentShipments_Status",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Status_Quantities",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_TriggerType",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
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

            migrationBuilder.AddColumn<decimal>(
                name: "DiscrepancyQuantity",
                table: "ReplenishmentShipments",
                type: "decimal(18,3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReceivedAt",
                table: "ReplenishmentShipments",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReceivedByUserId",
                table: "ReplenishmentShipments",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReceivedQuantity",
                table: "ReplenishmentShipments",
                type: "decimal(18,3)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Resolution",
                table: "ReplenishmentShipments",
                type: "varchar(24)",
                unicode: false,
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolutionReason",
                table: "ReplenishmentShipments",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ResolvedAt",
                table: "ReplenishmentShipments",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ResolvedByUserId",
                table: "ReplenishmentShipments",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CancelledQuantity",
                table: "ReplenishmentRequests",
                type: "decimal(18,3)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT', 'TRANSFER_DISPATCH', 'TRANSFER_RECEIPT', 'TRANSFER_RETURN', 'TRANSFER_LOSS')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_TransferDispatch_Shape",
                table: "StockMovements",
                sql: "([MovementType] <> 'TRANSFER_DISPATCH' OR ([FromLocationId] = 2 AND [ToLocationId] = 3 AND [ReferenceType] = 'REPLENISHMENT_SHIPMENT' AND [ReversalOfMovementId] IS NULL)) AND ([ReferenceType] <> 'REPLENISHMENT_SHIPMENT' OR [MovementType] IN ('TRANSFER_DISPATCH', 'TRANSFER_RECEIPT', 'TRANSFER_RETURN', 'TRANSFER_LOSS'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_TransferLeg_Shape",
                table: "StockMovements",
                sql: "([MovementType] <> 'TRANSFER_RECEIPT' OR ([FromLocationId] = 3 AND [ToLocationId] = 1)) AND ([MovementType] <> 'TRANSFER_RETURN' OR ([FromLocationId] = 3 AND [ToLocationId] = 2)) AND ([MovementType] <> 'TRANSFER_LOSS' OR ([FromLocationId] = 3 AND [ToLocationId] = 7)) AND ([MovementType] NOT IN ('TRANSFER_RECEIPT', 'TRANSFER_RETURN', 'TRANSFER_LOSS') OR ([ReferenceType] = 'REPLENISHMENT_SHIPMENT' AND [ReversalOfMovementId] IS NULL))");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentShipments_ReceivedByUserId",
                table: "ReplenishmentShipments",
                column: "ReceivedByUserId",
                filter: "[ReceivedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentShipments_ResolvedByUserId",
                table: "ReplenishmentShipments",
                column: "ResolvedByUserId",
                filter: "[ResolvedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentShipments_Status_ShippedAt",
                table: "ReplenishmentShipments",
                columns: new[] { "Status", "ShippedAt" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentShipments_Receipt_Shape",
                table: "ReplenishmentShipments",
                sql: "([Status] = 'IN_TRANSIT' AND [ReceivedQuantity] IS NULL AND [DiscrepancyQuantity] IS NULL AND [ReceivedAt] IS NULL AND [ReceivedByUserId] IS NULL) OR ([Status] = 'RECEIVED' AND [ReceivedQuantity] IS NOT NULL AND [DiscrepancyQuantity] IS NOT NULL AND [ReceivedAt] IS NOT NULL AND [ReceivedByUserId] IS NOT NULL AND [ReceivedQuantity] = [Quantity] AND [DiscrepancyQuantity] = 0 AND [ReceivedAt] >= [ShippedAt]) OR ([Status] IN ('DISCREPANCY', 'RESOLVED') AND [ReceivedQuantity] IS NOT NULL AND [DiscrepancyQuantity] IS NOT NULL AND [ReceivedAt] IS NOT NULL AND [ReceivedByUserId] IS NOT NULL AND [ReceivedQuantity] >= 0 AND [ReceivedQuantity] < [Quantity] AND [DiscrepancyQuantity] = [Quantity] - [ReceivedQuantity] AND [ReceivedAt] >= [ShippedAt])");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentShipments_ReceivedAt_Utc",
                table: "ReplenishmentShipments",
                sql: "[ReceivedAt] IS NULL OR DATEPART(TZoffset, [ReceivedAt]) = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentShipments_Resolution_Shape",
                table: "ReplenishmentShipments",
                sql: "([Status] <> 'RESOLVED' AND [Resolution] IS NULL AND [ResolutionReason] IS NULL AND [ResolvedAt] IS NULL AND [ResolvedByUserId] IS NULL) OR ([Status] = 'RESOLVED' AND [Resolution] IN ('RETURN_TO_WAREHOUSE', 'WRITE_OFF') AND [ResolutionReason] IS NOT NULL AND LEN([ResolutionReason]) BETWEEN 1 AND 500 AND [ResolvedAt] IS NOT NULL AND [ResolvedByUserId] IS NOT NULL AND [ReceivedAt] IS NOT NULL AND [ResolvedAt] >= [ReceivedAt])");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentShipments_ResolvedAt_Utc",
                table: "ReplenishmentShipments",
                sql: "[ResolvedAt] IS NULL OR DATEPART(TZoffset, [ResolvedAt]) = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentShipments_Status",
                table: "ReplenishmentShipments",
                sql: "[Status] IN ('IN_TRANSIT', 'RECEIVED', 'DISCREPANCY', 'RESOLVED')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                table: "ReplenishmentRequests",
                sql: "[ReservedQuantity] >= 0 AND [ShippedQuantity] >= 0 AND [CancelledQuantity] >= 0 AND [ReservedQuantity] + [ShippedQuantity] + [CancelledQuantity] <= [Quantity] AND [ReservedQuantity] <= 999999999.999 AND [ShippedQuantity] <= 999999999.999 AND [CancelledQuantity] <= 999999999.999");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Status_Quantities",
                table: "ReplenishmentRequests",
                sql: "([Status] <> 'CREATED' OR ([ReservedQuantity] = 0 AND [ShippedQuantity] = 0 AND [CancelledQuantity] = 0)) AND ([Status] NOT IN ('ON_HOLD', 'SHIPPED', 'COMPLETED', 'CANCELLED') OR [ReservedQuantity] = 0) AND ([Status] NOT IN ('SHIPPED', 'COMPLETED') OR ([ShippedQuantity] > 0 AND [ShippedQuantity] + [CancelledQuantity] = [Quantity])) AND ([Status] <> 'PREPARING' OR ([ShippedQuantity] = 0 AND [CancelledQuantity] = 0)) AND ([Status] <> 'PARTIALLY_SHIPPED' OR ([ShippedQuantity] > 0 AND [CancelledQuantity] = 0)) AND ([Status] <> 'ON_HOLD' OR [CancelledQuantity] = 0) AND ([Status] <> 'CANCELLED' OR [ShippedQuantity] = 0)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_TriggerType",
                table: "ReplenishmentRequests",
                sql: "[TriggerType] IN ('SALE', 'SALE_CANCEL', 'COUNT_APPROVAL', 'OPENING', 'POLICY_CHANGE', 'VARIANT_ACTIVATION', 'RECEIPT', 'REMAINDER_CANCEL', 'DISCREPANCY_RESOLUTION')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
                table: "ReplenishmentEvents",
                sql: "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'CANCELLED', 'PREPARATION_STARTED', 'RESERVATION_CHANGED', 'PUT_ON_HOLD', 'SHIPPED', 'COMPLETED', 'REMAINDER_CANCELLED')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Reason",
                table: "ReplenishmentEvents",
                sql: "([EventType] IN ('PUT_ON_HOLD', 'REMAINDER_CANCELLED') AND [Reason] IS NOT NULL AND LEN([Reason]) BETWEEN 1 AND 500) OR ([EventType] NOT IN ('PUT_ON_HOLD', 'REMAINDER_CANCELLED') AND [Reason] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_Shape",
                table: "ReplenishmentEvents",
                sql: "([EventType] = 'CREATED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL) OR ([EventType] = 'QUANTITY_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) OR ([EventType] = 'CANCELLED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL) OR [EventType] = 'PREPARATION_STARTED' OR ([EventType] = 'RESERVATION_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) OR [EventType] = 'PUT_ON_HOLD' OR ([EventType] = 'SHIPPED' AND [NewQuantity] IS NOT NULL) OR [EventType] = 'COMPLETED' OR ([EventType] = 'REMAINDER_CANCELLED' AND [NewQuantity] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_ShipmentId",
                table: "ReplenishmentEvents",
                sql: "([EventType] = 'SHIPPED' AND [ShipmentId] IS NOT NULL) OR [EventType] = 'COMPLETED' OR ([EventType] NOT IN ('SHIPPED', 'COMPLETED') AND [ShipmentId] IS NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_ReplenishmentShipments_Users_ReceivedByUserId",
                table: "ReplenishmentShipments",
                column: "ReceivedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ReplenishmentShipments_Users_ResolvedByUserId",
                table: "ReplenishmentShipments",
                column: "ResolvedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Hand-written parts (ADR-049 amendment 3). EF only records that the trigger exists, and EF 10 cannot index a complex-property member.
            migrationBuilder.Sql(ForwardOnlyTriggerSql);
            migrationBuilder.Sql("DROP INDEX [UX_StockMovements_TransferDispatch] ON [dbo].[StockMovements]");
            migrationBuilder.Sql(ReplenishmentShipmentIndexSql);
        }

        /// <summary>
        /// Forward-only replacement of the append-only trigger: DELETE and any change of the immutable columns are rejected (50906); once received, the receipt
        /// columns are frozen (50906); the only legal status moves are IN_TRANSIT to RECEIVED or DISCREPANCY and DISCREPANCY to RESOLVED (50908). EXCEPT compares NULL-safe.
        /// </summary>
        public const string ForwardOnlyTriggerBody =
            "ALTER TRIGGER [dbo].[TR_ReplenishmentShipments_AppendOnly] ON [dbo].[ReplenishmentShipments]\n" +
            "AFTER UPDATE, DELETE\n" +
            "AS\n" +
            "BEGIN\n" +
            "    SET NOCOUNT ON;\n" +
            "    IF NOT EXISTS (SELECT 1 FROM inserted)\n" +
            "    BEGIN\n" +
            "        IF EXISTS (SELECT 1 FROM deleted) THROW 50906, N'ReplenishmentShipments rows are never deleted (ADR-049 amendment 3).', 1;\n" +
            "        RETURN;\n" +
            "    END;\n" +
            "    IF EXISTS (SELECT 1 FROM inserted AS i JOIN deleted AS d ON d.[ReplenishmentShipmentId] = i.[ReplenishmentShipmentId]\n" +
            "               WHERE EXISTS (SELECT i.[ReplenishmentRequestId], i.[VariantId], i.[Quantity], i.[ShippedAt], i.[ShippedByUserId] EXCEPT SELECT d.[ReplenishmentRequestId], d.[VariantId], d.[Quantity], d.[ShippedAt], d.[ShippedByUserId])\n" +
            "                  OR (d.[Status] <> 'IN_TRANSIT' AND EXISTS (SELECT i.[ReceivedQuantity], i.[DiscrepancyQuantity], i.[ReceivedAt], i.[ReceivedByUserId] EXCEPT SELECT d.[ReceivedQuantity], d.[DiscrepancyQuantity], d.[ReceivedAt], d.[ReceivedByUserId])))\n" +
            "        THROW 50906, N'ReplenishmentShipments: identity, quantity, shipping and receipt columns are immutable (ADR-049 amendment 3).', 1;\n" +
            "    IF EXISTS (SELECT 1 FROM inserted AS i JOIN deleted AS d ON d.[ReplenishmentShipmentId] = i.[ReplenishmentShipmentId]\n" +
            "               WHERE NOT ((d.[Status] = 'IN_TRANSIT' AND i.[Status] IN ('RECEIVED', 'DISCREPANCY')) OR (d.[Status] = 'DISCREPANCY' AND i.[Status] = 'RESOLVED')))\n" +
            "        THROW 50908, N'ReplenishmentShipments status moves forward only: IN_TRANSIT to RECEIVED or DISCREPANCY, DISCREPANCY to RESOLVED (ADR-049 amendment 3).', 1;\n" +
            "END";

        /// <summary>EXEC-wrapped so it is legal in idempotent scripts (ALTER TRIGGER must otherwise start its batch).</summary>
        public static readonly string ForwardOnlyTriggerSql = "EXEC(N'" + ForwardOnlyTriggerBody.Replace("'", "''") + "')";

        /// <summary>One movement per shipment and movement type: the idempotency backstop for dispatch, receipt, return and loss (replaces UX_StockMovements_TransferDispatch).</summary>
        public const string ReplenishmentShipmentIndexSql =
            "CREATE UNIQUE INDEX [UX_StockMovements_ReplenishmentShipment] ON [dbo].[StockMovements] ([ReferenceId], [MovementType]) WHERE [ReferenceType] = 'REPLENISHMENT_SHIPMENT'";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when S3 data exists: receipts, discrepancies, cancelled remainders and their movements are business/audit records. Restore a backup instead.
            // S2 data (IN_TRANSIT shipments, dispatch movements, reservations) survives Down untouched.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [dbo].[ReplenishmentShipments] WHERE [Status] <> 'IN_TRANSIT') " +
                "OR EXISTS (SELECT 1 FROM [dbo].[StockMovements] WHERE [MovementType] IN ('TRANSFER_RECEIPT', 'TRANSFER_RETURN', 'TRANSFER_LOSS')) " +
                "OR EXISTS (SELECT 1 FROM [dbo].[ReplenishmentRequests] WHERE [CancelledQuantity] <> 0 OR [Status] = 'COMPLETED' OR [TriggerType] IN ('RECEIPT', 'REMAINDER_CANCEL', 'DISCREPANCY_RESOLUTION')) " +
                "OR EXISTS (SELECT 1 FROM [dbo].[ReplenishmentEvents] WHERE [EventType] IN ('COMPLETED', 'REMAINDER_CANCELLED')) " +
                "THROW 50909, N'Down refused: received or resolved shipments, receipt/return/loss movements, cancelled remainders or completed requests exist. Restore a backup instead.', 1;");

            migrationBuilder.Sql("DROP INDEX [UX_StockMovements_ReplenishmentShipment] ON [dbo].[StockMovements]");
            migrationBuilder.Sql(AddReplenishmentShipments.TransferDispatchIndexSql);
            migrationBuilder.Sql("EXEC(N'" + AddReplenishmentShipments.ShipmentsAppendOnlyTriggerBody.Replace("CREATE TRIGGER", "ALTER TRIGGER", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "')");

            migrationBuilder.DropForeignKey(
                name: "FK_ReplenishmentShipments_Users_ReceivedByUserId",
                table: "ReplenishmentShipments");

            migrationBuilder.DropForeignKey(
                name: "FK_ReplenishmentShipments_Users_ResolvedByUserId",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_TransferDispatch_Shape",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_TransferLeg_Shape",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_ReplenishmentShipments_ReceivedByUserId",
                table: "ReplenishmentShipments");

            migrationBuilder.DropIndex(
                name: "IX_ReplenishmentShipments_ResolvedByUserId",
                table: "ReplenishmentShipments");

            migrationBuilder.DropIndex(
                name: "IX_ReplenishmentShipments_Status_ShippedAt",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentShipments_Receipt_Shape",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentShipments_ReceivedAt_Utc",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentShipments_Resolution_Shape",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentShipments_ResolvedAt_Utc",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentShipments_Status",
                table: "ReplenishmentShipments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_Status_Quantities",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentRequests_TriggerType",
                table: "ReplenishmentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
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
                name: "DiscrepancyQuantity",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "ReceivedAt",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "ReceivedByUserId",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "ReceivedQuantity",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "Resolution",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "ResolutionReason",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "ResolvedAt",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "ResolvedByUserId",
                table: "ReplenishmentShipments");

            migrationBuilder.DropColumn(
                name: "CancelledQuantity",
                table: "ReplenishmentRequests");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT', 'TRANSFER_DISPATCH')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_TransferDispatch_Shape",
                table: "StockMovements",
                sql: "([MovementType] <> 'TRANSFER_DISPATCH' OR ([FromLocationId] = 2 AND [ToLocationId] = 3 AND [ReferenceType] = 'REPLENISHMENT_SHIPMENT' AND [ReversalOfMovementId] IS NULL)) AND ([ReferenceType] <> 'REPLENISHMENT_SHIPMENT' OR [MovementType] = 'TRANSFER_DISPATCH')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentShipments_Status",
                table: "ReplenishmentShipments",
                sql: "[Status] IN ('IN_TRANSIT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                table: "ReplenishmentRequests",
                sql: "[ReservedQuantity] >= 0 AND [ShippedQuantity] >= 0 AND [ReservedQuantity] + [ShippedQuantity] <= [Quantity] AND [ReservedQuantity] <= 999999999.999 AND [ShippedQuantity] <= 999999999.999");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_Status_Quantities",
                table: "ReplenishmentRequests",
                sql: "([Status] <> 'CREATED' OR ([ReservedQuantity] = 0 AND [ShippedQuantity] = 0)) AND ([Status] NOT IN ('ON_HOLD', 'SHIPPED', 'COMPLETED', 'CANCELLED') OR [ReservedQuantity] = 0) AND ([Status] <> 'SHIPPED' OR [ShippedQuantity] = [Quantity]) AND ([Status] <> 'PREPARING' OR [ShippedQuantity] = 0) AND ([Status] <> 'PARTIALLY_SHIPPED' OR [ShippedQuantity] > 0)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentRequests_TriggerType",
                table: "ReplenishmentRequests",
                sql: "[TriggerType] IN ('SALE', 'SALE_CANCEL', 'COUNT_APPROVAL', 'OPENING', 'POLICY_CHANGE', 'VARIANT_ACTIVATION')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReplenishmentEvents_EventType",
                table: "ReplenishmentEvents",
                sql: "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'CANCELLED', 'PREPARATION_STARTED', 'RESERVATION_CHANGED', 'PUT_ON_HOLD', 'SHIPPED')");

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
        }
    }
}
