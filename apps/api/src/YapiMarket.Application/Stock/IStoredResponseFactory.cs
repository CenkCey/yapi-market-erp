namespace YapiMarket.Application.Stock;

/// <summary>
/// Builds the exact HTTP response that <see cref="IIdempotencyStore.CompleteAsync"/> stores for a successful post (ADR-040 D6, plan section 5):
/// the final API JSON body (with actor display names) and the ETag, produced INSIDE the command transaction so a replay returns the
/// same bytes. Implemented in the Api project (it owns the JSON serialisation); the stored body is never logged.
/// </summary>
public interface IStoredResponseFactory
{
    /// <summary>Status 200, <c>application/json</c>, the serialised document and <see cref="OpeningBalanceDetail.ETag"/> as header value.</summary>
    StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document);

    /// <summary>The sale document with the given status (201 for <c>createSale</c>, 200 for <c>cancelSale</c>) and its <see cref="SaleDetail.ETag"/> (ADR-048 D5).</summary>
    StoredResponse ForSale(SaleDetail sale, int statusCode);

    /// <summary>The stock count with the given status (201 for <c>createStockCount</c>, 200 for approve, reject and cancel) and its <see cref="StockCountDetail.ETag"/> (ADR-048 D5).</summary>
    StoredResponse ForStockCount(StockCountDetail count, int statusCode);

    /// <summary>The replenishment request with the given status (200 for prepare and hold, 201 for ship, ADR-049 amendment 2) and its <see cref="ReplenishmentRequestDetail.ETag"/>.</summary>
    StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode);

    /// <summary>The replenishment shipment (200 for receive and resolve, ADR-049 amendment 3) and its <see cref="ReplenishmentShipmentDetail.ETag"/>.</summary>
    StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode);

    /// <summary>The purchase order (201 for <c>createPurchaseOrder</c>, 200 for <c>closePurchaseOrder</c>, ADR-050 S3) and its <see cref="PurchaseOrderDetail.ETag"/>.</summary>
    StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode);
}
