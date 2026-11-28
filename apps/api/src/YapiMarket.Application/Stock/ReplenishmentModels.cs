using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Replenishment request read models and ports (ADR-049 amendments 1 and 2, slices S1 and S2, contract 0.5.10).

public sealed record ReplenishmentEventView(
    long EventId, ReplenishmentEventType Type, Quantity? OldQuantity, Quantity? NewQuantity, UserSummary? Actor, DateTimeOffset OccurredAt, string? Reason, long? ShipmentId);

/// <summary>
/// One dispatch towards the shelf (S2) with its receipt (S3): <see cref="Status"/> is IN_TRANSIT, RECEIVED, DISCREPANCY or RESOLVED; the received and discrepancy
/// quantities are null while IN_TRANSIT.
/// </summary>
public sealed record ReplenishmentShipmentView(
    long ShipmentId, Quantity Quantity, string Status, DateTimeOffset ShippedAt, UserSummary ShippedBy, Quantity? ReceivedQuantity, Quantity? DiscrepancyQuantity);

/// <summary>A shipment as the receipt screens see it (list item and detail are the same shape): request, variant display data, receipt and resolution, plus its ETag.</summary>
public sealed record ReplenishmentShipmentDetail(
    long ShipmentId,
    long RequestId,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    Quantity Quantity,
    string Status,
    DateTimeOffset ShippedAt,
    UserSummary ShippedBy,
    Quantity? ReceivedQuantity,
    Quantity? DiscrepancyQuantity,
    DateTimeOffset? ReceivedAt,
    UserSummary? ReceivedBy,
    string? Resolution,
    string? ResolutionReason,
    DateTimeOffset? ResolvedAt,
    UserSummary? ResolvedBy,
    EntityTag ETag);

public enum ReplenishmentShipmentSortField
{
    ShippedAt = 0,
    ShipmentId = 1,
    Status = 2,
}

/// <summary>Default: shippedAt descending (newest first). Tiebreaker: shipment id ascending.</summary>
public readonly record struct ReplenishmentShipmentSort(ReplenishmentShipmentSortField Field, SortDirection Direction)
{
    public static ReplenishmentShipmentSort Default => new(ReplenishmentShipmentSortField.ShippedAt, SortDirection.Descending);
}

/// <summary>Statuses empty = all states; several = any of them. VariantId / RequestId null = no filter.</summary>
public sealed record ReplenishmentShipmentListQuery
{
    public ReplenishmentShipmentListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        ReplenishmentShipmentSort? sort = null,
        IReadOnlyCollection<string>? statuses = null,
        int? variantId = null,
        long? requestId = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? ReplenishmentShipmentSort.Default;
        Statuses = statuses ?? [];
        VariantId = variantId;
        RequestId = requestId;
    }

    public int Page { get; }
    public int PageSize { get; }
    public ReplenishmentShipmentSort Sort { get; }
    public IReadOnlyCollection<string> Statuses { get; }
    public int? VariantId { get; }
    public long? RequestId { get; }
}

/// <summary>The shipment row as the receipt flow reads it under its row lock (ADR-049 amendment 3).</summary>
public sealed record ShipmentRecord(
    long ShipmentId, long RequestId, int VariantId, Quantity Quantity, string Status, Quantity? ReceivedQuantity, Quantity? DiscrepancyQuantity, EntityTag ETag);

/// <summary>One row of a list page. <c>Unit</c> and <c>IsActive</c> are the variant's CURRENT values.</summary>
public sealed record ReplenishmentRequestListItem(
    long RequestId,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    bool IsActive,
    ReplenishmentStatus Status,
    Quantity Quantity,
    ReplenishmentTriggerType TriggerType,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CancelledAt);

/// <summary>Request with its events (ordered by event id). <see cref="ETag"/> goes to the response header, not the body.</summary>
public sealed record ReplenishmentRequestDetail(
    long RequestId,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    bool IsActive,
    ReplenishmentStatus Status,
    Quantity Quantity,
    Quantity InitialQuantity,
    ReplenishmentTriggerType TriggerType,
    long? TriggerReferenceId,
    Quantity ShelfQuantityAtTrigger,
    Quantity ShelfMinimumAtTrigger,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CancelledAt,
    UserSummary? CancelledBy,
    string? CancelReason,
    Quantity Reserved,
    Quantity Shipped,
    Quantity Remaining,
    Quantity Cancelled,
    DateTimeOffset? PreparedAt,
    UserSummary? PreparedBy,
    IReadOnlyList<ReplenishmentShipmentView> Shipments,
    bool MayNoLongerBeNeeded,
    IReadOnlyList<ReplenishmentEventView> Events,
    EntityTag ETag);

public enum ReplenishmentSortField
{
    CreatedAt = 0,
    RequestId = 1,
    Status = 2,
}

/// <summary>Default: createdAt descending (newest first). Tiebreaker: request id ascending.</summary>
public readonly record struct ReplenishmentSort(ReplenishmentSortField Field, SortDirection Direction)
{
    public static ReplenishmentSort Default => new(ReplenishmentSortField.CreatedAt, SortDirection.Descending);
}

