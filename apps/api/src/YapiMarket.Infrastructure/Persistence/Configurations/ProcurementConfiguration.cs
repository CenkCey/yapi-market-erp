using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// ADR-050 S2 procurement request: a planning row, never stock. Filtered unique index <see cref="PendingVariantIndex"/> = at most one PENDING_APPROVAL per variant
/// (a violation is a defect, never swallowed). CHECKs pin the per-status shape. Column names follow the Replenishment pattern.
/// </summary>
internal sealed class ProcurementRequestConfiguration : IEntityTypeConfiguration<ProcurementRequestRow>
{
    public const string PendingVariantIndex = "UX_ProcurementRequests_Pending_Variant";
    public const string Pending = ProcurementRequestRow.StatusPending;
    public const string Converted = ProcurementRequestRow.StatusConverted;
    public const string Rejected = ProcurementRequestRow.StatusRejected;
    public const string TriggerTypes = "'SALE', 'SALE_CANCEL', 'COUNT_APPROVAL', 'OPENING', 'POLICY_CHANGE', 'VARIANT_ACTIVATION', 'RECEIPT', 'REMAINDER_CANCEL', 'DISCREPANCY_RESOLUTION', 'REPLENISHMENT_EDIT', 'PO_CLOSE', 'GOODS_RECEIPT'";

    public void Configure(EntityTypeBuilder<ProcurementRequestRow> b)
    {
        b.ToTable("ProcurementRequests", t =>
        {
            t.HasCheckConstraint("CK_ProcurementRequests_Status", $"[Status] IN ('{Pending}', '{Converted}', '{Rejected}')");
            t.HasCheckConstraint("CK_ProcurementRequests_TriggerType", $"[TriggerType] IN ({TriggerTypes})");
            t.HasCheckConstraint("CK_ProcurementRequests_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
            t.HasCheckConstraint("CK_ProcurementRequests_MinimumAtTrigger_NonNegative", "[MinimumAtTrigger] >= 0");
            t.HasCheckConstraint("CK_ProcurementRequests_TriggerReferenceId_Positive", "[TriggerReferenceId] IS NULL OR [TriggerReferenceId] >= 1");
            t.HasCheckConstraint("CK_ProcurementRequests_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
            t.HasCheckConstraint("CK_ProcurementRequests_ConvertedAt_Utc", "[ConvertedAt] IS NULL OR DATEPART(TZoffset, [ConvertedAt]) = 0");
            t.HasCheckConstraint("CK_ProcurementRequests_RejectedAt_Utc", "[RejectedAt] IS NULL OR DATEPART(TZoffset, [RejectedAt]) = 0");
            // PENDING carries no decision data; CONVERTED carries who/when of the approval; REJECTED carries who/when/why (1..500).
            t.HasCheckConstraint(
                "CK_ProcurementRequests_Status_Shape",
                $"([Status] = '{Pending}' AND [ConvertedAt] IS NULL AND [ConvertedByUserId] IS NULL AND [RejectedAt] IS NULL AND [RejectedByUserId] IS NULL AND [RejectReason] IS NULL) " +
                $"OR ([Status] = '{Converted}' AND [ConvertedAt] IS NOT NULL AND [ConvertedByUserId] IS NOT NULL AND [ConvertedAt] >= [CreatedAt] AND [SupplierId] IS NOT NULL " +
                "AND [RejectedAt] IS NULL AND [RejectedByUserId] IS NULL AND [RejectReason] IS NULL) " +
                $"OR ([Status] = '{Rejected}' AND [RejectedAt] IS NOT NULL AND [RejectedByUserId] IS NOT NULL AND [RejectedAt] >= [CreatedAt] AND [RejectReason] IS NOT NULL " +
                $"AND LEN([RejectReason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength} AND [ConvertedAt] IS NULL AND [ConvertedByUserId] IS NULL)");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("ProcurementRequestId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.VariantId).IsRequired();
        b.Property(x => x.Status).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.Quantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.SupplierId);
        b.Property(x => x.TriggerType).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.TriggerReferenceId);
        b.Property(x => x.ProjectedAtTrigger).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.MinimumAtTrigger).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.CreatedAt).IsRequired();
        b.Property(x => x.RejectReason).HasMaxLength(StockLimits.MaxCancelReasonLength); // nvarchar: free user text
        b.Property(x => x.RowVersion).IsRowVersion();

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Supplier>().WithMany().HasForeignKey(x => x.SupplierId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ConvertedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.RejectedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => x.VariantId).IsUnique().HasFilter($"[Status] = '{Pending}'").HasDatabaseName(PendingVariantIndex);
        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("IX_ProcurementRequests_Status_CreatedAt");
        b.HasIndex(x => new { x.VariantId, x.CreatedAt }).HasDatabaseName("IX_ProcurementRequests_VariantId_CreatedAt");
        b.HasIndex(x => x.SupplierId).HasFilter("[SupplierId] IS NOT NULL").HasDatabaseName("IX_ProcurementRequests_SupplierId");
        b.HasIndex(x => x.ConvertedByUserId).HasFilter("[ConvertedByUserId] IS NOT NULL").HasDatabaseName("IX_ProcurementRequests_ConvertedByUserId");
        b.HasIndex(x => x.RejectedByUserId).HasFilter("[RejectedByUserId] IS NOT NULL").HasDatabaseName("IX_ProcurementRequests_RejectedByUserId");
    }
}

/// <summary>Append-only audit of a procurement request; the trigger is created by the migration SQL (EF only records it), error 50910.</summary>
internal sealed class ProcurementEventConfiguration : IEntityTypeConfiguration<ProcurementEventRow>
{
    public const string AppendOnlyTrigger = "TR_ProcurementEvents_AppendOnly";

