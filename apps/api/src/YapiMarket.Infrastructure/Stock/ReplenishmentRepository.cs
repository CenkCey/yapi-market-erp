using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Write-side store of the replenishment edit and cancel flows (ADR-049 amendment 1, S1). Lock order: W(v) first (rule G), then the request row. The row lock is
/// <c>UPDLOCK, ROWLOCK</c> followed by a tracked load, so the ETag the caller compares is the one of the locked, current row.
/// </summary>
public sealed class ReplenishmentRepository : IReplenishmentRepository
{
    private readonly YapiMarketDbContext _db;

    public ReplenishmentRepository(YapiMarketDbContext db) => _db = db;

    public Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default) =>
        _db.ReplenishmentRequests.AsNoTracking().AnyAsync(r => r.Id == requestId, cancellationToken);

    public async Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default) =>
        await _db.ReplenishmentRequests.AsNoTracking().Where(r => r.Id == requestId).Select(r => (int?)r.VariantId).SingleOrDefaultAsync(cancellationToken);

    public async Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        await _db.Database
            .SqlQuery<int>($"SELECT [VariantId] AS [Value] FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId} AND [LocationId] = {StockLocationIds.Warehouse}")
            .ToListAsync(cancellationToken);
    }

    public async Task<VersionedReplenishmentRequest?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [ReplenishmentRequestId] AS [Value] FROM [dbo].[ReplenishmentRequests] WITH (UPDLOCK, ROWLOCK) WHERE [ReplenishmentRequestId] = {requestId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // A stale tracked copy must not be returned instead of the locked, current state.
        if (_db.ChangeTracker.Entries<ReplenishmentRequest>().FirstOrDefault(e => e.Entity.Id == requestId) is { } tracked)
        {
            tracked.State = EntityState.Detached;
        }

        var request = await _db.ReplenishmentRequests.AsTracking().SingleOrDefaultAsync(r => r.Id == requestId, cancellationToken);
        return request is null ? null : new VersionedReplenishmentRequest(request, EntityTag.FromRowVersion(request.RowVersion));
    }

    public async Task<Quantity> GetWarehouseAvailableAsync(int variantId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Set<StockBalanceReadRow>().AsNoTracking()
            .Where(r => r.VariantId == variantId && r.LocationId == StockLocationIds.Warehouse)
            .Select(r => r.OnHand - r.Reserved)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? Quantity.Zero : Quantity.From(rows[0]);
    }

    public async Task<long> AddShipmentAsync(
        long requestId, int variantId, Quantity quantity, Guid shippedByUserId, DateTimeOffset shippedAt, CancellationToken cancellationToken = default)
    {
        var shipment = new ReplenishmentShipment
        {
            ReplenishmentRequestId = requestId,
            VariantId = variantId,
            Quantity = quantity,
            ShippedAt = shippedAt,
            ShippedByUserId = shippedByUserId,
        };
        _db.ReplenishmentShipments.Add(shipment);
        await _db.SaveChangesAsync(cancellationToken);
        return shipment.Id;
    }

    // ---------- S3: receive, resolve, cancel remainder (ADR-049 amendment 3) ----------

    public Task<bool> ShipmentExistsAsync(long shipmentId, CancellationToken cancellationToken = default) =>
        _db.ReplenishmentShipments.AsNoTracking().AnyAsync(s => s.Id == shipmentId, cancellationToken);

    public async Task<(long RequestId, int VariantId)?> GetShipmentKeysAsync(long shipmentId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.ReplenishmentShipments.AsNoTracking().Where(s => s.Id == shipmentId)
            .Select(s => new { s.ReplenishmentRequestId, s.VariantId }).ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : (rows[0].ReplenishmentRequestId, rows[0].VariantId);
    }

    public async Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        await _db.Database
            .SqlQuery<int>($"SELECT [VariantId] AS [Value] FROM [dbo].[ProductVariants] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {variantId}")
            .ToListAsync(cancellationToken);
    }

    public async Task<ShipmentRecord?> GetShipmentForUpdateAsync(long shipmentId, CancellationToken cancellationToken = default)
    {
        RequireTransaction();
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [ReplenishmentShipmentId] AS [Value] FROM [dbo].[ReplenishmentShipments] WITH (UPDLOCK, ROWLOCK) WHERE [ReplenishmentShipmentId] = {shipmentId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // The statement runs after the lock was granted, so it reads the committed, current row (RCSI).
        var s = await _db.ReplenishmentShipments.AsNoTracking().SingleAsync(x => x.Id == shipmentId, cancellationToken);
        return new ShipmentRecord(s.Id, s.ReplenishmentRequestId, s.VariantId, s.Quantity, s.Status, s.ReceivedQuantity, s.DiscrepancyQuantity, EntityTag.FromRowVersion(s.RowVersion));
    }

    public Task<bool> HasInTransitShipmentAsync(long requestId, long exceptShipmentId, CancellationToken cancellationToken = default) =>
        _db.ReplenishmentShipments.AsNoTracking().AnyAsync(
            s => s.ReplenishmentRequestId == requestId && s.Status == ReplenishmentShipment.StatusInTransit && s.Id != exceptShipmentId, cancellationToken);

    public async Task<EntityTag> SaveReceiptAsync(long shipmentId, ReceiptDecision decision, Guid receivedByUserId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
    {
        var shipment = await _db.ReplenishmentShipments.AsTracking().SingleAsync(s => s.Id == shipmentId, cancellationToken);
        shipment.Status = decision.Status;
        shipment.ReceivedQuantity = decision.Received;
        shipment.DiscrepancyQuantity = decision.Discrepancy;
        shipment.ReceivedAt = receivedAt < shipment.ShippedAt ? shipment.ShippedAt : receivedAt; // the CHECK requires ReceivedAt >= ShippedAt
        shipment.ReceivedByUserId = receivedByUserId;
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(shipment.RowVersion);
    }

    public async Task<EntityTag> SaveResolutionAsync(
        long shipmentId, ShipmentResolution resolution, string reason, Guid resolvedByUserId, DateTimeOffset resolvedAt, CancellationToken cancellationToken = default)
    {
        var shipment = await _db.ReplenishmentShipments.AsTracking().SingleAsync(s => s.Id == shipmentId, cancellationToken);
        shipment.Status = ReplenishmentShipment.StatusResolved;
        shipment.Resolution = ShipmentResolutions.ToWire(resolution);
        shipment.ResolutionReason = reason;
        shipment.ResolvedAt = shipment.ReceivedAt is { } receivedAt && resolvedAt < receivedAt ? receivedAt : resolvedAt; // the CHECK requires ResolvedAt >= ReceivedAt
        shipment.ResolvedByUserId = resolvedByUserId;
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(shipment.RowVersion);
    }

    public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default) =>
        _db.ProductVariants.AsNoTracking().Where(v => v.Id == variantId).Select(v => v.Unit.AllowsFractionalQuantity).SingleAsync(cancellationToken);

    public async Task<EntityTag> SaveAsync(ReplenishmentRequest request, IReadOnlyList<ReplenishmentEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(events);
        if (_db.Entry(request).State == EntityState.Detached)
        {
            throw new InvalidOperationException("The request must be loaded with GetForUpdateAsync by this repository's context before it is saved.");
        }

        _db.ReplenishmentEvents.AddRange(events);
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(request.RowVersion);
    }

    private void RequireTransaction()
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Row locks require an active transaction owned by the caller (the lock lives until it ends).");
        }
    }
}

