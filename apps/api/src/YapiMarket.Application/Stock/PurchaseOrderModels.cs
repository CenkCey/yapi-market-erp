using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Purchase order read models and ports (ADR-050 slice S3, contract 0.5.14). Incoming of a variant is the SQL definition in ProcurementSql, never derived here.

/// <summary>One order line: <c>Open = Ordered - Received - Closed</c> (the quantity still expected from the supplier, derived on read).</summary>
public sealed record PurchaseOrderLineView(
    long LineId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, long ProcurementRequestId,
    Quantity Ordered, Quantity Received, Quantity Closed)
{
    public Quantity Open => Ordered - Received - Closed;
}

/// <summary>The order with its lines (by line id). <see cref="ETag"/> goes to the response header and is also a body member (ADR-040).</summary>
public sealed record PurchaseOrderDetail(
    long PurchaseOrderId, SupplierSummary Supplier, PurchaseOrderStatus Status, IReadOnlyList<PurchaseOrderLineView> Lines,
    DateTimeOffset CreatedAt, UserSummary CreatedBy, DateTimeOffset? ClosedAt, UserSummary? ClosedBy, string? CloseReason, EntityTag ETag,
    string ShipmentStatus = PurchaseOrderShipmentStatuses.AwaitingShipment, DateOnly? ExpectedDeliveryDate = null);

public sealed record PurchaseOrderListItem(
    long PurchaseOrderId, SupplierSummary Supplier, PurchaseOrderStatus Status, int LineCount, DateTimeOffset CreatedAt, UserSummary CreatedBy,
    DateTimeOffset? ClosedAt, EntityTag ETag,
    string ShipmentStatus = PurchaseOrderShipmentStatuses.AwaitingShipment, DateOnly? ExpectedDeliveryDate = null);

public enum PurchaseOrderSortField
{
    CreatedAt = 0,
    PurchaseOrderId = 1,
    Status = 2,
}

/// <summary>Default: createdAt descending (newest first). Tiebreaker: order id ascending.</summary>
public readonly record struct PurchaseOrderSort(PurchaseOrderSortField Field, SortDirection Direction)
{
    public static PurchaseOrderSort Default => new(PurchaseOrderSortField.CreatedAt, SortDirection.Descending);
}

/// <summary>Statuses empty = all states; several = any of them. SupplierId null = all suppliers.</summary>
public sealed record PurchaseOrderListQuery
{
    public PurchaseOrderListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        PurchaseOrderSort? sort = null,
        IReadOnlyCollection<PurchaseOrderStatus>? statuses = null,
        int? supplierId = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? PurchaseOrderSort.Default;
        Statuses = statuses ?? [];
        SupplierId = supplierId;
    }

    public int Page { get; }
    public int PageSize { get; }
    public PurchaseOrderSort Sort { get; }
    public IReadOnlyCollection<PurchaseOrderStatus> Statuses { get; }
    public int? SupplierId { get; }
}

/// <summary>Read port (permission <c>Stock.Read</c>), same snapshot semantics as <see cref="IStockReadQueries"/>: one statement per call, no locks (RCSI).</summary>
public interface IPurchaseOrderReadQueries
{
    /// <summary>The order with its lines and current ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<PurchaseOrderDetail?> GetAsync(long purchaseOrderId, CancellationToken cancellationToken = default);

    Task<PagedResult<PurchaseOrderListItem>> ListAsync(PurchaseOrderListQuery query, CancellationToken cancellationToken = default);
}

/// <summary>The order header as the write flow reads it under its row lock.</summary>
public sealed record PurchaseOrderRecord(long PurchaseOrderId, int SupplierId, PurchaseOrderStatus Status, EntityTag ETag);

/// <summary>An order line as the write flow reads it under its row lock.</summary>
public sealed record PurchaseOrderLineRecord(long LineId, int VariantId, Quantity Ordered, Quantity Received, Quantity Closed)
{
    public Quantity Open => Ordered - Received - Closed;
}

public sealed record NewPurchaseOrderLine(int VariantId, long ProcurementRequestId, Quantity Ordered);

/// <summary>Write-side store of purchase orders (approve = create, close). All methods run inside the caller's transaction. Implemented in Infrastructure.</summary>
public interface IPurchaseOrderRepository
{
    /// <summary>Lock-free existence check (ADR-045 M1): 404 or 428 without queueing behind a writer.</summary>
    Task<bool> ExistsAsync(long purchaseOrderId, CancellationToken cancellationToken = default);

    /// <summary>Lock-free read of the immutable VariantId of every given request that exists; unknown ids are absent.</summary>
    Task<IReadOnlyDictionary<long, int>> GetRequestVariantIdsAsync(IReadOnlyCollection<long> requestIds, CancellationToken cancellationToken = default);

    /// <summary>Lock-free read of the distinct variant ids of the lines (immutable), ascending.</summary>
    Task<IReadOnlyList<int>> GetLineVariantIdsAsync(long purchaseOrderId, CancellationToken cancellationToken = default);

    /// <summary>Locks the WAREHOUSE balance row W(v) (<c>UPDLOCK, ROWLOCK</c>), the per-variant gate (rule G).</summary>
    Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>The CURRENT active flag of the variant (read under W(v) and V(v)).</summary>
    Task<bool> IsVariantActiveAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Locks the variant row V(v) (<c>UPDLOCK, ROWLOCK</c>), after W(v).</summary>
    Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Loads the order header under <c>UPDLOCK, ROWLOCK</c> (the document row: first lock of a close), never from a snapshot. Null when unknown.</summary>
    Task<PurchaseOrderRecord?> GetForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default);

    /// <summary>Loads the lines under <c>UPDLOCK, ROWLOCK</c> (after V(v)), tracked, by line id.</summary>
    Task<IReadOnlyList<PurchaseOrderLineRecord>> GetLinesForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default);

    /// <summary>Inserts a SUBMITTED order header (flushes) and returns its id and ETag. Called after every lock of the approval is held.</summary>
    Task<(long PurchaseOrderId, EntityTag ETag)> AddAsync(int supplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>Inserts the lines (flushes).</summary>
    Task AddLinesAsync(long purchaseOrderId, IReadOnlyList<NewPurchaseOrderLine> lines, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the open quantity of every locked line (<c>Closed = Ordered - Received</c>) and stores the final status with who, when and the trimmed reason (flushes).
    /// Returns the new header ETag.
    /// </summary>
    Task<EntityTag> SaveClosedAsync(long purchaseOrderId, PurchaseOrderStatus status, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>Stores the shipment fields of the locked header (flushes); the header is always UPDATEd, so the ETag changes with every call. Returns the new ETag.</summary>
    Task<EntityTag> SaveShipmentAsync(long purchaseOrderId, string shipmentStatus, DateOnly? expectedDeliveryDate, CancellationToken cancellationToken = default);
}
