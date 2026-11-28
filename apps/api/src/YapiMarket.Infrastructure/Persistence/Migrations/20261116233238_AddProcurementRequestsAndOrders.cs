using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProcurementRequestsAndOrders : Migration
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
                name: "ProcurementRequests",
                columns: table => new
                {
                    ProcurementRequestId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    SupplierId = table.Column<int>(type: "int", nullable: true),
                    TriggerType = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    TriggerReferenceId = table.Column<long>(type: "bigint", nullable: true),
                    ProjectedAtTrigger = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    MinimumAtTrigger = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ConvertedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ConvertedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RejectedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RejectedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RejectReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcurementRequests", x => x.ProcurementRequestId);
                    table.CheckConstraint("CK_ProcurementRequests_ConvertedAt_Utc", "[ConvertedAt] IS NULL OR DATEPART(TZoffset, [ConvertedAt]) = 0");
                    table.CheckConstraint("CK_ProcurementRequests_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
                    table.CheckConstraint("CK_ProcurementRequests_MinimumAtTrigger_NonNegative", "[MinimumAtTrigger] >= 0");
                    table.CheckConstraint("CK_ProcurementRequests_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
                    table.CheckConstraint("CK_ProcurementRequests_RejectedAt_Utc", "[RejectedAt] IS NULL OR DATEPART(TZoffset, [RejectedAt]) = 0");
                    table.CheckConstraint("CK_ProcurementRequests_Status", "[Status] IN ('PENDING_APPROVAL', 'CONVERTED_TO_PO', 'REJECTED')");
                    table.CheckConstraint("CK_ProcurementRequests_Status_Shape", "([Status] = 'PENDING_APPROVAL' AND [ConvertedAt] IS NULL AND [ConvertedByUserId] IS NULL AND [RejectedAt] IS NULL AND [RejectedByUserId] IS NULL AND [RejectReason] IS NULL) OR ([Status] = 'CONVERTED_TO_PO' AND [ConvertedAt] IS NOT NULL AND [ConvertedByUserId] IS NOT NULL AND [ConvertedAt] >= [CreatedAt] AND [SupplierId] IS NOT NULL AND [RejectedAt] IS NULL AND [RejectedByUserId] IS NULL AND [RejectReason] IS NULL) OR ([Status] = 'REJECTED' AND [RejectedAt] IS NOT NULL AND [RejectedByUserId] IS NOT NULL AND [RejectedAt] >= [CreatedAt] AND [RejectReason] IS NOT NULL AND LEN([RejectReason]) BETWEEN 1 AND 500 AND [ConvertedAt] IS NULL AND [ConvertedByUserId] IS NULL)");
                    table.CheckConstraint("CK_ProcurementRequests_TriggerReferenceId_Positive", "[TriggerReferenceId] IS NULL OR [TriggerReferenceId] >= 1");
                    table.CheckConstraint("CK_ProcurementRequests_TriggerType", "[TriggerType] IN ('SALE', 'SALE_CANCEL', 'COUNT_APPROVAL', 'OPENING', 'POLICY_CHANGE', 'VARIANT_ACTIVATION', 'RECEIPT', 'REMAINDER_CANCEL', 'DISCREPANCY_RESOLUTION', 'REPLENISHMENT_EDIT', 'PO_CLOSE', 'GOODS_RECEIPT')");
                    table.ForeignKey(
                        name: "FK_ProcurementRequests_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementRequests_Suppliers_SupplierId",
                        column: x => x.SupplierId,
                        principalTable: "Suppliers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementRequests_Users_ConvertedByUserId",
                        column: x => x.ConvertedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementRequests_Users_RejectedByUserId",
                        column: x => x.RejectedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PurchaseOrders",
                columns: table => new
                {
                    PurchaseOrderId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SupplierId = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClosedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CloseReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PurchaseOrders", x => x.PurchaseOrderId);
                    table.CheckConstraint("CK_PurchaseOrders_ClosedAt_Utc", "[ClosedAt] IS NULL OR DATEPART(TZoffset, [ClosedAt]) = 0");
                    table.CheckConstraint("CK_PurchaseOrders_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
                    table.CheckConstraint("CK_PurchaseOrders_Status", "[Status] IN ('SUBMITTED', 'PARTIALLY_RECEIVED', 'COMPLETED', 'CLOSED_SHORT', 'CANCELLED')");
                    table.CheckConstraint("CK_PurchaseOrders_Status_Shape", "([Status] IN ('SUBMITTED', 'PARTIALLY_RECEIVED') AND [ClosedAt] IS NULL AND [ClosedByUserId] IS NULL AND [CloseReason] IS NULL) OR ([Status] = 'COMPLETED' AND [ClosedAt] IS NOT NULL AND [ClosedByUserId] IS NOT NULL AND [ClosedAt] >= [CreatedAt] AND [CloseReason] IS NULL) OR ([Status] IN ('CLOSED_SHORT', 'CANCELLED') AND [ClosedAt] IS NOT NULL AND [ClosedByUserId] IS NOT NULL AND [ClosedAt] >= [CreatedAt] AND [CloseReason] IS NOT NULL AND LEN([CloseReason]) BETWEEN 1 AND 500)");
                    table.ForeignKey(
                        name: "FK_PurchaseOrders_Suppliers_SupplierId",
                        column: x => x.SupplierId,
                        principalTable: "Suppliers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurchaseOrders_Users_ClosedByUserId",
                        column: x => x.ClosedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurchaseOrders_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "GoodsReceipts",
                columns: table => new
                {
                    GoodsReceiptId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PurchaseOrderId = table.Column<long>(type: "bigint", nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ReceivedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GoodsReceipts", x => x.GoodsReceiptId);
                    table.CheckConstraint("CK_GoodsReceipts_Note_Length", "[Note] IS NULL OR LEN([Note]) BETWEEN 1 AND 500");
                    table.CheckConstraint("CK_GoodsReceipts_ReceivedAt_Utc", "DATEPART(TZoffset, [ReceivedAt]) = 0");
                    table.ForeignKey(
                        name: "FK_GoodsReceipts_PurchaseOrders_PurchaseOrderId",
                        column: x => x.PurchaseOrderId,
                        principalTable: "PurchaseOrders",
                        principalColumn: "PurchaseOrderId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_GoodsReceipts_Users_ReceivedByUserId",
                        column: x => x.ReceivedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProcurementEvents",
                columns: table => new
                {
                    ProcurementEventId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProcurementRequestId = table.Column<long>(type: "bigint", nullable: false),
                    EventType = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    OldQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: true),
                    NewQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: true),
                    OldSupplierId = table.Column<int>(type: "int", nullable: true),
                    NewSupplierId = table.Column<int>(type: "int", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    PurchaseOrderId = table.Column<long>(type: "bigint", nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcurementEvents", x => x.ProcurementEventId);
                    table.CheckConstraint("CK_ProcurementEvents_EventType", "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'SUPPLIER_CHANGED', 'REJECTED', 'CONVERTED_TO_PO')");
                    table.CheckConstraint("CK_ProcurementEvents_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
                    table.CheckConstraint("CK_ProcurementEvents_PurchaseOrderId", "([EventType] = 'CONVERTED_TO_PO' AND [PurchaseOrderId] IS NOT NULL) OR ([EventType] <> 'CONVERTED_TO_PO' AND [PurchaseOrderId] IS NULL)");
                    table.CheckConstraint("CK_ProcurementEvents_Quantities_Range", "([OldQuantity] IS NULL OR ([OldQuantity] > 0 AND [OldQuantity] <= 999999999.999)) AND ([NewQuantity] IS NULL OR ([NewQuantity] > 0 AND [NewQuantity] <= 999999999.999))");
                    table.CheckConstraint("CK_ProcurementEvents_Reason", "([EventType] = 'REJECTED' AND [Reason] IS NOT NULL AND LEN([Reason]) BETWEEN 1 AND 500) OR ([EventType] <> 'REJECTED' AND [Reason] IS NULL)");
                    table.CheckConstraint("CK_ProcurementEvents_Shape", "([EventType] = 'CREATED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NULL) OR ([EventType] = 'QUANTITY_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity] AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NULL) OR ([EventType] = 'SUPPLIER_CHANGED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL AND ([OldSupplierId] IS NOT NULL OR [NewSupplierId] IS NOT NULL) AND ([OldSupplierId] IS NULL OR [NewSupplierId] IS NULL OR [OldSupplierId] <> [NewSupplierId])) OR ([EventType] = 'REJECTED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NULL) OR ([EventType] = 'CONVERTED_TO_PO' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_ProcurementEvents_ProcurementRequests_ProcurementRequestId",
                        column: x => x.ProcurementRequestId,
                        principalTable: "ProcurementRequests",
                        principalColumn: "ProcurementRequestId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementEvents_PurchaseOrders_PurchaseOrderId",
                        column: x => x.PurchaseOrderId,
                        principalTable: "PurchaseOrders",
                        principalColumn: "PurchaseOrderId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementEvents_Suppliers_NewSupplierId",
                        column: x => x.NewSupplierId,
                        principalTable: "Suppliers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementEvents_Suppliers_OldSupplierId",
                        column: x => x.OldSupplierId,
                        principalTable: "Suppliers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProcurementEvents_Users_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PurchaseOrderLines",
                columns: table => new
                {
                    PurchaseOrderLineId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PurchaseOrderId = table.Column<long>(type: "bigint", nullable: false),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    ProcurementRequestId = table.Column<long>(type: "bigint", nullable: false),
                    OrderedQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    ReceivedQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    ClosedQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PurchaseOrderLines", x => x.PurchaseOrderLineId);
                    table.CheckConstraint("CK_PurchaseOrderLines_Ordered_Range", "[OrderedQuantity] > 0 AND [OrderedQuantity] <= 999999999.999");
                    table.CheckConstraint("CK_PurchaseOrderLines_Received_Closed_Range", "[ReceivedQuantity] >= 0 AND [ClosedQuantity] >= 0 AND [ReceivedQuantity] + [ClosedQuantity] <= [OrderedQuantity]");
                    table.ForeignKey(
                        name: "FK_PurchaseOrderLines_ProcurementRequests_ProcurementRequestId",
                        column: x => x.ProcurementRequestId,
                        principalTable: "ProcurementRequests",
                        principalColumn: "ProcurementRequestId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurchaseOrderLines_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurchaseOrderLines_PurchaseOrders_PurchaseOrderId",
                        column: x => x.PurchaseOrderId,
                        principalTable: "PurchaseOrders",
                        principalColumn: "PurchaseOrderId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "GoodsReceiptLines",
                columns: table => new
                {
                    GoodsReceiptLineId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GoodsReceiptId = table.Column<long>(type: "bigint", nullable: false),
                    PurchaseOrderLineId = table.Column<long>(type: "bigint", nullable: false),
                    AcceptedQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    RejectedQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    RejectReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GoodsReceiptLines", x => x.GoodsReceiptLineId);
                    table.CheckConstraint("CK_GoodsReceiptLines_Quantities", "[AcceptedQuantity] >= 0 AND [RejectedQuantity] >= 0 AND [AcceptedQuantity] <= 999999999.999 AND [RejectedQuantity] <= 999999999.999 AND [AcceptedQuantity] + [RejectedQuantity] > 0");
                    table.CheckConstraint("CK_GoodsReceiptLines_RejectReason", "([RejectedQuantity] = 0 AND [RejectReason] IS NULL) OR ([RejectedQuantity] > 0 AND [RejectReason] IS NOT NULL AND LEN([RejectReason]) BETWEEN 1 AND 500)");
                    table.ForeignKey(
                        name: "FK_GoodsReceiptLines_GoodsReceipts_GoodsReceiptId",
                        column: x => x.GoodsReceiptId,
                        principalTable: "GoodsReceipts",
                        principalColumn: "GoodsReceiptId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_GoodsReceiptLines_PurchaseOrderLines_PurchaseOrderLineId",
                        column: x => x.PurchaseOrderLineId,
                        principalTable: "PurchaseOrderLines",
                        principalColumn: "PurchaseOrderLineId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT', 'TRANSFER_DISPATCH', 'TRANSFER_RECEIPT', 'TRANSFER_RETURN', 'TRANSFER_LOSS', 'PURCHASE_RECEIPT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_PurchaseReceipt_Shape",
                table: "StockMovements",
                sql: "([MovementType] <> 'PURCHASE_RECEIPT' OR ([FromLocationId] = 5 AND [ToLocationId] = 2 AND [ReferenceType] = 'GOODS_RECEIPT' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)) AND ([ReferenceType] <> 'GOODS_RECEIPT' OR [MovementType] = 'PURCHASE_RECEIPT')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE', 'STOCK_COUNT', 'REPLENISHMENT_SHIPMENT', 'GOODS_RECEIPT')");

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceiptLines_PurchaseOrderLineId",
                table: "GoodsReceiptLines",
                column: "PurchaseOrderLineId")
                .Annotation("SqlServer:Include", new[] { "AcceptedQuantity" });

            migrationBuilder.CreateIndex(
                name: "UX_GoodsReceiptLines_GoodsReceiptId_PurchaseOrderLineId",
                table: "GoodsReceiptLines",
                columns: new[] { "GoodsReceiptId", "PurchaseOrderLineId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceipts_PurchaseOrderId_GoodsReceiptId",
                table: "GoodsReceipts",
                columns: new[] { "PurchaseOrderId", "GoodsReceiptId" });

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceipts_ReceivedByUserId",
                table: "GoodsReceipts",
                column: "ReceivedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementEvents_ActorUserId",
                table: "ProcurementEvents",
                column: "ActorUserId",
                filter: "[ActorUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementEvents_NewSupplierId",
                table: "ProcurementEvents",
                column: "NewSupplierId",
                filter: "[NewSupplierId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementEvents_OldSupplierId",
                table: "ProcurementEvents",
                column: "OldSupplierId",
                filter: "[OldSupplierId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementEvents_ProcurementRequestId_ProcurementEventId",
                table: "ProcurementEvents",
                columns: new[] { "ProcurementRequestId", "ProcurementEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementEvents_PurchaseOrderId",
                table: "ProcurementEvents",
                column: "PurchaseOrderId",
                filter: "[PurchaseOrderId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementRequests_ConvertedByUserId",
                table: "ProcurementRequests",
                column: "ConvertedByUserId",
                filter: "[ConvertedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementRequests_RejectedByUserId",
                table: "ProcurementRequests",
                column: "RejectedByUserId",
                filter: "[RejectedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementRequests_Status_CreatedAt",
                table: "ProcurementRequests",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementRequests_SupplierId",
                table: "ProcurementRequests",
                column: "SupplierId",
                filter: "[SupplierId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProcurementRequests_VariantId_CreatedAt",
                table: "ProcurementRequests",
                columns: new[] { "VariantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_ProcurementRequests_Pending_Variant",
                table: "ProcurementRequests",
                column: "VariantId",
                unique: true,
                filter: "[Status] = 'PENDING_APPROVAL'");

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderLines_VariantId_Incoming",
                table: "PurchaseOrderLines",
                column: "VariantId")
                .Annotation("SqlServer:Include", new[] { "OrderedQuantity", "ReceivedQuantity", "ClosedQuantity" });

            migrationBuilder.CreateIndex(
                name: "UX_PurchaseOrderLines_ProcurementRequestId",
                table: "PurchaseOrderLines",
                column: "ProcurementRequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_PurchaseOrderLines_PurchaseOrderId_VariantId",
                table: "PurchaseOrderLines",
                columns: new[] { "PurchaseOrderId", "VariantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrders_ClosedByUserId",
                table: "PurchaseOrders",
                column: "ClosedByUserId",
                filter: "[ClosedByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrders_CreatedByUserId",
                table: "PurchaseOrders",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrders_Status_CreatedAt",
                table: "PurchaseOrders",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrders_SupplierId_CreatedAt",
                table: "PurchaseOrders",
                columns: new[] { "SupplierId", "CreatedAt" });

            // Hand-written parts (ADR-050; same pattern as ADR-049 amendment 3). EF only records that the triggers exist, and EF 10 cannot index a complex-property member.
            migrationBuilder.Sql(AppendOnlyTriggerSql("ProcurementEvents", 50910));
            migrationBuilder.Sql(AppendOnlyTriggerSql("GoodsReceipts", 50912));
            migrationBuilder.Sql(AppendOnlyTriggerSql("GoodsReceiptLines", 50913));
            migrationBuilder.Sql(PurchaseReceiptLineIndexSql);
        }

        /// <summary>One PURCHASE_RECEIPT movement per goods receipt line: the idempotency backstop of a receipt (the line row is inserted before its movement).</summary>
        public const string PurchaseReceiptLineIndexSql =
            "CREATE UNIQUE INDEX [UX_StockMovements_PurchaseReceipt_Line] ON [dbo].[StockMovements] ([ReferenceLineId]) WHERE [MovementType] = 'PURCHASE_RECEIPT'";

        /// <summary>Trigger body wrapped in EXEC so it is legal in idempotent scripts (CREATE TRIGGER must otherwise start its batch).</summary>
        public static string AppendOnlyTriggerSql(string table, int error) =>
            "EXEC(N'" + (
                $"CREATE TRIGGER [dbo].[TR_{table}_AppendOnly] ON [dbo].[{table}]\n" +
                "AFTER UPDATE, DELETE\n" +
                "AS\n" +
                "BEGIN\n" +
                "    SET NOCOUNT ON;\n" +
                $"    THROW {error}, N'{table} is append-only: UPDATE and DELETE are rejected (ADR-050).', 1;\n" +
                "END").Replace("'", "''", StringComparison.Ordinal) + "')";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when procurement data exists: requests, orders, receipts and their movements are business/audit records. Restore a backup instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [dbo].[ProcurementRequests]) OR EXISTS (SELECT 1 FROM [dbo].[ProcurementEvents]) OR EXISTS (SELECT 1 FROM [dbo].[PurchaseOrders]) " +
                "OR EXISTS (SELECT 1 FROM [dbo].[PurchaseOrderLines]) OR EXISTS (SELECT 1 FROM [dbo].[GoodsReceipts]) OR EXISTS (SELECT 1 FROM [dbo].[GoodsReceiptLines]) " +
                "OR EXISTS (SELECT 1 FROM [dbo].[StockMovements] WHERE [MovementType] = 'PURCHASE_RECEIPT') " +
                "THROW 50911, N'Down refused: procurement requests, purchase orders, goods receipts or PURCHASE_RECEIPT movements exist. Restore a backup instead.', 1;");

            migrationBuilder.Sql("DROP INDEX [UX_StockMovements_PurchaseReceipt_Line] ON [dbo].[StockMovements]");

            migrationBuilder.DropTable(
                name: "GoodsReceiptLines");

            migrationBuilder.DropTable(
                name: "ProcurementEvents");

            migrationBuilder.DropTable(
                name: "GoodsReceipts");

            migrationBuilder.DropTable(
                name: "PurchaseOrderLines");

            migrationBuilder.DropTable(
                name: "ProcurementRequests");

            migrationBuilder.DropTable(
                name: "PurchaseOrders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_PurchaseReceipt_Shape",
                table: "StockMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_MovementType",
                table: "StockMovements",
                sql: "[MovementType] IN ('OPENING', 'SALE', 'SALE_REVERSAL', 'ADJUSTMENT', 'TRANSFER_DISPATCH', 'TRANSFER_RECEIPT', 'TRANSFER_RETURN', 'TRANSFER_LOSS')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockMovements_ReferenceType",
                table: "StockMovements",
                sql: "[ReferenceType] IN ('OPENING_BALANCE', 'SALE', 'STOCK_COUNT', 'REPLENISHMENT_SHIPMENT')");
        }
    }
}
