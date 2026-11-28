namespace YapiMarket.Domain.Stock;

/// <summary>Movement types (ADR-039 D3, ADR-048 D1). Grows additively. 0 is unused.</summary>
public enum MovementType
{
    Opening = 1,
    Sale = 2,
    SaleReversal = 3,
    Adjustment = 4,
    TransferDispatch = 5,
    TransferReceipt = 6,
    TransferReturn = 7,
    TransferLoss = 8,
    PurchaseReceipt = 9,
}

public static class MovementTypes
{
    public static string ToWire(MovementType type) => type switch
    {
        MovementType.Opening => "OPENING",
        MovementType.Sale => "SALE",
        MovementType.SaleReversal => "SALE_REVERSAL",
        MovementType.Adjustment => "ADJUSTMENT",
        MovementType.TransferDispatch => "TRANSFER_DISPATCH",
        MovementType.TransferReceipt => "TRANSFER_RECEIPT",
        MovementType.TransferReturn => "TRANSFER_RETURN",
        MovementType.TransferLoss => "TRANSFER_LOSS",
        MovementType.PurchaseReceipt => "PURCHASE_RECEIPT",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown movement type."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out MovementType type)
    {
        switch (wireValue)
        {
            case "OPENING":
                type = MovementType.Opening;
                return true;
            case "SALE":
                type = MovementType.Sale;
                return true;
            case "SALE_REVERSAL":
                type = MovementType.SaleReversal;
                return true;
            case "ADJUSTMENT":
                type = MovementType.Adjustment;
                return true;
            case "TRANSFER_DISPATCH":
                type = MovementType.TransferDispatch;
                return true;
            case "TRANSFER_RECEIPT":
                type = MovementType.TransferReceipt;
                return true;
            case "TRANSFER_RETURN":
                type = MovementType.TransferReturn;
                return true;
            case "TRANSFER_LOSS":
                type = MovementType.TransferLoss;
                return true;
            case "PURCHASE_RECEIPT":
                type = MovementType.PurchaseReceipt;
                return true;
            default:
                type = default;
                return false;
        }
    }
}

/// <summary>Business document kinds a movement can belong to (ADR-048 D1 adds SALE and STOCK_COUNT).</summary>
public enum MovementReferenceType
{
    OpeningBalance = 1,
    Sale = 2,
    StockCount = 3,
    ReplenishmentShipment = 4,
    GoodsReceipt = 5,
}

public static class MovementReferenceTypes
{
    public static string ToWire(MovementReferenceType type) => type switch
    {
        MovementReferenceType.OpeningBalance => "OPENING_BALANCE",
        MovementReferenceType.Sale => "SALE",
        MovementReferenceType.StockCount => "STOCK_COUNT",
        MovementReferenceType.ReplenishmentShipment => "REPLENISHMENT_SHIPMENT",
        MovementReferenceType.GoodsReceipt => "GOODS_RECEIPT",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown reference type."),
    };
}

/// <summary>The document (and optionally its line) that caused a movement.</summary>
public readonly record struct MovementReference(MovementReferenceType Type, long Id, long? LineId);

public enum LegDirection
{
    /// <summary>OnHand of the location decreases (the movement's From side).</summary>
    Outgoing = 1,

    /// <summary>OnHand of the location increases (the movement's To side).</summary>
    Incoming = 2,
}

/// <summary>One side of a movement that touches a balance row. Virtual locations without a balance have no leg.</summary>
/// <param name="ConsumesReservation">Outgoing leg at WAREHOUSE paid from the reservation (TRANSFER_DISPATCH, ADR-049 amendment 2): <c>OnHand -= q, Reserved -= q WHERE Reserved &gt;= q</c>.</param>
public readonly record struct MovementLeg(int VariantId, StockLocationCode Location, LegDirection Direction, Quantity Quantity, bool ConsumesReservation = false);

/// <summary>
/// Immutable, append-only ledger entry (ADR-010, ADR-039 D3): <see cref="Quantity"/> of <see cref="VariantId"/> moved from
/// <see cref="From"/> to <see cref="To"/>. The only way to create one is <see cref="Create"/>. Rows are never updated or deleted;
/// a correction is a new reversing movement pointing back via <see cref="ReversalOfMovementId"/>.
/// </summary>
public sealed class StockMovement
{
    private StockMovement() { } // EF Core