/// <summary>Statuses empty = all states; several = any of them. VariantId null = all variants.</summary>
public sealed record ReplenishmentListQuery
{
    public ReplenishmentListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        ReplenishmentSort? sort = null,
        IReadOnlyCollection<ReplenishmentStatus>? statuses = null,
        int? variantId = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? ReplenishmentSort.Default;
        Statuses = statuses ?? [];
        VariantId = variantId;
    }

    public int Page { get; }
    public int PageSize { get; }
    public ReplenishmentSort Sort { get; }
    public IReadOnlyCollection<ReplenishmentStatus> Statuses { get; }
    public int? VariantId { get; }
}

/// <summary>Read port (permission <c>Stock.Read</c>), same snapshot semantics as <see cref="IStockReadQueries"/>.</summary>
public interface IReplenishmentReadQueries
{
    /// <summary>The request with its events and current ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<ReplenishmentRequestDetail?> GetAsync(long requestId, CancellationToken cancellationToken = default);

    Task<PagedResult<ReplenishmentRequestListItem>> ListAsync(ReplenishmentListQuery query, CancellationToken cancellationToken = default);

    /// <summary>The shipment with its ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<ReplenishmentShipmentDetail?> GetShipmentAsync(long shipmentId, CancellationToken cancellationToken = default);

    Task<PagedResult<ReplenishmentShipmentDetail>> ListShipmentsAsync(ReplenishmentShipmentListQuery query, CancellationToken cancellationToken = default);
}

/// <summary>A request together with the ETag of the version that was loaded (and locked).</summary>
public sealed record VersionedReplenishmentRequest(ReplenishmentRequest Request, EntityTag ETag);

/// <summary>Write-side store of the replenishment writes (edit, cancel, prepare, hold, ship). All methods run inside the caller's transaction. Implemented in Infrastructure.</summary>
public interface IReplenishmentRepository
{
    /// <summary>Lock-free existence check (ADR-045 M1): 404 or 428 without queueing behind a writer.</summary>
    Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default);

    /// <summary>Lock-free read of the request's VariantId (immutable); null when unknown. The first step of the lock flow (rule G).</summary>
    Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default);

    /// <summary>Locks the WAREHOUSE balance row W(v) (<c>UPDLOCK, ROWLOCK</c>): the per-variant gate, taken before any request row (rule G).</summary>
    Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Loads the request under <c>UPDLOCK, ROWLOCK</c> on its row, never from a snapshot. Null when unknown.</summary>
    Task<VersionedReplenishmentRequest?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default);

    /// <summary>WAREHOUSE OnHand - Reserved of the variant, read after W(v) is held (S2 prepare). A missing row counts as zero.</summary>
    Task<Quantity> GetWarehouseAvailableAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Inserts the shipment (status IN_TRANSIT) and flushes, so the id exists before its TRANSFER_DISPATCH movement. Returns the shipment id.</summary>
    Task<long> AddShipmentAsync(long requestId, int variantId, Quantity quantity, Guid shippedByUserId, DateTimeOffset shippedAt, CancellationToken cancellationToken = default);

    // ---------- S3: receive, resolve, cancel remainder (ADR-049 amendment 3) ----------

    /// <summary>Lock-free existence check of a shipment (404 or 428 without queueing behind a writer).</summary>
    Task<bool> ShipmentExistsAsync(long shipmentId, CancellationToken cancellationToken = default);

    /// <summary>Lock-free read of the shipment's request and variant (both immutable); null when unknown. The first step of the lock flow (rule G).</summary>
    Task<(long RequestId, int VariantId)?> GetShipmentKeysAsync(long shipmentId, CancellationToken cancellationToken = default);

    /// <summary>Locks the variant row V(v) (<c>UPDLOCK, ROWLOCK</c>) after W(v); the evaluator takes the same lock later (re-entrant).</summary>
    Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Locks the shipment row (<c>UPDLOCK, ROWLOCK</c>) and reads it from the locked, current state. Null when unknown.</summary>
    Task<ShipmentRecord?> GetShipmentForUpdateAsync(long shipmentId, CancellationToken cancellationToken = default);

    /// <summary>True when the request has a shipment in IN_TRANSIT, other than <paramref name="exceptShipmentId"/> (0 = none excluded). Read under W(v).</summary>
    Task<bool> HasInTransitShipmentAsync(long requestId, long exceptShipmentId, CancellationToken cancellationToken = default);

    /// <summary>Stores the receipt (status, received and discrepancy quantity, who and when) on the shipment and flushes. Returns the new shipment ETag.</summary>
    Task<EntityTag> SaveReceiptAsync(long shipmentId, ReceiptDecision decision, Guid receivedByUserId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default);

    /// <summary>Stores the resolution (status RESOLVED, resolution, trimmed reason, who and when) on the shipment and flushes. Returns the new shipment ETag.</summary>
    Task<EntityTag> SaveResolutionAsync(long shipmentId, ShipmentResolution resolution, string reason, Guid resolvedByUserId, DateTimeOffset resolvedAt, CancellationToken cancellationToken = default);

    /// <summary>The COMMITTED unit rule of the variant, read after the locks (a unit change needs W(v), so it cannot change under us).</summary>
    Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Persists the changed request and the new events in one flush. Returns the new ETag.</summary>
    Task<EntityTag> SaveAsync(ReplenishmentRequest request, IReadOnlyList<ReplenishmentEvent> events, CancellationToken cancellationToken = default);
}
