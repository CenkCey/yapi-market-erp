using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Stock count read models and ports (ADR-024, ADR-048 D3/D7, contract 0.5.7). The difference (counted - system) is not a model member: clients and the domain derive it.

public sealed record StockCountLineView(
    long LineId,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    bool IsActive,
    StockLocationCode Location,
    Quantity SystemQuantity,
    Quantity CountedQuantity,
    StockCountReason Reason,
    string? Note);

/// <summary>Count with all lines (at most 100, ordered by LineId). <see cref="ETag"/> goes to the response header, not the body.</summary>
public sealed record StockCountDetail(
    long StockCountId,
    StockCountStatus Status,
    IReadOnlyList<StockCountLineView> Lines,
    DateTimeOffset CreatedAt,
    UserSummary CreatedBy,
    DateTimeOffset? ClosedAt,
    UserSummary? ClosedBy,
    EntityTag ETag);

public sealed record StockCountListItem(
    long StockCountId,
    StockCountStatus Status,
    int LineCount,
    DateTimeOffset CreatedAt,
    UserSummary CreatedBy,
    DateTimeOffset? ClosedAt);

public enum StockCountSortField
{
    CreatedAt = 0,
    StockCountId = 1,
    Status = 2,
}

/// <summary>Default: createdAt descending (newest first). Tiebreaker: StockCountId ascending.</summary>
public readonly record struct StockCountSort(StockCountSortField Field, SortDirection Direction)
{
    public static StockCountSort Default => new(StockCountSortField.CreatedAt, SortDirection.Descending);
}

/// <summary>Status null = all states.</summary>
public sealed record StockCountListQuery
{
    public StockCountListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        StockCountSort? sort = null,
        StockCountStatus? status = null,
        Guid? createdByUserId = null)
    {
        CreatedByUserId = createdByUserId;
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? StockCountSort.Default;
        Status = status;
    }

    public int Page { get; }
    public int PageSize { get; }
    public StockCountSort Sort { get; }
    public StockCountStatus? Status { get; }

    /// <summary>Only counts created by this user (<c>createdBy=me</c>); null = any creator.</summary>
    public Guid? CreatedByUserId { get; }

    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

/// <summary>Read port of stock counts (permission <c>Stock.Read</c>), same snapshot semantics as <see cref="IStockReadQueries"/>.</summary>
public interface IStockCountReadQueries
{
    /// <summary>Count with all lines and its current ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<StockCountDetail?> GetStockCountAsync(long stockCountId, CancellationToken cancellationToken = default);

    Task<PagedResult<StockCountListItem>> ListStockCountsAsync(StockCountListQuery query, CancellationToken cancellationToken = default);
}

/// <summary>A count document together with the ETag of the version that was loaded (and locked).</summary>
public sealed record VersionedStockCount(StockCount Document, EntityTag ETag);

/// <summary>Write-side store of stock counts. All methods run inside the caller's transaction (ADR-011). Implemented in Infrastructure.</summary>
public interface IStockCountRepository
{
    /// <summary>Inserts the count and its lines and flushes, so the database-generated ids are assigned before it returns. Returns the new ETag.</summary>
    Task<EntityTag> AddAsync(StockCount count, CancellationToken cancellationToken = default);

    /// <summary>Loads the count with all lines under <c>UPDLOCK, ROWLOCK</c> on its row, never from a snapshot (the If-Match comparison depends on it). Null when unknown.</summary>
    Task<VersionedStockCount?> GetForUpdateAsync(long stockCountId, CancellationToken cancellationToken = default);

    /// <summary>Lock-free existence check (ADR-045 M1): 404 or 428 without queueing behind a writer. Counts are never deleted.</summary>
    Task<bool> ExistsAsync(long stockCountId, CancellationToken cancellationToken = default);

    /// <summary>Persists the changes of a count loaded by <see cref="GetForUpdateAsync"/> (status, closing fields, line open flags, revision) and flushes. Returns the new ETag.</summary>
    Task<EntityTag> SaveAsync(StockCount count, CancellationToken cancellationToken = default);

    /// <summary>
    /// The first variant x location, in the order of <paramref name="keys"/>, that already has an OPEN count line (a SUBMITTED count); null when none. Called under the
    /// WAREHOUSE and variant locks of those variants, so the answer cannot change before the caller commits.
    /// </summary>
    Task<(int VariantId, StockLocationCode Location)?> FindOpenLineAsync(
        IReadOnlyList<(int VariantId, StockLocationCode Location)> keys, CancellationToken cancellationToken = default);
}

/// <summary>Variant facts read under the lock for a count: active flag, the committed unit rule and the OnHand of both counted locations.</summary>
public sealed record StockCountVariantInfo(bool IsActive, bool AllowsFractionalQuantity, Quantity ShelfOnHand, Quantity WarehouseOnHand)
{
    public Quantity OnHand(StockLocationCode location) => location == StockLocationCode.ShelfArea ? ShelfOnHand : WarehouseOnHand;
}

public interface IStockCountVariantReader
{
    /// <summary>
    /// Inside the caller's transaction: locks the WAREHOUSE balance rows (ascending) and then the variant rows (<c>UPDLOCK, ROWLOCK</c>, ascending; ADR-048 D4), then
    /// returns the COMMITTED facts of each existing variant, read after the locks were granted. The OnHand values are the system quantities. Unknown ids are absent.
    /// </summary>
    Task<IReadOnlyDictionary<int, StockCountVariantInfo>> LockAndGetAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default);
}
