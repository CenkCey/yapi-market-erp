namespace YapiMarket.Application.Stock;

/// <summary>
/// The store day (ADR-032: Europe/Istanbul) a clock instant falls in, as a calendar date and its UTC bounds [StartUtc, EndUtc).
/// shortcut: UTC+3 fixed (no DST since 2016); revisit if the store zone ever changes.
/// </summary>
public readonly record struct StoreDay(DateOnly Date, DateTimeOffset StartUtc, DateTimeOffset EndUtc)
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(3);

    /// <summary>The UTC instant at which the store date <paramref name="date"/> starts (00:00 store time).</summary>
    public static DateTimeOffset StartOf(DateOnly date) =>
        new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, Offset).ToUniversalTime();

    public static StoreDay Of(DateTimeOffset now)
    {
        var local = now.ToOffset(Offset);
        var start = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, Offset);
        return new StoreDay(DateOnly.FromDateTime(local.DateTime), start.ToUniversalTime(), start.AddDays(1).ToUniversalTime());
    }
}

/// <summary>
/// Contract 0.5.17 <c>DashboardSummary</c> (ADR-050 S5b). Counts only; <see cref="TodaySalesTotal"/> is the sum of quantity x unit price of the COMPLETED sales created
/// on <see cref="StoreDate"/>, rounded once to 2 decimals.
/// </summary>
public sealed record DashboardSummary(
    DateOnly StoreDate, int CriticalShelfSkus, int CriticalWarehouseSkus, int OpenReplenishmentRequests, int PendingProcurementRequests,
    int OpenPurchaseOrders, int ExpectedReceipts, int TodaySalesCount, decimal TodaySalesTotal,
    DashboardUrgent Urgent, IReadOnlyList<StockMovementItem> RecentMovements);

/// <summary>Contract 0.5.18 (ADR-051): urgent worklist kinds in priority order (the enum order IS the rank).</summary>
public enum DashboardUrgentKind
{
    ReplenishmentDiscrepancy,
    ReceiptOverdue,
    StockCountApproval,
    ReplenishmentToReceive,
    ReplenishmentToPrepare,
    ProcurementApproval,
    ReceiptExpected,
}

public static class DashboardUrgentKinds
{
    public static string ToWire(DashboardUrgentKind kind) => kind switch
    {
        DashboardUrgentKind.ReplenishmentDiscrepancy => "REPLENISHMENT_DISCREPANCY",
        DashboardUrgentKind.ReceiptOverdue => "RECEIPT_OVERDUE",
        DashboardUrgentKind.StockCountApproval => "STOCK_COUNT_APPROVAL",
        DashboardUrgentKind.ReplenishmentToReceive => "REPLENISHMENT_TO_RECEIVE",
        DashboardUrgentKind.ReplenishmentToPrepare => "REPLENISHMENT_TO_PREPARE",
        DashboardUrgentKind.ProcurementApproval => "PROCUREMENT_APPROVAL",
        DashboardUrgentKind.ReceiptExpected => "RECEIPT_EXPECTED",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown urgent kind."),
    };

    /// <summary>The permission that lets a caller see (and act on) the kind. Names are the real <c>AuthPermissions</c> values.</summary>
    public static string Permission(DashboardUrgentKind kind) => kind switch
    {
        DashboardUrgentKind.ReplenishmentDiscrepancy => Auth.AuthPermissions.DiscrepancyResolve,
        DashboardUrgentKind.ReceiptOverdue or DashboardUrgentKind.ReceiptExpected => Auth.AuthPermissions.GoodsReceiptConfirm,
        DashboardUrgentKind.StockCountApproval => Auth.AuthPermissions.StockAdjustApprove,
        DashboardUrgentKind.ReplenishmentToReceive => Auth.AuthPermissions.ReplenishmentReceive,
        DashboardUrgentKind.ReplenishmentToPrepare => Auth.AuthPermissions.ReplenishmentFulfil,
        DashboardUrgentKind.ProcurementApproval => Auth.AuthPermissions.ProcurementApprove,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown urgent kind."),
    };
}

public sealed record DashboardUrgentItem(DashboardUrgentKind Kind, long TargetId, int? VariantId, string? Sku, string? Label, DateTimeOffset Since);

public sealed record DashboardUrgent(IReadOnlyList<DashboardUrgentItem> Items, int TotalCount);

/// <summary>Who asks: the user (four-eyes exclusion of own stock counts) and the urgent kinds the caller's permissions allow.</summary>
public sealed record DashboardCaller(Guid UserId, IReadOnlySet<DashboardUrgentKind> AllowedKinds);

/// <summary>Read port of the dashboard (<c>Stock.Read</c>): no locks, read-committed snapshot (ADR-011).</summary>
public interface IDashboardReadQueries
{
    Task<DashboardSummary> GetSummaryAsync(StoreDay day, DashboardCaller caller, CancellationToken cancellationToken = default);
}
