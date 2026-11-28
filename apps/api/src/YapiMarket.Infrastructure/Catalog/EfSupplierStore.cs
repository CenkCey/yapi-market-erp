using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Catalog;

/// <summary>EF Core implementation of <see cref="ISupplierStore"/> (ADR-050 S1). Lock technique as in <see cref="EfCatalogShelfStore"/> (<c>UPDLOCK, ROWLOCK</c>, then a tracked load).</summary>
public sealed class EfSupplierStore(YapiMarketDbContext db) : ISupplierStore
{
    /// <summary>Index whose violation (2601/2627) is 409 DUPLICATE_VALUE.</summary>
    private const string CodeIndex = "IX_Suppliers_Code";

    public Task<bool> SupplierExistsAsync(int supplierId, CancellationToken ct = default) => db.Set<Supplier>().AsNoTracking().AnyAsync(x => x.Id == supplierId, ct);

    public Task<bool> CodeTakenAsync(string code, int exceptSupplierId, CancellationToken ct = default) =>
        db.Set<Supplier>().AsNoTracking().AnyAsync(x => x.Code == code && x.Id != exceptSupplierId, ct); // column collation decides case

    public async Task<Versioned<Supplier>?> LockSupplierAsync(int supplierId, CancellationToken ct = default)
    {
        RequireTransaction();
        var found = await db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[Suppliers] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {supplierId}").ToListAsync(ct);
        if (found.Count == 0) return null;
        var supplier = await db.Set<Supplier>().AsTracking().SingleAsync(x => x.Id == supplierId, ct);
        return new Versioned<Supplier>(supplier, TagOf(supplier));
    }

    public async Task<IReadOnlyDictionary<int, bool>> LockSuppliersAsync(IReadOnlyCollection<int> supplierIds, CancellationToken ct = default)
    {
        RequireTransaction();
        var result = new Dictionary<int, bool>();
        foreach (var id in supplierIds.Order()) // ids ascending: the lock order
        {
            var rows = await db.Database.SqlQuery<bool>($"SELECT [IsActive] AS [Value] FROM [dbo].[Suppliers] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}").ToListAsync(ct);
            if (rows.Count == 1) result[id] = rows[0];
        }

        return result;
    }

    public async Task<IReadOnlySet<int>> GetMappedSupplierIdsAsync(int variantId, CancellationToken ct = default) =>
        (await db.Set<VariantSupplier>().AsNoTracking().Where(m => m.VariantId == variantId).Select(m => m.SupplierId).ToListAsync(ct)).ToHashSet();

    public async Task ReplaceMappingsAsync(int variantId, IReadOnlyList<VariantSupplierInput> suppliers, CancellationToken ct = default)
    {
        await db.Set<VariantSupplier>().Where(m => m.VariantId == variantId).ExecuteDeleteAsync(ct);
        db.Set<VariantSupplier>().AddRange(suppliers.Select(s => new VariantSupplier(variantId, s.SupplierId, s.IsDefault)));
        await db.SaveChangesAsync(ct);
    }

    public void Add(Supplier supplier) => db.Set<Supplier>().Add(supplier);

    public async Task<CatalogSave> SaveAsync(CancellationToken ct = default)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return CatalogSave.Saved;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql
            && sql.Message.Contains($"'{CodeIndex}'", StringComparison.Ordinal))
        {
            return CatalogSave.Duplicate;
        }
    }

    public EntityTag TagOf(Supplier supplier) =>
        EntityTag.FromRowVersion((byte[]?)db.Entry(supplier).Property("RowVersion").CurrentValue
            ?? throw new InvalidOperationException("The entity has no persisted rowversion."));

    public async Task<SupplierView?> GetAsync(int supplierId, CancellationToken ct = default)
    {
        var row = await db.Set<Supplier>().AsNoTracking().Where(s => s.Id == supplierId).Select(Projection).SingleOrDefaultAsync(ct);
        return row is null ? null : ToView(row);
    }

    public async Task<PagedResult<SupplierView>> ListAsync(SupplierListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<Supplier> q = db.Set<Supplier>().AsNoTracking();
        if (query.IsActive is bool active) q = q.Where(s => s.IsActive == active);

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<Supplier> ordered = query.Sort.Field switch
        {
            SupplierSortField.SupplierId => desc ? q.OrderByDescending(s => s.Id) : q.OrderBy(s => s.Id),
            SupplierSortField.Name => (desc ? q.OrderByDescending(s => s.Name) : q.OrderBy(s => s.Name)).ThenBy(s => s.Id),
            _ => (desc ? q.OrderByDescending(s => s.Code) : q.OrderBy(s => s.Code)).ThenBy(s => s.Id),
        };

        var total = await q.CountAsync(ct);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<SupplierView>([], total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize).Select(Projection).ToListAsync(ct);
        return new PagedResult<SupplierView>(rows.Select(ToView).ToList(), total, query.Page, query.PageSize);
    }

    public async Task<VariantSuppliersView?> ListForVariantAsync(int variantId, CancellationToken ct = default)
    {
        if (!await db.ProductVariants.AsNoTracking().AnyAsync(v => v.Id == variantId, ct)) return null;

        var rows = await db.Set<VariantSupplier>().AsNoTracking().Where(m => m.VariantId == variantId)
            .Join(db.Set<Supplier>().AsNoTracking(), m => m.SupplierId, s => s.Id, (m, s) => new { s.Id, s.Code, s.Name, s.IsActive, m.IsDefault })
            .OrderBy(x => x.Code).ThenBy(x => x.Id).ToListAsync(ct);
        return new VariantSuppliersView(rows.Select(r => new VariantSupplierItem(new SupplierSummary(r.Id, r.Code, r.Name, r.IsActive), r.IsDefault)).ToList());
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Row locks require an active transaction owned by the caller.");
    }

    private static readonly System.Linq.Expressions.Expression<Func<Supplier, SupplierRow>> Projection = s =>
        new SupplierRow(s.Id, s.Code, s.Name, s.ContactName, s.Phone, s.Email, s.Address, s.IsActive, EF.Property<byte[]>(s, "RowVersion"));

    private static SupplierView ToView(SupplierRow r) =>
        new(r.Id, r.Code, r.Name, r.ContactName, r.Phone, r.Email, r.Address, r.IsActive, EntityTag.FromRowVersion(r.RowVersion));

    private sealed record SupplierRow(int Id, string Code, string Name, string? ContactName, string? Phone, string? Email, string? Address, bool IsActive, byte[] RowVersion);
}
