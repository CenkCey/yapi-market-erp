using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// EF Core implementation of the stock count read port (<c>Stock.Read</c>). AsNoTracking projections, sorting and paging in SQL, a stable tiebreaker on StockCountId, no locks
/// (READ_COMMITTED_SNAPSHOT, ADR-011). Same shape as <see cref="SaleReadQueries"/>.
/// </summary>
public sealed class StockCountReadQueries : IStockCountReadQueries
{
    private readonly YapiMarketDbContext _db;

    public StockCountReadQueries(YapiMarketDbContext db) => _db = db;

    public async Task<StockCountDetail?> GetStockCountAsync(long stockCountId, CancellationToken cancellationToken = default)
    {
        // ONE statement (count + lines + display names) so the ETag and the lines come from the same snapshot.
        var doc = await _db.Set<StockCount>().AsNoTracking()
            .Where(c => c.Id == stockCountId)
            .Select(c => new
            {
                c.Id,
                c.Status,
                c.CreatedAt,
                c.CreatedByUserId,
                CreatedByName = _db.Users.Where(u => u.Id == c.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                c.ClosedAt,
                c.ClosedByUserId,
                ClosedByName = _db.Users.Where(u => u.Id == c.ClosedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                c.RowVersion,
                Lines = (from l in c.Lines
                         join v in _db.ProductVariants on l.VariantId equals v.Id
                         orderby l.Id
                         select new StockCountLineView(
                             l.Id, l.VariantId, v.Sku, v.ProductFamily.Name,
                             new StockUnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
                             v.IsActive, l.Location, l.SystemQuantity, l.CountedQuantity, l.Reason, l.Note)).ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return null;
        }

        return new StockCountDetail(
            doc.Id,
            doc.Status,
            doc.Lines.OrderBy(l => l.LineId).ToList(),
            doc.CreatedAt,
            new UserSummary(doc.CreatedByUserId, doc.CreatedByName ?? string.Empty),
            doc.ClosedAt,
            doc.ClosedByUserId is Guid closedBy ? new UserSummary(closedBy, doc.ClosedByName ?? string.Empty) : null,
            EntityTag.FromRowVersion(doc.RowVersion));
    }

    public async Task<PagedResult<StockCountListItem>> ListStockCountsAsync(StockCountListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<StockCount> q = _db.Set<StockCount>().AsNoTracking();
        if (query.Status is StockCountStatus status)
        {
            q = q.Where(c => c.Status == status);
        }

        if (query.CreatedByUserId is Guid creator)
        {
            q = q.Where(c => c.CreatedByUserId == creator);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<StockCount> ordered = query.Sort.Field switch
        {
            StockCountSortField.StockCountId => desc ? q.OrderByDescending(c => c.Id) : q.OrderBy(c => c.Id),
            // Status sorts by its stored wire text.
            StockCountSortField.Status => (desc ? q.OrderByDescending(c => c.Status) : q.OrderBy(c => c.Status)).ThenBy(c => c.Id),
            _ => (desc ? q.OrderByDescending(c => c.CreatedAt) : q.OrderBy(c => c.CreatedAt)).ThenBy(c => c.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<StockCountListItem>(Array.Empty<StockCountListItem>(), total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(c => new
            {
                c.Id,
                c.Status,
                LineCount = c.Lines.Count,
                c.CreatedAt,
                c.CreatedByUserId,
                CreatedByName = _db.Users.Where(u => u.Id == c.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                c.ClosedAt,
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r => new StockCountListItem(
            r.Id, r.Status, r.LineCount, r.CreatedAt, new UserSummary(r.CreatedByUserId, r.CreatedByName ?? string.Empty), r.ClosedAt)).ToList();
        return new PagedResult<StockCountListItem>(items, total, query.Page, query.PageSize);
    }
}
