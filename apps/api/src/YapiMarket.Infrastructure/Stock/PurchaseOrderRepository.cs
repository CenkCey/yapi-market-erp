using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Write-side store of purchase orders (ADR-050 S3). Lock order of the handlers: PO header (close only) -> idempotency applock -> W(v) ascending -> V(v) ascending -> request rows ->
/// supplier and mapping rows -> PO lines. Row locks are <c>UPDLOCK, ROWLOCK</c> followed by a tracked load, so the ETag the caller compares is the one of the locked, current row.
/// A purchase order is never deleted; its lines only gain <c>ClosedQuantity</c> (and, from slice S4, <c>ReceivedQuantity</c>).
/// </summary>
public sealed class PurchaseOrderRepository : IPurchaseOrderRepository, IGoodsReceiptRepository
{
    private readonly YapiMarketDbContext _db;

    public PurchaseOrderRepository(YapiMarketDbContext db) => _db = db;

    public Task<bool> ExistsAsync(long purchaseOrderId, CancellationToken cancellationToken = default) =>
        _db.PurchaseOrders.AsNoTracking().AnyAsync(o => o.Id == purchaseOrderId, cancellationToken);

    public async Task<IReadOnlyDictionary<long, int>> GetRequestVariantIdsAsync(IReadOnlyCollection<long> requestIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestIds);
        return await _db.ProcurementRequests.AsNoTracking().Where(r => requestIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.VariantId, cancellationToken);
    }

    public async Task<IReadOnlyList<int>> GetLineVariantIdsAsync(long purchaseOrderId, CancellationToken cancellationToken = default) =>
        await _db.PurchaseOrderLines.AsNoTracking().Where(l => l.PurchaseOrderId == purchaseOrderId).Select(l => l.VariantId).Distinct().OrderBy(v => v).ToListAsync(cancellationToken);

    public async Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        await _db.Database
            .SqlQuery<int>($"SELECT [VariantId] AS [Value] FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId} AND [LocationId] = {StockLocationIds.Warehouse}")
            .ToListAsync(cancellationToken);
    }

    public Task<bool> IsVariantActiveAsync(int variantId, CancellationToken cancellationToken = default) =>
        _db.ProductVariants.AsNoTracking().Where(v => v.Id == variantId).Select(v => v.IsActive).SingleAsync(cancellationToken);

    public async Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        await _db.Database
            .SqlQuery<int>($"SELECT [VariantId] AS [Value] FROM [dbo].[ProductVariants] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId}")
            .ToListAsync(cancellationToken);
    }

    public async Task<PurchaseOrderRecord?> GetForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [PurchaseOrderId] AS [Value] FROM [dbo].[PurchaseOrders] WITH (UPDLOCK, ROWLOCK) WHERE [PurchaseOrderId] = {purchaseOrderId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // A stale tracked copy must not be returned instead of the locked, current state.
        if (_db.ChangeTracker.Entries<PurchaseOrderRow>().FirstOrDefault(e => e.Entity.Id == purchaseOrderId) is { } tracked)
        {
            tracked.State = EntityState.Detached;
        }

        var row = await _db.PurchaseOrders.AsTracking().SingleAsync(o => o.Id == purchaseOrderId, cancellationToken);
        return new PurchaseOrderRecord(row.Id, row.SupplierId, ParseStatus(row.Status), EntityTag.FromRowVersion(row.RowVersion));
    }

    public async Task<IReadOnlyList<PurchaseOrderLineRecord>> GetLinesForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        await _db.Database
            .SqlQuery<long>($"SELECT [PurchaseOrderLineId] AS [Value] FROM [dbo].[PurchaseOrderLines] WITH (UPDLOCK, ROWLOCK) WHERE [PurchaseOrderId] = {purchaseOrderId} ORDER BY [PurchaseOrderLineId]")
            .ToListAsync(cancellationToken);
        foreach (var tracked in _db.ChangeTracker.Entries<PurchaseOrderLineRow>().Where(e => e.Entity.PurchaseOrderId == purchaseOrderId).ToList())
        {
            tracked.State = EntityState.Detached;
        }

        var rows = await _db.PurchaseOrderLines.AsTracking().Where(l => l.PurchaseOrderId == purchaseOrderId).OrderBy(l => l.Id).ToListAsync(cancellationToken);
        return rows.Select(l => new PurchaseOrderLineRecord(l.Id, l.VariantId, l.OrderedQuantity, l.ReceivedQuantity, l.ClosedQuantity)).ToList();
    }

    public async Task<(long PurchaseOrderId, EntityTag ETag)> AddAsync(int supplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var row = new PurchaseOrderRow { SupplierId = supplierId, Status = PurchaseOrderRow.StatusSubmitted, CreatedAt = at, CreatedByUserId = actorUserId };
        _db.PurchaseOrders.Add(row);
        await _db.SaveChangesAsync(cancellationToken);
        return (row.Id, EntityTag.FromRowVersion(row.RowVersion));
    }

    public async Task AddLinesAsync(long purchaseOrderId, IReadOnlyList<NewPurchaseOrderLine> lines, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lines);
        _db.PurchaseOrderLines.AddRange(lines.Select(l => new PurchaseOrderLineRow
        {
            PurchaseOrderId = purchaseOrderId,
            VariantId = l.VariantId,
            ProcurementRequestId = l.ProcurementRequestId,
            OrderedQuantity = l.Ordered,
            ReceivedQuantity = Quantity.Zero,
            ClosedQuantity = Quantity.Zero,
        }));
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<EntityTag> SaveClosedAsync(
        long purchaseOrderId, PurchaseOrderStatus status, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var row = await _db.PurchaseOrders.FindAsync([purchaseOrderId], cancellationToken)
            ?? throw new InvalidOperationException("The purchase order must be loaded with GetForUpdateAsync before it is saved.");
        var lines = _db.ChangeTracker.Entries<PurchaseOrderLineRow>().Where(e => e.Entity.PurchaseOrderId == purchaseOrderId).Select(e => e.Entity).ToList();
        if (lines.Count == 0)
        {
            throw new InvalidOperationException("The purchase order lines must be loaded with GetLinesForUpdateAsync before the order is closed."); // else Incoming would never fall
        }

        foreach (var line in lines)
        {
            line.ClosedQuantity = line.OrderedQuantity - line.ReceivedQuantity; // everything not received stops being incoming
        }

        row.Status = PurchaseOrderStatuses.ToWire(status);
        row.ClosedAt = at < row.CreatedAt ? row.CreatedAt : at; // the CHECK requires ClosedAt >= CreatedAt
        row.ClosedByUserId = actorUserId;
        row.CloseReason = reason;
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(row.RowVersion);
    }

    public async Task<EntityTag> SaveShipmentAsync(long purchaseOrderId, string shipmentStatus, DateOnly? expectedDeliveryDate, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        var row = await _db.PurchaseOrders.FindAsync([purchaseOrderId], cancellationToken)
            ?? throw new InvalidOperationException("The purchase order must be loaded with GetForUpdateAsync before it is saved.");
        row.ShipmentStatus = shipmentStatus;
        row.ExpectedDeliveryDate = expectedDeliveryDate;
        _db.Entry(row).Property(r => r.ShipmentStatus).IsModified = true; // always UPDATE the header: the ETag must change with every shipment edit
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(row.RowVersion);
    }

    public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default) =>
        _db.ProductVariants.AsNoTracking().Where(v => v.Id == variantId).Select(v => v.Unit.AllowsFractionalQuantity).SingleAsync(cancellationToken);

    public async Task<StoredGoodsReceipt> AddAsync(
        long purchaseOrderId, Guid actorUserId, string? note, DateTimeOffset at, IReadOnlyList<NewGoodsReceiptLine> lines, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lines);
        RequireTransaction();
        var receipt = new GoodsReceiptRow { PurchaseOrderId = purchaseOrderId, ReceivedAt = at, ReceivedByUserId = actorUserId, Note = note };
        _db.GoodsReceipts.Add(receipt);
        await _db.SaveChangesAsync(cancellationToken);

        var rows = lines.Select(l => new GoodsReceiptLineRow
        {
            GoodsReceiptId = receipt.Id,
            PurchaseOrderLineId = l.PurchaseOrderLineId,
            AcceptedQuantity = l.Accepted,
            RejectedQuantity = l.Rejected,
            RejectReason = l.RejectReason,
        }).ToList();
        _db.GoodsReceiptLines.AddRange(rows);
        await _db.SaveChangesAsync(cancellationToken);
        return new StoredGoodsReceipt(receipt.Id, rows.ToDictionary(r => r.PurchaseOrderLineId, r => r.Id));
    }

    public async Task<EntityTag> SaveReceivedAsync(
        long purchaseOrderId, IReadOnlyDictionary<long, Quantity> acceptedByLineId, PurchaseOrderStatus status, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(acceptedByLineId);
        RequireTransaction();
        var row = await _db.PurchaseOrders.FindAsync([purchaseOrderId], cancellationToken)
            ?? throw new InvalidOperationException("The purchase order must be loaded with GetForUpdateAsync before it is saved.");
        var lines = _db.ChangeTracker.Entries<PurchaseOrderLineRow>().Where(e => e.Entity.PurchaseOrderId == purchaseOrderId).Select(e => e.Entity).ToList();
        if (lines.Count == 0)
        {
            throw new InvalidOperationException("The purchase order lines must be loaded with GetLinesForUpdateAsync before a receipt is saved.");
        }

        foreach (var line in lines.Where(l => acceptedByLineId.ContainsKey(l.Id)))
        {
            line.ReceivedQuantity += acceptedByLineId[line.Id];
        }

        row.Status = PurchaseOrderStatuses.ToWire(status);
        if (status == PurchaseOrderStatus.Completed)
        {
            row.ClosedAt = at < row.CreatedAt ? row.CreatedAt : at; // the CHECK requires ClosedAt >= CreatedAt
            row.ClosedByUserId = actorUserId;
        }

        _db.Entry(row).Property(r => r.Status).IsModified = true; // always UPDATE the header: the ETag must change with every receipt (D1)
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(row.RowVersion);
    }

    private static PurchaseOrderStatus ParseStatus(string wire) =>
        PurchaseOrderStatuses.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored purchase order status '{wire}'.");

    private void RequireTransaction()
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Row locks require an active transaction owned by the caller (the lock lives until it ends).");
        }
    }
}

