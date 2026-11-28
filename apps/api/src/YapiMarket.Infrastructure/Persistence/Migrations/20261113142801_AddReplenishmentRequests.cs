using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReplenishmentRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReplenishmentRequests",
                columns: table => new
                {
                    ReplenishmentRequestId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    VariantId = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    IsOpen = table.Column<bool>(type: "bit", nullable: false),
                    InitialQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    TriggerType = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    TriggerReferenceId = table.Column<long>(type: "bigint", nullable: true),
                    ShelfQuantityAtTrigger = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    ShelfMinimumAtTrigger = table.Column<decimal>(type: "decimal(18,3)", nullable: false),
                    CancelledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelledByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CancelReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReplenishmentRequests", x => x.ReplenishmentRequestId);
                    table.CheckConstraint("CK_ReplenishmentRequests_CancelledAt_Utc", "[CancelledAt] IS NULL OR DATEPART(TZoffset, [CancelledAt]) = 0");
                    table.CheckConstraint("CK_ReplenishmentRequests_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
                    table.CheckConstraint("CK_ReplenishmentRequests_InitialQuantity_Range", "[InitialQuantity] > 0 AND [InitialQuantity] <= 999999999.999");
                    table.CheckConstraint("CK_ReplenishmentRequests_IsOpen_Matches_Status", "([IsOpen] = 1 AND [Status] IN ('CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED')) OR ([IsOpen] = 0 AND [Status] IN ('COMPLETED', 'CANCELLED'))");
                    table.CheckConstraint("CK_ReplenishmentRequests_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
                    table.CheckConstraint("CK_ReplenishmentRequests_ShelfAtTrigger_NonNegative", "[ShelfQuantityAtTrigger] >= 0 AND [ShelfMinimumAtTrigger] >= 0");
                    table.CheckConstraint("CK_ReplenishmentRequests_Status", "[Status] IN ('CREATED', 'PREPARING', 'ON_HOLD', 'PARTIALLY_SHIPPED', 'SHIPPED', 'COMPLETED', 'CANCELLED')");
                    table.CheckConstraint("CK_ReplenishmentRequests_Status_Audit_Consistent", "([Status] <> 'CANCELLED' AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL AND [CancelReason] IS NULL) OR ([Status] = 'CANCELLED' AND [CancelledAt] IS NOT NULL AND [CancelReason] IS NOT NULL AND LEN([CancelReason]) BETWEEN 1 AND 500 AND [CancelledAt] >= [CreatedAt])");
                    table.CheckConstraint("CK_ReplenishmentRequests_TriggerReferenceId_Positive", "[TriggerReferenceId] IS NULL OR [TriggerReferenceId] >= 1");
                    table.CheckConstraint("CK_ReplenishmentRequests_TriggerType", "[TriggerType] IN ('SALE', 'SALE_CANCEL', 'COUNT_APPROVAL', 'OPENING', 'POLICY_CHANGE', 'VARIANT_ACTIVATION')");
                    table.ForeignKey(
                        name: "FK_ReplenishmentRequests_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "ProductVariants",
                        principalColumn: "VariantId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReplenishmentRequests_Users_CancelledByUserId",
                        column: x => x.CancelledByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReplenishmentEvents",
                columns: table => new
                {
                    ReplenishmentEventId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ReplenishmentRequestId = table.Column<long>(type: "bigint", nullable: false),
                    EventType = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    OldQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: true),
                    NewQuantity = table.Column<decimal>(type: "decimal(18,3)", nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReplenishmentEvents", x => x.ReplenishmentEventId);
                    table.CheckConstraint("CK_ReplenishmentEvents_EventType", "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'CANCELLED')");
                    table.CheckConstraint("CK_ReplenishmentEvents_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
                    table.CheckConstraint("CK_ReplenishmentEvents_Quantities_Range", "([OldQuantity] IS NULL OR ([OldQuantity] > 0 AND [OldQuantity] <= 999999999.999)) AND ([NewQuantity] IS NULL OR ([NewQuantity] > 0 AND [NewQuantity] <= 999999999.999))");
                    table.CheckConstraint("CK_ReplenishmentEvents_Shape", "([EventType] = 'CREATED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL) OR ([EventType] = 'QUANTITY_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) OR ([EventType] = 'CANCELLED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL)");
                    table.ForeignKey(
                        name: "FK_ReplenishmentEvents_ReplenishmentRequests_ReplenishmentRequestId",
                        column: x => x.ReplenishmentRequestId,
                        principalTable: "ReplenishmentRequests",
                        principalColumn: "ReplenishmentRequestId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReplenishmentEvents_Users_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentEvents_ActorUserId",
                table: "ReplenishmentEvents",
                column: "ActorUserId",
                filter: "[ActorUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentEvents_ReplenishmentRequestId_ReplenishmentEventId",
                table: "ReplenishmentEvents",
                columns: new[] { "ReplenishmentRequestId", "ReplenishmentEventId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentRequests_CancelledByUserId",
                table: "ReplenishmentRequests",
                column: "CancelledByUserId",
                filter: "[CancelledByUserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentRequests_CreatedAt_ReplenishmentRequestId",
                table: "ReplenishmentRequests",
                columns: new[] { "CreatedAt", "ReplenishmentRequestId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentRequests_Status_CreatedAt",
                table: "ReplenishmentRequests",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReplenishmentRequests_VariantId_CreatedAt",
                table: "ReplenishmentRequests",
                columns: new[] { "VariantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_ReplenishmentRequests_Open_Variant",
                table: "ReplenishmentRequests",
                column: "VariantId",
                unique: true,
                filter: "[IsOpen] = 1");

            // Hand-written part (ADR-049 D3): events are append-only. Same pattern as TR_StockMovements_AppendOnly (EF only records the trigger's existence).
            migrationBuilder.Sql(AppendOnlyTriggerSql);
        }

        public const string AppendOnlyTriggerBody =
            "CREATE TRIGGER [dbo].[TR_ReplenishmentEvents_AppendOnly] ON [dbo].[ReplenishmentEvents]\n" +
            "AFTER UPDATE, DELETE\n" +
            "AS\n" +
            "BEGIN\n" +
            "    SET NOCOUNT ON;\n" +
            "    THROW 50905, N'ReplenishmentEvents is append-only: UPDATE and DELETE are rejected (ADR-049 D3).', 1;\n" +
            "END";

        /// <summary>The trigger body wrapped in EXEC so it is legal in idempotent scripts (CREATE TRIGGER must otherwise start its batch).</summary>
        public static readonly string AppendOnlyTriggerSql = "EXEC(N'" + AppendOnlyTriggerBody.Replace("'", "''") + "')";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse (never delete) when requests exist: they are business/audit records (ADR-049). Restore a backup instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [dbo].[ReplenishmentRequests]) OR EXISTS (SELECT 1 FROM [dbo].[ReplenishmentEvents]) " +
                "THROW 50904, N'Down refused: replenishment requests or events exist. Restore a backup instead.', 1;");

            migrationBuilder.DropTable(
                name: "ReplenishmentEvents");

            migrationBuilder.DropTable(
                name: "ReplenishmentRequests");
        }
    }
}