/// <summary>EF Core implementation of the replenishment read port (<c>Stock.Read</c>): AsNoTracking projections, sorting and paging in SQL, no locks (RCSI, ADR-011).</summary>
public sealed class ReplenishmentReadQueries : IReplenishmentReadQueries
{
    private readonly YapiMarketDbContext _db;

    public ReplenishmentReadQueries(YapiMarketDbContext db) => _db = db;

    public async Task<ReplenishmentRequestDetail?> GetAsync(long requestId, CancellationToken cancellationToken = default)
    {
        // ONE statement (request + variant + display names + events) so the ETag and the events come from the same snapshot.
        var doc = await _db.ReplenishmentRequests.AsNoTracking()
            .Where(r => r.Id == requestId)
            .Select(r => new
            {
                Request = r,
                Variant = _db.ProductVariants.Where(v => v.Id == r.VariantId)
                    .Select(v => new { v.Sku, FamilyName = v.ProductFamily.Name, v.IsActive, UnitId = v.Unit.Id, UnitCode = v.Unit.Code, UnitName = v.Unit.Name, v.Unit.AllowsFractionalQuantity, v.ShelfMinimum })
                    .First(),
                // ADR-049 D9 input: shelf OnHand + in-transit OnHand (ADR-012), summed on the keyless decimal projection.
                ShelfPlusTransit = _db.Set<StockBalanceReadRow>().Where(b => b.VariantId == r.VariantId && (b.LocationId == StockLocationIds.ShelfArea || b.LocationId == StockLocationIds.Transit)).Sum(b => b.OnHand),
                CancelledByName = _db.Users.Where(u => u.Id == r.CancelledByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                PreparedByName = _db.Users.Where(u => u.Id == r.PreparedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                Shipments = _db.ReplenishmentShipments.Where(sh => sh.ReplenishmentRequestId == r.Id)
                    .OrderBy(sh => sh.Id)
                    .Select(sh => new
                    {
                        sh.Id, sh.Quantity, sh.Status, sh.ShippedAt, sh.ShippedByUserId, sh.ReceivedQuantity, sh.DiscrepancyQuantity,
                        ShippedByName = _db.Users.Where(u => u.Id == sh.ShippedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                    }).ToList(),
                Events = _db.ReplenishmentEvents.Where(e => e.ReplenishmentRequestId == r.Id)
                    .OrderBy(e => e.Id)
                    .Select(e => new
                    {
                        e.Id, e.Type, e.OldQuantity, e.NewQuantity, e.ActorUserId, e.OccurredAt, e.Reason, e.ShipmentId,
                        ActorName = _db.Users.Where(u => u.Id == e.ActorUserId).Select(u => u.DisplayName).FirstOrDefault(),
                    }).ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return null;
        }

        var r = doc.Request;
        return new ReplenishmentRequestDetail(
            r.Id, r.VariantId, doc.Variant.Sku, doc.Variant.FamilyName, new StockUnitSummary(doc.Variant.UnitId, doc.Variant.UnitCode, doc.Variant.UnitName, doc.Variant.AllowsFractionalQuantity), doc.Variant.IsActive, r.Status, r.Quantity, r.InitialQuantity,
            r.TriggerType, r.TriggerReferenceId, r.ShelfQuantityAtTrigger, r.ShelfMinimumAtTrigger, r.CreatedAt, r.CancelledAt,
            r.CancelledByUserId is Guid by ? new UserSummary(by, doc.CancelledByName ?? string.Empty) : null,
            r.CancelReason,
            r.ReservedQuantity, r.ShippedQuantity, r.Remaining, r.CancelledQuantity, r.PreparedAt,
            r.PreparedByUserId is Guid preparedBy ? new UserSummary(preparedBy, doc.PreparedByName ?? string.Empty) : null,
            doc.Shipments.Select(sh => new ReplenishmentShipmentView(
                sh.Id, sh.Quantity, sh.Status, sh.ShippedAt, new UserSummary(sh.ShippedByUserId, sh.ShippedByName ?? string.Empty), sh.ReceivedQuantity, sh.DiscrepancyQuantity)).ToList(),
            // ADR-049 D9: CREATED and (variant inactive, or shelf + in transit above the minimum). No minimum set: not flagged.
            r.Status == ReplenishmentStatus.Created && (!doc.Variant.IsActive || (doc.Variant.ShelfMinimum is { } minimum && doc.ShelfPlusTransit > minimum)),
            doc.Events.Select(e => new ReplenishmentEventView(
                e.Id, e.Type, e.OldQuantity, e.NewQuantity,
                e.ActorUserId is Guid actor ? new UserSummary(actor, e.ActorName ?? string.Empty) : null, e.OccurredAt, e.Reason, e.ShipmentId)).ToList(),
            EntityTag.FromRowVersion(r.RowVersion));
    }

    public async Task<PagedResult<ReplenishmentRequestListItem>> ListAsync(ReplenishmentListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<ReplenishmentRequest> q = _db.ReplenishmentRequests.AsNoTracking();
        if (query.Statuses.Count > 0)
        {
            var statuses = query.Statuses.ToArray();
            q = q.Where(r => statuses.Contains(r.Status));
        }

        if (query.VariantId is int variantId)
        {
            q = q.Where(r => r.VariantId == variantId);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<ReplenishmentRequest> ordered = query.Sort.Field switch
        {
            ReplenishmentSortField.RequestId => desc ? q.OrderByDescending(r => r.Id) : q.OrderBy(r => r.Id),
            // Status sorts by its stored wire text.
            ReplenishmentSortField.Status => (desc ? q.OrderByDescending(r => r.Status) : q.OrderBy(r => r.Status)).ThenBy(r => r.Id),
            _ => (desc ? q.OrderByDescending(r => r.CreatedAt) : q.OrderBy(r => r.CreatedAt)).ThenBy(r => r.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<ReplenishmentRequestListItem>(Array.Empty<ReplenishmentRequestListItem>(), total, query.Page, query.PageSize);
        }

        var rows = await ordered.Skip((int)offset).Take(query.PageSize)
            .Select(r => new
            {
                r.Id, r.VariantId, r.Status, r.Quantity, r.TriggerType, r.CreatedAt, r.CancelledAt,
                Variant = _db.ProductVariants.Where(v => v.Id == r.VariantId)
                    .Select(v => new { v.Sku, FamilyName = v.ProductFamily.Name, v.IsActive, UnitId = v.Unit.Id, UnitCode = v.Unit.Code, UnitName = v.Unit.Name, v.Unit.AllowsFractionalQuantity })
                    .First(),
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r => new ReplenishmentRequestListItem(
            r.Id, r.VariantId, r.Variant.Sku, r.Variant.FamilyName, new StockUnitSummary(r.Variant.UnitId, r.Variant.UnitCode, r.Variant.UnitName, r.Variant.AllowsFractionalQuantity), r.Variant.IsActive, r.Status, r.Quantity, r.TriggerType, r.CreatedAt, r.CancelledAt)).ToList();
        return new PagedResult<ReplenishmentRequestListItem>(items, total, query.Page, query.PageSize);
    }

    // ---------- shipments (contract 0.5.11) ----------

    public async Task<ReplenishmentShipmentDetail?> GetShipmentAsync(long shipmentId, CancellationToken cancellationToken = default)
    {
        var rows = await ShipmentRows(_db.ReplenishmentShipments.AsNoTracking().Where(s => s.Id == shipmentId)).ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDetail(rows[0]);
    }

    public async Task<PagedResult<ReplenishmentShipmentDetail>> ListShipmentsAsync(ReplenishmentShipmentListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        IQueryable<ReplenishmentShipment> q = _db.ReplenishmentShipments.AsNoTracking();
        if (query.Statuses.Count > 0)
        {
            var statuses = query.Statuses.ToArray();
            q = q.Where(s => statuses.Contains(s.Status));
        }

        if (query.VariantId is int variantId)
        {
            q = q.Where(s => s.VariantId == variantId);
        }

        if (query.RequestId is long requestId)
        {
            q = q.Where(s => s.ReplenishmentRequestId == requestId);
        }

        var desc = query.Sort.Direction == SortDirection.Descending;
        IOrderedQueryable<ReplenishmentShipment> ordered = query.Sort.Field switch
        {
            ReplenishmentShipmentSortField.ShipmentId => desc ? q.OrderByDescending(s => s.Id) : q.OrderBy(s => s.Id),
            ReplenishmentShipmentSortField.Status => (desc ? q.OrderByDescending(s => s.Status) : q.OrderBy(s => s.Status)).ThenBy(s => s.Id),
            _ => (desc ? q.OrderByDescending(s => s.ShippedAt) : q.OrderBy(s => s.ShippedAt)).ThenBy(s => s.Id),
        };

        var total = await q.CountAsync(cancellationToken);
        var offset = PagingRules.GetOffset(query.Page, query.PageSize);
        if (PagingRules.ExceedsInt32Offset(query.Page, query.PageSize) || offset >= total)
        {
            return new PagedResult<ReplenishmentShipmentDetail>(Array.Empty<ReplenishmentShipmentDetail>(), total, query.Page, query.PageSize);
        }

        var rows = await ShipmentRows(ordered.Skip((int)offset).Take(query.PageSize)).ToListAsync(cancellationToken);
        return new PagedResult<ReplenishmentShipmentDetail>(rows.Select(ToDetail).ToList(), total, query.Page, query.PageSize);
    }

    /// <summary>One statement: shipment + variant display data + user names (no locks).</summary>
    private IQueryable<ShipmentRow> ShipmentRows(IQueryable<ReplenishmentShipment> source) =>
        source.Select(s => new ShipmentRow
        {
            Shipment = s,
            Variant = _db.ProductVariants.Where(v => v.Id == s.VariantId)
                .Select(v => new VariantRow { Sku = v.Sku, FamilyName = v.ProductFamily.Name, UnitId = v.Unit.Id, UnitCode = v.Unit.Code, UnitName = v.Unit.Name, AllowsFractionalQuantity = v.Unit.AllowsFractionalQuantity })
                .First(),
            ShippedByName = _db.Users.Where(u => u.Id == s.ShippedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
            ReceivedByName = _db.Users.Where(u => u.Id == s.ReceivedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
            ResolvedByName = _db.Users.Where(u => u.Id == s.ResolvedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
        });

    private static ReplenishmentShipmentDetail ToDetail(ShipmentRow r)
    {
        var s = r.Shipment;
        return new ReplenishmentShipmentDetail(
            s.Id, s.ReplenishmentRequestId, s.VariantId, r.Variant.Sku, r.Variant.FamilyName,
            new StockUnitSummary(r.Variant.UnitId, r.Variant.UnitCode, r.Variant.UnitName, r.Variant.AllowsFractionalQuantity), s.Quantity, s.Status, s.ShippedAt,
            new UserSummary(s.ShippedByUserId, r.ShippedByName ?? string.Empty), s.ReceivedQuantity, s.DiscrepancyQuantity, s.ReceivedAt,
            s.ReceivedByUserId is Guid receivedBy ? new UserSummary(receivedBy, r.ReceivedByName ?? string.Empty) : null, s.Resolution, s.ResolutionReason, s.ResolvedAt,
            s.ResolvedByUserId is Guid resolvedBy ? new UserSummary(resolvedBy, r.ResolvedByName ?? string.Empty) : null, EntityTag.FromRowVersion(s.RowVersion));
    }

    private sealed class ShipmentRow
    {
        public required ReplenishmentShipment Shipment { get; init; }
        public required VariantRow Variant { get; init; }
        public string? ShippedByName { get; init; }
        public string? ReceivedByName { get; init; }
        public string? ResolvedByName { get; init; }
    }

    private sealed class VariantRow
    {
        public required string Sku { get; init; }
        public required string FamilyName { get; init; }
        public required int UnitId { get; init; }
        public required string UnitCode { get; init; }
        public required string UnitName { get; init; }
        public required bool AllowsFractionalQuantity { get; init; }
    }
}