/// <summary>EF Core implementation of the purchase order read port (<c>Stock.Read</c>): AsNoTracking projections, one statement per read, sorting and paging in SQL, no locks (RCSI, ADR-011).</summary>
public sealed class PurchaseOrderReadQueries : IPurchaseOrderReadQueries
{
    private readonly YapiMarketDbContext _db;

    public PurchaseOrderReadQueries(YapiMarketDbContext db) => _db = db;

    public async Task<PurchaseOrderDetail?> GetAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
    {
        // ONE statement (header + supplier + user names + lines with variant data), so the ETag and the lines come from the same snapshot.
        var doc = await _db.PurchaseOrders.AsNoTracking().Where(o => o.Id == purchaseOrderId)
            .Select(o => new
            {
                Order = o,
                Supplier = _db.Set<Supplier>().Where(s => s.Id == o.SupplierId).Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).First(),
                CreatedByName = _db.Users.Where(u => u.Id == o.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                ClosedByName = _db.Users.Where(u => u.Id == o.ClosedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                Lines = _db.PurchaseOrderLines.Where(l => l.PurchaseOrderId == o.Id).OrderBy(l => l.Id)
                    .Select(l => new
                    {
                        l.Id, l.VariantId, l.ProcurementRequestId, l.OrderedQuantity, l.ReceivedQuantity, l.ClosedQuantity,
                        Variant = _db.ProductVariants.Where(v => v.Id == l.VariantId)
                            .Select(v => new { v.Sku, FamilyName = v.ProductFamily.Name, UnitId = v.Unit.Id, UnitCode = v.Unit.Code, UnitName = v.Unit.Name, v.Unit.AllowsFractionalQuantity })
                            .First(),
                    }).ToList(),
            }).SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return null;
        }

        var o = doc.Order;
        return new PurchaseOrderDetail(
            o.Id, new SupplierSummary(doc.Supplier.Id, doc.Supplier.Code, doc.Supplier.Name, doc.Supplier.IsActive), ParseStatus(o.Status),
            doc.Lines.Select(l => new PurchaseOrderLineView(
                l.Id, l.VariantId, l.Variant.Sku, l.Variant.FamilyName, new StockUnitSummary(l.Variant.UnitId, l.Variant.UnitCode, l.Variant.UnitName, l.Variant.AllowsFractionalQuantity),
                l.ProcurementRequestId, l.OrderedQuantity, l.ReceivedQuantity, l.ClosedQuantity)).ToList(),
            o.CreatedAt, new UserSummary(o.CreatedByUserId, doc.CreatedByName ?? string.Empty),
            o.ClosedAt, o.ClosedByUserId is Guid cb ? new UserSummary(cb, doc.ClosedByName ?? string.Empty) : null, o.CloseReason, EntityTag.FromRowVersion(o.RowVersion),
            o.ShipmentStatus, o.ExpectedDeliveryDate);
    }

