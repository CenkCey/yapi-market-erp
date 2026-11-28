using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Read models mirror docs/contracts/openapi.yaml (approved for implementation). Quantities stay typed
// (Quantity); the JSON string form ("12.000") is an API serialisation concern. Instants are UTC.

/// <summary>
/// Unit as shown with stock. Separate from the catalog <see cref="UnitSummary"/> so the catalog contract (0.4.2) is unchanged until the
/// API step merges contract 0.5.0, which adds <c>allowsFractionalQuantity</c> to UnitSummary.
/// </summary>
public sealed record StockUnitSummary(int UnitId, string Code, string Name, bool AllowsFractionalQuantity);

/// <summary><c>Available = OnHand - Reserved</c> and is never negative.</summary>
public sealed record LocationBalance(Quantity OnHand, Quantity Reserved, Quantity Available);

/// <summary>
/// Physical stock of a variant. <see cref="Total"/> = shelf + warehouse + in-transit OnHand (ADR-039 D14). <see cref="Committed"/> (ADR-049 D5, contract 0.5.10) is what the
/// open replenishment request still needs and has neither reserved nor shipped; derived on read, not physical stock.
/// </summary>
public sealed record VariantStock(LocationBalance Shelf, LocationBalance Warehouse, LocationBalance InTransit, Quantity Total, Quantity Committed = default)
{
    /// <summary>Builds the stock with the D14 total. Throws <see cref="OverflowException"/> only if the total exceeds decimal(18,3).</summary>
    public static VariantStock Create(LocationBalance shelf, LocationBalance warehouse, LocationBalance inTransit, Quantity committed = default) =>
        new(shelf, warehouse, inTransit, shelf.OnHand.Add(warehouse.OnHand).Add(inTransit.OnHand), committed);
}

public sealed record StockBalanceItem(
    int VariantId,
    string Sku,
    bool IsActive,
    StockUnitSummary Unit,
    ProductFamilySummary ProductFamily,
    VariantStock Stock,
    Quantity? ShelfMinimum = null,
    Quantity? WarehouseMinimum = null,
    decimal WarehouseProjected = 0m);

public sealed record UserSummary(Guid UserId, string DisplayName);

public sealed record StockMovementItem(
    long MovementId,
    MovementType MovementType,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    StockLocationCode From,
    StockLocationCode To,
    Quantity Quantity,
    MovementReference Reference,
    long? ReversalOfMovementId,
    UserSummary CreatedBy,
    DateTimeOffset OccurredAt);

/// <summary>
/// Keyset page, newest first. <see cref="HasMore"/> is true when at least one older movement matches; the caller then issues a
/// cursor from the LAST item's id (<see cref="StockMovementCursorCodec"/>). Implementations fetch pageSize + 1 rows to know this.
/// </summary>
public sealed record StockMovementPage(IReadOnlyList<StockMovementItem> Items, bool HasMore);

public sealed record OpeningBalanceLineView(
    long LineId,
    int VariantId,
    string Sku,
    string ProductFamilyName,
    StockUnitSummary Unit,
    bool IsActive,
    StockLocationCode Location,
    Quantity Quantity);

/// <summary>Document with all lines (at most 1000, ordered by LineId). <see cref="ETag"/> goes to the response header, not the body.</summary>
public sealed record OpeningBalanceDetail(
    long OpeningBalanceId,
    OpeningBalanceStatus Status,
    IReadOnlyList<OpeningBalanceLineView> Lines,
    DateTimeOffset CreatedAt,
    UserSummary CreatedBy,
    DateTimeOffset? PostedAt,
    UserSummary? PostedBy,
    DateTimeOffset? CancelledAt,
    UserSummary? CancelledBy,
    EntityTag ETag);

public sealed record OpeningBalanceListItem(
    long OpeningBalanceId,
    OpeningBalanceStatus Status,
    int LineCount,
    DateTimeOffset CreatedAt,
    UserSummary CreatedBy,
    DateTimeOffset? PostedAt);
