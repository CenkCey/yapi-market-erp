using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>One variant x location whose OnHand differs from the net of its movements (invariant I5).</summary>
public sealed record StockReconciliationMismatch(int VariantId, byte LocationId, decimal OnHand, decimal MovementNet);

/// <summary>One variant whose open replenishment reservations differ from WAREHOUSE.Reserved (ADR-049 D5).</summary>
public sealed record ReservationMismatch(int VariantId, decimal RequestReserved, decimal WarehouseReserved);

/// <summary>One variant whose TRANSIT.OnHand differs from in-transit plus open-discrepancy shipment quantities (ADR-049 amendment 3).</summary>
public sealed record TransitMismatch(int VariantId, decimal ExpectedInTransit, decimal TransitOnHand);

/// <summary>One request whose ShippedQuantity differs from the sum of its shipments (ADR-049 amendment 3).</summary>
public sealed record ShippedMismatch(long RequestId, decimal RequestShipped, decimal ShipmentTotal);

/// <summary>One purchase-order line whose ReceivedQuantity differs from the sum of its receipt-line accepted quantities or of its PURCHASE_RECEIPT movements (ADR-050).</summary>
public sealed record PurchaseReceivedMismatch(long LineId, decimal LineReceived, decimal AcceptedTotal, decimal MovementTotal);

/// <summary>One PURCHASE_RECEIPT movement without a goods receipt line (ADR-050).</summary>
public sealed record OrphanPurchaseReceipt(long MovementId, long? ReferenceLineId);

/// <summary>One finished (COMPLETED, CLOSED_SHORT or CANCELLED) purchase order that still has open quantity: it would inflate Incoming forever (ADR-050).</summary>
public sealed record ClosedOrderOpenMismatch(long OrderId, string Status, decimal OpenQuantity);

