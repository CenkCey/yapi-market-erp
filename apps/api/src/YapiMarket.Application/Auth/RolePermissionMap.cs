namespace YapiMarket.Application.Auth;

/// <summary>Permission names (ADR-027, ADR-037). Authorization is by permission only; the channel is not a boundary (ADR-028).</summary>
public static class AuthPermissions
{
    public const string CatalogRead = "Catalog.Read";
    public const string StockRead = "Stock.Read";

    /// <summary>Create, edit, post and cancel opening-balance documents (ADR-041 D9): Manager only. Declared in the 0.5.0 contract.</summary>
    public const string OpeningBalancePost = "OpeningBalance.Post";

    /// <summary>Every catalog write (ADR-047, contract 0.5.2): Manager only (product decision).</summary>
    public const string CatalogManage = "Catalog.Manage";

    /// <summary>Create a simulated sale (ADR-048 D6, contract 0.5.6): Manager and Sales.</summary>
    public const string SalesCreate = "Sales.Create";

    /// <summary>Cancel a sale (ADR-048 D6): Manager only.</summary>
    public const string SalesCancel = "Sales.Cancel";

    /// <summary>Count SHELF_AREA stock (ADR-048 D6, contract 0.5.7): Shelf and Manager.</summary>
    public const string StockCountShelf = "Stock.Count.Shelf";

    /// <summary>Count WAREHOUSE stock (ADR-048 D6): Warehouse and Manager.</summary>
    public const string StockCountWarehouse = "Stock.Count.Warehouse";

    /// <summary>Approve or reject a stock count that someone else submitted (ADR-024, ADR-048 D6): Manager only.</summary>
    public const string StockAdjustApprove = "Stock.Adjust.Approve";

    /// <summary>Change the quantity of, or cancel, an automatic shelf replenishment request in CREATED (ADR-049 amendment 1, contract 0.5.9): Manager and Shelf.</summary>
    public const string ReplenishmentEdit = "Replenishment.Edit";

    /// <summary>Prepare, hold and ship a replenishment request at the warehouse (ADR-049 amendment 2, contract 0.5.10): Manager and Warehouse.</summary>
    public const string ReplenishmentFulfil = "Replenishment.Fulfil";

    /// <summary>Receive a replenishment shipment on the shelf (ADR-049 amendment 3, contract 0.5.11): Manager and Shelf.</summary>
    public const string ReplenishmentReceive = "Replenishment.Receive";

    /// <summary>Resolve the discrepancy of a short receipt: return to the warehouse or write off (ADR-049 amendment 3): Manager only.</summary>
    public const string DiscrepancyResolve = "Discrepancy.Resolve";

    /// <summary>Cancel the remainder of a request that is being prepared or partly shipped (ADR-049 amendment 3): Manager only.</summary>
    public const string ReplenishmentCancelRemainder = "Replenishment.CancelRemainder";

    /// <summary>Create, edit and deactivate suppliers and replace the suppliers of a variant (ADR-050 S1, contract 0.5.12): Manager and Purchasing.</summary>
    public const string SupplierManage = "Supplier.Manage";

    /// <summary>Edit the quantity and the supplier of a procurement request and reject it (ADR-050 P9, contract 0.5.13); approving it into a purchase order arrives with slice S3: Manager and Purchasing.</summary>
    public const string ProcurementApprove = "Procurement.Approve";

    /// <summary>Close a purchase order before everything was received: its open quantity stops counting as incoming (ADR-050 P12, contract 0.5.14): Manager only.</summary>
    public const string PoCloseShort = "PO.CloseShort";

    /// <summary>Confirm a goods receipt against a purchase order (ADR-050 S4, ADR-027, contract 0.5.15): Manager and Warehouse.</summary>
    public const string GoodsReceiptConfirm = "GoodsReceipt.Confirm";

    /// <summary>Read the audit log (ADR-055, ADR-027, contract 0.5.20): Manager only.</summary>
    public const string AuditView = "Audit.View";

    /// <summary>Manage users, roles and passwords (ADR-055, ADR-027): Manager only. Enforced from S2 (contract 0.5.21).</summary>
    public const string UsersManage = "Users.Manage";

    /// <summary>Read the sales reports (ADR-056, contract 0.5.22): Manager and Purchasing.</summary>
    public const string ReportsView = "Reports.View";

    /// <summary>Create, list, read, reply to and close own support requests (ADR-057, contract 0.5.23): all five roles.</summary>
    public const string SupportSubmit = "Support.Submit";

    /// <summary>Read and close every company support request and read the support actions list (ADR-057, contract 0.5.23): Manager only.</summary>
    public const string SupportViewAll = "Support.ViewAll";

