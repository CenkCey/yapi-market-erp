using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>One row of the dashboard count statement.</summary>
public sealed class DashboardCountsRow
{
    public int OpenReplenishment { get; set; }
    public int PendingProcurement { get; set; }
    public int OpenOrders { get; set; }
    public int ExpectedReceipts { get; set; }
    public int SalesCount { get; set; }
    public decimal SalesTotal { get; set; }
}

/// <summary>
/// Dashboard counts (ADR-050 S5b, <c>Stock.Read</c>): AsNoTracking, no locks, READ_COMMITTED_SNAPSHOT. Statement 1 counts everything the plain tables answer (all served by
/// existing indexes: the filtered IsOpen index, the (Status, CreatedAt) indexes of Sales, ProcurementRequests and PurchaseOrders, the StockBalances primary key; the open
/// order set is small so ShipmentStatus needs none). Statement 2 reads the warehouse need rows of <see cref="ProcurementNeedSql.WarehouseNeed"/> and applies
/// <see cref="ProcurementRules.Projected"/>, so the critical-warehouse rule is the evaluator's, never a copy. The two statements are each a snapshot; counts may differ by a
/// concurrent commit between them (a dashboard, not a ledger).
/// </summary>
public sealed class DashboardReadQueries : IDashboardReadQueries
{
    private static readonly string CountsSql =
        "SELECT " +
        "(SELECT COUNT(*) FROM [dbo].[ReplenishmentRequests] WHERE [IsOpen] = 1) AS [OpenReplenishment], " +
        $"(SELECT COUNT(*) FROM [dbo].[ProcurementRequests] WHERE [Status] = '{ProcurementRequestRow.StatusPending}') AS [PendingProcurement], " +
        $"(SELECT COUNT(*) FROM [dbo].[PurchaseOrders] WHERE [Status] IN ('{PurchaseOrderRow.StatusSubmitted}', '{PurchaseOrderRow.StatusPartiallyReceived}')) AS [OpenOrders], " +
        $"(SELECT COUNT(*) FROM [dbo].[PurchaseOrders] WHERE [Status] IN ('{PurchaseOrderRow.StatusSubmitted}', '{PurchaseOrderRow.StatusPartiallyReceived}') AND [ShipmentStatus] = '{PurchaseOrderRow.ShipmentInTransit}') AS [ExpectedReceipts], " +
        "(SELECT COUNT(*) FROM [dbo].[Sales] WHERE [Status] = 'COMPLETED' AND [CreatedAt] >= @from AND [CreatedAt] < @to) AS [SalesCount], " +
        "(SELECT COALESCE(SUM(l.[Quantity] * l.[UnitPrice]), 0) FROM [dbo].[Sales] AS s JOIN [dbo].[SaleLines] AS l ON l.[SaleId] = s.[SaleId] " +
        "WHERE s.[Status] = 'COMPLETED' AND s.[CreatedAt] >= @from AND s.[CreatedAt] < @to) AS [SalesTotal]";

    private readonly YapiMarketDbContext _db;

    public DashboardReadQueries(YapiMarketDbContext db) => _db = db;

    public async Task<DashboardSummary> GetSummaryAsync(StoreDay day, DashboardCaller caller, CancellationToken cancellationToken = default)
    {
        var counts = (await _db.Database.SqlQueryRaw<DashboardCountsRow>(
            CountsSql, new SqlParameter("@from", day.StartUtc), new SqlParameter("@to", day.EndUtc))
            .ToListAsync(cancellationToken)).Single();

        // ADR-051: the card counts and the belowMinimum list filter share ONE definition.
        var criticalShelf = (await CriticalStockQuery.CriticalVariantIdsAsync(_db, BelowMinimumKind.Shelf, cancellationToken)).Count;
        var criticalWarehouse = (await CriticalStockQuery.CriticalVariantIdsAsync(_db, BelowMinimumKind.Warehouse, cancellationToken)).Count;

        var urgent = await UrgentAsync(day, caller, cancellationToken);
        var recent = (await new StockReadQueries(_db).GetMovementsAsync(new StockMovementQuery(RecentMovementCount), cancellationToken)).Items;

        return new DashboardSummary(
            day.Date, criticalShelf, criticalWarehouse, counts.OpenReplenishment, counts.PendingProcurement,
            counts.OpenOrders, counts.ExpectedReceipts, counts.SalesCount, decimal.Round(counts.SalesTotal, 2, MidpointRounding.AwayFromZero),
            urgent, recent);
    }

    private sealed class Candidate
    {
        public long Id { get; set; }
        public int? VariantId { get; set; }
        public DateTimeOffset Since { get; set; }
        public DateOnly? Due { get; set; }
    }

    private static readonly string[] OpenOrderStatuses = [PurchaseOrderRow.StatusSubmitted, PurchaseOrderRow.StatusPartiallyReceived];

