using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Catalog;

/// <summary>
/// EF Core implementation of <see cref="ICatalogAttributeStore"/> (ADR-047 slice S2). Same lock technique as <see cref="EfCatalogWriteStore"/>:
/// <c>UPDLOCK, ROWLOCK</c> statement, then a tracked load, so the compared ETag is the one of the locked row. The AttributeDefinition and
/// AttributeOption tables and the Category rowversion are mapped by the persistence layer; until then the members that touch them fail at runtime.
/// </summary>
public sealed class EfCatalogAttributeStore(YapiMarketDbContext db) : ICatalogAttributeStore
{
    /// <summary>Index names (the persistence layer must use exactly these) whose violation (2601/2627) is 409 DUPLICATE_VALUE.</summary>
    private static readonly string[] CatalogUniqueIndexes = ["IX_Categories_Name", "IX_AttributeDefinitions_CategoryId_Key"];

    public Task<bool> CategoryExistsAsync(int categoryId, CancellationToken ct = default) => db.Categories.AsNoTracking().AnyAsync(x => x.Id == categoryId, ct);

    public Task<bool> DefinitionExistsAsync(int attributeDefinitionId, CancellationToken ct = default) =>
        db.Set<AttributeDefinition>().AsNoTracking().AnyAsync(x => x.Id == attributeDefinitionId, ct);

    public Task<bool> KeyTakenAsync(int categoryId, string key, CancellationToken ct = default) =>
        db.Set<AttributeDefinition>().AsNoTracking().AnyAsync(x => x.CategoryId == categoryId && x.Key == key, ct); // collation decides case

    public async Task<Versioned<Category>?> LockCategoryAsync(int categoryId, CancellationToken ct = default)
    {
        if (!await LockAsync(db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[Categories] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {categoryId}"), ct)) return null;
        var category = await db.Categories.AsTracking().SingleAsync(x => x.Id == categoryId, ct);
        return new Versioned<Category>(category, TagOf(category));
    }

    public async Task<Versioned<AttributeDefinition>?> LockDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default)
    {
        if (!await LockAsync(db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[AttributeDefinitions] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {attributeDefinitionId}"), ct)) return null;
        var definition = await db.Set<AttributeDefinition>().AsTracking().Include(x => x.Options).SingleAsync(x => x.Id == attributeDefinitionId, ct);
        return new Versioned<AttributeDefinition>(definition, TagOf(definition));
    }

    private async Task<bool> LockAsync(IQueryable<int> lockQuery, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Row locks require an active transaction owned by the caller.");
        return (await lockQuery.ToListAsync(ct)).Count > 0;
    }

    // Both run under the definition lock; value writers lock the definition rows too, so the answer cannot change before the caller commits.
    public Task<bool> DefinitionHasValuesAsync(int attributeDefinitionId, CancellationToken ct = default) =>
        db.Set<VariantAttributeValue>().AsNoTracking().AnyAsync(v => v.AttributeDefinitionId == attributeDefinitionId, ct);

    public async Task<IReadOnlySet<int>> UsedOptionIdsAsync(int attributeDefinitionId, CancellationToken ct = default) =>
        (await db.Set<VariantAttributeValue>().AsNoTracking().Where(v => v.AttributeDefinitionId == attributeDefinitionId && v.OptionId != null)
            .Select(v => v.OptionId!.Value).Distinct().ToListAsync(ct)).ToHashSet();

    public void Add(Category category) => db.Categories.Add(category);

    public void Add(AttributeDefinition definition) => db.Set<AttributeDefinition>().Add(definition);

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
            return CatalogSave.Duplicate;
        }
    }

    public async Task<EntityTag> BumpDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [dbo].[AttributeDefinitions] SET [Key] = [Key] WHERE [Id] = {attributeDefinitionId}", ct);
        var rowVersion = await db.Set<AttributeDefinition>().AsNoTracking().Where(x => x.Id == attributeDefinitionId)
            .Select(x => EF.Property<byte[]>(x, "RowVersion")).SingleAsync(ct);
        return EntityTag.FromRowVersion(rowVersion);
    }

    public EntityTag TagOf(object entity) =>
        EntityTag.FromRowVersion((byte[]?)db.Entry(entity).Property("RowVersion").CurrentValue
            ?? throw new InvalidOperationException("The entity has no persisted rowversion."));

    public async Task<CategoryView?> GetCategoryAsync(int categoryId, CancellationToken ct = default)
    {
        var row = await db.Categories.AsNoTracking().Where(c => c.Id == categoryId)
            .Select(c => new { c.Id, c.Name, RowVersion = EF.Property<byte[]>(c, "RowVersion") }).SingleOrDefaultAsync(ct);
        if (row is null) return null;

        var definitions = await db.Set<AttributeDefinition>().AsNoTracking().Where(d => d.CategoryId == categoryId).OrderBy(d => d.Id)
            .Select(Project).ToListAsync(ct);
        return new CategoryView(row.Id, row.Name, definitions.Select(ToView).ToList(), EntityTag.FromRowVersion(row.RowVersion));
    }

    public async Task<AttributeDefinitionView?> GetDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default)
    {
        var row = await db.Set<AttributeDefinition>().AsNoTracking().Where(d => d.Id == attributeDefinitionId)
            .Select(Project).SingleOrDefaultAsync(ct);
        return row is null ? null : ToView(row);
    }

    private sealed record Projection(
        int Id, int CategoryId, string Key, string Name, AttributeType Type, bool IsRequired, byte[] RowVersion, List<AttributeOptionView> Options);

    private static readonly System.Linq.Expressions.Expression<Func<AttributeDefinition, Projection>> Project = d => new(
        d.Id, d.CategoryId, d.Key, d.Name, d.Type, d.IsRequired, EF.Property<byte[]>(d, "RowVersion"),
        d.Options.OrderBy(o => o.SortOrder).ThenBy(o => o.Id).Select(o => new AttributeOptionView(o.Id, o.Value, o.IsActive)).ToList());

    private static AttributeDefinitionView ToView(Projection p) =>
        new(p.Id, p.CategoryId, p.Key, p.Name, p.Type, p.IsRequired, p.Options, EntityTag.FromRowVersion(p.RowVersion));
}