/// <summary>
/// Read-only stock integrity queries for startup and health checks (ADR-042 D-3: the balance-row check replaces the deferred trigger).
/// They change nothing and run on the caller's context.
/// </summary>
public static class StockIntegrityChecks
{
    /// <summary>Variants that lack at least one of the three balance rows (SHELF_AREA, WAREHOUSE, TRANSIT). Must be 0 (ADR-039 D4).</summary>
    public static async Task<int> CountVariantsMissingBalanceRowsAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<int>(MissingRowsSql).SingleAsync(ct);
    }

    // The three balance-holding locations are fixed by the Domain rule table; StockSchema tests pin the ids.
    private const string MissingRowsSql =
        "SELECT COUNT(*) AS [Value] FROM [dbo].[ProductVariants] AS v WHERE " +
        "(SELECT COUNT(DISTINCT b.[LocationId]) FROM [dbo].[StockBalances] AS b WHERE b.[VariantId] = v.[VariantId] AND b.[LocationId] IN (1, 2, 3)) <> 3"; // SHELF_AREA, WAREHOUSE, TRANSIT

    /// <summary>
    /// ADR-049 amendment 2 (D5): sum of open request Reserved = WAREHOUSE.Reserved for every variant. Returns the variants where it differs
    /// (empty = consistent). Only replenishment reserves warehouse stock today; a future second reserver must extend this query.
    /// </summary>
    public static async Task<IReadOnlyList<ReservationMismatch>> FindReservationMismatchesAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<ReservationMismatch>(ReservationMismatchSql).ToListAsync(ct);
    }

    // LocationId 2 = WAREHOUSE (pinned by the StockSchema tests). A variant with no open request and no reservation never appears (both sides 0).
    private const string ReservationMismatchSql = """
        SELECT COALESCE(r.[VariantId], b.[VariantId]) AS [VariantId],
               CAST(COALESCE(r.[RequestReserved], 0) AS decimal(18, 3)) AS [RequestReserved],
               CAST(COALESCE(b.[Reserved], 0) AS decimal(18, 3)) AS [WarehouseReserved]
        FROM (SELECT [VariantId], SUM([ReservedQuantity]) AS [RequestReserved] FROM [dbo].[ReplenishmentRequests] WHERE [IsOpen] = 1 GROUP BY [VariantId]) AS r
        FULL OUTER JOIN (SELECT [VariantId], [Reserved] FROM [dbo].[StockBalances] WHERE [LocationId] = 2) AS b ON b.[VariantId] = r.[VariantId]
        WHERE COALESCE(r.[RequestReserved], 0) <> COALESCE(b.[Reserved], 0)
        ORDER BY [VariantId]
        """;

    /// <summary>
    /// ADR-049 amendment 3: TRANSIT.OnHand = sum of IN_TRANSIT shipment quantities + sum of open DISCREPANCY quantities, per variant. Returns the variants where it differs
    /// (empty = consistent). Only replenishment shipments feed TRANSIT today; a future second feeder must extend this query.
    /// </summary>
    public static async Task<IReadOnlyList<TransitMismatch>> FindTransitMismatchesAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<TransitMismatch>(TransitMismatchSql).ToListAsync(ct);
    }

    // LocationId 3 = TRANSIT (pinned by the StockSchema tests). RECEIVED and RESOLVED shipments hold nothing in transit any more.
    private const string TransitMismatchSql = """
        SELECT COALESCE(s.[VariantId], b.[VariantId]) AS [VariantId],
               CAST(COALESCE(s.[Expected], 0) AS decimal(18, 3)) AS [ExpectedInTransit],
               CAST(COALESCE(b.[OnHand], 0) AS decimal(18, 3)) AS [TransitOnHand]
        FROM (SELECT [VariantId], SUM(CASE [Status] WHEN 'IN_TRANSIT' THEN [Quantity] WHEN 'DISCREPANCY' THEN [DiscrepancyQuantity] ELSE 0 END) AS [Expected]
              FROM [dbo].[ReplenishmentShipments] GROUP BY [VariantId]) AS s
        FULL OUTER JOIN (SELECT [VariantId], [OnHand] FROM [dbo].[StockBalances] WHERE [LocationId] = 3) AS b ON b.[VariantId] = s.[VariantId]
        WHERE COALESCE(s.[Expected], 0) <> COALESCE(b.[OnHand], 0)
        ORDER BY [VariantId]
        """;

    /// <summary>ADR-049 amendment 3: request ShippedQuantity = sum of its shipments' quantities (every request, open or closed). Returns the requests where it differs.</summary>
    public static async Task<IReadOnlyList<ShippedMismatch>> FindShippedMismatchesAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<ShippedMismatch>(ShippedMismatchSql).ToListAsync(ct);
    }

    private const string ShippedMismatchSql = """
        SELECT r.[ReplenishmentRequestId] AS [RequestId],
               CAST(r.[ShippedQuantity] AS decimal(18, 3)) AS [RequestShipped],
               CAST(COALESCE(s.[Total], 0) AS decimal(18, 3)) AS [ShipmentTotal]
        FROM [dbo].[ReplenishmentRequests] AS r
        LEFT JOIN (SELECT [ReplenishmentRequestId], SUM([Quantity]) AS [Total] FROM [dbo].[ReplenishmentShipments] GROUP BY [ReplenishmentRequestId]) AS s
            ON s.[ReplenishmentRequestId] = r.[ReplenishmentRequestId]
        WHERE r.[ShippedQuantity] <> COALESCE(s.[Total], 0)
        ORDER BY r.[ReplenishmentRequestId]
        """;

    /// <summary>ADR-050: Line.Received = sum(receipt-line Accepted) = sum(PURCHASE_RECEIPT movements of those lines), for every PO line. Returns the lines where they differ.</summary>
    public static async Task<IReadOnlyList<PurchaseReceivedMismatch>> FindPurchaseReceivedMismatchesAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<PurchaseReceivedMismatch>(PurchaseReceivedMismatchSql).ToListAsync(ct);
    }

    private const string PurchaseReceivedMismatchSql = """
        SELECT l.[PurchaseOrderLineId] AS [LineId],
               CAST(l.[ReceivedQuantity] AS decimal(18, 3)) AS [LineReceived],
               CAST(COALESCE(a.[Accepted], 0) AS decimal(18, 3)) AS [AcceptedTotal],
               CAST(COALESCE(m.[Moved], 0) AS decimal(18, 3)) AS [MovementTotal]
        FROM [dbo].[PurchaseOrderLines] AS l
        LEFT JOIN (SELECT [PurchaseOrderLineId], SUM([AcceptedQuantity]) AS [Accepted] FROM [dbo].[GoodsReceiptLines] GROUP BY [PurchaseOrderLineId]) AS a
            ON a.[PurchaseOrderLineId] = l.[PurchaseOrderLineId]
        LEFT JOIN (SELECT rl.[PurchaseOrderLineId], SUM(mv.[Quantity]) AS [Moved]
                   FROM [dbo].[GoodsReceiptLines] AS rl
                   JOIN [dbo].[StockMovements] AS mv ON mv.[MovementType] = 'PURCHASE_RECEIPT' AND mv.[ReferenceLineId] = rl.[GoodsReceiptLineId]
                   GROUP BY rl.[PurchaseOrderLineId]) AS m ON m.[PurchaseOrderLineId] = l.[PurchaseOrderLineId]
        WHERE l.[ReceivedQuantity] <> COALESCE(a.[Accepted], 0) OR l.[ReceivedQuantity] <> COALESCE(m.[Moved], 0)
        ORDER BY l.[PurchaseOrderLineId]
        """;

    /// <summary>ADR-050 (S2 review carry-over): every PURCHASE_RECEIPT movement belongs to a goods receipt line. The check above starts at the lines and cannot see a movement without one.</summary>
    public static async Task<IReadOnlyList<OrphanPurchaseReceipt>> FindOrphanPurchaseReceiptsAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<OrphanPurchaseReceipt>(OrphanPurchaseReceiptSql).ToListAsync(ct);
    }

    private const string OrphanPurchaseReceiptSql = """
        SELECT mv.[MovementId] AS [MovementId], mv.[ReferenceLineId] AS [ReferenceLineId]
        FROM [dbo].[StockMovements] AS mv
        WHERE mv.[MovementType] = 'PURCHASE_RECEIPT'
          AND NOT EXISTS (SELECT 1 FROM [dbo].[GoodsReceiptLines] AS rl WHERE rl.[GoodsReceiptLineId] = mv.[ReferenceLineId])
        ORDER BY mv.[MovementId]
        """;

    /// <summary>ADR-050: a COMPLETED, CLOSED_SHORT or CANCELLED order has no open quantity (Ordered - Received - Closed = 0 on every line). Returns the orders that still do.</summary>
    public static async Task<IReadOnlyList<ClosedOrderOpenMismatch>> FindClosedOrdersWithOpenQuantityAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQueryRaw<ClosedOrderOpenMismatch>(ClosedOrderOpenSql).ToListAsync(ct);
    }

    private const string ClosedOrderOpenSql = """
        SELECT o.[PurchaseOrderId] AS [OrderId], o.[Status] AS [Status],
               CAST(SUM(l.[OrderedQuantity] - l.[ReceivedQuantity] - l.[ClosedQuantity]) AS decimal(18, 3)) AS [OpenQuantity]
        FROM [dbo].[PurchaseOrders] AS o
        JOIN [dbo].[PurchaseOrderLines] AS l ON l.[PurchaseOrderId] = o.[PurchaseOrderId]
        WHERE o.[Status] IN ('COMPLETED', 'CLOSED_SHORT', 'CANCELLED')
        GROUP BY o.[PurchaseOrderId], o.[Status]
        HAVING SUM(l.[OrderedQuantity] - l.[ReceivedQuantity] - l.[ClosedQuantity]) <> 0
        ORDER BY o.[PurchaseOrderId]
        """;

    /// <summary>
    /// Invariant I5 for every variant x balance-holding location: sum(movements in) - sum(movements out) = OnHand. Empty list = reconciled.
    /// Scans all movements: run it from an ops/health endpoint or a scheduled check, not on every request.
    /// </summary>
    public static async Task<IReadOnlyList<StockReconciliationMismatch>> ReconcileAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        const string sql = """
            WITH Flow AS (
                SELECT [VariantId], [ToLocationId] AS [LocationId], SUM([Quantity]) AS [Net] FROM [dbo].[StockMovements] GROUP BY [VariantId], [ToLocationId]
                UNION ALL
                SELECT [VariantId], [FromLocationId], -SUM([Quantity]) FROM [dbo].[StockMovements] GROUP BY [VariantId], [FromLocationId]
            ), Net AS (
                SELECT [VariantId], [LocationId], SUM([Net]) AS [Net] FROM Flow GROUP BY [VariantId], [LocationId]
            )
            SELECT COALESCE(b.[VariantId], n.[VariantId]) AS [VariantId], CAST(COALESCE(b.[LocationId], n.[LocationId]) AS tinyint) AS [LocationId],
                   CAST(COALESCE(b.[OnHand], 0) AS decimal(18, 3)) AS [OnHand], CAST(COALESCE(n.[Net], 0) AS decimal(18, 3)) AS [MovementNet]
            FROM [dbo].[StockBalances] AS b
            FULL OUTER JOIN Net AS n ON n.[VariantId] = b.[VariantId] AND n.[LocationId] = b.[LocationId]
            JOIN [dbo].[StockLocations] AS l ON l.[LocationId] = COALESCE(b.[LocationId], n.[LocationId])
            WHERE l.[HasBalance] = 1 AND COALESCE(b.[OnHand], 0) <> COALESCE(n.[Net], 0)
            ORDER BY [VariantId], [LocationId];
            """;
        return await db.Database.SqlQueryRaw<StockReconciliationMismatch>(sql).ToListAsync(ct);
    }
}
