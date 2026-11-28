using YapiMarket.Domain.Stock;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// The persisted <c>StockLocations.LocationId</c> values (tinyint). The Domain enum <see cref="StockLocationCode"/> numerics are
/// deliberately NOT persisted (ADR-039 D3 / S2 brief): this table is the only place that connects a location to its stored id, and the
/// seeded reference rows carry the stable wire code (<c>StockLocations.Code</c>) so the mapping is verifiable in the database.
/// Changing a value here is a data migration; never renumber.
/// </summary>
public static class StockLocationIds
{
    public const byte ShelfArea = 1;
    public const byte Warehouse = 2;
    public const byte Transit = 3;
    public const byte ExternalOpening = 4;
    public const byte Supplier = 5;
    public const byte Customer = 6;
    public const byte Loss = 7;
    public const byte Adjustment = 8;

    public static byte ToId(StockLocationCode code) => code switch
    {
        StockLocationCode.ShelfArea => ShelfArea,
        StockLocationCode.Warehouse => Warehouse,
        StockLocationCode.Transit => Transit,
        StockLocationCode.ExternalOpening => ExternalOpening,
        StockLocationCode.Supplier => Supplier,
        StockLocationCode.Customer => Customer,
        StockLocationCode.Loss => Loss,
        StockLocationCode.Adjustment => Adjustment,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown stock location."),
    };

    public static StockLocationCode FromId(byte id) => id switch
    {
        ShelfArea => StockLocationCode.ShelfArea,
        Warehouse => StockLocationCode.Warehouse,
        Transit => StockLocationCode.Transit,
        ExternalOpening => StockLocationCode.ExternalOpening,
        Supplier => StockLocationCode.Supplier,
        Customer => StockLocationCode.Customer,
        Loss => StockLocationCode.Loss,
        Adjustment => StockLocationCode.Adjustment,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown stored stock location id."),
    };

    /// <summary>The locations that hold a balance row per variant (SHELF_AREA, WAREHOUSE, TRANSIT), in id order.</summary>
    public static IReadOnlyList<StockLocationCode> BalanceLocations { get; } =
        StockLocations.All.Where(l => l.HasBalance).Select(l => l.Code).OrderBy(c => ToId(c)).ToArray();

    /// <summary>Comma-separated stored ids for CHECK constraints, derived from the Domain rule table.</summary>
    internal static string IdList(Func<StockLocation, bool> predicate) =>
        string.Join(", ", StockLocations.All.Where(predicate).Select(l => ToId(l.Code)).OrderBy(i => i));
}
