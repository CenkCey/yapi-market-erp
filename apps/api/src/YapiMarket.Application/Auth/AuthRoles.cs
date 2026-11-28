namespace YapiMarket.Application.Auth;

/// <summary>
/// The five fixed roles (ADR-026) with their wire identifiers (ADR-038 amendment; renaming is breaking). Same strings as
/// the Identity role names and the P2 constants. <see cref="All"/> defines the ADR-026 order used on the wire.
/// </summary>
public static class AuthRoles
{
    public const string Manager = "Manager";
    public const string Purchasing = "Purchasing";
    public const string Warehouse = "Warehouse";
    public const string Shelf = "Shelf";
    public const string Sales = "Sales";

    /// <summary>ADR-026 order: Manager, Purchasing, Warehouse, Shelf, Sales.</summary>
    public static readonly IReadOnlyList<string> All = [Manager, Purchasing, Warehouse, Shelf, Sales];

    /// <summary>
    /// Keeps only known roles (exact, case-sensitive match), removes duplicates and sorts into ADR-026 order. Unknown role
    /// names are dropped (they grant nothing and are not declared in the contract's Role enum).
    /// </summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var held = new HashSet<string>(roles, StringComparer.Ordinal);
        return All.Where(held.Contains).ToArray();
    }
}