    /// <summary>
    /// Permission names declared in the approved contract's <c>Permission</c> enum (0.5.0: these three). Only these may be
    /// emitted by <c>/me</c> and token responses (ADR-038 amendment). Each later slice appends its names here together with its
    /// contract change.
    /// </summary>
    public static readonly IReadOnlySet<string> DeclaredInContract =
        new HashSet<string>(StringComparer.Ordinal)
        {
            CatalogRead, StockRead, OpeningBalancePost, CatalogManage, SalesCreate, SalesCancel, StockCountShelf, StockCountWarehouse, StockAdjustApprove, ReplenishmentEdit, ReplenishmentFulfil,
            ReplenishmentReceive, DiscrepancyResolve, ReplenishmentCancelRemainder, SupplierManage, ProcurementApprove, PoCloseShort, GoodsReceiptConfirm, AuditView, UsersManage, ReportsView, SupportSubmit, SupportViewAll,
        };
}

/// <summary>
/// Fixed role to permission map in code (ADR-026/027): the single source for both authorization (<see cref="Grants"/>) and
/// <c>/me</c> (<see cref="PermissionsFor"/>). Unknown roles grant nothing. In ADR-027 "Read catalog and stock" is held by all five roles.
/// </summary>
public static class RolePermissionMap
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Map = BuildMap();

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> BuildMap()
    {
        var read = new HashSet<string>(StringComparer.Ordinal) { AuthPermissions.CatalogRead, AuthPermissions.StockRead, AuthPermissions.SupportSubmit }; // Support.Submit: all five roles (ADR-057)
        var map = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var role in AuthRoles.All)
        {
            var set = new HashSet<string>(read, StringComparer.Ordinal);
            if (role == AuthRoles.Manager)
            {
                set.UnionWith([
                    AuthPermissions.OpeningBalancePost, AuthPermissions.CatalogManage, AuthPermissions.SalesCreate, AuthPermissions.SalesCancel,
                    AuthPermissions.StockCountShelf, AuthPermissions.StockCountWarehouse, AuthPermissions.StockAdjustApprove, AuthPermissions.ReplenishmentEdit, AuthPermissions.ReplenishmentFulfil,
                    AuthPermissions.ReplenishmentReceive, AuthPermissions.DiscrepancyResolve, AuthPermissions.ReplenishmentCancelRemainder, AuthPermissions.SupplierManage, AuthPermissions.ProcurementApprove, AuthPermissions.PoCloseShort, AuthPermissions.GoodsReceiptConfirm,
                    AuthPermissions.AuditView, AuthPermissions.UsersManage, AuthPermissions.ReportsView, AuthPermissions.SupportViewAll]);
            }
            else if (role == AuthRoles.Purchasing)
            {
                set.UnionWith([AuthPermissions.SupplierManage, AuthPermissions.ProcurementApprove, AuthPermissions.ReportsView]); // ADR-050 S1, S2 (P9), ADR-056
            }
            else if (role == AuthRoles.Shelf)
            {
                set.UnionWith([AuthPermissions.StockCountShelf, AuthPermissions.ReplenishmentEdit, AuthPermissions.ReplenishmentReceive]); // ADR-048 D6, ADR-049 amendments 1 and 3
            }
            else if (role == AuthRoles.Warehouse)
            {
                set.UnionWith([AuthPermissions.StockCountWarehouse, AuthPermissions.ReplenishmentFulfil, AuthPermissions.GoodsReceiptConfirm]); // ADR-048 D6, ADR-049 amendment 2, ADR-050 S4
            }
            else if (role == AuthRoles.Sales)
            {
                set.Add(AuthPermissions.SalesCreate); // ADR-048 D6
            }

            map[role] = set;
        }

        return map;
    }

    /// <summary>True when <paramref name="role"/> (exact name) grants <paramref name="permission"/> (exact name).</summary>
    public static bool Grants(string role, string permission) =>
        Map.TryGetValue(role, out var set) && set.Contains(permission);

    /// <summary>
    /// Effective permissions of a role set for display in <c>CurrentUser.permissions</c>: union over the roles, restricted to
    /// <see cref="AuthPermissions.DeclaredInContract"/>, unique, in ordinal (code-point) order.
    /// </summary>
    public static IReadOnlyList<string> PermissionsFor(IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            if (Map.TryGetValue(role, out var set))
            {
                foreach (var permission in set)
                {
                    if (AuthPermissions.DeclaredInContract.Contains(permission))
                    {
                        result.Add(permission);
                    }
                }
            }
        }

        return result.ToArray();
    }
}
