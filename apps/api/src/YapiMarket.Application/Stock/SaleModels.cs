using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Sale read models and ports (ADR-048 D2, D7, contract 0.5.6). UnitPrice is the stored copy of SalesPrice at the moment of the sale (decimal, 2 places).

public sealed record SaleLineView(
    long LineId,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    bool IsActive,
    Quantity Quantity,
    decimal UnitPrice);

/// <summary>Sale with all lines (at most 100, ordered by LineId). <see cref="ETag"/> goes to the response header, not the body.</summary>
public sealed record SaleDetail(
    long SaleId,
    SaleStatus Status,
    IReadOnlyList<SaleLineView> Lines,
    DateTimeOffset CreatedAt,
    UserSummary CreatedBy,
    DateTimeOffset? CancelledAt,
    UserSummary? CancelledBy,
    string? CancelReason,
    EntityTag ETag);

public sealed record SaleListItem(
    long SaleId,
    SaleStatus Status,
    int LineCount,
    DateTimeOffset CreatedAt,
    UserSummary CreatedBy,
    DateTimeOffset? CancelledAt);

public enum SaleSortField
{
    CreatedAt = 0,
    SaleId = 1,
    Status = 2,
}

/// <summary>Default: createdAt descending (newest first). Tiebreaker: SaleId ascending.</summary>
public readonly record struct SaleSort(SaleSortField Field, SortDirection Direction)
{
    public static SaleSort Default => new(SaleSortField.CreatedAt, SortDirection.Descending);
}

/// <summary>Status null = all states.</summary>
public sealed record SaleListQuery
{
    public SaleListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        SaleSort? sort = null,
        SaleStatus? status = null,
        DateTimeOffset? createdFromUtc = null,
        DateTimeOffset? createdToUtc = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? SaleSort.Default;
        Status = status;
        CreatedFromUtc = createdFromUtc;
        CreatedToUtc = createdToUtc;
    }

    /// <summary>Contract 0.5.22: <c>CreatedAt</c> &gt;= this (the start of the store day <c>from</c>); null = no lower bound.</summary>
    public DateTimeOffset? CreatedFromUtc { get; }

    /// <summary>Contract 0.5.22: <c>CreatedAt</c> &lt; this (the start of the store day <c>to</c>, exclusive); null = no upper bound.</summary>
    public DateTimeOffset? CreatedToUtc { get; }

    public int Page { get; }
    public int PageSize { get; }
    public SaleSort Sort { get; }
    public SaleStatus? Status { get; }

    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

/// <summary>Read port of sales (permission <c>Stock.Read</c>), same snapshot semantics as <see cref="IStockReadQueries"/>.</summary>
public interface ISaleReadQueries
{
    /// <summary>Sale with all lines and its current ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<SaleDetail?> GetSaleAsync(long saleId, CancellationToken cancellationToken = default);

    Task<PagedResult<SaleListItem>> ListSalesAsync(SaleListQuery query, CancellationToken cancellationToken = default);
}

/// <summary>A sale document together with the ETag of the version that was loaded (and locked).</summary>
public sealed record VersionedSale(Sale Document, EntityTag ETag);

/// <summary>Write-side store of sales. All methods run inside the caller's transaction (ADR-011). Implemented in Infrastructure.</summary>
public interface ISaleRepository
{
    /// <summary>Inserts the sale and its lines and flushes, so the database-generated ids are assigned before it returns. Returns the new ETag.</summary>
    Task<EntityTag> AddAsync(Sale sale, CancellationToken cancellationToken = default);

    /// <summary>Loads the sale with all lines under <c>UPDLOCK, ROWLOCK</c> on its row, never from a snapshot (the If-Match comparison depends on it). Null when unknown.</summary>
    Task<VersionedSale?> GetForUpdateAsync(long saleId, CancellationToken cancellationToken = default);

    /// <summary>Lock-free existence check (ADR-045 M1): 404 or 428 without queueing behind a writer. Sales are never deleted.</summary>
    Task<bool> ExistsAsync(long saleId, CancellationToken cancellationToken = default);

    /// <summary>Persists the changes of a sale loaded by <see cref="GetForUpdateAsync"/> (cancel fields, <see cref="Sale.Revision"/>) and flushes. Returns the new ETag.</summary>
    Task<EntityTag> SaveAsync(Sale sale, CancellationToken cancellationToken = default);

    /// <summary>Sale line id to the id of the SALE movement written for that line (the movements a cancel reverses). Lines without a movement are absent.</summary>
    Task<IReadOnlyDictionary<long, long>> GetSaleMovementIdsAsync(long saleId, CancellationToken cancellationToken = default);
}

/// <summary>Variant facts read under the lock for a sale: price copy, active flag and the committed unit rule.</summary>
public sealed record SaleVariantInfo(bool IsActive, bool AllowsFractionalQuantity, decimal SalesPrice);

public interface ISaleVariantReader
{
    /// <summary>
    /// Inside the caller's transaction: locks the WAREHOUSE balance rows (ascending) and then the variant rows (<c>UPDLOCK, ROWLOCK</c>, ascending; ADR-048 D4),
    /// then returns the COMMITTED facts of each existing variant, read after the locks were granted. Unknown ids are absent.
    /// </summary>
    Task<IReadOnlyDictionary<int, SaleVariantInfo>> LockAndGetAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default);
}
