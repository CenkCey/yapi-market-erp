using System.Globalization;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>Contract 0.5.17/0.5.18 (ADR-050 S5b, ADR-051): the read-only dashboard counts, urgent worklist and recent movements. Pipeline: 401, 403 (Stock.Read); no parameters, so no 400.</summary>
public static class DashboardEndpoints
{
    public const string GetDashboardSummary = "getDashboardSummary";

    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/dashboard/summary", GetAsync).WithName(GetDashboardSummary).RequireAuthorization(Permissions.StockRead);
        return app;
    }

    private static async Task<IResult> GetAsync(HttpContext http, IDashboardReadQueries reads, TimeProvider clock, CancellationToken ct)
    {
        if (!SessionPrincipal.TryRead(http.User, out var userId, out _))
        {
            throw new InvalidOperationException("Authorized request without a session principal.");
        }

        // Same rule as the policies: any role claim of the session that grants the permission through the shared Application map.
        var allowed = Enum.GetValues<DashboardUrgentKind>()
            .Where(k => http.User.Claims.Any(c => c.Type == AuthConstants.RoleClaim && RolePermissionMap.Grants(c.Value, DashboardUrgentKinds.Permission(k))))
            .ToHashSet();
        var s = await reads.GetSummaryAsync(StoreDay.Of(clock.GetUtcNow()), new DashboardCaller(userId, allowed), ct);
        return TypedResults.Ok(new DashboardSummaryDto(
            s.StoreDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), s.CriticalShelfSkus, s.CriticalWarehouseSkus, s.OpenReplenishmentRequests,
            s.PendingProcurementRequests, s.OpenPurchaseOrders, s.ExpectedReceipts, s.TodaySalesCount, s.TodaySalesTotal,
            new DashboardUrgentDto(
                s.Urgent.Items.Select(i => new DashboardUrgentItemDto(DashboardUrgentKinds.ToWire(i.Kind), i.TargetId, i.VariantId, i.Sku, i.Label, i.Since.UtcDateTime)).ToList(),
                s.Urgent.TotalCount),
            s.RecentMovements.Select(StockDtos.Map).ToList()));
    }
}

internal sealed record DashboardSummaryDto(
    string StoreDate, int CriticalShelfSkus, int CriticalWarehouseSkus, int OpenReplenishmentRequests, int PendingProcurementRequests,
    int OpenPurchaseOrders, int ExpectedReceipts, int TodaySalesCount, decimal TodaySalesTotal, DashboardUrgentDto Urgent, IReadOnlyList<StockMovementDto> RecentMovements);

internal sealed record DashboardUrgentItemDto(string Kind, long TargetId, int? VariantId, string? Sku, string? Label, DateTime Since);

internal sealed record DashboardUrgentDto(IReadOnlyList<DashboardUrgentItemDto> Items, int TotalCount);
