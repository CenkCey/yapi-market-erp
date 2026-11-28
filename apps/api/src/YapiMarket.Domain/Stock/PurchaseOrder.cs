namespace YapiMarket.Domain.Stock;

/// <summary>
/// Purchase order states (ADR-050 P3): SUBMITTED -> PARTIALLY_RECEIVED (slice S4) -> COMPLETED | CLOSED_SHORT | CANCELLED. The last three are final.
/// There is no DRAFT, AWAITING_SHIPMENT or IN_TRANSIT state that moves stock.
/// </summary>
public enum PurchaseOrderStatus
{
    Submitted = 1,
    PartiallyReceived = 2,
    Completed = 3,
    ClosedShort = 4,
    Cancelled = 5,
}

public static class PurchaseOrderStatuses
{
    public static string ToWire(PurchaseOrderStatus status) => status switch
    {
        PurchaseOrderStatus.Submitted => "SUBMITTED",
        PurchaseOrderStatus.PartiallyReceived => "PARTIALLY_RECEIVED",
        PurchaseOrderStatus.Completed => "COMPLETED",
        PurchaseOrderStatus.ClosedShort => "CLOSED_SHORT",
        PurchaseOrderStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown purchase order status."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out PurchaseOrderStatus status)
    {
        foreach (var candidate in Enum.GetValues<PurchaseOrderStatus>())
        {
            if (ToWire(candidate) == wireValue)
            {
                status = candidate;
                return true;
            }
        }

        status = default;
        return false;
    }
}

/// <summary>Shipment tracking of an order (ADR-050 S5a): informational, no stock effect, independent of <see cref="PurchaseOrderStatus"/>.</summary>
public static class PurchaseOrderShipmentStatuses
{
    public const string AwaitingShipment = "AWAITING_SHIPMENT";
    public const string InTransit = "IN_TRANSIT";

    public static readonly IReadOnlyList<string> All = [AwaitingShipment, InTransit];
}

/// <summary>Rules of the purchase order state machine that need no storage (ADR-050, P12: closing exists only at order level).</summary>
public static class PurchaseOrderRules
{
    /// <summary>Only SUBMITTED and PARTIALLY_RECEIVED can be closed (409 INVALID_STATE_TRANSITION otherwise).</summary>
    public static DomainResult RequireOpen(PurchaseOrderStatus status) =>
        status is PurchaseOrderStatus.Submitted or PurchaseOrderStatus.PartiallyReceived
            ? DomainResult.Success()
            : DomainResult.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, $"The purchase order is {PurchaseOrderStatuses.ToWire(status)} and cannot be closed."));

    /// <summary>Only SUBMITTED and PARTIALLY_RECEIVED orders take a goods receipt (409 INVALID_STATE_TRANSITION otherwise).</summary>
    public static DomainResult RequireReceivable(PurchaseOrderStatus status) =>
        status is PurchaseOrderStatus.Submitted or PurchaseOrderStatus.PartiallyReceived
            ? DomainResult.Success()
            : DomainResult.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, $"The purchase order is {PurchaseOrderStatuses.ToWire(status)} and cannot take a goods receipt."));

    /// <summary>
    /// The state after a goods receipt (ADR-050 S4): COMPLETED when nothing is open on any line (a rejected quantity stays open, D3), PARTIALLY_RECEIVED once anything was
    /// accepted on the order, otherwise unchanged (a receipt that only rejected goods keeps SUBMITTED, so a later close still means CANCELLED).
    /// </summary>
    public static PurchaseOrderStatus ReceivedStatus(PurchaseOrderStatus current, Quantity totalOpenAfter, Quantity totalReceivedAfter) =>
        totalOpenAfter.IsZero ? PurchaseOrderStatus.Completed : totalReceivedAfter.IsPositive ? PurchaseOrderStatus.PartiallyReceived : current;

    /// <summary>Only SUBMITTED and PARTIALLY_RECEIVED orders take a shipment edit (ADR-050 S5a; 409 INVALID_STATE_TRANSITION otherwise).</summary>
    public static DomainResult RequireShipmentEditable(PurchaseOrderStatus status) =>
        status is PurchaseOrderStatus.Submitted or PurchaseOrderStatus.PartiallyReceived
            ? DomainResult.Success()
            : DomainResult.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, $"The purchase order is {PurchaseOrderStatuses.ToWire(status)} and its shipment cannot be changed."));

    /// <summary>The state a close leads to: CANCELLED when nothing was received on any line, otherwise CLOSED_SHORT.</summary>
    public static PurchaseOrderStatus ClosedStatus(Quantity totalReceived) =>
        totalReceived.IsZero ? PurchaseOrderStatus.Cancelled : PurchaseOrderStatus.ClosedShort;
}
