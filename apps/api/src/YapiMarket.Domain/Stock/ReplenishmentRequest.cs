namespace YapiMarket.Domain.Stock;

/// <summary>Replenishment request state (ADR-049 D2). Slice S1 uses only Created and Cancelled; the rest are reserved for S2/S3. 0 is unused.</summary>
public enum ReplenishmentStatus
{
    Created = 1,
    Preparing = 2,
    OnHold = 3,
    PartiallyShipped = 4,
    Shipped = 5,
    Completed = 6,
    Cancelled = 7,
}

public static class ReplenishmentStatuses
{
    public static string ToWire(ReplenishmentStatus status) => status switch
    {
        ReplenishmentStatus.Created => "CREATED",
        ReplenishmentStatus.Preparing => "PREPARING",
        ReplenishmentStatus.OnHold => "ON_HOLD",
        ReplenishmentStatus.PartiallyShipped => "PARTIALLY_SHIPPED",
        ReplenishmentStatus.Shipped => "SHIPPED",
        ReplenishmentStatus.Completed => "COMPLETED",
        ReplenishmentStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown status."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out ReplenishmentStatus status)
    {
        foreach (var candidate in Enum.GetValues<ReplenishmentStatus>())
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

    /// <summary>
    /// Open = blocks a second request for the variant (filtered unique index). Everything except the two terminal states.
    /// SHIPPED is open on purpose (goods still in transit, discrepancy / cancel-remainder possible in S3); open question for the architect.
    /// </summary>
    public static bool IsOpen(ReplenishmentStatus status) => status is not (ReplenishmentStatus.Completed or ReplenishmentStatus.Cancelled);
}

/// <summary>What caused the evaluator to create the request (ADR-049 amendment 1 callers).</summary>
public enum ReplenishmentTriggerType
{
    Sale = 1,
    SaleCancel = 2,
    CountApproval = 3,
    Opening = 4,
    PolicyChange = 5,
    VariantActivation = 6,
    Receipt = 7,
    RemainderCancel = 8,
    DiscrepancyResolution = 9,

    // ADR-050: evaluator callers that can only create a PROCUREMENT request (never stored on a shelf request; see ReplenishmentTriggerTypes.IsShelfTrigger).
    ReplenishmentEdit = 10,
    PoClose = 11,
    GoodsReceipt = 12,
}

public static class ReplenishmentTriggerTypes
{
    /// <summary>False for the triggers that exist only for the procurement rule: the shelf rule ignores them and the shelf CHECK does not allow them.</summary>
    public static bool IsShelfTrigger(ReplenishmentTriggerType type) => type < ReplenishmentTriggerType.ReplenishmentEdit;

    public static string ToWire(ReplenishmentTriggerType type) => type switch
    {
        ReplenishmentTriggerType.Sale => "SALE",
        ReplenishmentTriggerType.SaleCancel => "SALE_CANCEL",
        ReplenishmentTriggerType.CountApproval => "COUNT_APPROVAL",
        ReplenishmentTriggerType.Opening => "OPENING",
        ReplenishmentTriggerType.PolicyChange => "POLICY_CHANGE",
        ReplenishmentTriggerType.VariantActivation => "VARIANT_ACTIVATION",
        ReplenishmentTriggerType.Receipt => "RECEIPT",
        ReplenishmentTriggerType.RemainderCancel => "REMAINDER_CANCEL",
        ReplenishmentTriggerType.DiscrepancyResolution => "DISCREPANCY_RESOLUTION",
        ReplenishmentTriggerType.ReplenishmentEdit => "REPLENISHMENT_EDIT",
        ReplenishmentTriggerType.PoClose => "PO_CLOSE",
        ReplenishmentTriggerType.GoodsReceipt => "GOODS_RECEIPT",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown trigger type."),
    };

    public static bool TryParse(string? wireValue, out ReplenishmentTriggerType type)
    {
        foreach (var candidate in Enum.GetValues<ReplenishmentTriggerType>())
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

public enum ReplenishmentEventType
{
    Created = 1,
    QuantityChanged = 2,
    Cancelled = 3,
    PreparationStarted = 4,
    ReservationChanged = 5,
    PutOnHold = 6,
    Shipped = 7,
    Completed = 8,
    RemainderCancelled = 9,
}

public static class ReplenishmentEventTypes
{
    public static string ToWire(ReplenishmentEventType type) => type switch
    {
        ReplenishmentEventType.Created => "CREATED",
        ReplenishmentEventType.QuantityChanged => "QUANTITY_CHANGED",
        ReplenishmentEventType.Cancelled => "CANCELLED",
        ReplenishmentEventType.PreparationStarted => "PREPARATION_STARTED",
        ReplenishmentEventType.ReservationChanged => "RESERVATION_CHANGED",
        ReplenishmentEventType.PutOnHold => "PUT_ON_HOLD",
        ReplenishmentEventType.Shipped => "SHIPPED",
        ReplenishmentEventType.Completed => "COMPLETED",
        ReplenishmentEventType.RemainderCancelled => "REMAINDER_CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown event type."),
    };

    public static bool TryParse(string? wireValue, out ReplenishmentEventType type)
    {
        foreach (var candidate in Enum.GetValues<ReplenishmentEventType>())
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
/// Replenishment request (ADR-049, amendments 1 and 2; slices S1, S2). Behaviour: create via the evaluator only, edit and cancel in CREATED, prepare, hold and ship (S2). A planning row, never a stock mover. <see cref="IsOpen"/> is stored (CHECK-tied
/// to <see cref="Status"/>) so the filtered unique index (one open request per variant) can use it. <see cref="ShelfQuantityAtTrigger"/> is
/// SHELF_AREA OnHand + TRANSIT InTransit at creation (ADR-012). The system creates requests, so there is no creator user.
/// </summary>
public class ReplenishmentRequest
{
    public long Id { get; set; }
    public int VariantId { get; set; }
    public ReplenishmentStatus Status { get; set; }
    public bool IsOpen { get; set; }
    public Quantity InitialQuantity { get; set; }
    public Quantity Quantity { get; set; }
    public ReplenishmentTriggerType TriggerType { get; set; }
    public long? TriggerReferenceId { get; set; }
    public Quantity ShelfQuantityAtTrigger { get; set; }
    public Quantity ShelfMinimumAtTrigger { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    /// <summary>Null when CANCELLED by the system (reserved); a user for the S1 cancel endpoint.</summary>
    public Guid? CancelledByUserId { get; set; }

    public string? CancelReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public byte[] RowVersion { get; set; } = [];

    /// <summary>Quantity reserved at the WAREHOUSE for this request (S2). The sum over open requests equals WAREHOUSE.Reserved (ADR-049 D5).</summary>
    public Quantity ReservedQuantity { get; set; }

    /// <summary>Quantity already shipped (sum of the shipments, S2).</summary>
    public Quantity ShippedQuantity { get; set; }

    public DateTimeOffset? PreparedAt { get; set; }
    public Guid? PreparedByUserId { get; set; }

    /// <summary>Quantity of the remainder that was cancelled (ADR-049 amendment 3, S3). Greater than 0 only in SHIPPED, COMPLETED or CANCELLED.</summary>
    public Quantity CancelledQuantity { get; set; }

    /// <summary>Still to ship: Quantity - ShippedQuantity - CancelledQuantity.</summary>
    public Quantity Remaining => Quantity.Subtract(ShippedQuantity).Subtract(CancelledQuantity);

    /// <summary>
    /// A new CREATED request. Called ONLY by the threshold evaluator (a source-scan test pins it): requests are never created by a user.
    /// The caller guarantees that <paramref name="quantity"/> is greater than 0 (the database CHECK is the backstop).
    /// </summary>
    public static ReplenishmentRequest Create(
        int variantId, Quantity quantity, ReplenishmentTriggerType trigger, long? triggerReferenceId,
        Quantity shelfQuantityAtTrigger, Quantity shelfMinimumAtTrigger, DateTimeOffset now) => new()
    {
        VariantId = variantId,
        Status = ReplenishmentStatus.Created,
        IsOpen = true,
        InitialQuantity = quantity,
        Quantity = quantity,
        TriggerType = trigger,
        TriggerReferenceId = triggerReferenceId,
        ShelfQuantityAtTrigger = shelfQuantityAtTrigger,
        ShelfMinimumAtTrigger = shelfMinimumAtTrigger,
        CreatedAt = now,
    };

    /// <summary>
    /// Edit of the quantity (ADR-049 D3, slice S1): only in CREATED; greater than 0, at most <see cref="StockLimits.MaxOpeningLineQuantity"/>, integral when the unit
    /// does not allow fractions. Order: state (REQUEST_LOCKED / INVALID_STATE_TRANSITION), validation, fraction rule. Success carries the QUANTITY_CHANGED event, or null
    /// when the quantity is unchanged (nothing is modified, so the ETag stays).
    /// </summary>
    public DomainResult<ReplenishmentEvent?> ChangeQuantity(Quantity quantity, bool allowsFractionalQuantity, Guid actorUserId, DateTimeOffset now)
    {
        if (CheckEditable() is { } blocked)
        {
            return DomainResult<ReplenishmentEvent?>.Failure(blocked);
        }

        if (!quantity.IsPositive || !quantity.IsWithinSingleLineBound)
        {
            var message = $"quantity must be greater than 0 and at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.";
            return DomainResult<ReplenishmentEvent?>.Failure(DomainError.Validation(
                [new ValidationIssue("quantity", quantity.IsPositive ? ValidationIssueCodes.ExceedsMaximum : ValidationIssueCodes.NotPositive, message)]));
        }

        if (!allowsFractionalQuantity && !quantity.IsIntegral)
        {
            return DomainResult<ReplenishmentEvent?>.Failure(new DomainError(StockErrorCodes.FractionNotAllowed, "The unit of the variant does not allow fractions."));
        }

        if (quantity == Quantity)
        {
            return DomainResult<ReplenishmentEvent?>.Success(null);
        }

        var change = new ReplenishmentEvent
        {
            ReplenishmentRequestId = Id,
            Type = ReplenishmentEventType.QuantityChanged,
            OldQuantity = Quantity,
            NewQuantity = quantity,
            ActorUserId = actorUserId,
            OccurredAt = now,
        };
        Quantity = quantity;
        return DomainResult<ReplenishmentEvent?>.Success(change);
    }

    /// <summary>CREATED to CANCELLED (S1) with a mandatory reason (1..500 after trimming). The request is no longer open, so the variant can get a new one.</summary>
    public DomainResult<ReplenishmentEvent> Cancel(Guid actorUserId, string? reason, DateTimeOffset now)
    {
        if (CheckEditable() is { } blocked)
        {
            return DomainResult<ReplenishmentEvent>.Failure(blocked);
        }

        if (SaleLineRules.ValidateReason(reason, out var trimmed) is { } issue)
        {
            return DomainResult<ReplenishmentEvent>.Failure(DomainError.Validation([issue]));
        }

        Status = ReplenishmentStatus.Cancelled;
        IsOpen = false;
        CancelledAt = now < CreatedAt ? CreatedAt : now; // the CHECK requires CancelledAt >= CreatedAt
        CancelledByUserId = actorUserId;
        CancelReason = trimmed;
        return DomainResult<ReplenishmentEvent>.Success(new ReplenishmentEvent
        {
            ReplenishmentRequestId = Id,
            Type = ReplenishmentEventType.Cancelled,
            ActorUserId = actorUserId,
            OccurredAt = CancelledAt.Value,
        });
    }

    /// <summary>
    /// Prepare (ADR-049 amendment 2, from CREATED, ON_HOLD, PREPARING or PARTIALLY_SHIPPED): reserves <c>min(Remaining - Reserved, available)</c>. Nothing left to reserve is a
    /// no-op (no event, same ETag). Nothing available: CREATED starts preparation and waits in ON_HOLD (ADR-049 D4); any other state is INSUFFICIENT_STOCK (O2).
    /// Afterwards Shipped 0 is PREPARING, otherwise PARTIALLY_SHIPPED. The caller reserves <see cref="PreparationOutcome.Reserve"/> at the ledger.
    /// </summary>
    public DomainResult<PreparationOutcome> Prepare(Quantity warehouseAvailable, Guid actorUserId, DateTimeOffset now)
    {
        if (Status is not (ReplenishmentStatus.Created or ReplenishmentStatus.OnHold or ReplenishmentStatus.Preparing or ReplenishmentStatus.PartiallyShipped))
        {
            return DomainResult<PreparationOutcome>.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, StateMessage()));
        }

        var need = Remaining.Subtract(ReservedQuantity);
        if (need.IsZero)
        {
            return DomainResult<PreparationOutcome>.Success(new PreparationOutcome(Quantity.Zero, []));
        }

        var started = Status == ReplenishmentStatus.Created;
        var amount = warehouseAvailable < need ? warehouseAvailable : need;
        // Nothing to reserve and not the first prepare: 409, no change (ON_HOLD stays 409, O2), except a PARTIALLY_SHIPPED request that holds no reservation: it waits in
        // ON_HOLD with a system reason (ADR-049 amendment 3), like a first prepare without stock.
        var topUpWithoutReservation = Status == ReplenishmentStatus.PartiallyShipped && ReservedQuantity.IsZero;
        if (amount.IsZero && !started && !topUpWithoutReservation)
        {
            return DomainResult<PreparationOutcome>.Failure(new DomainError(StockErrorCodes.InsufficientStock, "No stock is available at the warehouse. Nothing was reserved."));
        }

        var before = ReservedQuantity;
        ReservedQuantity = before.Add(amount);
        PreparedAt ??= now < CreatedAt ? CreatedAt : now;
        PreparedByUserId ??= actorUserId;
        var events = new List<ReplenishmentEvent>();
        if (started)
        {
            events.Add(NewEvent(ReplenishmentEventType.PreparationStarted, actorUserId, now, null, ReservedQuantity));
        }
        else if (!amount.IsZero)
        {
            events.Add(NewEvent(ReplenishmentEventType.ReservationChanged, actorUserId, now, before, ReservedQuantity));
        }

        if (amount.IsZero)
        {
            Status = ReplenishmentStatus.OnHold; // ADR-022: no stock yet; the warehouse resumes it by hand (Q4)
            events.Add(NewEvent(ReplenishmentEventType.PutOnHold, actorUserId, now, null, null, "No stock was available at the warehouse when the request was prepared."));
        }
        else
        {
            Status = ShippedQuantity.IsZero ? ReplenishmentStatus.Preparing : ReplenishmentStatus.PartiallyShipped;
        }

        return DomainResult<PreparationOutcome>.Success(new PreparationOutcome(amount, events));
    }

    /// <summary>
    /// Hold (ADR-049 amendment 2, from PREPARING or PARTIALLY_SHIPPED): releases the whole reservation and sets ON_HOLD, reason 1..500 after trimming. The caller releases
    /// <see cref="HoldOutcome.Release"/> at the ledger.
    /// </summary>
    public DomainResult<HoldOutcome> Hold(Guid actorUserId, string? reason, DateTimeOffset now)
    {
        if (Status is not (ReplenishmentStatus.Preparing or ReplenishmentStatus.PartiallyShipped))
        {
            return DomainResult<HoldOutcome>.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, StateMessage()));
        }

        if (SaleLineRules.ValidateReason(reason, out var trimmed) is { } issue)
        {
            return DomainResult<HoldOutcome>.Failure(DomainError.Validation([issue]));
        }

        var released = ReservedQuantity;
        var events = new List<ReplenishmentEvent>();
        if (!released.IsZero)
        {
            events.Add(NewEvent(ReplenishmentEventType.ReservationChanged, actorUserId, now, released, Quantity.Zero));
        }

        ReservedQuantity = Quantity.Zero;
        Status = ReplenishmentStatus.OnHold;
        events.Add(NewEvent(ReplenishmentEventType.PutOnHold, actorUserId, now, null, null, trimmed));
        return DomainResult<HoldOutcome>.Success(new HoldOutcome(released, events));
    }

    /// <summary>
    /// Ship (ADR-049 amendment 2, from PREPARING or PARTIALLY_SHIPPED): <paramref name="quantity"/> greater than 0, within the single-line bound, integral when the unit says so
    /// and at most <see cref="ReservedQuantity"/> (QUANTITY_EXCEEDS_RESERVED). Order: state, validation, fraction rule, reserved. Remaining 0 gives SHIPPED (still open until S3),
    /// else PARTIALLY_SHIPPED with any leftover reservation kept. The returned event has no ShipmentId yet: the caller sets it after inserting the shipment.
    /// </summary>
    public DomainResult<ReplenishmentEvent> Ship(Quantity quantity, bool allowsFractionalQuantity, Guid actorUserId, DateTimeOffset now)
    {
        if (Status is not (ReplenishmentStatus.Preparing or ReplenishmentStatus.PartiallyShipped))
        {
            return DomainResult<ReplenishmentEvent>.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, StateMessage()));
        }

        if (!quantity.IsPositive || !quantity.IsWithinSingleLineBound)
        {
            var message = $"quantity must be greater than 0 and at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.";
            return DomainResult<ReplenishmentEvent>.Failure(DomainError.Validation(
                [new ValidationIssue("quantity", quantity.IsPositive ? ValidationIssueCodes.ExceedsMaximum : ValidationIssueCodes.NotPositive, message)]));
        }

        if (!allowsFractionalQuantity && !quantity.IsIntegral)
        {
            return DomainResult<ReplenishmentEvent>.Failure(new DomainError(StockErrorCodes.FractionNotAllowed, "The unit of the variant does not allow fractions."));
        }

        if (quantity > ReservedQuantity)
        {
            return DomainResult<ReplenishmentEvent>.Failure(new DomainError(StockErrorCodes.QuantityExceedsReserved, "The quantity is above the reserved quantity of the request."));
        }

        ReservedQuantity = ReservedQuantity.Subtract(quantity);
        ShippedQuantity = ShippedQuantity.Add(quantity);
        Status = Remaining.IsZero ? ReplenishmentStatus.Shipped : ReplenishmentStatus.PartiallyShipped;
        return DomainResult<ReplenishmentEvent>.Success(NewEvent(ReplenishmentEventType.Shipped, actorUserId, now, null, quantity));
    }

