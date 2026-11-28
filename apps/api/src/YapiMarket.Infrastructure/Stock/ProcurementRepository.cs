using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Write-side store of the procurement edits (ADR-050 S2). Lock order: W(v) first (rule G), then the request row, then the supplier row (catalog rows last). The row lock is
/// <c>UPDLOCK, ROWLOCK</c> followed by a tracked load, so the ETag the caller compares is the one of the locked, current row.
/// </summary>
public sealed class ProcurementRepository : IProcurementRepository
{
    private readonly YapiMarketDbContext _db;

    public ProcurementRepository(YapiMarketDbContext db) => _db = db;

    public Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default) =>
        _db.ProcurementRequests.AsNoTracking().AnyAsync(r => r.Id == requestId, cancellationToken);

    public async Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default) =>
        await _db.ProcurementRequests.AsNoTracking().Where(r => r.Id == requestId).Select(r => (int?)r.VariantId).SingleOrDefaultAsync(cancellationToken);

    public async Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        await _db.Database
            .SqlQuery<int>($"SELECT [VariantId] AS [Value] FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId} AND [LocationId] = {StockLocationIds.Warehouse}")
            .ToListAsync(cancellationToken);
    }

    public async Task<ProcurementRecord?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [ProcurementRequestId] AS [Value] FROM [dbo].[ProcurementRequests] WITH (UPDLOCK, ROWLOCK) WHERE [ProcurementRequestId] = {requestId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // A stale tracked copy must not be returned instead of the locked, current state.
        if (_db.ChangeTracker.Entries<ProcurementRequestRow>().FirstOrDefault(e => e.Entity.Id == requestId) is { } tracked)
        {
            tracked.State = EntityState.Detached;
        }

        var row = await _db.ProcurementRequests.AsTracking().SingleAsync(r => r.Id == requestId, cancellationToken);
        return ProcurementStatuses.TryParse(row.Status, out var status)
            ? new ProcurementRecord(row.Id, row.VariantId, status, row.Quantity, row.SupplierId, EntityTag.FromRowVersion(row.RowVersion))
            : throw new InvalidOperationException($"Unknown stored procurement status '{row.Status}'.");
    }

    public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default) =>
        _db.ProductVariants.AsNoTracking().Where(v => v.Id == variantId).Select(v => v.Unit.AllowsFractionalQuantity).SingleAsync(cancellationToken);

    public async Task<SupplierCheck> CheckSupplierAsync(int variantId, int supplierId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        var active = await _db.Database
            .SqlQuery<bool>($"SELECT [IsActive] AS [Value] FROM [dbo].[Suppliers] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {supplierId}")
            .ToListAsync(cancellationToken);
        if (active.Count == 0)
        {
            return SupplierCheck.NotMapped;
        }

        // The mapping row is read under UPDLOCK too (S2 review carry-over): a concurrent replace of the variant's suppliers cannot slip between this check and our commit.
        var mapped = await _db.Database
            .SqlQuery<int>($"SELECT [SupplierId] AS [Value] FROM [dbo].[VariantSuppliers] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId} AND [SupplierId] = {supplierId}")
            .ToListAsync(cancellationToken);
        if (mapped.Count == 0)
        {
            return SupplierCheck.NotMapped;
        }

        return active[0] ? SupplierCheck.Ok : SupplierCheck.Inactive;
    }

    public async Task SaveConvertedAsync(
        long requestId, int supplierId, Quantity ordered, long purchaseOrderId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var row = await LoadAsync(requestId, cancellationToken);
        row.Status = ProcurementRequestRow.StatusConverted;
        row.SupplierId = supplierId;
        row.ConvertedAt = at < row.CreatedAt ? row.CreatedAt : at; // the CHECK requires ConvertedAt >= CreatedAt
        row.ConvertedByUserId = actorUserId;
        var @event = Event(requestId, ProcurementEventType.ConvertedToPo, actorUserId, at, null, ordered);
        @event.NewSupplierId = supplierId;
        @event.PurchaseOrderId = purchaseOrderId;
        _db.ProcurementEvents.Add(@event);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<EntityTag> SaveQuantityAsync(
        long requestId, Quantity oldQuantity, Quantity newQuantity, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var row = await LoadAsync(requestId, cancellationToken);
        row.Quantity = newQuantity;
        _db.ProcurementEvents.Add(Event(requestId, ProcurementEventType.QuantityChanged, actorUserId, at, oldQuantity, newQuantity));
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(row.RowVersion);
    }

    public async Task<EntityTag> SaveSupplierAsync(
        long requestId, int? oldSupplierId, int? newSupplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var row = await LoadAsync(requestId, cancellationToken);
        row.SupplierId = newSupplierId;
        var @event = Event(requestId, ProcurementEventType.SupplierChanged, actorUserId, at);
        @event.OldSupplierId = oldSupplierId;
        @event.NewSupplierId = newSupplierId;
        _db.ProcurementEvents.Add(@event);
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(row.RowVersion);
    }

    public async Task<EntityTag> SaveRejectAsync(long requestId, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var row = await LoadAsync(requestId, cancellationToken);
        row.Status = ProcurementRequestRow.StatusRejected;
        row.RejectedAt = at < row.CreatedAt ? row.CreatedAt : at; // the CHECK requires RejectedAt >= CreatedAt
        row.RejectedByUserId = actorUserId;
        row.RejectReason = reason;
        var @event = Event(requestId, ProcurementEventType.Rejected, actorUserId, at);
        @event.Reason = reason;
        _db.ProcurementEvents.Add(@event);
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(row.RowVersion);
    }

    /// <summary>The tracked, locked row loaded by <see cref="GetForUpdateAsync"/>.</summary>
    private async Task<ProcurementRequestRow> LoadAsync(long requestId, CancellationToken ct) =>
        await _db.ProcurementRequests.FindAsync([requestId], ct)
            ?? throw new InvalidOperationException("The procurement request must be loaded with GetForUpdateAsync before it is saved.");

    private static ProcurementEventRow Event(long requestId, ProcurementEventType type, Guid actor, DateTimeOffset at, Quantity? oldQuantity = null, Quantity? newQuantity = null) => new()
    {
        ProcurementRequestId = requestId,
        Type = ProcurementEventTypes.ToWire(type),
        OldQuantity = oldQuantity,
        NewQuantity = newQuantity,
        ActorUserId = actor,
        OccurredAt = at,
    };

    private void RequireTransaction()
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Row locks require an active transaction owned by the caller (the lock lives until it ends).");
        }
    }
}

