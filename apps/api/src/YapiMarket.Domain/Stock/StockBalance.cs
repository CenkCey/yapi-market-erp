namespace YapiMarket.Domain.Stock;

/// <summary>
/// Balance of one variant at one location that holds a balance (SHELF_AREA, WAREHOUSE, TRANSIT). Invariants (ADR-039, I3):
/// OnHand &gt;= 0, Reserved &gt;= 0, Reserved &lt;= OnHand (so <see cref="Available"/> is never negative), and Reserved = 0 at every location
/// that cannot hold reserved quantity (everything except WAREHOUSE). The class enforces them on every change and refuses, with a
/// <see cref="DomainResult"/>, instead of throwing or clamping. A refused change leaves the balance untouched.
/// This is the in-memory rule model: the database is protected separately (CHECK constraints and conditional UPDATEs, ADR-011/039 D4).
/// The ledger (<c>IStockLedger</c>) is the only caller that may change a balance (I1). Reserving and releasing quantity is
/// ERP-006b and is deliberately not modelled here yet.
/// </summary>
public sealed class StockBalance
{
    private StockBalance() { } // EF Core

    private StockBalance(int variantId, StockLocationCode location, Quantity onHand, Quantity reserved)
    {
        VariantId = variantId;
        Location = location;
        OnHand = onHand;
        Reserved = reserved;
    }

    public int VariantId { get; private set; }
    public StockLocationCode Location { get; private set; }
    public Quantity OnHand { get; private set; }
    public Quantity Reserved { get; private set; }

    /// <summary>Concurrency token (rowversion, ADR-010); empty until persisted. Not part of the business rules.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>OnHand - Reserved; never negative.</summary>
    public Quantity Available => OnHand.Subtract(Reserved);

    /// <summary>Zero balance row created together with the variant (ADR-039 D4). Throws for a location without a balance (programming error).</summary>
    public static StockBalance Open(int variantId, StockLocationCode location)
    {
        if (variantId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(variantId), variantId, "variantId must be positive.");
        }

        if (!StockLocations.Get(location).HasBalance)
        {
            throw new ArgumentException($"Location {StockLocations.ToWire(location)} holds no balance.", nameof(location));
        }

        return new StockBalance(variantId, location, Quantity.Zero, Quantity.Zero);
    }

    /// <summary>Rebuilds a balance from stored values and verifies the invariants (a violation means corrupt data).</summary>
    public static DomainResult<StockBalance> Restore(int variantId, StockLocationCode location, Quantity onHand, Quantity reserved)
    {
        if (variantId < 1 || !Enum.IsDefined(location) || !StockLocations.Get(location).HasBalance)
        {
            return DomainResult<StockBalance>.Failure(new DomainError(
                StockErrorCodes.BalanceInvariantViolation, "A balance needs a positive variantId and a location that holds a balance."));
        }

        if (reserved > onHand)
        {
            return DomainResult<StockBalance>.Failure(new DomainError(
                StockErrorCodes.BalanceInvariantViolation, "Reserved must not exceed OnHand."));
        }

        if (!reserved.IsZero && !StockLocations.Get(location).CanHoldReserved)
        {
            return DomainResult<StockBalance>.Failure(new DomainError(
                StockErrorCodes.BalanceInvariantViolation, $"Reserved must be 0 at {StockLocations.ToWire(location)}."));
        }

        return DomainResult<StockBalance>.Success(new StockBalance(variantId, location, onHand, reserved));
    }

    /// <summary>
    /// Applies one movement leg. Incoming adds to OnHand (QUANTITY_OVERFLOW above decimal(18,3)); outgoing needs
    /// <c>Available &gt;= quantity</c> (INSUFFICIENT_STOCK otherwise), which also keeps Reserved &lt;= OnHand. A leg for another variant
    /// or location, or with a non-positive quantity, is INVALID_MOVEMENT. Internal (ADR-042 D-1): callers outside Domain cannot change a balance;
    /// the ledger writes balances with guarded SQL, not through this method.
    /// </summary>
    internal DomainResult Apply(MovementLeg leg)
    {
        if (leg.VariantId != VariantId || leg.Location != Location)
        {
            return DomainResult.Failure(new DomainError(StockErrorCodes.InvalidMovement, "The leg belongs to another balance."));
        }

        if (!leg.Quantity.IsPositive)
        {
            return DomainResult.Failure(new DomainError(StockErrorCodes.InvalidMovement, "A leg quantity must be greater than 0."));
        }

        switch (leg.Direction)
        {
            case LegDirection.Incoming:
                if (!OnHand.TryAdd(leg.Quantity, out var increased))
                {
                    return DomainResult.Failure(new DomainError(StockErrorCodes.QuantityOverflow, "OnHand would exceed decimal(18,3)."));
                }

                OnHand = increased;
                return DomainResult.Success();

            case LegDirection.Outgoing:
                if (Available < leg.Quantity)
                {
                    return DomainResult.Failure(new DomainError(StockErrorCodes.InsufficientStock, "Available quantity is lower than requested."));
                }

                OnHand = OnHand.Subtract(leg.Quantity);
                return DomainResult.Success();

            default:
                return DomainResult.Failure(new DomainError(StockErrorCodes.InvalidMovement, "Unknown leg direction."));
        }
    }
}
