using YapiMarket.Domain.Stock;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Persistence shape of a replenishment shipment (ADR-049 amendment 2, S2): one dispatch of reserved warehouse stock towards the shelf, created together with its
/// TRANSFER_DISPATCH movement. Append-only in S2 (trigger, grants, write-guard); S3 (receive) relaxes the status transition in its own migration.
/// Lives in Infrastructure until the API layer decides whether the domain needs its own shipment type (no schema impact: only the CLR location changes).
/// </summary>
public class ReplenishmentShipment
{
    public const string StatusInTransit = "IN_TRANSIT";
    public const string StatusReceived = "RECEIVED";
    public const string StatusDiscrepancy = "DISCREPANCY";
    public const string StatusResolved = "RESOLVED";
    public const string ResolutionReturnToWarehouse = "RETURN_TO_WAREHOUSE";
    public const string ResolutionWriteOff = "WRITE_OFF";

    public long Id { get; set; }
    public long ReplenishmentRequestId { get; set; }
    public int VariantId { get; set; }
    public Quantity Quantity { get; set; }
    public string Status { get; set; } = StatusInTransit;
    public DateTimeOffset ShippedAt { get; set; }
    public Guid ShippedByUserId { get; set; }
    public byte[] RowVersion { get; set; } = [];

    // ADR-049 amendment 3 (S3). Receipt: IN_TRANSIT -> RECEIVED (Received = Quantity) or DISCREPANCY (Received < Quantity, 0 allowed, Discrepancy = Quantity - Received).
    // Resolution: DISCREPANCY -> RESOLVED (whole difference returned to the warehouse or written off, with a reason). Forward-only: the DB trigger rejects anything else.
    public Quantity? ReceivedQuantity { get; set; }
    public Quantity? DiscrepancyQuantity { get; set; }
    public DateTimeOffset? ReceivedAt { get; set; }
    public Guid? ReceivedByUserId { get; set; }
    public string? Resolution { get; set; }
    public string? ResolutionReason { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Guid? ResolvedByUserId { get; set; }
}
