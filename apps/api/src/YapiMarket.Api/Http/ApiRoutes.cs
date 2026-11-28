using System.Text.RegularExpressions;

namespace YapiMarket.Api.Http;

/// <summary>
/// Registry of the known API routes and their methods (G11). The catch-all under /api uses it to answer 405 METHOD_NOT_ALLOWED with an
/// Allow header for a known route hit with another method, instead of 404. Must list every mapped route (a test compares it with the endpoints).
/// </summary>
public static partial class ApiRoutes
{
    private sealed record Route(Regex Pattern, string Allow);

    private static readonly Route[] Routes =
    [
        new(CatalogPattern(), "GET"),
        new(Exact("/api/v1/categories"), "GET, POST"),
        new(Segment("categories", null), "GET, PUT"),
        new(Segment("categories", "attributes"), "POST"),
        new(Segment("attribute-definitions", null), "PUT"),
        new(Segment("attribute-definitions", "options"), "PUT"),
        new(Exact("/api/v1/brands"), "GET, POST"),
        new(Segment("brands", null), "PUT"),
        new(Segment("variants", null), "GET, PUT"),
        new(Segment("variants", "activate"), "POST"),
        new(Segment("variants", "deactivate"), "POST"),
        new(Segment("variants", "attributes"), "PUT"),
        new(Segment("variants", "shelf-assignment"), "PUT"),
        new(Segment("variants", "stock-policy"), "PUT"),
        new(Segment("variants", "shelf-assignments"), "GET"),
        new(Segment("variants", "suppliers"), "GET, PUT"), // 0.5.12
        new(Exact("/api/v1/shelves"), "GET, POST"),
        new(Segment("shelves", null), "PUT"),
        new(Segment("shelves", "deactivate"), "POST"),
        new(Exact("/api/v1/product-families"), "POST"),
        new(Segment("product-families", null), "GET, PUT"),
        new(Segment("product-families", "variants"), "POST"),
        new(Exact("/api/v1/auth/csrf"), "GET"),
        new(Exact("/api/v1/auth/login"), "POST"),
        new(Exact("/api/v1/auth/logout"), "POST"),
        new(Exact("/api/v1/auth/token"), "POST"),
        new(Exact("/api/v1/auth/token/refresh"), "POST"),
        new(Exact("/api/v1/auth/token/revoke"), "POST"),
        new(Exact("/api/v1/auth/me"), "GET"),
        new(Exact("/api/v1/stock/balances"), "GET"),
        new(Exact("/api/v1/stock/movements"), "GET"),
        new(Exact("/api/v1/opening-balances"), "GET, POST"),
        new(OpeningBalanceItemPattern(), "GET"),
        new(OpeningBalanceActionPattern("lines"), "PUT"),
        new(OpeningBalanceActionPattern("post"), "POST"),
        new(OpeningBalanceActionPattern("cancel"), "POST"),
        new(Exact("/api/v1/sales"), "GET, POST"), // 0.5.6
        new(Segment("sales", null), "GET"),
        new(Segment("sales", "cancel"), "POST"),
        new(Exact("/api/v1/stock-counts"), "GET, POST"), // 0.5.7
        new(Segment("stock-counts", null), "GET"),
        new(Segment("stock-counts", "approve"), "POST"),
        new(Segment("stock-counts", "reject"), "POST"),
        new(Segment("stock-counts", "cancel"), "POST"),
        new(Exact("/api/v1/replenishment-requests"), "GET"), // 0.5.9
        new(Segment("replenishment-requests", null), "GET"),
        new(Segment("replenishment-requests", "quantity"), "PUT"),
        new(Segment("replenishment-requests", "cancel"), "POST"),
        new(Segment("replenishment-requests", "prepare"), "POST"), // 0.5.10
        new(Segment("replenishment-requests", "hold"), "POST"),
        new(Segment("replenishment-requests", "shipments"), "POST"),
        new(Segment("replenishment-requests", "cancel-remainder"), "POST"), // 0.5.11
        new(Exact("/api/v1/suppliers"), "GET, POST"), // 0.5.12
        new(Segment("suppliers", null), "GET, PUT"),
        new(Segment("suppliers", "deactivate"), "POST"),
        new(Exact("/api/v1/replenishment-shipments"), "GET"),
        new(Segment("replenishment-shipments", null), "GET"),
        new(Segment("replenishment-shipments", "receive"), "POST"),
        new(Segment("replenishment-shipments", "resolve"), "POST"),
        new(Exact("/api/v1/procurement-requests"), "GET"), // 0.5.13
        new(Segment("procurement-requests", null), "GET"),
        new(Segment("procurement-requests", "quantity"), "PUT"),
        new(Segment("procurement-requests", "supplier"), "PUT"),
        new(Segment("procurement-requests", "reject"), "POST"),
        new(Exact("/api/v1/purchase-orders"), "GET, POST"), // 0.5.14
        new(Segment("purchase-orders", null), "GET"),
        new(Segment("purchase-orders", "close"), "POST"),
        new(Segment("purchase-orders", "receipts"), "POST"), // 0.5.15
        new(Segment("purchase-orders", "shipment"), "PUT"), // 0.5.16
        new(Exact("/api/v1/dashboard/summary"), "GET"), // 0.5.17
        new(Exact("/api/v1/audit-events"), "GET"), // 0.5.20
        new(Exact("/api/v1/reports/sales/summary"), "GET"), // 0.5.22
        new(Exact("/api/v1/reports/sales/top-variants"), "GET"),
        new(Exact("/api/v1/reports/sales/by-group"), "GET"),
        new(Exact("/api/v1/reports/shelf-cover"), "GET"),
        new(Exact("/api/v1/auth/password"), "POST"), // 0.5.21
        new(Exact("/api/v1/users"), "GET, POST"),
        new(Segment("users", null), "GET, PUT"),
        new(Segment("users", "roles"), "PUT"),
        new(Segment("users", "deactivate"), "POST"),
        new(Segment("users", "reactivate"), "POST"),
        new(Segment("users", "reset-password"), "POST"),
        new(Segment("users", "revoke-sessions"), "POST"),
        new(Exact("/api/v1/support-requests"), "GET, POST"), // 0.5.23
        new(Segment("support-requests", null), "GET"),
        new(Segment("support-requests", "messages"), "POST"),
        new(Segment("support-requests", "close"), "POST"),
        new(Exact("/api/v1/support-actions"), "GET"),
    ];

    [GeneratedRegex(@"^/api/v1/opening-balances/[^/]+/?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OpeningBalanceItemPattern();

    private static Regex OpeningBalanceActionPattern(string action) =>
        new("^/api/v1/opening-balances/[^/]+/" + action + "/?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    [GeneratedRegex(@"^/api/v1/(variants|units)/?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CatalogPattern();

    /// <summary><c>/api/v1/{collection}/{id}</c> or, with an action, <c>/api/v1/{collection}/{id}/{action}</c>.</summary>
    private static Regex Segment(string collection, string? action) =>
        new("^/api/v1/" + collection + "/[^/]+" + (action is null ? "" : "/" + action) + "/?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static Regex Exact(string path) =>
        new("^" + Regex.Escape(path) + "/?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The value for the Allow header when <paramref name="path"/> is a known route, otherwise null.</summary>
    public static string? AllowedMethods(string path)
    {
        foreach (var route in Routes)
        {
            if (route.Pattern.IsMatch(path))
            {
                return route.Allow;
            }
        }

        return null;
    }
}
