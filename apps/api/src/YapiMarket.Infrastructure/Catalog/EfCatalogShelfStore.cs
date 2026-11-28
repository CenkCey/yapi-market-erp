using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Catalog;

/// <summary>
/// EF Core implementation of <see cref="ICatalogShelfStore"/> (ADR-047 slice S4). Same lock technique as <see cref="EfCatalogWriteStore"/>
/// (<c>UPDLOCK, ROWLOCK</c> statement, then a tracked load). The Shelf and VariantShelfAssignment tables are mapped by the persistence layer
/// (names below are the contract with that mapping); until then the members that touch them fail at runtime.
/// </summary>
public sealed class EfCatalogShelfStore(YapiMarketDbContext db) : ICatalogShelfStore
{
    /// <summary>Index name (the persistence layer must use exactly this) whose violation (2601/2627) is 409 DUPLICATE_VALUE.</summary>
    private const string CodeIndex = "IX_Shelves_Code";

    public Task<bool> ShelfExistsAsync(int shelfId, CancellationToken ct = default) => db.Set<Shelf>().AsNoTracking().AnyAsync(x => x.Id == shelfId, ct);

    public Task<bool> CodeTakenAsync(string code, int exceptShelfId, CancellationToken ct = default) =>
        db.Set<Shelf>().AsNoTracking().AnyAsync(x => x.Code == code && x.Id != exceptShelfId, ct); // column collation decides case

    public async Task<Versioned<Shelf>?> LockShelfAsync(int shelfId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Row locks require an active transaction owned by the caller.");
        var found = await db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [dbo].[Shelves] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {shelfId}").ToListAsync(ct);
        if (found.Count == 0) return null;
        var shelf = await db.Set<Shelf>().AsTracking().SingleAsync(x => x.Id == shelfId, ct);
        return new Versioned<Shelf>(shelf, TagOf(shelf));
    }

    // Runs under the shelf lock; assignment writers lock the shelf too, and variant activation locks it before reading IsActive, so the answer
    // cannot change before the caller commits.
    public Task<bool> HasActiveAssignmentsAsync(int shelfId, CancellationToken ct = default) =>
        db.Set<VariantShelfAssignment>().AsNoTracking().AnyAsync(
            a => a.ShelfId == shelfId && a.EndedAt == null && db.ProductVariants.Any(v => v.Id == a.VariantId && v.IsActive), ct);

    public Task<int?> GetCurrentShelfIdAsync(int variantId, CancellationToken ct = default) =>
        db.Set<VariantShelfAssignment>().AsNoTracking().Where(a => a.VariantId == variantId && a.EndedAt == null)
            .Select(a => (int?)a.ShelfId).SingleOrDefaultAsync(ct);

    public async Task ReplaceAssignmentAsync(int variantId, int? shelfId, DateTimeOffset now, CancellationToken ct = default)
    {
        var open = await db.Set<VariantShelfAssignment>().AsTracking().Where(a => a.VariantId == variantId && a.EndedAt == null).ToListAsync(ct);
        if (open.Count == 1 && open[0].ShelfId == shelfId) return;
        if (open.Count == 0 && shelfId is null) return;

        foreach (var assignment in open) assignment.End(now);
        await db.SaveChangesAsync(ct); // close first: the filtered unique index allows one open row per variant
        if (shelfId is { } id)
        {
            db.Set<VariantShelfAssignment>().Add(new VariantShelfAssignment(variantId, id, now));
            await db.SaveChangesAsync(ct);
        }
    }

    public void Add(Shelf shelf) => db.Set<Shelf>().Add(shelf);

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

    public EntityTag TagOf(Shelf shelf) =>
        EntityTag.FromRowVersion((byte[]?)db.Entry(shelf).Property("RowVersion").CurrentValue
            ?? throw new InvalidOperationException("The entity has no persisted rowversion."));

    public async Task<PagedResult<ShelfView>> ListAsync(ShelfListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<Shelf> q = db.Set<Shelf>().AsNoTracking();
        if (query.IsActive is bool active) q = q.Where(s => s.IsActive == active);

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<Shelf> ordered = query.Sort.Field switch
        {
            ShelfSortField.ShelfId => desc ? q.OrderByDescending(s => s.Id) : q.OrderBy(s => s.Id),
            _ => (desc ? q.OrderByDescending(s => s.Code) : q.OrderBy(s => s.Code)).ThenBy(s => s.Id),
        };

        var total = await q.CountAsync(ct);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<ShelfView>([], total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(s => new { s.Id, s.Code, s.Name, s.IsActive, RowVersion = EF.Property<byte[]>(s, "RowVersion") }).ToListAsync(ct);
        var items = rows.Select(r => new ShelfView(r.Id, r.Code, r.Name, r.IsActive, EntityTag.FromRowVersion(r.RowVersion))).ToList();
        return new PagedResult<ShelfView>(items, total, query.Page, query.PageSize);
    }

    public async Task<IReadOnlyList<ShelfAssignmentView>?> ListAssignmentsAsync(int variantId, CancellationToken ct = default)
    {
        if (!await db.ProductVariants.AsNoTracking().AnyAsync(v => v.Id == variantId, ct)) return null;

        var rows = await db.Set<VariantShelfAssignment>().AsNoTracking().Where(a => a.VariantId == variantId)
            .OrderByDescending(a => a.AssignedAt).ThenByDescending(a => a.Id)
            .Select(a => new { a.Shelf.Id, a.Shelf.Code, a.Shelf.Name, a.Shelf.IsActive, a.AssignedAt, a.EndedAt }).ToListAsync(ct);
        return rows.Select(r => new ShelfAssignmentView(new ShelfSummary(r.Id, r.Code, r.Name, r.IsActive), r.AssignedAt, r.EndedAt)).ToList();
    }
}