    private StockMovement(
        MovementType type,
        int variantId,
        StockLocationCode from,
        StockLocationCode to,
        Quantity quantity,
        MovementReference reference,
        long? reversalOfMovementId,
        Guid createdByUserId,
        DateTimeOffset occurredAt)
    {
        Type = type;
        VariantId = variantId;
        From = from;
        To = to;
        Quantity = quantity;
        Reference = reference;
        ReversalOfMovementId = reversalOfMovementId;
        CreatedByUserId = createdByUserId;
        OccurredAt = occurredAt;
    }

    /// <summary>Database-generated (0 until persisted).</summary>
    public long Id { get; private set; }

    public MovementType Type { get; private set; }
    public int VariantId { get; private set; }
    public StockLocationCode From { get; private set; }
    public StockLocationCode To { get; private set; }
    public Quantity Quantity { get; private set; }
    public MovementReference Reference { get; private set; }
    public long? ReversalOfMovementId { get; private set; }
    public Guid CreatedByUserId { get; private set; }

    /// <summary>Server clock, UTC (ADR-032).</summary>
    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>
    /// Creates a movement or returns <see cref="StockErrorCodes.InvalidMovement"/> with one issue per broken rule. Common rules:
    /// variantId &gt; 0, quantity &gt; 0, from != to, createdBy not empty, occurredAt in UTC, reference id (and line id) within 1..9007199254740991,
    /// reversal id (when set) within the same range. Type rules: OPENING = from EXTERNAL_OPENING, to SHELF_AREA or WAREHOUSE, reference
    /// OPENING_BALANCE with a line id, and no reversal id. SALE = from SHELF_AREA, to CUSTOMER, reference SALE with a line id, no reversal id.
    /// SALE_REVERSAL = from CUSTOMER, to SHELF_AREA, reference SALE with a line id, reversal id required (the SALE movement it undoes, ADR-048 D1).
    /// ADJUSTMENT = exactly one side is ADJUSTMENT and the other SHELF_AREA or WAREHOUSE (ADJUSTMENT to the location for a surplus, the location to
    /// ADJUSTMENT for a shortage), reference STOCK_COUNT with a line id, no reversal id (ADR-048 D1/D3).
    /// </summary>
    public static DomainResult<StockMovement> Create(
        MovementType type,
        int variantId,
        StockLocationCode from,
        StockLocationCode to,
        Quantity quantity,
        MovementReference reference,
        Guid createdByUserId,
        DateTimeOffset occurredAt,
        long? reversalOfMovementId = null)
    {
        var issues = new List<ValidationIssue>();

        if (!Enum.IsDefined(type))
        {
            issues.Add(new("movementType", ValidationIssueCodes.InvalidValue, "Unknown movement type."));
        }

        if (variantId < 1)
        {
            issues.Add(new("variantId", ValidationIssueCodes.OutOfRange, "variantId must be positive."));
        }

        var fromKnown = Enum.IsDefined(from);
        var toKnown = Enum.IsDefined(to);
        if (!fromKnown)
        {
            issues.Add(new("from", ValidationIssueCodes.InvalidValue, "Unknown from location."));
        }

        if (!toKnown)
        {
            issues.Add(new("to", ValidationIssueCodes.InvalidValue, "Unknown to location."));
        }

        if (fromKnown && toKnown && from == to)
        {
            issues.Add(new("to", ValidationIssueCodes.InvalidValue, "from and to must differ."));
        }

        if (!quantity.IsPositive)
        {
            issues.Add(new("quantity", ValidationIssueCodes.NotPositive, "quantity must be greater than 0."));
        }

        if (createdByUserId == Guid.Empty)
        {
            issues.Add(new("createdBy", ValidationIssueCodes.Required, "createdBy is required."));
        }

        if (occurredAt.Offset != TimeSpan.Zero)
        {
            issues.Add(new("occurredAt", ValidationIssueCodes.InvalidValue, "occurredAt must be a UTC instant."));
        }

        if (!IsValidId(reference.Id) || (reference.LineId is { } lineId && !IsValidId(lineId)))
        {
            issues.Add(new("reference", ValidationIssueCodes.OutOfRange, "reference ids must be within 1..9007199254740991."));
        }

        if (reversalOfMovementId is { } reversal && !IsValidId(reversal))
        {
            issues.Add(new("reversalOfMovementId", ValidationIssueCodes.OutOfRange, "reversalOfMovementId must be within 1..9007199254740991."));
        }

        if (type == MovementType.Opening)
        {
            if (fromKnown && from != StockLocationCode.ExternalOpening)
            {
                issues.Add(new("from", ValidationIssueCodes.LocationNotAllowed, "OPENING must come from EXTERNAL_OPENING."));
            }

            if (toKnown && !StockLocations.IsOpeningTarget(to))
            {
                issues.Add(new("to", ValidationIssueCodes.LocationNotAllowed, "OPENING must go to SHELF_AREA or WAREHOUSE."));
            }

            if (reference.Type != MovementReferenceType.OpeningBalance || reference.LineId is null)
            {
                issues.Add(new("reference", ValidationIssueCodes.InvalidValue, "OPENING requires an OPENING_BALANCE reference with a line id."));
            }

            if (reversalOfMovementId is not null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.InvalidValue, "An OPENING movement cannot be a reversal."));
            }
        }

