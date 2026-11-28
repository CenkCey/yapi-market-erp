using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Catalog;

/// <summary>
/// EF Core implementation of <see cref="ICatalogWriteStore"/> (ADR-047).
/// Row locks are <c>UPDLOCK, ROWLOCK</c> statements followed by a tracked load, so the ETag (rowversion) compared by the caller is the one of
/// the locked, current row. The change tracker is cleared by the transaction runner at the start of every attempt.
/// </summary>
public sealed class EfCatalogWriteStore(YapiMarketDbContext db) : ICatalogWriteStore
{
    /// <summary>Unique indexes whose violation (2601/2627) is 409 DUPLICATE_VALUE; any other index violation stays a 500 (amendment: map by name).</summary>
    private static readonly string[] CatalogUniqueIndexes = ["IX_Brands_Name", "IX_ProductVariants_Sku"];

    // ---------- lock-free lookups ----------

    public Task<bool> BrandExistsAsync(int brandId, CancellationToken ct = default) => db.Brands.AsNoTracking().AnyAsync(x => x.Id == brandId, ct);

    public Task<bool> CategoryExistsAsync(int categoryId, CancellationToken ct = default) => db.Categories.AsNoTracking().AnyAsync(x => x.Id == categoryId, ct);

    public Task<bool> UnitExistsAsync(int unitId, CancellationToken ct = default) => db.Units.AsNoTracking().AnyAsync(x => x.Id == unitId, ct);

    public Task<bool> FamilyExistsAsync(int productFamilyId, CancellationToken ct = default) => db.ProductFamilies.AsNoTracking().AnyAsync(x => x.Id == productFamilyId, ct);

    public Task<bool> VariantExistsAsync(int variantId, CancellationToken ct = default) => db.ProductVariants.AsNoTracking().AnyAsync(x => x.Id == variantId, ct);

    public Task<bool> UnitAllowsFractionsAsync(int unitId, CancellationToken ct = default) =>
        db.Units.AsNoTracking().Where(x => x.Id == unitId).Select(x => x.AllowsFractionalQuantity).SingleAsync(ct);

    public Task<string?> UnitCodeAsync(int unitId, CancellationToken ct = default) =>
        db.Units.AsNoTracking().Where(x => x.Id == unitId).Select(x => (string?)x.Code).SingleOrDefaultAsync(ct);

    public async Task<(int ProductFamilyId, int UnitId)?> PeekVariantAsync(int variantId, CancellationToken ct = default)
    {
        var row = await db.ProductVariants.AsNoTracking().Where(x => x.Id == variantId)
            .Select(x => new { x.ProductFamilyId, x.UnitId }).SingleOrDefaultAsync(ct);
        return row is null ? null : (row.ProductFamilyId, row.UnitId);
    }

    public Task<bool> SkuTakenAsync(string sku, int exceptVariantId, CancellationToken ct = default) =>
        db.ProductVariants.AsNoTracking().AnyAsync(x => x.Sku == sku && x.Id != exceptVariantId, ct); // column collation decides case

    // ---------- row locks ----------

