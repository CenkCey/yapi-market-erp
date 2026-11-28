using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

public sealed record AttributeOptionView(int OptionId, string Value, bool IsActive);

/// <summary>An attribute definition with its options (display order) and its ETag (the definition row; option changes bump it).</summary>
public sealed record AttributeDefinitionView(
    int AttributeDefinitionId, int CategoryId, string Key, string Name, AttributeType Type, bool IsRequired,
    IReadOnlyList<AttributeOptionView> Options, EntityTag ETag);

/// <summary>A category with its attribute definitions (creation order) and the ETag of the category row.</summary>
public sealed record CategoryView(int CategoryId, string Name, IReadOnlyList<AttributeDefinitionView> Attributes, EntityTag ETag);

/// <summary>
/// Write-side store of catalog slice S2 (categories, attribute definitions and options; ADR-047). Locking members need the caller's transaction.
/// Locks are only <c>UPDLOCK, ROWLOCK</c> on one row (Category or AttributeDefinition); neither takes a stock or family/variant lock, so the
/// amendment's order (stock, ProductFamily, Variant, AttributeDefinition, Shelf) holds trivially. Implemented over EF Core.
/// </summary>
public interface ICatalogAttributeStore
{
    Task<bool> CategoryExistsAsync(int categoryId, CancellationToken ct = default);
    Task<bool> DefinitionExistsAsync(int attributeDefinitionId, CancellationToken ct = default);

    /// <summary>True when the category already has a definition with this key (database collation decides case).</summary>
    Task<bool> KeyTakenAsync(int categoryId, string key, CancellationToken ct = default);

    Task<Versioned<Category>?> LockCategoryAsync(int categoryId, CancellationToken ct = default);

    /// <summary>Locks the definition row, then loads it tracked together with its options.</summary>
    Task<Versioned<AttributeDefinition>?> LockDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default);

    /// <summary>True when any variant has a value for the definition (needs the S3 value table; false until it exists).</summary>
    Task<bool> DefinitionHasValuesAsync(int attributeDefinitionId, CancellationToken ct = default);

    /// <summary>Ids of the options of the definition that a variant value uses (empty until the S3 value table exists).</summary>
    Task<IReadOnlySet<int>> UsedOptionIdsAsync(int attributeDefinitionId, CancellationToken ct = default);

    void Add(Category category);
    void Add(AttributeDefinition definition);

    /// <summary>Flushes tracked changes. Unique-index violations of the catalog (category name, definition key) become <see cref="CatalogSave.Duplicate"/>.</summary>
    Task<CatalogSave> SaveAsync(CancellationToken ct = default);

    /// <summary>Touches the definition row so its rowversion changes (option rows are children), then returns the new tag.</summary>
    Task<EntityTag> BumpDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default);

    /// <summary>The ETag of a tracked, saved entity (Category, AttributeDefinition).</summary>
    EntityTag TagOf(object entity);

    Task<CategoryView?> GetCategoryAsync(int categoryId, CancellationToken ct = default);
    Task<AttributeDefinitionView?> GetDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default);
}
