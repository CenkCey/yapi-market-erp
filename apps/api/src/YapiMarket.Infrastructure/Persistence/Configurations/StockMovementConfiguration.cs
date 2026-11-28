using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Append-only ledger (ADR-010, ADR-039 D3/D5). Rows are inserted by <c>StockLedger</c> with raw SQL (so the identity order follows the
/// input order); this mapping is for reads and tests. The trigger <see cref="AppendOnlyTrigger"/> is created by the migration SQL
/// (EF only records its existence) and rejects every UPDATE and DELETE.
/// </summary>
internal sealed class StockMovementConfiguration : IEntityTypeConfiguration<StockMovement>
{
    public const string AppendOnlyTrigger = "TR_StockMovements_AppendOnly";
    public const string OpeningIndex = "UX_StockMovements_Opening";
    public const string ReplenishmentShipmentIndex = "UX_StockMovements_ReplenishmentShipment"; // (ReferenceId, MovementType) WHERE ReferenceType = REPLENISHMENT_SHIPMENT (amendment 3; replaces UX_StockMovements_TransferDispatch)

    // ADR-049 amendments 2 and 3. Wire strings only: the Domain enums gain the values with the API layer's slice.
    public const string TransferDispatchWire = "TRANSFER_DISPATCH";
    public const string TransferReceiptWire = "TRANSFER_RECEIPT";
    public const string TransferReturnWire = "TRANSFER_RETURN";
    public const string TransferLossWire = "TRANSFER_LOSS";
    public const string ReplenishmentShipmentReferenceWire = "REPLENISHMENT_SHIPMENT";
    public const string PurchaseReceiptWire = "PURCHASE_RECEIPT"; // ADR-050: SUPPLIER to WAREHOUSE, reference GOODS_RECEIPT (ReferenceId = receipt, ReferenceLineId = receipt line)
    public const string GoodsReceiptReferenceWire = "GOODS_RECEIPT";
    public const string PurchaseReceiptLineIndex = "UX_StockMovements_PurchaseReceipt_Line"; // unique (ReferenceLineId) WHERE MovementType = PURCHASE_RECEIPT; created by the migration SQL

    public void Configure(EntityTypeBuilder<StockMovement> b)
    {
        var openingTargets = StockLocationIds.IdList(l => StockLocations.IsOpeningTarget(l.Code));
        var openingWire = MovementTypes.ToWire(MovementType.Opening);
        var openingReference = MovementReferenceTypes.ToWire(MovementReferenceType.OpeningBalance);
        var saleWire = MovementTypes.ToWire(MovementType.Sale);
        var reversalWire = MovementTypes.ToWire(MovementType.SaleReversal);
        var saleReference = MovementReferenceTypes.ToWire(MovementReferenceType.Sale);
        var adjustmentWire = MovementTypes.ToWire(MovementType.Adjustment);
        var countReference = MovementReferenceTypes.ToWire(MovementReferenceType.StockCount);
        var adjustment = StockLocationIds.Adjustment;
        var shelf = StockLocationIds.ShelfArea;
        var customer = StockLocationIds.Customer;

        b.ToTable("StockMovements", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_StockMovements_Quantity_Positive", "[Quantity] > 0");
            t.HasCheckConstraint("CK_StockMovements_From_To_Differ", "[FromLocationId] <> [ToLocationId]");
            t.HasCheckConstraint("CK_StockMovements_MovementType", $"[MovementType] IN ('{openingWire}', '{saleWire}', '{reversalWire}', '{adjustmentWire}', '{TransferDispatchWire}', '{TransferReceiptWire}', '{TransferReturnWire}', '{TransferLossWire}', '{PurchaseReceiptWire}')");
            t.HasCheckConstraint("CK_StockMovements_ReferenceType", $"[ReferenceType] IN ('{openingReference}', '{saleReference}', '{countReference}', '{ReplenishmentShipmentReferenceWire}', '{GoodsReceiptReferenceWire}')");
            t.HasCheckConstraint("CK_StockMovements_ReferenceId_Positive", "[ReferenceId] >= 1");
            t.HasCheckConstraint("CK_StockMovements_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
            t.HasCheckConstraint(
                "CK_StockMovements_Opening_Shape",
                $"[MovementType] <> '{openingWire}' OR ([FromLocationId] = {StockLocationIds.ExternalOpening} AND [ToLocationId] IN ({openingTargets}) AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)");
            // ADR-048 D1: SALE = shelf to customer; SALE_REVERSAL = customer to shelf and must point at the movement it undoes.
            t.HasCheckConstraint(
                "CK_StockMovements_Sale_Shape",
                $"[MovementType] <> '{saleWire}' OR ([FromLocationId] = {shelf} AND [ToLocationId] = {customer} AND [ReferenceType] = '{saleReference}' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)");
            t.HasCheckConstraint(
                "CK_StockMovements_SaleReversal_Shape",
                $"[MovementType] <> '{reversalWire}' OR ([FromLocationId] = {customer} AND [ToLocationId] = {shelf} AND [ReferenceType] = '{saleReference}' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NOT NULL)");
            // ADR-048 D1: ADJUSTMENT = ADJUSTMENT to a countable location (surplus) or a countable location to ADJUSTMENT (shortage), of a STOCK_COUNT line.
            t.HasCheckConstraint(
                "CK_StockMovements_Adjustment_Shape",
                $"[MovementType] <> '{adjustmentWire}' OR ((([FromLocationId] = {adjustment} AND [ToLocationId] IN ({openingTargets})) OR ([ToLocationId] = {adjustment} AND [FromLocationId] IN ({openingTargets}))) " +
                $"AND [ReferenceType] = '{countReference}' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)");
            // ADR-049 amendments 2 and 3: TRANSFER_DISPATCH = WAREHOUSE to TRANSIT of a REPLENISHMENT_SHIPMENT (ReferenceId = ShipmentId); only the four transfer types use that reference.
            t.HasCheckConstraint(
                "CK_StockMovements_TransferDispatch_Shape",
                $"([MovementType] <> '{TransferDispatchWire}' OR ([FromLocationId] = {StockLocationIds.Warehouse} AND [ToLocationId] = {StockLocationIds.Transit} " +
                $"AND [ReferenceType] = '{ReplenishmentShipmentReferenceWire}' AND [ReversalOfMovementId] IS NULL)) " +
                $"AND ([ReferenceType] <> '{ReplenishmentShipmentReferenceWire}' OR [MovementType] IN ('{TransferDispatchWire}', '{TransferReceiptWire}', '{TransferReturnWire}', '{TransferLossWire}'))");
            // Receipt = TRANSIT to SHELF_AREA, return = TRANSIT to WAREHOUSE, loss = TRANSIT to LOSS; all three belong to a shipment and are never reversals.
            t.HasCheckConstraint(
                "CK_StockMovements_TransferLeg_Shape",
                $"([MovementType] <> '{TransferReceiptWire}' OR ([FromLocationId] = {StockLocationIds.Transit} AND [ToLocationId] = {shelf})) " +
                $"AND ([MovementType] <> '{TransferReturnWire}' OR ([FromLocationId] = {StockLocationIds.Transit} AND [ToLocationId] = {StockLocationIds.Warehouse})) " +
                $"AND ([MovementType] <> '{TransferLossWire}' OR ([FromLocationId] = {StockLocationIds.Transit} AND [ToLocationId] = {StockLocationIds.Loss})) " +
                $"AND ([MovementType] NOT IN ('{TransferReceiptWire}', '{TransferReturnWire}', '{TransferLossWire}') OR ([ReferenceType] = '{ReplenishmentShipmentReferenceWire}' AND [ReversalOfMovementId] IS NULL))");
            // ADR-050: PURCHASE_RECEIPT = SUPPLIER to WAREHOUSE of a goods receipt line, never a reversal; only that type uses the GOODS_RECEIPT reference.
            t.HasCheckConstraint(
                "CK_StockMovements_PurchaseReceipt_Shape",
                $"([MovementType] <> '{PurchaseReceiptWire}' OR ([FromLocationId] = {StockLocationIds.Supplier} AND [ToLocationId] = {StockLocationIds.Warehouse} " +
                $"AND [ReferenceType] = '{GoodsReceiptReferenceWire}' AND [ReferenceLineId] IS NOT NULL AND [ReversalOfMovementId] IS NULL)) " +
                $"AND ([ReferenceType] <> '{GoodsReceiptReferenceWire}' OR [MovementType] = '{PurchaseReceiptWire}')");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("MovementId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.Type).HasColumnName("MovementType").HasConversion(StockConversions.MovementTypeConverter)
            .IsRequired().HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.From).HasColumnName("FromLocationId").HasConversion(StockConversions.LocationConverter).IsRequired();
        b.Property(x => x.To).HasColumnName("ToLocationId").HasConversion(StockConversions.LocationConverter).IsRequired();
        b.Property(x => x.Quantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.OccurredAt).IsRequired();

        b.ComplexProperty(x => x.Reference, c =>
        {
            c.Property(r => r.Type).HasColumnName("ReferenceType").HasConversion(StockConversions.ReferenceTypeConverter)
                .IsRequired().HasMaxLength(32).IsUnicode(false);
            c.Property(r => r.Id).HasColumnName("ReferenceId").IsRequired();
            c.Property(r => r.LineId).HasColumnName("ReferenceLineId");
        });

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockLocation>().WithMany().HasForeignKey(x => x.From).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockLocation>().WithMany().HasForeignKey(x => x.To).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockMovement>().WithMany().HasForeignKey(x => x.ReversalOfMovementId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);

        // I6 (ADR-039): a variant x location is opened once. The filtered unique index is the last line of defence behind the ledger's lock protocol.
        b.HasIndex(x => new { x.VariantId, x.To }).IsUnique().HasFilter($"[MovementType] = '{openingWire}'").HasDatabaseName(OpeningIndex);
        b.HasIndex(x => new { x.VariantId, x.Id }).HasDatabaseName("IX_StockMovements_VariantId_MovementId");
        b.HasIndex(x => new { x.From, x.Id }).HasDatabaseName("IX_StockMovements_FromLocationId_MovementId");
        b.HasIndex(x => new { x.To, x.Id }).HasDatabaseName("IX_StockMovements_ToLocationId_MovementId");
        // ADR-048 D1: a movement is reversed at most once; the unique index backs the double-cancel race.
        b.HasIndex(x => x.ReversalOfMovementId).IsUnique().HasFilter("[ReversalOfMovementId] IS NOT NULL").HasDatabaseName("UX_StockMovements_ReversalOf");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("IX_StockMovements_CreatedByUserId");
        // ADR-049 amendment 3: UX_StockMovements_ReplenishmentShipment (unique (ReferenceId, MovementType) WHERE ReferenceType = REPLENISHMENT_SHIPMENT) is created by the migration SQL:
        // EF 10 cannot index a complex-property member. Pinned by tests; one movement per shipment and type is the idempotency backstop (the shipment row is inserted before the movement).
    }
}
