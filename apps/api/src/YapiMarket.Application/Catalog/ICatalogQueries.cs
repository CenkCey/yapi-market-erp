namespace YapiMarket.Application.Catalog;

/// <summary>
/// Read port for the catalog slice (ERP-005). Implemented in Infrastructure (EF Core, AsNoTracking projections).
/// All methods are read-only, take no locks, and never track entities. Implementations apply the query's Sort and then the
/// resource-id ascending tiebreaker; compute offsets via <see cref="PagingRules.GetOffset"/> (int64) and, when
/// <see cref="PagingRules.ExceedsInt32Offset"/> is true, return empty Items with the real TotalCount.
/// </summary>
public interface ICatalogQueries
{
    /// <summary>Returns null when no variant has this id. Inactive variants ARE returned (ADR-036). variantId is already validated (1..int.MaxValue).</summary>
    Task<ProductVariantDetail?> GetVariantByIdAsync(int variantId, CancellationToken cancellationToken = default);

    Task<PagedResult<ProductVariantListItem>> ListVariantsAsync(VariantListQuery query, CancellationToken cancellationToken = default);

    Task<PagedResult<CategoryListItem>> ListCategoriesAsync(CategoryListQuery query, CancellationToken cancellationToken = default);

    Task<PagedResult<BrandListItem>> ListBrandsAsync(BrandListQuery query, CancellationToken cancellationToken = default);

    Task<PagedResult<UnitListItem>> ListUnitsAsync(UnitListQuery query, CancellationToken cancellationToken = default);
}
