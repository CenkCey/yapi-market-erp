using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Procurement request read models and ports (ADR-050 slice S2, contract 0.5.13).

/// <summary>
/// The warehouse figures of one variant, derived on read with the SAME SQL as the evaluator (<c>ProcurementSql.IncomingByVariant</c> inside it): nothing here is stored.
/// <see cref="Projected"/> may be negative.
/// </summary>
public sealed record ProcurementNeedView(
    Quantity OnHand, Quantity Reserved, Quantity Committed, Quantity Incoming, decimal Projected, Quantity? WarehouseMinimum, Quantity? TargetStock);

public sealed record ProcurementEventView(
    long EventId, ProcurementEventType Type, Quantity? OldQuantity, Quantity? NewQuantity, SupplierSummary? OldSupplier, SupplierSummary? NewSupplier,
    string? Reason, long? PurchaseOrderId, UserSummary? Actor, DateTimeOffset OccurredAt);

/// <summary>One row of a list page. <c>Unit</c>, <c>IsActive</c> and <see cref="SuggestedQuantity"/> are CURRENT values (the suggestion is derived on read, ADR-050 P1).</summary>
public sealed record ProcurementRequestListItem(
    long RequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, ProcurementStatus Status,
    Quantity Quantity, Quantity SuggestedQuantity, SupplierSummary? Supplier, ReplenishmentTriggerType TriggerType, DateTimeOffset CreatedAt, EntityTag ETag);

/// <summary>Request with its events (ordered by event id). <see cref="ETag"/> goes to the response header, not the body.</summary>
public sealed record ProcurementRequestDetail(
    long RequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, ProcurementStatus Status,
    Quantity Quantity, Quantity SuggestedQuantity, SupplierSummary? Supplier, ReplenishmentTriggerType TriggerType, long? TriggerReferenceId,
    decimal ProjectedAtTrigger, Quantity MinimumAtTrigger, ProcurementNeedView Need, DateTimeOffset CreatedAt,
    DateTimeOffset? ConvertedAt, UserSummary? ConvertedBy, DateTimeOffset? RejectedAt, UserSummary? RejectedBy, string? RejectReason,
    IReadOnlyList<ProcurementEventView> Events, EntityTag ETag);

public enum ProcurementSortField
{
    CreatedAt = 0,
    RequestId = 1,
    Status = 2,
}

/// <summary>Default: createdAt descending (newest first). Tiebreaker: request id ascending.</summary>
public readonly record struct ProcurementSort(ProcurementSortField Field, SortDirection Direction)
{
    public static ProcurementSort Default => new(ProcurementSortField.CreatedAt, SortDirection.Descending);
}

/// <summary>Statuses empty = all states; several = any of them. VariantId null = all variants.</summary>
public sealed record ProcurementListQuery
{
    public ProcurementListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        ProcurementSort? sort = null,
        IReadOnlyCollection<ProcurementStatus>? statuses = null,
        int? variantId = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? ProcurementSort.Default;
        Statuses = statuses ?? [];
        VariantId = variantId;
    }

    public int Page { get; }
    public int PageSize { get; }
    public ProcurementSort Sort { get; }
    public IReadOnlyCollection<ProcurementStatus> Statuses { get; }
    public int? VariantId { get; }
}

/// <summary>Read port (permission <c>Stock.Read</c>), same snapshot semantics as <see cref="IStockReadQueries"/>.</summary>
public interface IProcurementReadQueries
{
    /// <summary>The request with its events, derived need and current ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<ProcurementRequestDetail?> GetAsync(long requestId, CancellationToken cancellationToken = default);

    Task<PagedResult<ProcurementRequestListItem>> ListAsync(ProcurementListQuery query, CancellationToken cancellationToken = default);
}

/// <summary>The request row as the write flow reads it under its row lock.</summary>
public sealed record ProcurementRecord(long RequestId, int VariantId, ProcurementStatus Status, Quantity Quantity, int? SupplierId, EntityTag ETag);

public enum SupplierCheck
{
    Ok = 0,
    NotMapped = 1,
    Inactive = 2,
}

/// <summary>Write-side store of the procurement edits (quantity, supplier, reject). All methods run inside the caller's transaction. Implemented in Infrastructure.</summary>
public interface IProcurementRepository
{
    /// <summary>Lock-free existence check (ADR-045 M1): 404 or 428 without queueing behind a writer.</summary>
    Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default);

    /// <summary>Lock-free read of the request's VariantId (immutable); null when unknown. The first step of the lock flow (rule G).</summary>
    Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default);

    /// <summary>Locks the WAREHOUSE balance row W(v) (<c>UPDLOCK, ROWLOCK</c>): the per-variant gate, taken before any request row (rule G).</summary>
    Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Loads the request under <c>UPDLOCK, ROWLOCK</c>, never from a snapshot. Null when unknown.</summary>
    Task<ProcurementRecord?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default);

    /// <summary>The COMMITTED unit rule of the variant, read after W(v) (a unit change needs W(v), so it cannot change under us).</summary>
    Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Locks the supplier row and then the mapping row (catalog rows come last in the lock order), then checks that the variant maps the supplier and that it is active.</summary>
    Task<SupplierCheck> CheckSupplierAsync(int variantId, int supplierId, CancellationToken cancellationToken = default);

    /// <summary>Stores the new quantity and its QUANTITY_CHANGED event, flushes. Returns the new ETag.</summary>
    Task<EntityTag> SaveQuantityAsync(long requestId, Quantity oldQuantity, Quantity newQuantity, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>Stores the new supplier (null = cleared) and its SUPPLIER_CHANGED event, flushes. Returns the new ETag.</summary>
    Task<EntityTag> SaveSupplierAsync(long requestId, int? oldSupplierId, int? newSupplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores CONVERTED_TO_PO (who, when, the order's supplier on the request) and its CONVERTED_TO_PO event (<paramref name="ordered"/> and the supplier as new values, the order id), flushes.
    /// The request must be loaded with <see cref="GetForUpdateAsync"/> first. The stored <c>Quantity</c> of the request is not changed (the ordered quantity lives on the order line).
    /// </summary>
    Task SaveConvertedAsync(long requestId, int supplierId, Quantity ordered, long purchaseOrderId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>Stores REJECTED (who, when, trimmed reason) and its REJECTED event, flushes. Returns the new ETag.</summary>
    Task<EntityTag> SaveRejectAsync(long requestId, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);
}