    /// <summary>
    /// Cancel the remainder (ADR-049 amendment 3, from PREPARING, ON_HOLD or PARTIALLY_SHIPPED; reason 1..500 after trimming): releases the whole reservation and adds
    /// <see cref="Remaining"/> to <see cref="CancelledQuantity"/>. Nothing shipped gives CANCELLED (cancel data set), a shipment still <paramref name="hasInTransit"/> gives
    /// SHIPPED (open until it is received), otherwise COMPLETED. The caller releases <see cref="HoldOutcome.Release"/> at the ledger.
    /// </summary>
    public DomainResult<HoldOutcome> CancelRemainder(Guid actorUserId, string? reason, bool hasInTransit, DateTimeOffset now)
    {
        if (Status is not (ReplenishmentStatus.Preparing or ReplenishmentStatus.OnHold or ReplenishmentStatus.PartiallyShipped))
        {
            return DomainResult<HoldOutcome>.Failure(new DomainError(StockErrorCodes.InvalidStateTransition, StateMessage()));
        }

        if (SaleLineRules.ValidateReason(reason, out var trimmed) is { } issue)
        {
            return DomainResult<HoldOutcome>.Failure(DomainError.Validation([issue]));
        }

        var released = ReservedQuantity;
        var cancelled = Remaining;
        var events = new List<ReplenishmentEvent>();
        if (!released.IsZero)
        {
            events.Add(NewEvent(ReplenishmentEventType.ReservationChanged, actorUserId, now, released, Quantity.Zero));
        }

        ReservedQuantity = Quantity.Zero;
        CancelledQuantity = CancelledQuantity.Add(cancelled);
        events.Add(NewEvent(ReplenishmentEventType.RemainderCancelled, actorUserId, now, null, cancelled, trimmed));
        if (ShippedQuantity.IsZero)
        {
            Status = ReplenishmentStatus.Cancelled;
            IsOpen = false;
            CancelledAt = now < CreatedAt ? CreatedAt : now; // the CHECK requires CancelledAt >= CreatedAt
            CancelledByUserId = actorUserId;
            CancelReason = trimmed;
        }
        else if (hasInTransit)
        {
            Status = ReplenishmentStatus.Shipped;
        }
        else
        {
            Status = ReplenishmentStatus.Completed;
            IsOpen = false;
            events.Add(NewEvent(ReplenishmentEventType.Completed, actorUserId, now, null, null));
        }

        return DomainResult<HoldOutcome>.Success(new HoldOutcome(released, events));
    }