    public async Task<PagedResult<PurchaseOrderListItem>> ListAsync(PurchaseOrderListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<PurchaseOrderRow> q = _db.PurchaseOrders.AsNoTracking();
        if (query.Statuses.Count > 0)
        {
            var statuses = query.Statuses.Select(PurchaseOrderStatuses.ToWire).ToArray();
            q = q.Where(o => statuses.Contains(o.Status));
        }

        if (query.SupplierId is int supplierId)
        {
            q = q.Where(o => o.SupplierId == supplierId);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<PurchaseOrderRow> ordered = query.Sort.Field switch
        {
            PurchaseOrderSortField.PurchaseOrderId => desc ? q.OrderByDescending(o => o.Id) : q.OrderBy(o => o.Id),
            // Status sorts by its stored wire text.
            PurchaseOrderSortField.Status => (desc ? q.OrderByDescending(o => o.Status) : q.OrderBy(o => o.Status)).ThenBy(o => o.Id),
            _ => (desc ? q.OrderByDescending(o => o.CreatedAt) : q.OrderBy(o => o.CreatedAt)).ThenBy(o => o.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<PurchaseOrderListItem>(Array.Empty<PurchaseOrderListItem>(), total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(o => new
            {
                o.Id, o.Status, o.CreatedAt, o.CreatedByUserId, o.ClosedAt, o.RowVersion, o.ShipmentStatus, o.ExpectedDeliveryDate,
                Supplier = _db.Set<Supplier>().Where(s => s.Id == o.SupplierId).Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).First(),
                CreatedByName = _db.Users.Where(u => u.Id == o.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                LineCount = _db.PurchaseOrderLines.Count(l => l.PurchaseOrderId == o.Id),
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r => new PurchaseOrderListItem(
            r.Id, new SupplierSummary(r.Supplier.Id, r.Supplier.Code, r.Supplier.Name, r.Supplier.IsActive), ParseStatus(r.Status), r.LineCount, r.CreatedAt,
            new UserSummary(r.CreatedByUserId, r.CreatedByName ?? string.Empty), r.ClosedAt, EntityTag.FromRowVersion(r.RowVersion), r.ShipmentStatus, r.ExpectedDeliveryDate)).ToList();
        return new PagedResult<PurchaseOrderListItem>(items, total, query.Page, query.PageSize);
    }

    private static PurchaseOrderStatus ParseStatus(string wire) =>
        PurchaseOrderStatuses.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored purchase order status '{wire}'.");
}