/// <summary>EF Core implementation of the procurement read port (<c>Stock.Read</c>): AsNoTracking projections, sorting and paging in SQL, no locks (RCSI, ADR-011).</summary>
public sealed class ProcurementReadQueries : IProcurementReadQueries
{
    private readonly YapiMarketDbContext _db;

    public ProcurementReadQueries(YapiMarketDbContext db) => _db = db;

    public async Task<ProcurementRequestDetail?> GetAsync(long requestId, CancellationToken cancellationToken = default)
    {
        // ONE statement (request + variant + display names + the derived need + events) so the ETag, the suggestion and the events come from the same snapshot.
        var needs = _db.Database.SqlQueryRaw<WarehouseNeedRow>(ProcurementNeedSql.WarehouseNeed);
        var doc = await (
            from r in _db.ProcurementRequests.AsNoTracking().Where(r => r.Id == requestId)
            join v in _db.ProductVariants.AsNoTracking() on r.VariantId equals v.Id
            select new
            {
                Request = r,
                OnHand = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.OnHand).FirstOrDefault(),
                Reserved = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.Reserved).FirstOrDefault(),
                Committed = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.Committed).FirstOrDefault(),
                Incoming = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.Incoming).FirstOrDefault(),
                v.Sku,
                FamilyName = v.ProductFamily.Name,
                v.IsActive,
                UnitId = v.Unit.Id,
                UnitCode = v.Unit.Code,
                UnitName = v.Unit.Name,
                v.Unit.AllowsFractionalQuantity,
                v.WarehouseMinimum,
                v.TargetStock,
                Supplier = _db.Set<Supplier>().Where(s => s.Id == r.SupplierId).Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).FirstOrDefault(),
                ConvertedByName = _db.Users.Where(u => u.Id == r.ConvertedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                RejectedByName = _db.Users.Where(u => u.Id == r.RejectedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                Events = _db.ProcurementEvents.Where(e => e.ProcurementRequestId == r.Id)
                    .OrderBy(e => e.Id)
                    .Select(e => new
                    {
                        e.Id, e.Type, e.OldQuantity, e.NewQuantity, e.Reason, e.PurchaseOrderId, e.ActorUserId, e.OccurredAt,
                        ActorName = _db.Users.Where(u => u.Id == e.ActorUserId).Select(u => u.DisplayName).FirstOrDefault(),
                        OldSupplier = _db.Set<Supplier>().Where(s => s.Id == e.OldSupplierId).Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).FirstOrDefault(),
                        NewSupplier = _db.Set<Supplier>().Where(s => s.Id == e.NewSupplierId).Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).FirstOrDefault(),
                    }).ToList(),
            }).SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return null;
        }

        var req = doc.Request;
        var onHand = Quantity.From(doc.OnHand);
        var reserved = Quantity.From(doc.Reserved);
        var committed = Quantity.From(doc.Committed);
        var incoming = Quantity.From(doc.Incoming);
        var projected = ProcurementRules.Projected(onHand, reserved, committed, incoming);
        var target = doc.TargetStock;
        var need = new ProcurementNeedView(onHand, reserved, committed, incoming, projected, ToQuantity(doc.WarehouseMinimum), ToQuantity(target));
        return new ProcurementRequestDetail(
            req.Id, req.VariantId, doc.Sku, doc.FamilyName, new StockUnitSummary(doc.UnitId, doc.UnitCode, doc.UnitName, doc.AllowsFractionalQuantity), doc.IsActive,
            ParseStatus(req.Status), req.Quantity, ProcurementRules.Suggest(target, projected),
            doc.Supplier is { } s ? new SupplierSummary(s.Id, s.Code, s.Name, s.IsActive) : null,
            ParseTrigger(req.TriggerType), req.TriggerReferenceId, req.ProjectedAtTrigger, req.MinimumAtTrigger, need, req.CreatedAt,
            req.ConvertedAt, req.ConvertedByUserId is Guid cb ? new UserSummary(cb, doc.ConvertedByName ?? string.Empty) : null,
            req.RejectedAt, req.RejectedByUserId is Guid rb ? new UserSummary(rb, doc.RejectedByName ?? string.Empty) : null, req.RejectReason,
            doc.Events.Select(e => new ProcurementEventView(
                e.Id, ParseEvent(e.Type), e.OldQuantity, e.NewQuantity,
                e.OldSupplier is { } o ? new SupplierSummary(o.Id, o.Code, o.Name, o.IsActive) : null,
                e.NewSupplier is { } n ? new SupplierSummary(n.Id, n.Code, n.Name, n.IsActive) : null,
                e.Reason, e.PurchaseOrderId, e.ActorUserId is Guid actor ? new UserSummary(actor, e.ActorName ?? string.Empty) : null, e.OccurredAt)).ToList(),
            EntityTag.FromRowVersion(req.RowVersion));
    }

    public async Task<PagedResult<ProcurementRequestListItem>> ListAsync(ProcurementListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<ProcurementRequestRow> q = _db.ProcurementRequests.AsNoTracking();
        if (query.Statuses.Count > 0)
        {
            var statuses = query.Statuses.Select(ProcurementStatuses.ToWire).ToArray();
            q = q.Where(r => statuses.Contains(r.Status));
        }

        if (query.VariantId is int variantId)
        {
            q = q.Where(r => r.VariantId == variantId);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<ProcurementRequestRow> ordered = query.Sort.Field switch
        {
            ProcurementSortField.RequestId => desc ? q.OrderByDescending(r => r.Id) : q.OrderBy(r => r.Id),
            // Status sorts by its stored wire text.
            ProcurementSortField.Status => (desc ? q.OrderByDescending(r => r.Status) : q.OrderBy(r => r.Status)).ThenBy(r => r.Id),
            _ => (desc ? q.OrderByDescending(r => r.CreatedAt) : q.OrderBy(r => r.CreatedAt)).ThenBy(r => r.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<ProcurementRequestListItem>(Array.Empty<ProcurementRequestListItem>(), total, query.Page, query.PageSize);
        }

        // ONE statement: the page rows, the variants (TargetStock) and the derived need of each (same SQL as the evaluator), so the suggestion never mixes two snapshots (S2 review carry-over).
        var needs = _db.Database.SqlQueryRaw<WarehouseNeedRow>(ProcurementNeedSql.WarehouseNeed);
        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(r => new
            {
                r.Id, r.VariantId, r.Status, r.Quantity, r.TriggerType, r.CreatedAt, r.RowVersion,
                Variant = _db.ProductVariants.Where(v => v.Id == r.VariantId)
                    .Select(v => new { v.Sku, FamilyName = v.ProductFamily.Name, v.IsActive, UnitId = v.Unit.Id, UnitCode = v.Unit.Code, UnitName = v.Unit.Name, v.Unit.AllowsFractionalQuantity, v.TargetStock })
                    .First(),
                OnHand = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.OnHand).FirstOrDefault(),
                Reserved = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.Reserved).FirstOrDefault(),
                Committed = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.Committed).FirstOrDefault(),
                Incoming = needs.Where(n => n.VariantId == r.VariantId).Select(n => n.Incoming).FirstOrDefault(),
                Supplier = _db.Set<Supplier>().Where(s => s.Id == r.SupplierId).Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r =>
        {
            var projected = ProcurementRules.Projected(Quantity.From(r.OnHand), Quantity.From(r.Reserved), Quantity.From(r.Committed), Quantity.From(r.Incoming));
            return new ProcurementRequestListItem(
                r.Id, r.VariantId, r.Variant.Sku, r.Variant.FamilyName,
                new StockUnitSummary(r.Variant.UnitId, r.Variant.UnitCode, r.Variant.UnitName, r.Variant.AllowsFractionalQuantity), r.Variant.IsActive,
                ParseStatus(r.Status), r.Quantity, ProcurementRules.Suggest(r.Variant.TargetStock, projected),
                r.Supplier is { } s ? new SupplierSummary(s.Id, s.Code, s.Name, s.IsActive) : null, ParseTrigger(r.TriggerType), r.CreatedAt, EntityTag.FromRowVersion(r.RowVersion));
        }).ToList();
        return new PagedResult<ProcurementRequestListItem>(items, total, query.Page, query.PageSize);
    }

    private static Quantity? ToQuantity(decimal? value) => value is { } v ? Quantity.From(v) : null;

    private static ProcurementStatus ParseStatus(string wire) =>
        ProcurementStatuses.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored procurement status '{wire}'.");

    private static ReplenishmentTriggerType ParseTrigger(string wire) =>
        ReplenishmentTriggerTypes.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored procurement trigger type '{wire}'.");

    private static ProcurementEventType ParseEvent(string wire) =>
        ProcurementEventTypes.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored procurement event type '{wire}'.");
}
