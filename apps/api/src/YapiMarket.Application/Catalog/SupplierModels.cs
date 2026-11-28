using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>A supplier with its ETag (the supplier row version) as read and returned by the supplier writes.</summary>
public sealed record SupplierView(
    int SupplierId, string Code, string Name, string? ContactName, string? Phone, string? Email, string? Address, bool IsActive, EntityTag ETag);

public sealed record SupplierSummary(int SupplierId, string Code, string Name, bool IsActive);

public sealed record VariantSupplierItem(SupplierSummary Supplier, bool IsDefault);

/// <summary>The suppliers mapped to one variant (ADR-050 S1, P5: at most one default).</summary>
public sealed record VariantSuppliersView(IReadOnlyList<VariantSupplierItem> Items);

/// <summary>Raw body of <c>createSupplier</c> / <c>updateSupplier</c>: optional members are null when blank.</summary>
public sealed record SupplierBody(string Code, string Name, string? ContactName, string? Phone, string? Email, string? Address);

/// <summary>One entry of the <c>replaceVariantSuppliers</c> body.</summary>
public sealed record VariantSupplierInput(int SupplierId, bool IsDefault);

public enum SupplierSortField
{
    Code = 0,
    Name = 1,
    SupplierId = 2,
}

/// <summary>Default: code ascending. Tiebreaker: SupplierId ascending.</summary>
public readonly record struct SupplierSort(SupplierSortField Field, SortDirection Direction)
{
    public static SupplierSort Default => new(SupplierSortField.Code, SortDirection.Ascending);
}

/// <summary>IsActive null = both.</summary>
public sealed record SupplierListQuery
{
    public SupplierListQuery(int page = PagingRules.DefaultPage, int pageSize = PagingRules.DefaultPageSize, SupplierSort? sort = null, bool? isActive = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? SupplierSort.Default;
        IsActive = isActive;
    }

    public int Page { get; }
    public int PageSize { get; }
    public SupplierSort Sort { get; }
    public bool? IsActive { get; }
}

/// <summary>
/// Store of ADR-050 slice S1 (suppliers and variant-supplier mapping). Locking members need the caller's transaction. Lock order after the
/// variant row (ADR-050 rule): Supplier rows ascending last. Shares the scoped DbContext with <see cref="ICatalogWriteStore"/>.
/// </summary>
public interface ISupplierStore
{
    Task<bool> SupplierExistsAsync(int supplierId, CancellationToken ct = default);

    /// <summary>True when another supplier (not <paramref name="exceptSupplierId"/>) has this code (database collation decides case).</summary>
    Task<bool> CodeTakenAsync(string code, int exceptSupplierId, CancellationToken ct = default);

    Task<Versioned<Supplier>?> LockSupplierAsync(int supplierId, CancellationToken ct = default);

    /// <summary>Locks the given suppliers (UPDLOCK, ROWLOCK, ids ascending) and returns id to IsActive for those that exist. Caller holds the variant lock.</summary>
    Task<IReadOnlyDictionary<int, bool>> LockSuppliersAsync(IReadOnlyCollection<int> supplierIds, CancellationToken ct = default);

    /// <summary>The supplier ids currently mapped to the variant.</summary>
    Task<IReadOnlySet<int>> GetMappedSupplierIdsAsync(int variantId, CancellationToken ct = default);

    /// <summary>Replaces the complete mapping of the variant. Caller holds the variant and supplier locks and validated the list.</summary>
    Task ReplaceMappingsAsync(int variantId, IReadOnlyList<VariantSupplierInput> suppliers, CancellationToken ct = default);

    void Add(Supplier supplier);

    /// <summary>Flushes tracked changes. A violation of the supplier code index (2601/2627) becomes <see cref="CatalogSave.Duplicate"/>.</summary>
    Task<CatalogSave> SaveAsync(CancellationToken ct = default);

    /// <summary>The ETag of a tracked, saved supplier.</summary>
    EntityTag TagOf(Supplier supplier);

    // ---- reads (no locks) ----
    Task<SupplierView?> GetAsync(int supplierId, CancellationToken ct = default);

    Task<PagedResult<SupplierView>> ListAsync(SupplierListQuery query, CancellationToken ct = default);

    /// <summary>By supplier code ascending; null when the variant does not exist.</summary>
    Task<VariantSuppliersView?> ListForVariantAsync(int variantId, CancellationToken ct = default);
}
