using YapiMarket.Application.Auth;

namespace YapiMarket.Api.Auth;

/// <summary>
/// Permission names enforced by endpoints (ADR-027, ADR-037). The role to permission map and the role constants live in the
/// Application layer (<see cref="RolePermissionMap"/>, <see cref="AuthRoles"/>) so that authorization and <c>/me</c> share one source.
/// </summary>
public static class Permissions
{
    public const string CatalogRead = AuthPermissions.CatalogRead;
    public const string StockRead = AuthPermissions.StockRead;
    public const string OpeningBalancePost = AuthPermissions.OpeningBalancePost;
    public const string CatalogManage = AuthPermissions.CatalogManage;
    public const string SalesCreate = AuthPermissions.SalesCreate;
    public const string SalesCancel = AuthPermissions.SalesCancel;
    public const string StockCountShelf = AuthPermissions.StockCountShelf;
    public const string StockCountWarehouse = AuthPermissions.StockCountWarehouse;
    public const string StockAdjustApprove = AuthPermissions.StockAdjustApprove;
    public const string ReplenishmentEdit = AuthPermissions.ReplenishmentEdit;
    public const string ReplenishmentFulfil = AuthPermissions.ReplenishmentFulfil;
    public const string ReplenishmentReceive = AuthPermissions.ReplenishmentReceive;
    public const string DiscrepancyResolve = AuthPermissions.DiscrepancyResolve;
    public const string ReplenishmentCancelRemainder = AuthPermissions.ReplenishmentCancelRemainder;
    public const string SupplierManage = AuthPermissions.SupplierManage;
    public const string ProcurementApprove = AuthPermissions.ProcurementApprove;
    public const string PoCloseShort = AuthPermissions.PoCloseShort;
    public const string GoodsReceiptConfirm = AuthPermissions.GoodsReceiptConfirm;
    public const string AuditView = AuthPermissions.AuditView;
    public const string UsersManage = AuthPermissions.UsersManage;
    public const string ReportsView = AuthPermissions.ReportsView;
    public const string SupportSubmit = AuthPermissions.SupportSubmit;
    public const string SupportViewAll = AuthPermissions.SupportViewAll;

    /// <summary>Policy name (not a permission): the caller holds at least one of the two count permissions. The per-line check (ADR-048 D6) is the handler's.</summary>
    public const string StockCountAny = "Stock.Count.Any";
}
