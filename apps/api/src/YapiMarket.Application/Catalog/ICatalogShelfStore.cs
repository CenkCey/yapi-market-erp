using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>A shelf with its ETag (the shelf row version) as listed and returned by the shelf writes.</summary>
public sealed record ShelfView(int ShelfId, string Code, string Name, bool IsActive, EntityTag ETag);

/// <summary>One entry of a variant's assignment history; <see cref="EndedAt"/> is null for the current one.</summary>
public sealed record ShelfAssignmentView(ShelfSummary Shelf, DateTimeOffset AssignedAt, DateTimeOffset? EndedAt);

public enum ShelfSortField
{
    Code = 0,
    ShelfId = 1,
}

/// <summary>Default: code ascending. Tiebreaker: ShelfId ascending.</summary>
public readonly record struct ShelfSort(ShelfSortField Field, SortDirection Direction)
{
    public static ShelfSort Default => new(ShelfSortField.Code, SortDirection.Ascending);
}

/// <summary>IsActive null = both.</summary>
public sealed record ShelfListQuery
{
    public ShelfListQuery(int page = PagingRules.DefaultPage, int pageSize = PagingRules.DefaultPageSize, ShelfSort? sort = null, bool? isActive = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? ShelfSort.Default;
        IsActive = isActive;
    }

    public int Page { get; }
    public int PageSize { get; }
    public ShelfSort Sort { get; }
    public bool? IsActive { get; }
    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

/// <summary>Raw body of <c>createShelf</c> / <c>updateShelf</c>.</summary>
public sealed record ShelfBody(string Code, string Name);

/// <summary>
/// Store of catalog slice S4 (shelves and variant shelf assignment, ADR-047). Locking members need the caller's transaction. The Shelf row is
/// always the LAST lock of a transaction (order: stock, ProductFamily, Variant, AttributeDefinition, Shelf). Shares the scoped DbContext with
/// <see cref="ICatalogWriteStore"/>, so one <see cref="SaveAsync"/> flushes both.
/// </summary>
public interface ICatalogShelfStore
{
    Task<bool> ShelfExistsAsync(int shelfId, CancellationToken ct = default);

    /// <summary>True when another shelf (not <paramref name="exceptShelfId"/>) has this code (database collation decides case).</summary>
    Task<bool> CodeTakenAsync(string code, int exceptShelfId, CancellationToken ct = default);

    Task<Versioned<Shelf>?> LockShelfAsync(int shelfId, CancellationToken ct = default);

    /// <summary>True when an ACTIVE variant has this shelf as its current assignment (OQ-8). Caller holds the shelf lock.</summary>
    Task<bool> HasActiveAssignmentsAsync(int shelfId, CancellationToken ct = default);

    /// <summary>The shelf id of the variant's current assignment, or null when unassigned. Caller holds the variant lock.</summary>
    Task<int?> GetCurrentShelfIdAsync(int variantId, CancellationToken ct = default);

    /// <summary>
    /// Makes <paramref name="shelfId"/> (null = none) the variant's current assignment: closes the open row and opens a new one; nothing happens
    /// when it already is the current shelf. Caller holds the variant lock and the shelf lock.
    /// </summary>
    Task ReplaceAssignmentAsync(int variantId, int? shelfId, DateTimeOffset now, CancellationToken ct = default);

    void Add(Shelf shelf);

    /// <summary>Flushes tracked changes. A violation of the shelf code index (2601/2627) becomes <see cref="CatalogSave.Duplicate"/>.</summary>
    Task<CatalogSave> SaveAsync(CancellationToken ct = default);

    /// <summary>The ETag of a tracked, saved shelf.</summary>
    EntityTag TagOf(Shelf shelf);

    // ---- reads (no locks) ----
    Task<PagedResult<ShelfView>> ListAsync(ShelfListQuery query, CancellationToken ct = default);

    /// <summary>Newest first; null when the variant does not exist.</summary>
    Task<IReadOnlyList<ShelfAssignmentView>?> ListAssignmentsAsync(int variantId, CancellationToken ct = default);
}
