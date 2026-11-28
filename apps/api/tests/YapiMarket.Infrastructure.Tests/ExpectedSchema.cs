namespace YapiMarket.Infrastructure.Tests;

/// <summary>The tables of the current model/migration stream, ordinal-sorted (catalog + identity + sessions + stock core + procurement).</summary>
internal static class ExpectedSchema
{
    public static readonly string[] Tables =
    [
        "AttributeDefinitions", "AttributeOptions", "AuditEvents", "AuthSessions", "Brands", "Categories", "GoodsReceiptLines", "GoodsReceipts", "IdempotencyRecords", "OpeningBalanceLines", "OpeningBalances", "PlatformMfaChallenges", "PlatformRecoveryCodes", "PlatformSessions", "PlatformUsers", "ProcurementEvents", "ProcurementRequests", "ProductFamilies",
        "ProductVariants", "PurchaseOrderLines", "PurchaseOrders", "RefreshTokens", "ReplenishmentEvents", "ReplenishmentRequests", "ReplenishmentShipments", "Roles", "SaleLines", "Sales", "Shelves", "StockBalances", "StockCountLines", "StockCounts", "StockLocations", "StockMovements", "Suppliers", "SupportEvents", "SupportMessages", "SupportRequests", "Units", "UserRoles", "Users", "VariantAttributeValues", "VariantShelfAssignments", "VariantSuppliers",
    ];
}
