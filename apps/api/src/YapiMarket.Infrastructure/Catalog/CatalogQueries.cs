using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Catalog;

/// <summary>
/// EF Core implementation of the catalog read port (ERP-005). AsNoTracking, direct projection to Application records,
/// ordering and paging in SQL (string order uses the column collation), no locks / snapshot transaction.
/// </summary>
public sealed class CatalogQueries : ICatalogQueries
{
    private readonly YapiMarketDbContext _db;

    public CatalogQueries(YapiMarketDbContext db) => _db = db;

    public async Task<ProductVariantDetail?> GetVariantByIdAsync(int variantId, CancellationToken cancellationToken = default)
    {
        var detail = await _db.ProductVariants.AsNoTracking()
            .Where(v => v.Id == variantId)
            .Select(ProjectDetail)
            .SingleOrDefaultAsync(cancellationToken);
        if (detail is null) return null;

        var shelf = await _db.Set<VariantShelfAssignment>().AsNoTracking().Where(a => a.VariantId == variantId && a.EndedAt == null)
            .Select(a => new ShelfSummary(a.Shelf.Id, a.Shelf.Code, a.Shelf.Name, a.Shelf.IsActive)).SingleOrDefaultAsync(cancellationToken);
        var policy = await _db.ProductVariants.AsNoTracking().Where(v => v.Id == variantId)
            .Select(v => new { v.ShelfMinimum, v.ShelfRequestQuantity, v.WarehouseMinimum, v.TargetStock }).SingleAsync(cancellationToken);
        return detail with
        {
            AttributeValues = await ReadAttributeValuesAsync(variantId, cancellationToken),
            ShelfAssignment = shelf,
            StockPolicy = new StockPolicyView(Wire(policy.ShelfMinimum), Wire(policy.ShelfRequestQuantity), Wire(policy.WarehouseMinimum), Wire(policy.TargetStock)),
        };
    }