    /// <summary>
    /// After a shipment of a SHIPPED request was received (ADR-049 amendment 3): when no other shipment is still in transit the request is COMPLETED (closed at receipt, Q6).
    /// Returns the COMPLETED event, or null when nothing changes (another shipment is in transit, or the request is not SHIPPED).
    /// </summary>
    public ReplenishmentEvent? CompleteAfterReceipt(long shipmentId, bool otherInTransit, Guid actorUserId, DateTimeOffset now)
    {
        if (Status != ReplenishmentStatus.Shipped || otherInTransit)
        {
            return null;
        }

        Status = ReplenishmentStatus.Completed;
        IsOpen = false;
        var completed = NewEvent(ReplenishmentEventType.Completed, actorUserId, now, null, null);
        completed.ShipmentId = shipmentId;
        return completed;
    }

    private ReplenishmentEvent NewEvent(ReplenishmentEventType type, Guid actor, DateTimeOffset at, Quantity? oldQuantity, Quantity? newQuantity, string? reason = null) => new()
    {
        ReplenishmentRequestId = Id,
        Type = type,
        OldQuantity = oldQuantity,
        NewQuantity = newQuantity,
        ActorUserId = actor,
        OccurredAt = at,
        Reason = reason,
    };

    private string StateMessage() => Status switch
    {
        ReplenishmentStatus.Created => "The request is not being prepared yet.",
        ReplenishmentStatus.OnHold => "The request is on hold. Prepare it to reserve stock again.",
        ReplenishmentStatus.Shipped => "The whole quantity is already shipped or cancelled.",
        ReplenishmentStatus.Preparing or ReplenishmentStatus.PartiallyShipped => "The request is already being prepared.",
        _ => "The request is closed.",
    };

