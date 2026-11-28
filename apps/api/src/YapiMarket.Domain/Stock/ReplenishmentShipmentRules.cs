namespace YapiMarket.Domain.Stock;

/// <summary>
/// Shipment states and rules of the receipt flow (ADR-049 amendment 3, slice S3). The persistence entity lives in Infrastructure (its CLR name is part of the EF model
/// snapshot), so the rules are pure functions over values: the handler reads the shipment under its row lock, asks the rule, posts the ledger movement and has the
/// repository store the decision.
/// </summary>
public static class ReplenishmentShipmentStatuses
{
    public const string InTransit = "IN_TRANSIT";
    public const string Received = "RECEIVED";
    public const string Discrepancy = "DISCREPANCY";
    public const string Resolved = "RESOLVED";
}

/// <summary>How the whole difference of a short receipt is settled (ADR-049 amendment 3). Split resolutions are not supported.</summary>
public enum ShipmentResolution
{
    ReturnToWarehouse = 1,
    WriteOff = 2,
}

public static class ShipmentResolutions
{
    public static string ToWire(ShipmentResolution resolution) => resolution switch
    {
        ShipmentResolution.ReturnToWarehouse => "RETURN_TO_WAREHOUSE",
        ShipmentResolution.WriteOff => "WRITE_OFF",
        _ => throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "Unknown resolution."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out ShipmentResolution resolution)
    {
        foreach (var candidate in Enum.GetValues<ShipmentResolution>())
        {
            if (ToWire(candidate) == wireValue)
            {
                resolution = candidate;
                return true;
            }
        }

        resolution = default;
        return false;
    }
}

/// <summary>Decision of <see cref="ReplenishmentShipmentRules.Receive"/>: the new status and the two stored quantities (Received + Discrepancy = shipped quantity).</summary>
public sealed record ReceiptDecision(string Status, Quantity Received, Quantity Discrepancy);

/// <summary>Decision of <see cref="ReplenishmentShipmentRules.Resolve"/>: the trimmed reason that is stored.</summary>
public sealed record ResolutionDecision(string Reason);

public static class ReplenishmentShipmentRules
{
    /// <summary>
    /// Receipt of a shipment (only from IN_TRANSIT, else INVALID_STATE_TRANSITION). Order: state, bounds (400), fraction rule (FRACTION_NOT_ALLOWED), above the shipped quantity
    /// (QUANTITY_EXCEEDS_SHIPPED). Zero received is allowed (everything missing). Received = shipped gives RECEIVED, anything less DISCREPANCY.
    /// </summary>
    public static DomainResult<ReceiptDecision> Receive(string status, Quantity shipped, Quantity received, bool allowsFractionalQuantity)
    {
        if (status != ReplenishmentShipmentStatuses.InTransit)
        {
            return DomainResult<ReceiptDecision>.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, StateMessage(status)));
        }

        if (!received.IsWithinSingleLineBound)
        {
            return DomainResult<ReceiptDecision>.Failure(DomainError.Validation(
                [new ValidationIssue("receivedQuantity", ValidationIssueCodes.ExceedsMaximum,
                    $"receivedQuantity must be at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.")]));
        }

        if (!allowsFractionalQuantity && !received.IsIntegral)
        {
            return DomainResult<ReceiptDecision>.Failure(new DomainError(StockErrorCodes.FractionNotAllowed, "The unit of the variant does not allow fractions."));
        }

        if (received > shipped)
        {
            return DomainResult<ReceiptDecision>.Failure(new DomainError(StockErrorCodes.QuantityExceedsShipped, "The received quantity is above the shipped quantity."));
        }

        return DomainResult<ReceiptDecision>.Success(received == shipped
            ? new ReceiptDecision(ReplenishmentShipmentStatuses.Received, received, Quantity.Zero)
            : new ReceiptDecision(ReplenishmentShipmentStatuses.Discrepancy, received, shipped.Subtract(received)));
    }

    /// <summary>Resolution of a short receipt (only from DISCREPANCY, else INVALID_STATE_TRANSITION): the reason is trimmed, 1..500 characters.</summary>
    public static DomainResult<ResolutionDecision> Resolve(string status, string? reason)
    {
        if (status != ReplenishmentShipmentStatuses.Discrepancy)
        {
            return DomainResult<ResolutionDecision>.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, StateMessage(status)));
        }

        return SaleLineRules.ValidateReason(reason, out var trimmed) is { } issue
            ? DomainResult<ResolutionDecision>.Failure(DomainError.Validation([issue]))
            : DomainResult<ResolutionDecision>.Success(new ResolutionDecision(trimmed));
    }

    private static string StateMessage(string status) => status switch
    {
        ReplenishmentShipmentStatuses.InTransit => "The shipment is still in transit and has no discrepancy to resolve.",
        ReplenishmentShipmentStatuses.Discrepancy => "The shipment was already received; its difference is waiting for a resolution.",
        ReplenishmentShipmentStatuses.Resolved => "The shipment is already received and its difference is resolved.",
        _ => "The shipment was already received.",
    };
}