    public async Task<Versioned<Brand>?> LockBrandAsync(int brandId, CancellationToken ct = default)
    {
        if (!await LockAsync(db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[Brands] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {brandId}"), ct)) return null;
        var brand = await db.Brands.AsTracking().SingleAsync(x => x.Id == brandId, ct);
        return new Versioned<Brand>(brand, TagOf(brand));
    }

    public async Task<Versioned<ProductFamily>?> LockFamilyAsync(int productFamilyId, CancellationToken ct = default)
    {
        if (!await LockAsync(db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[ProductFamilies] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {productFamilyId}"), ct)) return null;
        var family = await db.ProductFamilies.AsTracking().SingleAsync(x => x.Id == productFamilyId, ct);
        return new Versioned<ProductFamily>(family, TagOf(family));
    }

    public async Task<Versioned<ProductVariant>?> LockVariantAsync(int variantId, CancellationToken ct = default)
    {
        if (!await LockAsync(db.Database.SqlQuery<int>($"SELECT [VariantId] AS [Value] FROM [dbo].[ProductVariants] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId}"), ct)) return null;
        var variant = await db.ProductVariants.AsTracking().SingleAsync(x => x.Id == variantId, ct);
        return new Versioned<ProductVariant>(variant, TagOf(variant));
    }

    public async Task LockVariantBalancesAsync(int variantId, CancellationToken ct = default)
    {
        // Same order as StockLedger: the WAREHOUSE row first (every balance writer takes it first), then the other two.
        foreach (var location in new[] { StockLocationIds.Warehouse, StockLocationIds.ShelfArea, StockLocationIds.Transit })
        {
            await LockAsync(db.Database.SqlQuery<int>(
                $"SELECT [VariantId] AS [Value] FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId} AND [LocationId] = {location}"), ct);
        }
    }

    public Task LockWarehouseBalanceAsync(int variantId, CancellationToken ct = default) => LockAsync(db.Database.SqlQuery<int>(
        $"SELECT [VariantId] AS [Value] FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId} AND [LocationId] = {StockLocationIds.Warehouse}"), ct);

    private async Task<bool> LockAsync(IQueryable<int> lockQuery, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Row locks require an active transaction owned by the caller.");
        }

        return (await lockQuery.ToListAsync(ct)).Count > 0;
    }

    public async Task<string?> UnitChangeBlockerAsync(int variantId, CancellationToken ct = default)
    {
        if (await db.StockMovements.AsNoTracking().AnyAsync(m => m.VariantId == variantId, ct)) return "the variant has stock movements.";
        if (await db.OpeningBalances.AsNoTracking().AnyAsync(d => d.Status == OpeningBalanceStatus.Draft && d.Lines.Any(l => l.VariantId == variantId), ct))
        {
            return "the variant is on a DRAFT opening-balance document.";
        }

        // ADR-048 D3: an open (SUBMITTED) count was validated against the unit; changing it before approval could post a fraction on an integral unit.
        if (await db.Set<StockCountLine>().AsNoTracking().AnyAsync(l => l.IsOpen && l.VariantId == variantId, ct))
        {
            return "the variant is on an open stock count.";
        }

        // ADR-049: an open replenishment request carries a quantity validated against the unit.
        if (await db.Set<ReplenishmentRequest>().AsNoTracking().AnyAsync(r => r.IsOpen && r.VariantId == variantId, ct))
        {
            return "the variant has an open replenishment request.";
        }

        // ADR-049: goods in transit carry a quantity validated against the unit until they are received.
        if (await db.ReplenishmentShipments.AsNoTracking().AnyAsync(s => s.VariantId == variantId && s.Status == ReplenishmentShipment.StatusInTransit, ct))
        {
            return "the variant has an in-transit replenishment shipment.";
        }

        return null;
    }

    // ---------- attribute values (S3) ----------

    public async Task<IReadOnlyList<AttributeRule>> LockCategoryRulesAsync(int categoryId, CancellationToken ct = default)
    {
        var ids = await db.Set<AttributeDefinition>().AsNoTracking().Where(d => d.CategoryId == categoryId).OrderBy(d => d.Id).Select(d => d.Id).ToListAsync(ct);
        foreach (var id in ids) // one statement per row keeps the ascending order explicit
        {
            await LockAsync(db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[AttributeDefinitions] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}"), ct);
        }

        // Read after the locks: the committed state is now the final one for this transaction.
        var rows = await db.Set<AttributeDefinition>().AsNoTracking().Where(d => d.CategoryId == categoryId).OrderBy(d => d.Id)
            .Select(d => new
            {
                d.Id, d.Key, d.Name, d.Type, d.IsRequired,
                Options = d.Options.OrderBy(o => o.SortOrder).ThenBy(o => o.Id).Select(o => new AttributeOptionView(o.Id, o.Value, o.IsActive)).ToList(),
            }).ToListAsync(ct);
        return rows.Select(r => new AttributeRule(r.Id, r.Key, r.Name, r.Type, r.IsRequired, r.Options)).ToList();
    }

    public async Task<IReadOnlySet<int>> GetValueDefinitionIdsAsync(int variantId, CancellationToken ct = default) =>
        (await db.Set<VariantAttributeValue>().AsNoTracking().Where(v => v.VariantId == variantId).Select(v => v.AttributeDefinitionId).ToListAsync(ct)).ToHashSet();

    public async Task ReplaceAttributeValuesAsync(int variantId, IReadOnlyList<AttributeValueInput> values, CancellationToken ct = default)
    {
        await db.Set<VariantAttributeValue>().Where(v => v.VariantId == variantId).ExecuteDeleteAsync(ct);
        db.Set<VariantAttributeValue>().AddRange(values.Select(v => new VariantAttributeValue(variantId, v.AttributeDefinitionId, v.OptionId, v.Value)));
        await db.SaveChangesAsync(ct);
    }

    public Task<bool> FamilyHasAttributeValuesAsync(int productFamilyId, CancellationToken ct = default) =>
        db.Set<VariantAttributeValue>().AsNoTracking().AnyAsync(v => db.ProductVariants.Any(p => p.Id == v.VariantId && p.ProductFamilyId == productFamilyId), ct);

    // ---------- writes ----------

    public void Add(Brand brand) => db.Brands.Add(brand);

    public void Add(ProductFamily family) => db.ProductFamilies.Add(family);

    public void Add(ProductVariant variant) => db.ProductVariants.Add(variant);

    public async Task<CatalogSave> SaveAsync(CancellationToken ct = default)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return CatalogSave.Saved;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql
            && CatalogUniqueIndexes.Any(index => sql.Message.Contains($"'{index}'", StringComparison.Ordinal)))
        {
            return CatalogSave.Duplicate; // the caller rolls back; the runner clears the tracker
        }
    }

    public async Task AddZeroBalancesAsync(int variantId, CancellationToken ct = default)
    {
        await StockBalanceRows.EnsureAsync(db, [variantId], ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task<EntityTag> BumpVariantAsync(int variantId, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [dbo].[ProductVariants] SET [Sku] = [Sku] WHERE [VariantId] = {variantId}", ct);
        var rowVersion = await db.ProductVariants.AsNoTracking().Where(x => x.Id == variantId)
            .Select(x => EF.Property<byte[]>(x, "RowVersion")).SingleAsync(ct);
        return EntityTag.FromRowVersion(rowVersion);
    }

    public EntityTag TagOf(object entity) =>
        EntityTag.FromRowVersion((byte[]?)db.Entry(entity).Property("RowVersion").CurrentValue
            ?? throw new InvalidOperationException("The entity has no persisted rowversion."));

    // ---------- reads ----------

    public async Task<FamilyView?> GetFamilyAsync(int productFamilyId, CancellationToken ct = default)
    {
        var row = await db.ProductFamilies.AsNoTracking().Where(f => f.Id == productFamilyId)
            .Select(f => new
            {
                Summary = new ProductFamilySummary(
                    f.Id, f.Name,
                    f.Brand == null ? null : new BrandSummary(f.Brand.Id, f.Brand.Name),
                    new CategorySummary(f.Category.Id, f.Category.Name)),
                RowVersion = EF.Property<byte[]>(f, "RowVersion"),
            }).SingleOrDefaultAsync(ct);
        return row is null ? null : new FamilyView(row.Summary, EntityTag.FromRowVersion(row.RowVersion));
    }

    public async Task<EntityTag?> GetVariantTagAsync(int variantId, CancellationToken ct = default)
    {
        var rowVersion = await db.ProductVariants.AsNoTracking().Where(x => x.Id == variantId)
            .Select(x => EF.Property<byte[]>(x, "RowVersion")).SingleOrDefaultAsync(ct);
        return rowVersion is null ? null : EntityTag.FromRowVersion(rowVersion);
    }

    public async Task<IReadOnlyDictionary<int, EntityTag>> GetBrandTagsAsync(IReadOnlyCollection<int> brandIds, CancellationToken ct = default)
    {
        var rows = await db.Brands.AsNoTracking().Where(b => brandIds.Contains(b.Id))
            .Select(b => new { b.Id, RowVersion = EF.Property<byte[]>(b, "RowVersion") }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => EntityTag.FromRowVersion(r.RowVersion));
    }
}
