using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// EF Core implementation of the sale read port (<c>Stock.Read</c>). AsNoTracking projections, sorting and paging in SQL, a stable tiebreaker on SaleId, no locks
/// (READ_COMMITTED_SNAPSHOT, ADR-011).
/// </summary>
public sealed class SaleReadQueries : ISaleReadQueries
{
    private readonly YapiMarketDbContext _db;

    public SaleReadQueries(YapiMarketDbContext db) => _db = db;

    public async Task<SaleDetail?> GetSaleAsync(long saleId, CancellationToken cancellationToken = default)
    {
        // ONE statement (sale + lines + display names) so the ETag and the lines come from the same snapshot.
        var doc = await _db.Set<Sale>().AsNoTracking()
            .Where(s => s.Id == saleId)
            .Select(s => new
            {
                s.Id,
                s.Status,
                s.CreatedAt,
                s.CreatedByUserId,
                CreatedByName = _db.Users.Where(u => u.Id == s.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                s.CancelledAt,
                s.CancelledByUserId,
                CancelledByName = _db.Users.Where(u => u.Id == s.CancelledByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                s.CancelReason,
                s.RowVersion,
                Lines = (from l in s.Lines
                         join v in _db.ProductVariants on l.VariantId equals v.Id
                         orderby l.Id
                         select new SaleLineView(
                             l.Id, l.VariantId, v.Sku, v.ProductFamily.Name,
                             new StockUnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
                             v.IsActive, l.Quantity, l.UnitPrice)).ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return null;
        }

        return new SaleDetail(
            doc.Id,
            doc.Status,
            doc.Lines.OrderBy(l => l.LineId).ToList(),
            doc.CreatedAt,
            new UserSummary(doc.CreatedByUserId, doc.CreatedByName ?? string.Empty),
            doc.CancelledAt,
            doc.CancelledByUserId is Guid cancelledBy ? new UserSummary(cancelledBy, doc.CancelledByName ?? string.Empty) : null,
            doc.CancelReason,
            EntityTag.FromRowVersion(doc.RowVersion));
    }

    public async Task<PagedResult<SaleListItem>> ListSalesAsync(SaleListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<Sale> q = _db.Set<Sale>().AsNoTracking();
        if (query.Status is SaleStatus status)
        {
            q = q.Where(s => s.Status == status);
        }

        if (query.CreatedFromUtc is { } createdFrom)
        {
            q = q.Where(s => s.CreatedAt >= createdFrom);
        }

        if (query.CreatedToUtc is { } createdTo)
        {
            q = q.Where(s => s.CreatedAt < createdTo);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<Sale> ordered = query.Sort.Field switch
        {
            SaleSortField.SaleId => desc ? q.OrderByDescending(s => s.Id) : q.OrderBy(s => s.Id),
            // Status sorts by its stored wire text (CANCELLED < COMPLETED).
            SaleSortField.Status => (desc ? q.OrderByDescending(s => s.Status) : q.OrderBy(s => s.Status)).ThenBy(s => s.Id),
            _ => (desc ? q.OrderByDescending(s => s.CreatedAt) : q.OrderBy(s => s.CreatedAt)).ThenBy(s => s.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<SaleListItem>(Array.Empty<SaleListItem>(), total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(s => new
            {
                s.Id,
                s.Status,
                LineCount = s.Lines.Count,
                s.CreatedAt,
                s.CreatedByUserId,
                CreatedByName = _db.Users.Where(u => u.Id == s.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                s.CancelledAt,
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r => new SaleListItem(
            r.Id, r.Status, r.LineCount, r.CreatedAt, new UserSummary(r.CreatedByUserId, r.CreatedByName ?? string.Empty), r.CancelledAt)).ToList();
        return new PagedResult<SaleListItem>(items, total, query.Page, query.PageSize);
    }
}