    /// <summary>
    /// Seven short statements (one per allowed kind: count + the 20 oldest), merged in kind-priority order. Order inside a kind: oldest <c>since</c>, then id.
    /// Receipt kinds: an open order past its expected date is OVERDUE, an IN_TRANSIT one not past it is EXPECTED (never both).
    /// </summary>
    // shortcut: ~14 short statements (count + top rows per kind) and an id-list Contains for the critical filter; fine for one store, compose a single query if it ever shows up in profiles.
    private async Task<DashboardUrgent> UrgentAsync(StoreDay day, DashboardCaller caller, CancellationToken ct)
    {
        var today = day.Date;
        IQueryable<PurchaseOrderRow> openOrders = _db.PurchaseOrders.AsNoTracking().Where(o => OpenOrderStatuses.Contains(o.Status));
        var shipments = _db.ReplenishmentShipments.AsNoTracking();
        var userId = caller.UserId;

        IQueryable<Candidate>? Source(DashboardUrgentKind kind) => kind switch
        {
            DashboardUrgentKind.ReplenishmentDiscrepancy => shipments.Where(x => x.Status == ReplenishmentShipment.StatusDiscrepancy)
                .Select(x => new Candidate { Id = x.Id, VariantId = x.VariantId, Since = x.ReceivedAt ?? x.ShippedAt }),
            DashboardUrgentKind.ReceiptOverdue => openOrders.Where(o => o.ExpectedDeliveryDate != null && o.ExpectedDeliveryDate < today)
                .Select(o => new Candidate { Id = o.Id, Since = o.CreatedAt, Due = o.ExpectedDeliveryDate }),
            DashboardUrgentKind.StockCountApproval => _db.StockCounts.AsNoTracking().Where(c => c.Status == StockCountStatus.Submitted && c.CreatedByUserId != userId)
                .Select(c => new Candidate { Id = c.Id, Since = c.CreatedAt }),
            DashboardUrgentKind.ReplenishmentToReceive => shipments.Where(x => x.Status == ReplenishmentShipment.StatusInTransit)
                .Select(x => new Candidate { Id = x.Id, VariantId = x.VariantId, Since = x.ShippedAt }),
            DashboardUrgentKind.ReplenishmentToPrepare => _db.ReplenishmentRequests.AsNoTracking().Where(r => r.Status == ReplenishmentStatus.Created)
                .Select(r => new Candidate { Id = r.Id, VariantId = r.VariantId, Since = r.CreatedAt }),
            DashboardUrgentKind.ProcurementApproval => _db.ProcurementRequests.AsNoTracking().Where(r => r.Status == ProcurementRequestRow.StatusPending)
                .Select(r => new Candidate { Id = r.Id, VariantId = r.VariantId, Since = r.CreatedAt }),
            DashboardUrgentKind.ReceiptExpected => openOrders.Where(o => o.ShipmentStatus == PurchaseOrderRow.ShipmentInTransit && (o.ExpectedDeliveryDate == null || o.ExpectedDeliveryDate >= today))
                .Select(o => new Candidate { Id = o.Id, Since = o.CreatedAt }),
            _ => null,
        };

        var total = 0;
        var picked = new List<(DashboardUrgentKind Kind, Candidate C)>();
        foreach (var kind in Enum.GetValues<DashboardUrgentKind>().Where(caller.AllowedKinds.Contains))
        {
            var source = Source(kind)!;
            total += await source.CountAsync(ct);
            var room = UrgentMaxItems - picked.Count;
            if (room <= 0)
            {
                continue;
            }

            var ordered = kind == DashboardUrgentKind.ReceiptOverdue
                ? source.OrderBy(c => c.Due).ThenBy(c => c.Id)
                : source.OrderBy(c => c.Since).ThenBy(c => c.Id);
            picked.AddRange((await ordered.Take(room).ToListAsync(ct)).Select(c => (kind, c)));
        }

        var variantIds = picked.Where(p => p.C.VariantId is not null).Select(p => p.C.VariantId!.Value).Distinct().ToArray();
        var names = await _db.ProductVariants.AsNoTracking().Where(v => variantIds.Contains(v.Id))
            .Select(v => new { v.Id, v.Sku, Label = v.ProductFamily.Name }).ToDictionaryAsync(v => v.Id, ct);
        var items = picked.Select(p =>
        {
            var name = p.C.VariantId is { } id ? names.GetValueOrDefault(id) : null;
            var since = p.C.Due is { } due ? new DateTimeOffset(due.Year, due.Month, due.Day, 0, 0, 0, StoreDay.Offset).ToUniversalTime() : p.C.Since;
            return new DashboardUrgentItem(p.Kind, p.C.Id, p.C.VariantId, name?.Sku, name?.Label, since);
        }).ToList();
        return new DashboardUrgent(items, total);
    }

    private const int UrgentMaxItems = 20;
    private const int RecentMovementCount = 10;
}
