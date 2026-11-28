namespace YapiMarket.Domain.Stock;

/// <summary>
/// Stock locations (ADR-010, ADR-039 D3). The numeric values are NOT persisted or sent anywhere: storage maps by
/// <see cref="StockLocation.WireCode"/> or its own seeded ids. 0 is deliberately unused so an uninitialised value is invalid.
/// </summary>
public enum StockLocationCode
{
    ShelfArea = 1,
    Warehouse = 2,
    Transit = 3,
    ExternalOpening = 4,
    Supplier = 5,
    Customer = 6,
    Loss = 7,
    Adjustment = 8,
}

public enum StockLocationKind
{
    /// <summary>Real place with a balance: SHELF_AREA, WAREHOUSE.</summary>
    Physical = 1,

    /// <summary>Virtual location that holds a balance: TRANSIT.</summary>
    VirtualWithBalance = 2,

    /// <summary>Virtual counter-location that only appears as from/to of movements: EXTERNAL_OPENING, SUPPLIER, CUSTOMER, LOSS, ADJUSTMENT.</summary>
    VirtualWithoutBalance = 3,
}

/// <summary>Rule table entry of one location.</summary>
public sealed record StockLocation(StockLocationCode Code, string WireCode, StockLocationKind Kind, bool HasBalance, bool CanHoldReserved);

/// <summary>The location rule table. Reserved can only be held at WAREHOUSE (ADR-010: shelf Reserved = 0; TRANSIT holds none).</summary>
public static class StockLocations
{
    private static readonly StockLocation[] Table =
    [
        new(StockLocationCode.ShelfArea, "SHELF_AREA", StockLocationKind.Physical, HasBalance: true, CanHoldReserved: false),
        new(StockLocationCode.Warehouse, "WAREHOUSE", StockLocationKind.Physical, HasBalance: true, CanHoldReserved: true),
        new(StockLocationCode.Transit, "TRANSIT", StockLocationKind.VirtualWithBalance, HasBalance: true, CanHoldReserved: false),
        new(StockLocationCode.ExternalOpening, "EXTERNAL_OPENING", StockLocationKind.VirtualWithoutBalance, HasBalance: false, CanHoldReserved: false),
        new(StockLocationCode.Supplier, "SUPPLIER", StockLocationKind.VirtualWithoutBalance, HasBalance: false, CanHoldReserved: false),
        new(StockLocationCode.Customer, "CUSTOMER", StockLocationKind.VirtualWithoutBalance, HasBalance: false, CanHoldReserved: false),
        new(StockLocationCode.Loss, "LOSS", StockLocationKind.VirtualWithoutBalance, HasBalance: false, CanHoldReserved: false),
        new(StockLocationCode.Adjustment, "ADJUSTMENT", StockLocationKind.VirtualWithoutBalance, HasBalance: false, CanHoldReserved: false),
    ];

    public static IReadOnlyList<StockLocation> All => Table;

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for an undefined enum value.</summary>
    public static StockLocation Get(StockLocationCode code)
    {
        foreach (var location in Table)
        {
            if (location.Code == code)
            {
                return location;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown stock location.");
    }

    public static string ToWire(StockLocationCode code) => Get(code).WireCode;

    /// <summary>Exact, case-sensitive match of the wire code (as the contract requires for request values).</summary>
    public static bool TryParse(string? wireCode, out StockLocationCode code)
    {
        foreach (var location in Table)
        {
            if (string.Equals(location.WireCode, wireCode, StringComparison.Ordinal))
            {
                code = location.Code;
                return true;
            }
        }

        code = default;
        return false;
    }

    /// <summary>Locations an opening-balance line may open (ADR-020): SHELF_AREA and WAREHOUSE.</summary>
    public static bool IsOpeningTarget(StockLocationCode code) =>
        code is StockLocationCode.ShelfArea or StockLocationCode.Warehouse;
}