    public void Configure(EntityTypeBuilder<ProcurementEventRow> b)
    {
        const string max = "999999999.999";
        b.ToTable("ProcurementEvents", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_ProcurementEvents_EventType", "[EventType] IN ('CREATED', 'QUANTITY_CHANGED', 'SUPPLIER_CHANGED', 'REJECTED', 'CONVERTED_TO_PO')");
            t.HasCheckConstraint("CK_ProcurementEvents_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
            t.HasCheckConstraint(
                "CK_ProcurementEvents_Quantities_Range",
                $"([OldQuantity] IS NULL OR ([OldQuantity] > 0 AND [OldQuantity] <= {max})) AND ([NewQuantity] IS NULL OR ([NewQuantity] > 0 AND [NewQuantity] <= {max}))");
            t.HasCheckConstraint(
                "CK_ProcurementEvents_Shape",
                "([EventType] = 'CREATED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NULL) " +
                "OR ([EventType] = 'QUANTITY_CHANGED' AND [OldQuantity] IS NOT NULL AND [NewQuantity] IS NOT NULL AND [OldQuantity] <> [NewQuantity] AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NULL) " +
                "OR ([EventType] = 'SUPPLIER_CHANGED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL AND ([OldSupplierId] IS NOT NULL OR [NewSupplierId] IS NOT NULL) " +
                "AND ([OldSupplierId] IS NULL OR [NewSupplierId] IS NULL OR [OldSupplierId] <> [NewSupplierId])) " +
                "OR ([EventType] = 'REJECTED' AND [OldQuantity] IS NULL AND [NewQuantity] IS NULL AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NULL) " +
                "OR ([EventType] = 'CONVERTED_TO_PO' AND [OldQuantity] IS NULL AND [NewQuantity] IS NOT NULL AND [OldSupplierId] IS NULL AND [NewSupplierId] IS NOT NULL)"); // New = the ordered quantity and supplier
            // Reason belongs to REJECTED (1..500); PurchaseOrderId to CONVERTED_TO_PO.
            t.HasCheckConstraint(
                "CK_ProcurementEvents_Reason",
                $"([EventType] = 'REJECTED' AND [Reason] IS NOT NULL AND LEN([Reason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength}) OR ([EventType] <> 'REJECTED' AND [Reason] IS NULL)");
            t.HasCheckConstraint(
                "CK_ProcurementEvents_PurchaseOrderId",
                "([EventType] = 'CONVERTED_TO_PO' AND [PurchaseOrderId] IS NOT NULL) OR ([EventType] <> 'CONVERTED_TO_PO' AND [PurchaseOrderId] IS NULL)");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("ProcurementEventId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.Type).HasColumnName("EventType").IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.OldQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)");
        b.Property(x => x.NewQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)");
        b.Property(x => x.Reason).HasMaxLength(StockLimits.MaxCancelReasonLength);
        b.Property(x => x.OccurredAt).IsRequired();

        b.HasOne<ProcurementRequestRow>().WithMany().HasForeignKey(x => x.ProcurementRequestId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Supplier>().WithMany().HasForeignKey(x => x.OldSupplierId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Supplier>().WithMany().HasForeignKey(x => x.NewSupplierId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PurchaseOrderRow>().WithMany().HasForeignKey(x => x.PurchaseOrderId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ActorUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.ProcurementRequestId, x.Id }).HasDatabaseName("IX_ProcurementEvents_ProcurementRequestId_ProcurementEventId");
        b.HasIndex(x => x.OldSupplierId).HasFilter("[OldSupplierId] IS NOT NULL").HasDatabaseName("IX_ProcurementEvents_OldSupplierId");
        b.HasIndex(x => x.NewSupplierId).HasFilter("[NewSupplierId] IS NOT NULL").HasDatabaseName("IX_ProcurementEvents_NewSupplierId");
        b.HasIndex(x => x.PurchaseOrderId).HasFilter("[PurchaseOrderId] IS NOT NULL").HasDatabaseName("IX_ProcurementEvents_PurchaseOrderId");
        b.HasIndex(x => x.ActorUserId).HasFilter("[ActorUserId] IS NOT NULL").HasDatabaseName("IX_ProcurementEvents_ActorUserId");
    }
}

/// <summary>Purchase order header (empty until S3). Terminal states carry ClosedAt/By; CLOSED_SHORT and CANCELLED also a reason (1..500).</summary>
internal sealed class PurchaseOrderConfiguration : IEntityTypeConfiguration<PurchaseOrderRow>
{
    public void Configure(EntityTypeBuilder<PurchaseOrderRow> b)
    {
        b.ToTable("PurchaseOrders", t =>
        {
            t.HasCheckConstraint("CK_PurchaseOrders_Status", "[Status] IN ('SUBMITTED', 'PARTIALLY_RECEIVED', 'COMPLETED', 'CLOSED_SHORT', 'CANCELLED')");
            t.HasCheckConstraint("CK_PurchaseOrders_ShipmentStatus", "[ShipmentStatus] IN ('AWAITING_SHIPMENT', 'IN_TRANSIT')");
            t.HasCheckConstraint("CK_PurchaseOrders_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
            t.HasCheckConstraint("CK_PurchaseOrders_ClosedAt_Utc", "[ClosedAt] IS NULL OR DATEPART(TZoffset, [ClosedAt]) = 0");
            t.HasCheckConstraint(
                "CK_PurchaseOrders_Status_Shape",
                "([Status] IN ('SUBMITTED', 'PARTIALLY_RECEIVED') AND [ClosedAt] IS NULL AND [ClosedByUserId] IS NULL AND [CloseReason] IS NULL) " +
                "OR ([Status] = 'COMPLETED' AND [ClosedAt] IS NOT NULL AND [ClosedByUserId] IS NOT NULL AND [ClosedAt] >= [CreatedAt] AND [CloseReason] IS NULL) " +
                $"OR ([Status] IN ('CLOSED_SHORT', 'CANCELLED') AND [ClosedAt] IS NOT NULL AND [ClosedByUserId] IS NOT NULL AND [ClosedAt] >= [CreatedAt] AND [CloseReason] IS NOT NULL AND LEN([CloseReason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength})");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("PurchaseOrderId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.SupplierId).IsRequired();
        b.Property(x => x.Status).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.ShipmentStatus).IsRequired().HasMaxLength(24).IsUnicode(false).HasDefaultValue(PurchaseOrderRow.ShipmentAwaiting);
        b.Property(x => x.ExpectedDeliveryDate).HasColumnType("date");
        b.Property(x => x.CreatedAt).IsRequired();
        b.Property(x => x.CreatedByUserId).IsRequired();
        b.Property(x => x.CloseReason).HasMaxLength(StockLimits.MaxCancelReasonLength);
        b.Property(x => x.RowVersion).IsRowVersion();

        b.HasOne<Supplier>().WithMany().HasForeignKey(x => x.SupplierId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ClosedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("IX_PurchaseOrders_Status_CreatedAt");
        b.HasIndex(x => new { x.SupplierId, x.CreatedAt }).HasDatabaseName("IX_PurchaseOrders_SupplierId_CreatedAt");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("IX_PurchaseOrders_CreatedByUserId");
        b.HasIndex(x => x.ClosedByUserId).HasFilter("[ClosedByUserId] IS NOT NULL").HasDatabaseName("IX_PurchaseOrders_ClosedByUserId");
    }
}

/// <summary>
/// PO line (empty until S3). Incoming of a variant = sum(Ordered - Received - Closed) (<see cref="ProcurementSql.IncomingByVariant"/>); the CHECK keeps
/// 0 &lt;= Received + Closed &lt;= Ordered. A request converts at most once (unique ProcurementRequestId); a variant appears once per order.
/// </summary>
internal sealed class PurchaseOrderLineConfiguration : IEntityTypeConfiguration<PurchaseOrderLineRow>
{
    public const string RequestIndex = "UX_PurchaseOrderLines_ProcurementRequestId";
    public const string OrderVariantIndex = "UX_PurchaseOrderLines_PurchaseOrderId_VariantId";
    public const string IncomingIndex = "IX_PurchaseOrderLines_VariantId_Incoming";

    public void Configure(EntityTypeBuilder<PurchaseOrderLineRow> b)
    {
        const string max = "999999999.999";
        b.ToTable("PurchaseOrderLines", t =>
        {
            t.HasCheckConstraint("CK_PurchaseOrderLines_Ordered_Range", $"[OrderedQuantity] > 0 AND [OrderedQuantity] <= {max}");
            t.HasCheckConstraint("CK_PurchaseOrderLines_Received_Closed_Range", "[ReceivedQuantity] >= 0 AND [ClosedQuantity] >= 0 AND [ReceivedQuantity] + [ClosedQuantity] <= [OrderedQuantity]");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("PurchaseOrderLineId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.OrderedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.ReceivedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.ClosedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();

        b.HasOne<PurchaseOrderRow>().WithMany().HasForeignKey(x => x.PurchaseOrderId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ProcurementRequestRow>().WithMany().HasForeignKey(x => x.ProcurementRequestId).IsRequired().OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => x.ProcurementRequestId).IsUnique().HasDatabaseName(RequestIndex);
        b.HasIndex(x => new { x.PurchaseOrderId, x.VariantId }).IsUnique().HasDatabaseName(OrderVariantIndex);
        // The Incoming sum reads this index only.
        b.HasIndex(x => x.VariantId).IncludeProperties(x => new { x.OrderedQuantity, x.ReceivedQuantity, x.ClosedQuantity }).HasDatabaseName(IncomingIndex);
    }
}

/// <summary>Goods receipt header (empty until S4). Append-only: trigger error 50912, grants SELECT + INSERT.</summary>
internal sealed class GoodsReceiptConfiguration : IEntityTypeConfiguration<GoodsReceiptRow>
{
    public const string AppendOnlyTrigger = "TR_GoodsReceipts_AppendOnly";

    public void Configure(EntityTypeBuilder<GoodsReceiptRow> b)
    {
        b.ToTable("GoodsReceipts", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_GoodsReceipts_ReceivedAt_Utc", "DATEPART(TZoffset, [ReceivedAt]) = 0");
            t.HasCheckConstraint("CK_GoodsReceipts_Note_Length", $"[Note] IS NULL OR LEN([Note]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength}");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("GoodsReceiptId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.ReceivedAt).IsRequired();
        b.Property(x => x.ReceivedByUserId).IsRequired();
        b.Property(x => x.Note).HasMaxLength(StockLimits.MaxCancelReasonLength);

        b.HasOne<PurchaseOrderRow>().WithMany().HasForeignKey(x => x.PurchaseOrderId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ReceivedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.PurchaseOrderId, x.Id }).HasDatabaseName("IX_GoodsReceipts_PurchaseOrderId_GoodsReceiptId");
        b.HasIndex(x => x.ReceivedByUserId).HasDatabaseName("IX_GoodsReceipts_ReceivedByUserId");
    }
}

/// <summary>
/// Goods receipt line (empty until S4), append-only (trigger error 50913). Accepted + Rejected &gt; 0; a rejected quantity needs a reason; the PURCHASE_RECEIPT movement
/// of an accepted quantity is unique per line (<c>UX_StockMovements_PurchaseReceipt_Line</c>, created by the migration SQL).
/// </summary>
internal sealed class GoodsReceiptLineConfiguration : IEntityTypeConfiguration<GoodsReceiptLineRow>
{
    public const string AppendOnlyTrigger = "TR_GoodsReceiptLines_AppendOnly";

    public void Configure(EntityTypeBuilder<GoodsReceiptLineRow> b)
    {
        const string max = "999999999.999";
        b.ToTable("GoodsReceiptLines", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint(
                "CK_GoodsReceiptLines_Quantities",
                $"[AcceptedQuantity] >= 0 AND [RejectedQuantity] >= 0 AND [AcceptedQuantity] <= {max} AND [RejectedQuantity] <= {max} AND [AcceptedQuantity] + [RejectedQuantity] > 0");
            t.HasCheckConstraint(
                "CK_GoodsReceiptLines_RejectReason",
                $"([RejectedQuantity] = 0 AND [RejectReason] IS NULL) OR ([RejectedQuantity] > 0 AND [RejectReason] IS NOT NULL AND LEN([RejectReason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength})");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("GoodsReceiptLineId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.AcceptedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.RejectedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.RejectReason).HasMaxLength(StockLimits.MaxCancelReasonLength);

        b.HasOne<GoodsReceiptRow>().WithMany().HasForeignKey(x => x.GoodsReceiptId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PurchaseOrderLineRow>().WithMany().HasForeignKey(x => x.PurchaseOrderLineId).IsRequired().OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.GoodsReceiptId, x.PurchaseOrderLineId }).IsUnique().HasDatabaseName("UX_GoodsReceiptLines_GoodsReceiptId_PurchaseOrderLineId");
        b.HasIndex(x => x.PurchaseOrderLineId).IncludeProperties(x => x.AcceptedQuantity).HasDatabaseName("IX_GoodsReceiptLines_PurchaseOrderLineId");
    }
}