    private static string? Wire(decimal? value) => value?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The variant's values in definition order (creation order of the category's definitions); OPTION values show the option text.</summary>
    private async Task<IReadOnlyList<AttributeValue>> ReadAttributeValuesAsync(int variantId, CancellationToken ct)
    {
        var rows = await _db.Set<VariantAttributeValue>().AsNoTracking().Where(x => x.VariantId == variantId)
            .Join(_db.Set<AttributeDefinition>(), x => x.AttributeDefinitionId, d => d.Id, (x, d) => new { d.Id, d.Key, d.Name, d.Type, x.OptionId, x.Value })
            .OrderBy(r => r.Id).ToListAsync(ct);
        if (rows.Count == 0) return [];

        var optionIds = rows.Where(r => r.OptionId != null).Select(r => r.OptionId!.Value).ToList();
        var optionTexts = optionIds.Count == 0
            ? new Dictionary<int, string>()
            : await _db.Set<AttributeOption>().AsNoTracking().Where(o => optionIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Value, ct);
        return rows.Select(r => new AttributeValue(
            r.Id, r.Key, r.Name, AttributeTypes.ToWire(r.Type), r.OptionId, r.OptionId is { } o ? optionTexts[o] : r.Value)).ToList();
    }

    public async Task<PagedResult<ProductVariantListItem>> ListVariantsAsync(VariantListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<ProductVariant> q = _db.ProductVariants.AsNoTracking();
        if (query.CategoryId is int categoryId) q = q.Where(v => v.ProductFamily.CategoryId == categoryId);
        if (query.BrandId is int brandId) q = q.Where(v => v.ProductFamily.BrandId == brandId); // null BrandId never equals
        if (query.ProductFamilyId is int familyId) q = q.Where(v => v.ProductFamilyId == familyId);
        if (query.IsActive is bool active) q = q.Where(v => v.IsActive == active);

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<ProductVariant> ordered = query.Sort.Field switch
        {
            VariantSortField.Sku => (desc ? q.OrderByDescending(v => v.Sku) : q.OrderBy(v => v.Sku)).ThenBy(v => v.Id),
            VariantSortField.ProductFamilyName => (desc ? q.OrderByDescending(v => v.ProductFamily.Name) : q.OrderBy(v => v.ProductFamily.Name)).ThenBy(v => v.Id),
            VariantSortField.SalesPrice => (desc ? q.OrderByDescending(v => v.SalesPrice) : q.OrderBy(v => v.SalesPrice)).ThenBy(v => v.Id),
            _ => desc ? q.OrderByDescending(v => v.Id) : q.OrderBy(v => v.Id),
        };

        return await PageAsync(q, ordered, ProjectListItem, query.Page, query.PageSize, cancellationToken);
    }

    public async Task<PagedResult<CategoryListItem>> ListCategoriesAsync(CategoryListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<Category> q = _db.Categories.AsNoTracking();
        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<Category> ordered = query.Sort.Field switch
        {
            CategorySortField.CategoryId => desc ? q.OrderByDescending(c => c.Id) : q.OrderBy(c => c.Id),
            _ => (desc ? q.OrderByDescending(c => c.Name) : q.OrderBy(c => c.Name)).ThenBy(c => c.Id),
        };
        return await PageAsync(q, ordered, c => new CategoryListItem(c.Id, c.Name, _db.ProductFamilies.Count(f => f.CategoryId == c.Id)), query.Page, query.PageSize, cancellationToken);
    }

    public async Task<PagedResult<BrandListItem>> ListBrandsAsync(BrandListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<Brand> q = _db.Brands.AsNoTracking();
        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<Brand> ordered = query.Sort.Field switch
        {
            BrandSortField.BrandId => desc ? q.OrderByDescending(b => b.Id) : q.OrderBy(b => b.Id),
            _ => (desc ? q.OrderByDescending(b => b.Name) : q.OrderBy(b => b.Name)).ThenBy(b => b.Id),
        };
        return await PageAsync(q, ordered, b => new BrandListItem(b.Id, b.Name), query.Page, query.PageSize, cancellationToken);
    }

    public async Task<PagedResult<UnitListItem>> ListUnitsAsync(UnitListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<Unit> q = _db.Units.AsNoTracking();
        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<Unit> ordered = query.Sort.Field switch
        {
            UnitSortField.UnitId => desc ? q.OrderByDescending(u => u.Id) : q.OrderBy(u => u.Id),
            UnitSortField.Name => (desc ? q.OrderByDescending(u => u.Name) : q.OrderBy(u => u.Name)).ThenBy(u => u.Id),
            _ => (desc ? q.OrderByDescending(u => u.Code) : q.OrderBy(u => u.Code)).ThenBy(u => u.Id),
        };
        return await PageAsync(q, ordered, u => new UnitListItem(u.Id, u.Code, u.Name), query.Page, query.PageSize, cancellationToken);
    }

    private static readonly System.Linq.Expressions.Expression<Func<ProductVariant, ProductVariantDetail>> ProjectDetail =
        v => new ProductVariantDetail(
            v.Id, v.Sku, v.SalesPrice, v.IsActive,
            new UnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
            new ProductFamilySummary(
                v.ProductFamily.Id,
                v.ProductFamily.Name,
                v.ProductFamily.Brand == null ? null : new BrandSummary(v.ProductFamily.Brand.Id, v.ProductFamily.Brand.Name),
                new CategorySummary(v.ProductFamily.Category.Id, v.ProductFamily.Category.Name)));

    private static readonly System.Linq.Expressions.Expression<Func<ProductVariant, ProductVariantListItem>> ProjectListItem =
        v => new ProductVariantListItem(
            v.Id, v.Sku, v.SalesPrice, v.IsActive,
            new UnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
            new ProductFamilySummary(
                v.ProductFamily.Id,
                v.ProductFamily.Name,
                v.ProductFamily.Brand == null ? null : new BrandSummary(v.ProductFamily.Brand.Id, v.ProductFamily.Brand.Name),
                new CategorySummary(v.ProductFamily.Category.Id, v.ProductFamily.Category.Name)));

    private static async Task<PagedResult<TResult>> PageAsync<TEntity, TResult>(
        IQueryable<TEntity> filtered,
        IOrderedQueryable<TEntity> ordered,
        System.Linq.Expressions.Expression<Func<TEntity, TResult>> projection,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var total = await filtered.CountAsync(ct);
        var offset = PagingRules.GetOffset(page, pageSize);
        if (PagingRules.ExceedsInt32Offset(page, pageSize) || offset >= total)
        {
            return new PagedResult<TResult>(Array.Empty<TResult>(), total, page, pageSize);
        }

        var items = await ordered.Skip((int)offset).Take(pageSize).Select(projection).ToListAsync(ct);
        return new PagedResult<TResult>(items, total, page, pageSize);
    }
}
