using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// EF value converters of the stock core. Wire strings (not enum numerics) are what is stored for movement type, reference type
/// and document status, so stored data stays readable and independent of enum order. Converters throw on unknown stored text
/// (corrupt data) instead of mapping to a default.
/// </summary>
internal static class StockConversions
{
    public static readonly ValueConverter<Quantity, decimal> QuantityConverter = new(q => q.Value, d => Quantity.From(d));

    public static readonly ValueConverter<StockLocationCode, byte> LocationConverter =
        new(c => StockLocationIds.ToId(c), id => StockLocationIds.FromId(id));

    public static readonly ValueConverter<MovementType, string> MovementTypeConverter =
        new(t => MovementTypes.ToWire(t), s => ParseMovementType(s));

    public static readonly ValueConverter<MovementReferenceType, string> ReferenceTypeConverter =
        new(t => MovementReferenceTypes.ToWire(t), s => ParseReferenceType(s));

    public static readonly ValueConverter<OpeningBalanceStatus, string> OpeningStatusConverter =
        new(s => OpeningBalanceStatuses.ToWire(s), s => ParseOpeningStatus(s));

    public static readonly ValueConverter<SaleStatus, string> SaleStatusConverter =
        new(s => SaleStatuses.ToWire(s), s => ParseSaleStatus(s));

    public static readonly ValueConverter<StockCountStatus, string> StockCountStatusConverter =
        new(s => StockCountStatuses.ToWire(s), s => ParseStockCountStatus(s));

    public static readonly ValueConverter<StockCountReason, string> StockCountReasonConverter =
        new(r => StockCountReasons.ToWire(r), s => ParseStockCountReason(s));

    public static readonly ValueConverter<StockLocationKind, string> LocationKindConverter =
        new(k => k.ToString(), s => Enum.Parse<StockLocationKind>(s));

    public static readonly ValueConverter<ReplenishmentStatus, string> ReplenishmentStatusConverter =
        new(s => ReplenishmentStatuses.ToWire(s), s => ParseReplenishmentStatus(s));

    public static readonly ValueConverter<ReplenishmentTriggerType, string> ReplenishmentTriggerTypeConverter =
        new(t => ReplenishmentTriggerTypes.ToWire(t), s => ParseReplenishmentTriggerType(s));

    public static readonly ValueConverter<ReplenishmentEventType, string> ReplenishmentEventTypeConverter =
        new(t => ReplenishmentEventTypes.ToWire(t), s => ParseReplenishmentEventType(s));

    private static ReplenishmentStatus ParseReplenishmentStatus(string wire) =>
        ReplenishmentStatuses.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored replenishment status '{wire}'.");

    private static ReplenishmentTriggerType ParseReplenishmentTriggerType(string wire) =>
        ReplenishmentTriggerTypes.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored replenishment trigger type '{wire}'.");

    private static ReplenishmentEventType ParseReplenishmentEventType(string wire) =>
        ReplenishmentEventTypes.TryParse(wire, out var v) ? v : throw new InvalidOperationException($"Unknown stored replenishment event type '{wire}'.");

    private static MovementType ParseMovementType(string wire) =>
        MovementTypes.TryParse(wire, out var type) ? type : throw new InvalidOperationException($"Unknown stored movement type '{wire}'.");

    private static MovementReferenceType ParseReferenceType(string wire) => wire switch
    {
        "OPENING_BALANCE" => MovementReferenceType.OpeningBalance,
        "SALE" => MovementReferenceType.Sale,
        "STOCK_COUNT" => MovementReferenceType.StockCount,
        "REPLENISHMENT_SHIPMENT" => MovementReferenceType.ReplenishmentShipment,
        "GOODS_RECEIPT" => MovementReferenceType.GoodsReceipt,
        _ => throw new InvalidOperationException($"Unknown stored reference type '{wire}'."),
    };

    private static SaleStatus ParseSaleStatus(string wire) =>
        SaleStatuses.TryParse(wire, out var status) ? status : throw new InvalidOperationException($"Unknown stored sale status '{wire}'.");

    private static StockCountStatus ParseStockCountStatus(string wire) =>
        StockCountStatuses.TryParse(wire, out var status) ? status : throw new InvalidOperationException($"Unknown stored stock count status '{wire}'.");

    private static StockCountReason ParseStockCountReason(string wire) =>
        StockCountReasons.TryParse(wire, out var reason) ? reason : throw new InvalidOperationException($"Unknown stored stock count reason '{wire}'.");

    private static OpeningBalanceStatus ParseOpeningStatus(string wire) =>
        OpeningBalanceStatuses.TryParse(wire, out var status) ? status : throw new InvalidOperationException($"Unknown stored document status '{wire}'.");
}
