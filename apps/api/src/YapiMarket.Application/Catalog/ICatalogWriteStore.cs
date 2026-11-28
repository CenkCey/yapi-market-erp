using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>A tracked row loaded under <c>UPDLOCK, ROWLOCK</c> together with the ETag of the locked version.</summary>
public sealed record Versioned<T>(T Entity, EntityTag ETag);

/// <summary>Result of flushing catalog changes: a unique index of the catalog was violated (2601/2627) is <see cref="Duplicate"/>, never an exception.</summary>
public enum CatalogSave
{
    Saved = 0,
    Duplicate = 1,
}

/// <summary>An attribute definition as the value rules need it: type, required flag and (OPTION) its options.</summary>
public sealed record AttributeRule(int Id, string Key, string Name, AttributeType Type, bool IsRequired, IReadOnlyList<AttributeOptionView> Options);

/// <summary>A family with its ETag (single statement, so data and tag belong together).</summary>
public sealed record FamilyView(ProductFamilySummary Family, EntityTag ETag);

/// <summary>
/// Write-side store of the catalog write slice (ADR-047). All locking members need the caller's transaction (<see cref="ITransactionRunner"/>).
/// Lock protocol (amendment): only <c>UPDLOCK, ROWLOCK</c> row locks, ids ascending, AFTER the stock order (WAREHOUSE balance row, then
/// SHELF_AREA and TRANSIT), then ProductFamily, Variant. Implemented over EF Core; Application never sees EF.
/// </summary>
public interface ICatalogWriteStore
{
    // ---- lock-free lookups (committed data; catalog rows are never deleted) ----
    Task<bool> BrandExistsAsync(int brandId, CancellationToken ct = default);
    Task<bool> CategoryExistsAsync(int categoryId, CancellationToken ct = default);
    Task<bool> UnitExistsAsync(int unitId, CancellationToken ct = default);
    Task<bool> FamilyExistsAsync(int productFamilyId, CancellationToken ct = default);
    Task<bool> VariantExistsAsync(int variantId, CancellationToken ct = default);

    /// <summary>Whether the unit allows fractional quantities (stable while the caller holds the variant lock: a unit change needs it).</summary>
    Task<bool> UnitAllowsFractionsAsync(int unitId, CancellationToken ct = default);

    /// <summary>The code of a unit (audit display value); null when unknown.</summary>
    Task<string?> UnitCodeAsync(int unitId, CancellationToken ct = default);

    /// <summary>The current family id and unit id of a variant, read without a lock (used only to plan the lock order); null when unknown.</summary>
    Task<(int ProductFamilyId, int UnitId)?> PeekVariantAsync(int variantId, CancellationToken ct = default);

    /// <summary>True when another variant (not <paramref name="exceptVariantId"/>) has this SKU (database collation decides case).</summary>
    Task<bool> SkuTakenAsync(string sku, int exceptVariantId, CancellationToken ct = default);

    // ---- row locks (load tracked AFTER the lock) ----
    Task<Versioned<Brand>?> LockBrandAsync(int brandId, CancellationToken ct = default);
    Task<Versioned<ProductFamily>?> LockFamilyAsync(int productFamilyId, CancellationToken ct = default);
    Task<Versioned<ProductVariant>?> LockVariantAsync(int variantId, CancellationToken ct = default);

    /// <summary>Locks the 3 balance rows of the variant: WAREHOUSE first, then SHELF_AREA and TRANSIT (the ledger's order).</summary>
    Task LockVariantBalancesAsync(int variantId, CancellationToken ct = default);

    /// <summary>Locks only the WAREHOUSE balance row W(v) (rule G of ADR-049 amendment 1: the per-variant gate, taken BEFORE the variant row). A missing row locks nothing.</summary>
    Task LockWarehouseBalanceAsync(int variantId, CancellationToken ct = default);

    /// <summary>Why a unit change is refused (null = allowed): the variant has stock movements, or is on a DRAFT opening-balance line.</summary>
    Task<string?> UnitChangeBlockerAsync(int variantId, CancellationToken ct = default);

    // ---- attribute values (slice S3) ----

    /// <summary>
    /// Locks the attribute definitions of the category (UPDLOCK, ROWLOCK, ids ascending), then returns them with their options in creation
    /// order. Caller holds the family (and variant) lock. The locks serialise value writes against type changes and option removal.
    /// </summary>
    Task<IReadOnlyList<AttributeRule>> LockCategoryRulesAsync(int categoryId, CancellationToken ct = default);

    /// <summary>The definition ids the variant currently has a value for.</summary>
    Task<IReadOnlySet<int>> GetValueDefinitionIdsAsync(int variantId, CancellationToken ct = default);

    /// <summary>Replaces the complete value set of the variant with the (validated) <paramref name="values"/>. Caller holds the variant and definition locks.</summary>
    Task ReplaceAttributeValuesAsync(int variantId, IReadOnlyList<AttributeValueInput> values, CancellationToken ct = default);

    /// <summary>True when any variant of the family has an attribute value (A2). Caller holds the family lock.</summary>
    Task<bool> FamilyHasAttributeValuesAsync(int productFamilyId, CancellationToken ct = default);

    // ---- writes ----
    void Add(Brand brand);
    void Add(ProductFamily family);
    void Add(ProductVariant variant);

    /// <summary>Flushes the tracked changes. Unique-index violations of the catalog become <see cref="CatalogSave.Duplicate"/>.</summary>
    Task<CatalogSave> SaveAsync(CancellationToken ct = default);

    /// <summary>Adds (and flushes) the three zero balance rows of a new variant in the caller's transaction (closes ADR-042 D-3).</summary>
    Task AddZeroBalancesAsync(int variantId, CancellationToken ct = default);

    /// <summary>Touches the variant row so its rowversion (the variant-wide ETag) changes, then returns the new tag.</summary>
    Task<EntityTag> BumpVariantAsync(int variantId, CancellationToken ct = default);

    /// <summary>The ETag of a tracked, saved entity (Brand, ProductFamily, ProductVariant).</summary>
    EntityTag TagOf(object entity);

    // ---- reads ----
    Task<FamilyView?> GetFamilyAsync(int productFamilyId, CancellationToken ct = default);
    Task<EntityTag?> GetVariantTagAsync(int variantId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<int, EntityTag>> GetBrandTagsAsync(IReadOnlyCollection<int> brandIds, CancellationToken ct = default);
}
