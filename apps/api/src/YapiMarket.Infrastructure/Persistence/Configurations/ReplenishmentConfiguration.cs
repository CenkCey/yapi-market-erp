using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Replenishment request (ADR-049, amendments 1 and 2): a planning row, never a stock mover. <c>IsOpen</c> is CHECK-tied to <c>Status</c> and the filtered
/// unique index allows one open request per variant (last line of defence behind the WAREHOUSE-lock protocol; a violation is a defect, never swallowed).
/// Column and CHECK names follow the Sales/StockCounts pattern. S2 adds ReservedQuantity, ShippedQuantity, PreparedAt and PreparedByUserId (real Domain
/// properties with the same names and column types) and the per-state quantity CHECKs.
/// </summary>
internal sealed class ReplenishmentRequestConfiguration : IEntityTypeConfiguration<ReplenishmentRequest>
{
    public const string OpenVariantIndex = "UX_ReplenishmentRequests_Open_Variant";
    public const string ReservedColumn = "ReservedQuantity";
    public const string ShippedColumn = "ShippedQuantity";
    public const string PreparedAtColumn = "PreparedAt";
    public const string PreparedByColumn = "PreparedByUserId";
    public const string CancelledQuantityColumn = "CancelledQuantity"; // ADR-049 amendment 3

