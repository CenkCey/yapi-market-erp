using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// EF Core implementation of the stock read port (permission <c>Stock.Read</c>). AsNoTracking projections, sorting and paging in SQL,
/// a stable tiebreaker on the resource id, no locks: under READ_COMMITTED_SNAPSHOT a reader is never blocked by a writer and each
/// statement sees one consistent committed snapshot (ADR-011). Quantities are summed/ordered through a keyless decimal projection of
/// <c>StockBalances</c> (<see cref="StockBalanceReadRow"/>); the value-converted <see cref="Quantity"/> cannot be aggregated in SQL.
/// </summary>
public sealed class StockReadQueries : IStockReadQueries
{
    private readonly YapiMarketDbContext _db;

    public StockReadQueries(YapiMarketDbContext db) => _db = db;

    private IQueryable<StockBalanceReadRow> BalanceRows => _db.Set<StockBalanceReadRow>().AsNoTracking();

    public async Task<PagedResult<StockBalanceItem>> GetBalancesAsync(StockBalanceQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<ProductVariant> q = _db.ProductVariants.AsNoTracking();
        if (query.CategoryId is int categoryId)
        {
            q = q.Where(v => v.ProductFamily.CategoryId == categoryId);
        }

        if (query.IsActive is bool active)
        {
            q = q.Where(v => v.IsActive == active);
        }

        if (query.BelowMinimum is { } below)
        {
            // ADR-051: the same id set the dashboard counts; implies active variants (the shared query only returns active ones).
            var criticalIds = await CriticalStockQuery.CriticalVariantIdsAsync(_db, below, cancellationToken);
            q = q.Where(v => criticalIds.Contains(v.Id));
        }

        var rows = BalanceRows;
        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<ProductVariant> ordered = query.Sort.Field switch
        {
            StockBalanceSortField.Sku => (desc ? q.OrderByDescending(v => v.Sku) : q.OrderBy(v => v.Sku)).ThenBy(v => v.Id),
            StockBalanceSortField.ProductFamilyName => (desc ? q.OrderByDescending(v => v.ProductFamily.Name) : q.OrderBy(v => v.ProductFamily.Name)).ThenBy(v => v.Id),
            StockBalanceSortField.ShelfOnHand => (desc
                ? q.OrderByDescending(v => rows.Where(r => r.VariantId == v.Id && r.LocationId == StockLocationIds.ShelfArea).Sum(r => r.OnHand))
                : q.OrderBy(v => rows.Where(r => r.VariantId == v.Id && r.LocationId == StockLocationIds.ShelfArea).Sum(r => r.OnHand))).ThenBy(v => v.Id),
            StockBalanceSortField.WarehouseOnHand => (desc
                ? q.OrderByDescending(v => rows.Where(r => r.VariantId == v.Id && r.LocationId == StockLocationIds.Warehouse).Sum(r => r.OnHand))
                : q.OrderBy(v => rows.Where(r => r.VariantId == v.Id && r.LocationId == StockLocationIds.Warehouse).Sum(r => r.OnHand))).ThenBy(v => v.Id),
            StockBalanceSortField.TotalOnHand => (desc
                ? q.OrderByDescending(v => rows.Where(r => r.VariantId == v.Id).Sum(r => r.OnHand))
                : q.OrderBy(v => rows.Where(r => r.VariantId == v.Id).Sum(r => r.OnHand))).ThenBy(v => v.Id),
            _ => desc ? q.OrderByDescending(v => v.Id) : q.OrderBy(v => v.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<StockBalanceItem>(Array.Empty<StockBalanceItem>(), total, query.Page, query.PageSize);
        }

        var page = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(v => new
            {
                v.Id,
                v.Sku,
                v.IsActive,
                v.ShelfMinimum,
                v.WarehouseMinimum,
                Unit = new StockUnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
                ProductFamily = new ProductFamilySummary(
                    v.ProductFamily.Id,
                    v.ProductFamily.Name,
                    v.ProductFamily.Brand == null ? null : new BrandSummary(v.ProductFamily.Brand.Id, v.ProductFamily.Brand.Name),
                    new CategorySummary(v.ProductFamily.Category.Id, v.ProductFamily.Category.Name)),
            })
            .ToListAsync(cancellationToken);

        var stocks = await StocksAsync(page.Select(p => p.Id).ToArray(), cancellationToken);
        var pageIds = page.Select(p => p.Id).ToArray();
        var needs = (await _db.Database.SqlQueryRaw<WarehouseNeedRow>(ProcurementNeedSql.WarehouseNeed)
            .Where(n => pageIds.Contains(n.VariantId)).ToListAsync(cancellationToken)).ToDictionary(n => n.VariantId);
        var items = page.Select(p =>
        {
            var n = needs.GetValueOrDefault(p.Id) ?? new WarehouseNeedRow { VariantId = p.Id };
            return new StockBalanceItem(
                p.Id, p.Sku, p.IsActive, p.Unit, p.ProductFamily,
                stocks.TryGetValue(p.Id, out var stock) ? stock : BuildStock([]),
                p.ShelfMinimum is { } sm ? Quantity.From(sm) : null,
                p.WarehouseMinimum is { } wm ? Quantity.From(wm) : null,
                ProcurementRules.Projected(Quantity.From(n.OnHand), Quantity.From(n.Reserved), Quantity.From(n.Committed), Quantity.From(n.Incoming)));
        }).ToList();
        return new PagedResult<StockBalanceItem>(items, total, query.Page, query.PageSize);
    }

    public async Task<StockMovementPage> GetMovementsAsync(StockMovementQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<StockMovement> q = _db.StockMovements.AsNoTracking();
        if (query.BeforeMovementId is long before)
        {
            q = q.Where(m => m.Id < before);
        }

        if (query.Filter.VariantId is int variantId)
        {
            q = q.Where(m => m.VariantId == variantId);
        }

        if (query.Filter.Location is StockLocationCode location)
        {
            q = q.Where(m => m.From == location || m.To == location);
        }

        if (query.Filter.MovementType is MovementType type)
        {
            q = q.Where(m => m.Type == type);
        }

        var rows = await (
            from m in q.OrderByDescending(m => m.Id).Take(query.PageSize + 1)
            join v in _db.ProductVariants on m.VariantId equals v.Id
            join u in _db.Users on m.CreatedByUserId equals u.Id
            orderby m.Id descending
            select new StockMovementItem(
                m.Id,
                m.Type,
                m.VariantId,
                v.Sku,
                v.ProductFamily.Name,
                new StockUnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
                m.From,
                m.To,
                m.Quantity,
                m.Reference,
                m.ReversalOfMovementId,
                new UserSummary(u.Id, u.DisplayName),
                m.OccurredAt)).AsNoTracking().ToListAsync(cancellationToken);

        var hasMore = rows.Count > query.PageSize;
        return new StockMovementPage(hasMore ? rows.Take(query.PageSize).ToList() : rows, hasMore);
    }

    public async Task<VariantStock?> GetVariantStockAsync(int variantId, CancellationToken cancellationToken = default)
    {
        // Existence, balances and committed are read in ONE statement (one snapshot, no torn read between the balance rows and the open request).
        var stocks = await StocksAsync([variantId], cancellationToken);
        return stocks.TryGetValue(variantId, out var stock) ? stock : null;
    }

    /// <summary>
    /// One statement for the given variants: each variant row joined to its balance rows, plus ADR-049 D5 <c>committed</c> derived on read (never stored) from the open request
    /// (<c>Quantity - Shipped - Cancelled - Reserved</c>; the filtered unique index allows one open request per variant, none = 0). Unknown variants are absent from the result.
    /// </summary>
    private async Task<Dictionary<int, VariantStock>> StocksAsync(int[] variantIds, CancellationToken cancellationToken)
    {
        var rows = await (
            from v in _db.ProductVariants.AsNoTracking().Where(v => variantIds.Contains(v.Id))
            from r in BalanceRows.Where(r => r.VariantId == v.Id).DefaultIfEmpty()
            select new
            {
                VariantId = v.Id,
                Row = r,
                OpenQuantity = _db.ReplenishmentRequests.Where(o => o.IsOpen && o.VariantId == v.Id).Select(o => (Quantity?)o.Quantity).FirstOrDefault(),
                OpenShipped = _db.ReplenishmentRequests.Where(o => o.IsOpen && o.VariantId == v.Id).Select(o => (Quantity?)o.ShippedQuantity).FirstOrDefault(),
                OpenReserved = _db.ReplenishmentRequests.Where(o => o.IsOpen && o.VariantId == v.Id).Select(o => (Quantity?)o.ReservedQuantity).FirstOrDefault(),
                OpenCancelled = _db.ReplenishmentRequests.Where(o => o.IsOpen && o.VariantId == v.Id).Select(o => (Quantity?)o.CancelledQuantity).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.VariantId).ToDictionary(
            g => g.Key,
            g =>
            {
                var open = g.First();
                var committed = open.OpenQuantity is { } quantity
                    ? quantity.Subtract(open.OpenShipped ?? Quantity.Zero).Subtract(open.OpenCancelled ?? Quantity.Zero).Subtract(open.OpenReserved ?? Quantity.Zero)
                    : Quantity.Zero;
                return BuildStock(g.Where(r => r.Row is not null).Select(r => r.Row!).ToList(), committed);
            });
    }

    public async Task<OpeningBalanceDetail?> GetOpeningBalanceAsync(long openingBalanceId, CancellationToken cancellationToken = default)
    {
        // ONE statement (document + lines + display names) so the ETag and the lines come from the same snapshot.
        var doc = await _db.OpeningBalances.AsNoTracking()
            .Where(d => d.Id == openingBalanceId)
            .Select(d => new
            {
                d.Id,
                d.Status,
                d.CreatedAt,
                d.CreatedByUserId,
                CreatedByName = _db.Users.Where(u => u.Id == d.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                d.PostedAt,
                d.PostedByUserId,
                PostedByName = _db.Users.Where(u => u.Id == d.PostedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                d.CancelledAt,
                d.CancelledByUserId,
                CancelledByName = _db.Users.Where(u => u.Id == d.CancelledByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                d.RowVersion,
                Lines = (from l in d.Lines
                         join v in _db.ProductVariants on l.VariantId equals v.Id
                         orderby l.Id
                         select new OpeningBalanceLineView(
                             l.Id, l.VariantId, v.Sku, v.ProductFamily.Name,
                             new StockUnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity),
                             v.IsActive, l.Location, l.Quantity)).ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return null;
        }

        return new OpeningBalanceDetail(
            doc.Id,
            doc.Status,
            doc.Lines.OrderBy(l => l.LineId).ToList(),
            doc.CreatedAt,
            new UserSummary(doc.CreatedByUserId, doc.CreatedByName ?? string.Empty),
            doc.PostedAt,
            doc.PostedByUserId is Guid postedBy ? new UserSummary(postedBy, doc.PostedByName ?? string.Empty) : null,
            doc.CancelledAt,
            doc.CancelledByUserId is Guid cancelledBy ? new UserSummary(cancelledBy, doc.CancelledByName ?? string.Empty) : null,
            EntityTag.FromRowVersion(doc.RowVersion));
    }

    public async Task<PagedResult<OpeningBalanceListItem>> ListOpeningBalancesAsync(OpeningBalanceListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<OpeningBalance> q = _db.OpeningBalances.AsNoTracking();
        if (query.Status is OpeningBalanceStatus status)
        {
            q = q.Where(d => d.Status == status);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<OpeningBalance> ordered = query.Sort.Field switch
        {
            OpeningBalanceSortField.OpeningBalanceId => desc ? q.OrderByDescending(d => d.Id) : q.OrderBy(d => d.Id),
            // Status sorts by its stored wire text (CANCELLED < DRAFT < POSTED).
            OpeningBalanceSortField.Status => (desc ? q.OrderByDescending(d => d.Status) : q.OrderBy(d => d.Status)).ThenBy(d => d.Id),
            _ => (desc ? q.OrderByDescending(d => d.CreatedAt) : q.OrderBy(d => d.CreatedAt)).ThenBy(d => d.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<OpeningBalanceListItem>(Array.Empty<OpeningBalanceListItem>(), total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(d => new
            {
                d.Id,
                d.Status,
                LineCount = d.Lines.Count,
                d.CreatedAt,
                d.CreatedByUserId,
                CreatedByName = _db.Users.Where(u => u.Id == d.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                d.PostedAt,
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r => new OpeningBalanceListItem(
            r.Id, r.Status, r.LineCount, r.CreatedAt, new UserSummary(r.CreatedByUserId, r.CreatedByName ?? string.Empty), r.PostedAt)).ToList();
        return new PagedResult<OpeningBalanceListItem>(items, total, query.Page, query.PageSize);
    }

    /// <summary>Missing rows (a variant without balance rows) count as zero.</summary>
    private static VariantStock BuildStock(IReadOnlyCollection<StockBalanceReadRow> rows, Quantity committed = default) =>
        VariantStock.Create(
            ToBalance(rows.FirstOrDefault(r => r.LocationId == StockLocationIds.ShelfArea)),
            ToBalance(rows.FirstOrDefault(r => r.LocationId == StockLocationIds.Warehouse)),
            ToBalance(rows.FirstOrDefault(r => r.LocationId == StockLocationIds.Transit)),
            committed);

    private static LocationBalance ToBalance(StockBalanceReadRow? row)
    {
        if (row is null)
        {
            return new LocationBalance(Quantity.Zero, Quantity.Zero, Quantity.Zero);
        }

        var onHand = Quantity.From(row.OnHand);
        var reserved = Quantity.From(row.Reserved);
        return new LocationBalance(onHand, reserved, onHand.Subtract(reserved));
    }
}