    /// <summary>Null when the request is CREATED. Open past CREATED is REQUEST_LOCKED; a closed request is INVALID_STATE_TRANSITION.</summary>
    private DomainError? CheckEditable() => Status == ReplenishmentStatus.Created
        ? null
        : IsOpen
            ? new DomainError(StockErrorCodes.RequestLocked, "The request is already being prepared and can no longer be changed.")
            : new DomainError(StockErrorCodes.InvalidStateTransition, "The request is closed.");
}

/// <summary>Result of <see cref="ReplenishmentRequest.Prepare"/>: the quantity to reserve at the ledger (may be zero) and the events to save.</summary>
public sealed record PreparationOutcome(Quantity Reserve, IReadOnlyList<ReplenishmentEvent> Events);

/// <summary>Result of <see cref="ReplenishmentRequest.Hold"/>: the quantity to release at the ledger (may be zero) and the events to save.</summary>
public sealed record HoldOutcome(Quantity Release, IReadOnlyList<ReplenishmentEvent> Events);

/// <summary>Append-only audit row of a request (ADR-049 D3). <see cref="ActorUserId"/> null = system. Old/new quantity: CREATED has new only, QUANTITY_CHANGED both, CANCELLED neither.</summary>
public class ReplenishmentEvent
{
    public long Id { get; set; }
    public long ReplenishmentRequestId { get; set; }
    public ReplenishmentEventType Type { get; set; }
    public Quantity? OldQuantity { get; set; }
    public Quantity? NewQuantity { get; set; }
    public Guid? ActorUserId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>PUT_ON_HOLD only (mandatory there, 1..500); null for every other type.</summary>
    public string? Reason { get; set; }

    /// <summary>SHIPPED only (mandatory there): the shipment this event belongs to.</summary>
    public long? ShipmentId { get; set; }

    /// <summary>The CREATED event of a request the system just made (actor null). The request must already have its id.</summary>
    public static ReplenishmentEvent ForCreated(ReplenishmentRequest request) => new()
    {
        ReplenishmentRequestId = request.Id,
        Type = ReplenishmentEventType.Created,
        NewQuantity = request.Quantity,
        OccurredAt = request.CreatedAt,
    };
}