        if (type is MovementType.Sale or MovementType.SaleReversal)
        {
            var sale = type == MovementType.Sale;
            var expectedFrom = sale ? StockLocationCode.ShelfArea : StockLocationCode.Customer;
            var expectedTo = sale ? StockLocationCode.Customer : StockLocationCode.ShelfArea;
            var wire = MovementTypes.ToWire(type);
            if (fromKnown && from != expectedFrom)
            {
                issues.Add(new("from", ValidationIssueCodes.LocationNotAllowed, $"{wire} must come from {StockLocations.ToWire(expectedFrom)}."));
            }

            if (toKnown && to != expectedTo)
            {
                issues.Add(new("to", ValidationIssueCodes.LocationNotAllowed, $"{wire} must go to {StockLocations.ToWire(expectedTo)}."));
            }

            if (reference.Type != MovementReferenceType.Sale || reference.LineId is null)
            {
                issues.Add(new("reference", ValidationIssueCodes.InvalidValue, $"{wire} requires a SALE reference with a line id."));
            }

            if (sale && reversalOfMovementId is not null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.InvalidValue, "A SALE movement cannot be a reversal."));
            }

            if (!sale && reversalOfMovementId is null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.Required, "SALE_REVERSAL requires reversalOfMovementId."));
            }
        }

        if (type == MovementType.Adjustment)
        {
            var surplus = from == StockLocationCode.Adjustment;
            var other = surplus ? to : from;
            if (fromKnown && toKnown && from != StockLocationCode.Adjustment && to != StockLocationCode.Adjustment)
            {
                issues.Add(new("from", ValidationIssueCodes.LocationNotAllowed, "ADJUSTMENT must come from or go to ADJUSTMENT."));
            }
            else if (fromKnown && toKnown && !StockLocations.IsOpeningTarget(other))
            {
                issues.Add(new(surplus ? "to" : "from", ValidationIssueCodes.LocationNotAllowed, "ADJUSTMENT must involve SHELF_AREA or WAREHOUSE."));
            }

            if (reference.Type != MovementReferenceType.StockCount || reference.LineId is null)
            {
                issues.Add(new("reference", ValidationIssueCodes.InvalidValue, "ADJUSTMENT requires a STOCK_COUNT reference with a line id."));
            }

            if (reversalOfMovementId is not null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.InvalidValue, "An ADJUSTMENT movement cannot be a reversal."));
            }
        }

        if (type == MovementType.TransferDispatch)
        {
            if (fromKnown && from != StockLocationCode.Warehouse)
            {
                issues.Add(new("from", ValidationIssueCodes.LocationNotAllowed, "TRANSFER_DISPATCH must come from WAREHOUSE."));
            }

            if (toKnown && to != StockLocationCode.Transit)
            {
                issues.Add(new("to", ValidationIssueCodes.LocationNotAllowed, "TRANSFER_DISPATCH must go to TRANSIT."));
            }

            if (reference.Type != MovementReferenceType.ReplenishmentShipment || reference.LineId is not null)
            {
                issues.Add(new("reference", ValidationIssueCodes.InvalidValue, "TRANSFER_DISPATCH requires a REPLENISHMENT_SHIPMENT reference without a line id."));
            }

            if (reversalOfMovementId is not null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.InvalidValue, "A TRANSFER_DISPATCH movement cannot be a reversal."));
            }
        }
        else if (type is MovementType.TransferReceipt or MovementType.TransferReturn or MovementType.TransferLoss)
        {
            // ADR-049 amendment 3: all three leave TRANSIT; the receipt reaches the shelf, the return the warehouse, the loss the LOSS counter-location.
            var wire = MovementTypes.ToWire(type);
            var expectedTo = type switch
            {
                MovementType.TransferReceipt => StockLocationCode.ShelfArea,
                MovementType.TransferReturn => StockLocationCode.Warehouse,
                _ => StockLocationCode.Loss,
            };
            if (fromKnown && from != StockLocationCode.Transit)
            {
                issues.Add(new("from", ValidationIssueCodes.LocationNotAllowed, $"{wire} must come from TRANSIT."));
            }

            if (toKnown && to != expectedTo)
            {
                issues.Add(new("to", ValidationIssueCodes.LocationNotAllowed, $"{wire} must go to {StockLocations.ToWire(expectedTo)}."));
            }

            if (reference.Type != MovementReferenceType.ReplenishmentShipment || reference.LineId is not null)
            {
                issues.Add(new("reference", ValidationIssueCodes.InvalidValue, $"{wire} requires a REPLENISHMENT_SHIPMENT reference without a line id."));
            }

            if (reversalOfMovementId is not null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.InvalidValue, $"A {wire} movement cannot be a reversal."));
            }
        }
        else if (reference.Type == MovementReferenceType.ReplenishmentShipment)
        {
            issues.Add(new("reference", ValidationIssueCodes.InvalidValue, "A REPLENISHMENT_SHIPMENT reference belongs to the TRANSFER movements only."));
        }

        if (type == MovementType.PurchaseReceipt)
        {
            // ADR-050: the accepted quantity of one goods receipt line enters the warehouse from the SUPPLIER counter-location (no balance).
            if (fromKnown && from != StockLocationCode.Supplier)
            {
                issues.Add(new("from", ValidationIssueCodes.LocationNotAllowed, "PURCHASE_RECEIPT must come from SUPPLIER."));
            }

            if (toKnown && to != StockLocationCode.Warehouse)
            {
                issues.Add(new("to", ValidationIssueCodes.LocationNotAllowed, "PURCHASE_RECEIPT must go to WAREHOUSE."));
            }

            if (reference.Type != MovementReferenceType.GoodsReceipt || reference.LineId is null)
            {
                issues.Add(new("reference", ValidationIssueCodes.InvalidValue, "PURCHASE_RECEIPT requires a GOODS_RECEIPT reference with a line id."));
            }

            if (reversalOfMovementId is not null)
            {
                issues.Add(new("reversalOfMovementId", ValidationIssueCodes.InvalidValue, "A PURCHASE_RECEIPT movement cannot be a reversal."));
            }
        }
        else if (reference.Type == MovementReferenceType.GoodsReceipt)
        {
            issues.Add(new("reference", ValidationIssueCodes.InvalidValue, "A GOODS_RECEIPT reference belongs to PURCHASE_RECEIPT movements only."));
        }

        if (issues.Count > 0)
        {
            return DomainResult<StockMovement>.Failure(
                new DomainError(StockErrorCodes.InvalidMovement, "The movement breaks a ledger rule.", issues));
        }

        return DomainResult<StockMovement>.Success(
            new StockMovement(type, variantId, from, to, quantity, reference, reversalOfMovementId, createdByUserId, occurredAt));
    }

    /// <summary>Factory for an OPENING movement (EXTERNAL_OPENING to <paramref name="to"/>).</summary>
    public static DomainResult<StockMovement> CreateOpening(
        int variantId,
        StockLocationCode to,
        Quantity quantity,
        MovementReference reference,
        Guid createdByUserId,
        DateTimeOffset occurredAt) =>
        Create(MovementType.Opening, variantId, StockLocationCode.ExternalOpening, to, quantity, reference, createdByUserId, occurredAt);

    /// <summary>Factory for a SALE movement (SHELF_AREA to CUSTOMER, ADR-048 D1).</summary>
    public static DomainResult<StockMovement> CreateSale(
        int variantId, Quantity quantity, MovementReference reference, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.Sale, variantId, StockLocationCode.ShelfArea, StockLocationCode.Customer, quantity, reference, createdByUserId, occurredAt);

    /// <summary>Factory for a SALE_REVERSAL movement (CUSTOMER to SHELF_AREA, pointing at the SALE movement it undoes).</summary>
    public static DomainResult<StockMovement> CreateSaleReversal(
        int variantId, Quantity quantity, MovementReference reference, long reversalOfMovementId, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.SaleReversal, variantId, StockLocationCode.Customer, StockLocationCode.ShelfArea, quantity, reference, createdByUserId, occurredAt, reversalOfMovementId);

    /// <summary>
    /// Factory for an ADJUSTMENT movement of one count line (ADR-048 D1): <paramref name="surplus"/> = ADJUSTMENT to <paramref name="location"/>,
    /// otherwise <paramref name="location"/> to ADJUSTMENT. <paramref name="quantity"/> is the absolute difference.
    /// </summary>
    public static DomainResult<StockMovement> CreateAdjustment(
        int variantId, StockLocationCode location, bool surplus, Quantity quantity, MovementReference reference, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.Adjustment, variantId,
            surplus ? StockLocationCode.Adjustment : location, surplus ? location : StockLocationCode.Adjustment,
            quantity, reference, createdByUserId, occurredAt);

    /// <summary>
    /// Factory for a TRANSFER_DISPATCH movement (WAREHOUSE to TRANSIT, ADR-049 amendment 2). The reference is the REPLENISHMENT_SHIPMENT; its WAREHOUSE leg consumes
    /// the reservation of the request instead of Available.
    /// </summary>
    public static DomainResult<StockMovement> CreateTransferDispatch(
        int variantId, Quantity quantity, long shipmentId, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.TransferDispatch, variantId, StockLocationCode.Warehouse, StockLocationCode.Transit, quantity,
            new MovementReference(MovementReferenceType.ReplenishmentShipment, shipmentId, null), createdByUserId, occurredAt);

    /// <summary>Factory for the shipment receipt (TRANSIT to SHELF_AREA, ADR-049 amendment 3; only for a received quantity above 0).</summary>
    public static DomainResult<StockMovement> CreateTransferReceipt(
        int variantId, Quantity quantity, long shipmentId, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.TransferReceipt, variantId, StockLocationCode.Transit, StockLocationCode.ShelfArea, quantity,
            new MovementReference(MovementReferenceType.ReplenishmentShipment, shipmentId, null), createdByUserId, occurredAt);

    /// <summary>Factory for a resolved discrepancy that goes back to the warehouse (TRANSIT to WAREHOUSE).</summary>
    public static DomainResult<StockMovement> CreateTransferReturn(
        int variantId, Quantity quantity, long shipmentId, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.TransferReturn, variantId, StockLocationCode.Transit, StockLocationCode.Warehouse, quantity,
            new MovementReference(MovementReferenceType.ReplenishmentShipment, shipmentId, null), createdByUserId, occurredAt);

    /// <summary>Factory for a resolved discrepancy that is written off (TRANSIT to LOSS, a counter-location without balance).</summary>
    public static DomainResult<StockMovement> CreateTransferLoss(
        int variantId, Quantity quantity, long shipmentId, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.TransferLoss, variantId, StockLocationCode.Transit, StockLocationCode.Loss, quantity,
            new MovementReference(MovementReferenceType.ReplenishmentShipment, shipmentId, null), createdByUserId, occurredAt);

    /// <summary>Factory for the accepted quantity of one goods receipt line (SUPPLIER to WAREHOUSE, ADR-050): reference = the receipt and its line.</summary>
    public static DomainResult<StockMovement> CreatePurchaseReceipt(
        int variantId, Quantity quantity, long goodsReceiptId, long goodsReceiptLineId, Guid createdByUserId, DateTimeOffset occurredAt) =>
        Create(MovementType.PurchaseReceipt, variantId, StockLocationCode.Supplier, StockLocationCode.Warehouse, quantity,
            new MovementReference(MovementReferenceType.GoodsReceipt, goodsReceiptId, goodsReceiptLineId), createdByUserId, occurredAt);

    /// <summary>
    /// The balance changes this movement implies: an outgoing leg on <see cref="From"/> and an incoming leg on <see cref="To"/>,
    /// each only when that location holds a balance. The ledger applies them in one transaction.
    /// </summary>
    public IReadOnlyList<MovementLeg> BalanceLegs()
    {
        var legs = new List<MovementLeg>(2);
        if (StockLocations.Get(From).HasBalance)
        {
            legs.Add(new MovementLeg(VariantId, From, LegDirection.Outgoing, Quantity, ConsumesReservation: Type == MovementType.TransferDispatch));
        }

        if (StockLocations.Get(To).HasBalance)
        {
            legs.Add(new MovementLeg(VariantId, To, LegDirection.Incoming, Quantity));
        }

        return legs;
    }

    private static bool IsValidId(long id) => id is >= 1 and <= StockLimits.MaxDocumentId;
}
