namespace YapiMarket.Domain.Stock;

/// <summary>Procurement request states (ADR-050): PENDING_APPROVAL moves to CONVERTED_TO_PO (slice S3) or REJECTED; both are final. There is no CANCELLED (P4).</summary>
public enum ProcurementStatus
{
    PendingApproval = 1,
    ConvertedToPo = 2,
    Rejected = 3,
}

public static class ProcurementStatuses
{
    public static string ToWire(ProcurementStatus status) => status switch
    {
        ProcurementStatus.PendingApproval => "PENDING_APPROVAL",
        ProcurementStatus.ConvertedToPo => "CONVERTED_TO_PO",
        ProcurementStatus.Rejected => "REJECTED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown procurement status."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out ProcurementStatus status)
    {
        foreach (var candidate in Enum.GetValues<ProcurementStatus>())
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

public enum ProcurementEventType
{
    Created = 1,
    QuantityChanged = 2,
    SupplierChanged = 3,
    Rejected = 4,
    ConvertedToPo = 5,
}

public static class ProcurementEventTypes
{
    public static string ToWire(ProcurementEventType type) => type switch
    {
        ProcurementEventType.Created => "CREATED",
        ProcurementEventType.QuantityChanged => "QUANTITY_CHANGED",
        ProcurementEventType.SupplierChanged => "SUPPLIER_CHANGED",
        ProcurementEventType.Rejected => "REJECTED",
        ProcurementEventType.ConvertedToPo => "CONVERTED_TO_PO",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown procurement event type."),
    };

    public static bool TryParse(string? wireValue, out ProcurementEventType type)
    {
        foreach (var candidate in Enum.GetValues<ProcurementEventType>())
        {
            if (ToWire(candidate) == wireValue)
            {
                type = candidate;
                return true;
            }
        }

        type = default;
        return false;
    }
}

/// <summary>
/// The warehouse need of one variant (ADR-050 invariants, ADR-008, ADR-010, ADR-012): <c>Projected = OnHand - Reserved - Committed + Incoming</c>
/// (may be negative, so it is a plain decimal, never a <see cref="Quantity"/>). The trigger is <c>OnHand &lt;= minimum OR projected &lt;= minimum</c> (ADR-012);
/// the amount is <c>target - projected</c> (order-up-to, ADR-008) and a request exists only when that amount is above zero.
/// </summary>
public static class ProcurementRules
{
    public static decimal Projected(Quantity onHand, Quantity reserved, Quantity committed, Quantity incoming) =>
        onHand.Value - reserved.Value - committed.Value + incoming.Value;

    /// <summary>
    /// The suggested order quantity <c>max(0, target - projected)</c>, capped at the single-line bound. Zero when the target is unset or already covered.
    /// shortcut: the cap is not an error (a target near 999999999 is not a real case); a larger need is shown capped.
    /// </summary>
    public static Quantity Suggest(decimal? target, decimal projected)
    {
        if (target is not { } t || t - projected <= 0m)
        {
            return Quantity.Zero;
        }

        return Quantity.From(Math.Min(t - projected, StockLimits.MaxOpeningLineQuantity));
    }

    /// <summary>
    /// The creation decision for one variant. Null = no request: variant inactive, a pending request exists, the minimum or the target is unset
    /// (an unset policy value triggers nothing), the trigger is not reached, or there is nothing to order.
    /// </summary>
    public static Quantity? DecideQuantity(
        bool isActive, bool hasPending, Quantity? minimum, Quantity? target, Quantity onHand, Quantity reserved, Quantity committed, Quantity incoming)
    {
        if (!isActive || hasPending || minimum is not { } min || target is not { } tgt)
        {
            return null;
        }

        var projected = Projected(onHand, reserved, committed, incoming);
        if (onHand > min && projected > min.Value)
        {
            return null;
        }

        var quantity = Suggest(tgt.Value, projected);
        return quantity.IsPositive ? quantity : null;
    }

    /// <summary>Edit rules shared by the quantity and the supplier change: only a PENDING_APPROVAL request can change (409 INVALID_STATE_TRANSITION otherwise).</summary>
    public static DomainResult RequirePending(ProcurementStatus status) =>
        status == ProcurementStatus.PendingApproval
            ? DomainResult.Success()
            : DomainResult.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, $"The procurement request is {ProcurementStatuses.ToWire(status)}, not PENDING_APPROVAL."));

    /// <summary>The new quantity of a pending request must be integral when the unit does not allow fractions (the 400 bounds are checked by the caller first).</summary>
    public static DomainResult CheckQuantity(Quantity quantity, bool unitAllowsFractions) =>
        !unitAllowsFractions && !quantity.IsIntegral
            ? DomainResult.Failure(new DomainError(StockErrorCodes.FractionNotAllowed, "The quantity has fractions but the unit does not allow them."))
            : DomainResult.Success();
}
