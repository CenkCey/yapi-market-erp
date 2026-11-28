namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// The five fixed roles (ADR-026) with their wire identifiers (ADR-038 amendment: renaming later is breaking)
/// and the fixed Guids under which they are seeded by the migration. Names equal the Identity role names.
/// </summary>
public static class AppRoles
{
    public const string Manager = "Manager";
    public const string Purchasing = "Purchasing";
    public const string Warehouse = "Warehouse";
    public const string Shelf = "Shelf";
    public const string Sales = "Sales";

    public static readonly Guid ManagerId = new("0b3ae6a7-3e0a-408e-ba9e-9a5b8e5e19a2");
    public static readonly Guid PurchasingId = new("e909f6a2-9d67-40b2-bfdb-d5acd3c47d56");
    public static readonly Guid WarehouseId = new("f37630e4-67bc-4a53-90eb-b38444044027");
    public static readonly Guid ShelfId = new("d8a30736-70c3-4aeb-a016-cd1a458d2fd7");
    public static readonly Guid SalesId = new("fa0d788f-6fac-4877-a690-398e54135cda");

    /// <summary>All seeded roles in display order (Manager first).</summary>
    public static readonly IReadOnlyList<(Guid Id, string Name)> All =
    [
        (ManagerId, Manager),
        (PurchasingId, Purchasing),
        (WarehouseId, Warehouse),
        (ShelfId, Shelf),
        (SalesId, Sales),
    ];

    /// <summary>Identity normalised name (upper-case invariant), as stored in <c>Roles.NormalizedName</c>.</summary>
    public static string Normalize(string name) => name.ToUpperInvariant();

    /// <summary>Constant ConcurrencyStamp of the seeded rows (seed data must be deterministic).</summary>
    public static string SeedConcurrencyStamp(Guid roleId) => roleId.ToString("D");
}
