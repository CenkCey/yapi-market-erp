using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Query models. Callers pass already-validated values; constructors guard with ArgumentOutOfRangeException (as the catalog queries).
// Raw HTTP validation (400 VALIDATION_FAILED, error keys) belongs to the API step. A stable tiebreaker on the resource id,
// ascending, is ALWAYS applied last by implementations.

public enum StockBalanceSortField
{
    VariantId = 0,
    Sku = 1,
    ProductFamilyName = 2,
    ShelfOnHand = 3,
    WarehouseOnHand = 4,
    TotalOnHand = 5,
}

/// <summary>Default: variantId ascending. Tiebreaker: VariantId ascending.</summary>
public readonly record struct StockBalanceSort(StockBalanceSortField Field, SortDirection Direction)
{
    public static StockBalanceSort Default => new(StockBalanceSortField.VariantId, SortDirection.Ascending);
}

/// <summary>Contract 0.5.18 <c>belowMinimum</c>: which critical set (ADR-051) restricts the balance list.</summary>
public enum BelowMinimumKind
{
    Shelf,
    Warehouse,
}

/// <summary>One row per variant (also variants without stock). IsActive null = active and inactive. CategoryId = exact category.</summary>
public sealed record StockBalanceQuery
{
    public StockBalanceQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        StockBalanceSort? sort = null,
        int? categoryId = null,
        bool? isActive = null,
        BelowMinimumKind? belowMinimum = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? StockBalanceSort.Default;
        CategoryId = categoryId;
        IsActive = isActive;
        BelowMinimum = belowMinimum;
    }

    public int Page { get; }
    public int PageSize { get; }
    public StockBalanceSort Sort { get; }
    public int? CategoryId { get; }
    public bool? IsActive { get; }
    public BelowMinimumKind? BelowMinimum { get; }

    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

/// <summary>Movement filters (AND). Location matches movements where EITHER side is that location. Part of the cursor binding.</summary>
public sealed record StockMovementFilter(int? VariantId = null, StockLocationCode? Location = null, MovementType? MovementType = null);

/// <summary>
/// Newest first (MovementId descending). <paramref name="BeforeMovementId"/> (from a decoded cursor) returns only movements with a
/// strictly smaller id; null = first page.
/// </summary>
public sealed record StockMovementQuery
{
    public StockMovementQuery(int pageSize = PagingRules.DefaultPageSize, long? beforeMovementId = null, StockMovementFilter? filter = null)
    {
        if (!PagingRules.IsValidPageSize(pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, $"pageSize must be {PagingRules.MinPageSize}..{PagingRules.MaxPageSize}.");
        }

        if (beforeMovementId is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(beforeMovementId), beforeMovementId, "beforeMovementId must be positive.");
        }

        PageSize = pageSize;
        BeforeMovementId = beforeMovementId;
        Filter = filter ?? new StockMovementFilter();
    }

    public int PageSize { get; }
    public long? BeforeMovementId { get; }
    public StockMovementFilter Filter { get; }
}

public enum OpeningBalanceSortField
{
    CreatedAt = 0,
    OpeningBalanceId = 1,
    Status = 2,
}

/// <summary>Default: createdAt descending (newest first). Tiebreaker: OpeningBalanceId ascending.</summary>
public readonly record struct OpeningBalanceSort(OpeningBalanceSortField Field, SortDirection Direction)
{
    public static OpeningBalanceSort Default => new(OpeningBalanceSortField.CreatedAt, SortDirection.Descending);
}

/// <summary>Status null = all states.</summary>
public sealed record OpeningBalanceListQuery
{
    public OpeningBalanceListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        OpeningBalanceSort? sort = null,
        OpeningBalanceStatus? status = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? OpeningBalanceSort.Default;
        Status = status;
    }

    public int Page { get; }
    public int PageSize { get; }
    public OpeningBalanceSort Sort { get; }
    public OpeningBalanceStatus? Status { get; }

    public long Offset => PagingRules.GetOffset(Page, PageSize);
}