    public void Configure(EntityTypeBuilder<ReplenishmentRequest> b)
    {
        var all = Enum.GetValues<ReplenishmentStatus>();
        string List(IEnumerable<ReplenishmentStatus> s) => string.Join(", ", s.Select(x => $"'{ReplenishmentStatuses.ToWire(x)}'"));
        string W(ReplenishmentStatus s) => $"'{ReplenishmentStatuses.ToWire(s)}'";
        var cancelled = ReplenishmentStatuses.ToWire(ReplenishmentStatus.Cancelled);
        var triggers = string.Join(", ", Enum.GetValues<ReplenishmentTriggerType>().Where(ReplenishmentTriggerTypes.IsShelfTrigger).Select(ReplenishmentTriggerTypes.ToWire).Distinct().Select(x => $"'{x}'"));
        const string max = "999999999.999";
        const string cancelledQty = "[CancelledQuantity]";

        b.ToTable("ReplenishmentRequests", t =>
        {
            t.HasCheckConstraint("CK_ReplenishmentRequests_Status", $"[Status] IN ({List(all)})");
            t.HasCheckConstraint("CK_ReplenishmentRequests_TriggerType", $"[TriggerType] IN ({triggers})");
            t.HasCheckConstraint(
                "CK_ReplenishmentRequests_IsOpen_Matches_Status",
                $"([IsOpen] = 1 AND [Status] IN ({List(all.Where(ReplenishmentStatuses.IsOpen))})) OR ([IsOpen] = 0 AND [Status] IN ({List(all.Where(s => !ReplenishmentStatuses.IsOpen(s)))}))");
            t.HasCheckConstraint("CK_ReplenishmentRequests_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
            t.HasCheckConstraint("CK_ReplenishmentRequests_InitialQuantity_Range", "[InitialQuantity] > 0 AND [InitialQuantity] <= 999999999.999");
            t.HasCheckConstraint("CK_ReplenishmentRequests_ShelfAtTrigger_NonNegative", "[ShelfQuantityAtTrigger] >= 0 AND [ShelfMinimumAtTrigger] >= 0");
            t.HasCheckConstraint("CK_ReplenishmentRequests_TriggerReferenceId_Positive", "[TriggerReferenceId] IS NULL OR [TriggerReferenceId] >= 1");
            t.HasCheckConstraint("CK_ReplenishmentRequests_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
            t.HasCheckConstraint("CK_ReplenishmentRequests_CancelledAt_Utc", "[CancelledAt] IS NULL OR DATEPART(TZoffset, [CancelledAt]) = 0");
            // CANCELLED carries time and reason (the actor may be null for a future system cancel); every other state carries no cancel data.
            t.HasCheckConstraint(
                "CK_ReplenishmentRequests_Status_Audit_Consistent",
                $"([Status] <> '{cancelled}' AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL AND [CancelReason] IS NULL) " +
                $"OR ([Status] = '{cancelled}' AND [CancelledAt] IS NOT NULL AND [CancelReason] IS NOT NULL " +
                $"AND LEN([CancelReason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength} AND [CancelledAt] >= [CreatedAt])");
            // ADR-049 amendments 2 and 3: Reserved/Shipped/Cancelled ranges and the per-state shape. Reserved + Shipped + Cancelled <= Quantity keeps Remaining - Reserved >= 0
            // (Remaining = Quantity - Shipped - Cancelled). Cancelled > 0 exists only once the request left the preparing states (cancel-remainder moves it to SHIPPED, COMPLETED or CANCELLED).
            t.HasCheckConstraint(
                "CK_ReplenishmentRequests_Reserved_Shipped_Range",
                $"[ReservedQuantity] >= 0 AND [ShippedQuantity] >= 0 AND {cancelledQty} >= 0 AND [ReservedQuantity] + [ShippedQuantity] + {cancelledQty} <= [Quantity] " +
                $"AND [ReservedQuantity] <= {max} AND [ShippedQuantity] <= {max} AND {cancelledQty} <= {max}");
            t.HasCheckConstraint(
                "CK_ReplenishmentRequests_Status_Quantities",
                $"([Status] <> {W(ReplenishmentStatus.Created)} OR ([ReservedQuantity] = 0 AND [ShippedQuantity] = 0 AND {cancelledQty} = 0)) " +
                $"AND ([Status] NOT IN ({W(ReplenishmentStatus.OnHold)}, {W(ReplenishmentStatus.Shipped)}, {W(ReplenishmentStatus.Completed)}, {W(ReplenishmentStatus.Cancelled)}) OR [ReservedQuantity] = 0) " +
                $"AND ([Status] NOT IN ({W(ReplenishmentStatus.Shipped)}, {W(ReplenishmentStatus.Completed)}) OR ([ShippedQuantity] > 0 AND [ShippedQuantity] + {cancelledQty} = [Quantity])) " +
                $"AND ([Status] <> {W(ReplenishmentStatus.Preparing)} OR ([ShippedQuantity] = 0 AND {cancelledQty} = 0)) " +
                $"AND ([Status] <> {W(ReplenishmentStatus.PartiallyShipped)} OR ([ShippedQuantity] > 0 AND {cancelledQty} = 0)) " +
                $"AND ([Status] <> {W(ReplenishmentStatus.OnHold)} OR {cancelledQty} = 0) " +
                $"AND ([Status] <> {W(ReplenishmentStatus.Cancelled)} OR [ShippedQuantity] = 0)");
            t.HasCheckConstraint("CK_ReplenishmentRequests_PreparedAt_Utc", "[PreparedAt] IS NULL OR DATEPART(TZoffset, [PreparedAt]) = 0");
            // Prepared data is set together on the first prepare; a CREATED request has none; the states that follow a prepare have it.
            t.HasCheckConstraint(
                "CK_ReplenishmentRequests_Prepared_Consistent",
                "(([PreparedAt] IS NULL AND [PreparedByUserId] IS NULL) OR ([PreparedAt] IS NOT NULL AND [PreparedByUserId] IS NOT NULL)) " +
                $"AND ([Status] <> {W(ReplenishmentStatus.Created)} OR [PreparedAt] IS NULL) " +
                $"AND ([Status] NOT IN ({W(ReplenishmentStatus.Preparing)}, {W(ReplenishmentStatus.OnHold)}, {W(ReplenishmentStatus.PartiallyShipped)}, {W(ReplenishmentStatus.Shipped)}) OR ([PreparedAt] IS NOT NULL AND [PreparedAt] >= [CreatedAt]))");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("ReplenishmentRequestId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.VariantId).IsRequired();
        b.Property(x => x.Status).HasConversion(StockConversions.ReplenishmentStatusConverter).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.IsOpen).IsRequired();
        b.Property(x => x.InitialQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.Quantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.TriggerType).HasConversion(StockConversions.ReplenishmentTriggerTypeConverter).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.TriggerReferenceId);
        b.Property(x => x.ShelfQuantityAtTrigger).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.ShelfMinimumAtTrigger).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.CancelledAt);
        b.Property(x => x.CancelReason).HasMaxLength(StockLimits.MaxCancelReasonLength); // nvarchar: free user text
        b.Property(x => x.CreatedAt).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
        b.Property(x => x.ReservedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.ShippedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.PreparedAt);
        b.Property(x => x.PreparedByUserId);
        b.Property(x => x.CancelledQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CancelledByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.PreparedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        // ADR-049 D7: one open request per variant.
        b.HasIndex(x => x.VariantId).IsUnique().HasFilter("[IsOpen] = 1").HasDatabaseName(OpenVariantIndex);
        b.HasIndex(x => new { x.VariantId, x.CreatedAt }).HasDatabaseName("IX_ReplenishmentRequests_VariantId_CreatedAt");
        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("IX_ReplenishmentRequests_Status_CreatedAt");
        b.HasIndex(x => new { x.CreatedAt, x.Id }).HasDatabaseName("IX_ReplenishmentRequests_CreatedAt_ReplenishmentRequestId");
        b.HasIndex(x => x.CancelledByUserId).HasFilter("[CancelledByUserId] IS NOT NULL").HasDatabaseName("IX_ReplenishmentRequests_CancelledByUserId");
        b.HasIndex(x => x.PreparedByUserId).HasFilter("[PreparedByUserId] IS NOT NULL").HasDatabaseName("IX_ReplenishmentRequests_PreparedByUserId");
    }
}

/// <summary>
/// Append-only audit of a request (ADR-049 D3, amendments 1 and 2). The trigger <see cref="AppendOnlyTrigger"/> is created by the migration SQL
/// (EF only records its existence) and rejects every UPDATE and DELETE; the runtime grants give SELECT + INSERT only; the write-guard interceptor
/// rejects Modified/Deleted tracked entries. Inserts through EF are allowed (the events are written together with the request by the evaluator/handlers).
/// S2 event types (PREPARATION_STARTED, RESERVATION_CHANGED, PUT_ON_HOLD, SHIPPED) are Domain enum values with their wire strings; Reason and ShipmentId are Domain properties.
/// Old/New quantity of the S2 types are reserved quantities (RESERVATION_CHANGED, zero allowed) or the shipped quantity (SHIPPED, New).
/// </summary>
internal sealed class ReplenishmentEventConfiguration : IEntityTypeConfiguration<ReplenishmentEvent>
{
    public const string AppendOnlyTrigger = "TR_ReplenishmentEvents_AppendOnly";
    public const string ReasonColumn = "Reason";
    public const string ShipmentColumn = "ShipmentId";

    public void Configure(EntityTypeBuilder<ReplenishmentEvent> b)
    {
        var created = ReplenishmentEventTypes.ToWire(ReplenishmentEventType.Created);
        var changed = ReplenishmentEventTypes.ToWire(ReplenishmentEventType.QuantityChanged);
        var cancelled = ReplenishmentEventTypes.ToWire(ReplenishmentEventType.Cancelled);
        const string started = "PREPARATION_STARTED";
        const string reservation = "RESERVATION_CHANGED";
        const string hold = "PUT_ON_HOLD";
        const string shipped = "SHIPPED";
        var completed = ReplenishmentEventTypes.ToWire(ReplenishmentEventType.Completed);
        var remainder = ReplenishmentEventTypes.ToWire(ReplenishmentEventType.RemainderCancelled);
        const string max = "999999999.999";
        var zeroOk = $"'{started}', '{reservation}', '{hold}'";

        b.ToTable("ReplenishmentEvents", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_ReplenishmentEvents_EventType", $"[EventType] IN ('{created}', '{changed}', '{cancelled}', '{started}', '{reservation}', '{hold}', '{shipped}', '{completed}', '{remainder}')");
            t.HasCheckConstraint("CK_ReplenishmentEvents_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
            // Quantities are positive, except where a reserved quantity may be 0 (preparation, reserve changes, hold).
            t.HasCheckConstraint(
                "CK_ReplenishmentEvents_Quantities_Range",
                $"([OldQuantity] IS NULL OR ([OldQuantity] <= {max} AND ([OldQuantity] > 0 OR [EventType] IN ({zeroOk})))) " +
                $"AND ([NewQuantity] IS NULL OR ([NewQuantity] <= {max} AND ([NewQuantity] > 0 OR [EventType] IN ({zeroOk}))))");
            t.HasCheckConstraint(
                "CK_ReplenishmentEvents_Shape",
                $"([EventType] = '{created}' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL) " +
                $"OR ([EventType] = '{changed}' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) " +
                $"OR ([EventType] = '{cancelled}' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL) " +
                $"OR [EventType] = '{started}' " +
                $"OR ([EventType] = '{reservation}' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity]) " +
                $"OR [EventType] = '{hold}' " +
                $"OR ([EventType] = '{shipped}' AND [NewQuantity] IS NOT NULL) " +
                $"OR [EventType] = '{completed}' " +
                $"OR ([EventType] = '{remainder}' AND [NewQuantity] IS NOT NULL)"); // NewQuantity = the quantity cancelled
            // Reason belongs to PUT_ON_HOLD and REMAINDER_CANCELLED (mandatory, 1..500); ShipmentId to SHIPPED (mandatory) and COMPLETED (optional: the shipment whose receipt completed it).
            t.HasCheckConstraint(
                "CK_ReplenishmentEvents_Reason",
                $"([EventType] IN ('{hold}', '{remainder}') AND [Reason] IS NOT NULL AND LEN([Reason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength}) OR ([EventType] NOT IN ('{hold}', '{remainder}') AND [Reason] IS NULL)");
            t.HasCheckConstraint(
                "CK_ReplenishmentEvents_ShipmentId",
                $"([EventType] = '{shipped}' AND [ShipmentId] IS NOT NULL) OR [EventType] = '{completed}' OR ([EventType] NOT IN ('{shipped}', '{completed}') AND [ShipmentId] IS NULL)");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("ReplenishmentEventId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.ReplenishmentRequestId).IsRequired();
        b.Property(x => x.Type).HasColumnName("EventType").HasConversion(StockConversions.ReplenishmentEventTypeConverter).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.OldQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)");
        b.Property(x => x.NewQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)");
        b.Property(x => x.OccurredAt).IsRequired();
        b.Property(x => x.Reason).HasMaxLength(StockLimits.MaxCancelReasonLength); // nvarchar: free user text
        b.Property(x => x.ShipmentId);

        b.HasOne<ReplenishmentRequest>().WithMany().HasForeignKey(x => x.ReplenishmentRequestId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ActorUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ReplenishmentShipment>().WithMany().HasForeignKey(x => x.ShipmentId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.ReplenishmentRequestId, x.Id }).HasDatabaseName("IX_ReplenishmentEvents_ReplenishmentRequestId_ReplenishmentEventId");
        b.HasIndex(x => x.ActorUserId).HasFilter("[ActorUserId] IS NOT NULL").HasDatabaseName("IX_ReplenishmentEvents_ActorUserId");
        b.HasIndex(x => x.ShipmentId).HasFilter("[ShipmentId] IS NOT NULL").HasDatabaseName("IX_ReplenishmentEvents_ShipmentId");
    }
}

/// <summary>
/// Shipment (ADR-049 amendments 2 and 3): inserted before its TRANSFER_DISPATCH movement in the same transaction. From S3 the trigger
/// <see cref="AppendOnlyTrigger"/> is forward-only: DELETE and any change of the immutable columns are rejected, and a row may only move IN_TRANSIT to
/// RECEIVED or DISCREPANCY and DISCREPANCY to RESOLVED (receipt columns then frozen). Runtime grants: column-level UPDATE on the receipt/resolution
/// columns only; the write-guard rejects Deleted and Modified immutable properties. Shipments are never deleted (the request FK is Restrict).
/// </summary>
internal sealed class ReplenishmentShipmentConfiguration : IEntityTypeConfiguration<ReplenishmentShipment>
{
    public const string AppendOnlyTrigger = "TR_ReplenishmentShipments_AppendOnly";

    public void Configure(EntityTypeBuilder<ReplenishmentShipment> b)
    {
        b.ToTable("ReplenishmentShipments", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_ReplenishmentShipments_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
            t.HasCheckConstraint(
                "CK_ReplenishmentShipments_Status",
                $"[Status] IN ('{ReplenishmentShipment.StatusInTransit}', '{ReplenishmentShipment.StatusReceived}', '{ReplenishmentShipment.StatusDiscrepancy}', '{ReplenishmentShipment.StatusResolved}')");
            t.HasCheckConstraint("CK_ReplenishmentShipments_ShippedAt_Utc", "DATEPART(TZoffset, [ShippedAt]) = 0");
            t.HasCheckConstraint("CK_ReplenishmentShipments_ReceivedAt_Utc", "[ReceivedAt] IS NULL OR DATEPART(TZoffset, [ReceivedAt]) = 0");
            t.HasCheckConstraint("CK_ReplenishmentShipments_ResolvedAt_Utc", "[ResolvedAt] IS NULL OR DATEPART(TZoffset, [ResolvedAt]) = 0");
            // Every branch tests IS NOT NULL first: a NULL comparison is UNKNOWN and a CHECK lets UNKNOWN pass.
            t.HasCheckConstraint(
                "CK_ReplenishmentShipments_Receipt_Shape",
                $"([Status] = '{ReplenishmentShipment.StatusInTransit}' AND [ReceivedQuantity] IS NULL AND [DiscrepancyQuantity] IS NULL AND [ReceivedAt] IS NULL AND [ReceivedByUserId] IS NULL) " +
                $"OR ([Status] = '{ReplenishmentShipment.StatusReceived}' AND [ReceivedQuantity] IS NOT NULL AND [DiscrepancyQuantity] IS NOT NULL AND [ReceivedAt] IS NOT NULL AND [ReceivedByUserId] IS NOT NULL " +
                "AND [ReceivedQuantity] = [Quantity] AND [DiscrepancyQuantity] = 0 AND [ReceivedAt] >= [ShippedAt]) " +
                $"OR ([Status] IN ('{ReplenishmentShipment.StatusDiscrepancy}', '{ReplenishmentShipment.StatusResolved}') AND [ReceivedQuantity] IS NOT NULL AND [DiscrepancyQuantity] IS NOT NULL AND [ReceivedAt] IS NOT NULL AND [ReceivedByUserId] IS NOT NULL " +
                "AND [ReceivedQuantity] >= 0 AND [ReceivedQuantity] < [Quantity] AND [DiscrepancyQuantity] = [Quantity] - [ReceivedQuantity] AND [ReceivedAt] >= [ShippedAt])");
            t.HasCheckConstraint(
                "CK_ReplenishmentShipments_Resolution_Shape",
                $"([Status] <> '{ReplenishmentShipment.StatusResolved}' AND [Resolution] IS NULL AND [ResolutionReason] IS NULL AND [ResolvedAt] IS NULL AND [ResolvedByUserId] IS NULL) " +
                $"OR ([Status] = '{ReplenishmentShipment.StatusResolved}' AND [Resolution] IN ('{ReplenishmentShipment.ResolutionReturnToWarehouse}', '{ReplenishmentShipment.ResolutionWriteOff}') " +
                $"AND [ResolutionReason] IS NOT NULL AND LEN([ResolutionReason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength} AND [ResolvedAt] IS NOT NULL AND [ResolvedByUserId] IS NOT NULL AND [ReceivedAt] IS NOT NULL AND [ResolvedAt] >= [ReceivedAt])");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("ReplenishmentShipmentId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.ReplenishmentRequestId).IsRequired();
        b.Property(x => x.VariantId).IsRequired();
        b.Property(x => x.Quantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.Status).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.ShippedAt).IsRequired();
        b.Property(x => x.ShippedByUserId).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
        b.Property(x => x.ReceivedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)");
        b.Property(x => x.DiscrepancyQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)");
        b.Property(x => x.ReceivedAt);
        b.Property(x => x.ReceivedByUserId);
        b.Property(x => x.Resolution).HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.ResolutionReason).HasMaxLength(StockLimits.MaxCancelReasonLength); // nvarchar: free user text
        b.Property(x => x.ResolvedAt);
        b.Property(x => x.ResolvedByUserId);

        b.HasOne<ReplenishmentRequest>().WithMany().HasForeignKey(x => x.ReplenishmentRequestId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ShippedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ReceivedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ResolvedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.ReplenishmentRequestId, x.Id }).HasDatabaseName("IX_ReplenishmentShipments_ReplenishmentRequestId_ReplenishmentShipmentId");
        b.HasIndex(x => new { x.VariantId, x.Id }).HasDatabaseName("IX_ReplenishmentShipments_VariantId_ReplenishmentShipmentId");
        b.HasIndex(x => x.ShippedByUserId).HasDatabaseName("IX_ReplenishmentShipments_ShippedByUserId");
        b.HasIndex(x => new { x.Status, x.ShippedAt }).HasDatabaseName("IX_ReplenishmentShipments_Status_ShippedAt"); // GET /replenishment-shipments?status=
        b.HasIndex(x => x.ReceivedByUserId).HasFilter("[ReceivedByUserId] IS NOT NULL").HasDatabaseName("IX_ReplenishmentShipments_ReceivedByUserId");
        b.HasIndex(x => x.ResolvedByUserId).HasFilter("[ResolvedByUserId] IS NOT NULL").HasDatabaseName("IX_ReplenishmentShipments_ResolvedByUserId");
    }
}
