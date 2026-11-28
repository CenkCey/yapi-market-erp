using YapiMarket.Domain.Stock;

namespace YapiMarket.Infrastructure.Stock;

// Persistence shapes of ADR-050 S2 (procurement requests) and the empty S3/S4 tables (purchase orders, goods receipts). They live in Infrastructure, like
// ReplenishmentShipment, until the API layer decides on Domain types (no schema impact: only the CLR location changes). Status and type columns are wire strings.

/// <summary>A procurement request: a planning row, never stock. PENDING_APPROVAL moves to CONVERTED_TO_PO or REJECTED (final).</summary>
public class ProcurementRequestRow
{
    public const string StatusPending = "PENDING_APPROVAL";
    public const string StatusConverted = "CONVERTED_TO_PO";
    public const string StatusRejected = "REJECTED";

    public long Id { get; set; }
    public int VariantId { get; set; }
    public string Status { get; set; } = StatusPending;
    public Quantity Quantity { get; set; }
    public int? SupplierId { get; set; }
    public string TriggerType { get; set; } = "";
    public long? TriggerReferenceId { get; set; }
    /// <summary>Warehouse projected stock (OnHand - Reserved - Committed + Incoming) and minimum when the request was created; projected may be negative.</summary>
    public decimal ProjectedAtTrigger { get; set; }
    public Quantity MinimumAtTrigger { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ConvertedAt { get; set; }
    public Guid? ConvertedByUserId { get; set; }
    public DateTimeOffset? RejectedAt { get; set; }
    public Guid? RejectedByUserId { get; set; }
    public string? RejectReason { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Append-only audit of a request (trigger TR_ProcurementEvents_AppendOnly, grants SELECT + INSERT).</summary>
public class ProcurementEventRow
{
    public long Id { get; set; }
    public long ProcurementRequestId { get; set; }
    public string Type { get; set; } = "";
    public Quantity? OldQuantity { get; set; }
    public Quantity? NewQuantity { get; set; }
    public int? OldSupplierId { get; set; }
    public int? NewSupplierId { get; set; }
    public string? Reason { get; set; }
    public long? PurchaseOrderId { get; set; }
    public Guid? ActorUserId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public class PurchaseOrderRow
{
    public const string StatusSubmitted = "SUBMITTED";
    public const string StatusPartiallyReceived = "PARTIALLY_RECEIVED";
    public const string StatusCompleted = "COMPLETED";
    public const string StatusClosedShort = "CLOSED_SHORT";
    public const string StatusCancelled = "CANCELLED";

    public long Id { get; set; }
    public int SupplierId { get; set; }
    public const string ShipmentAwaiting = "AWAITING_SHIPMENT";
    public const string ShipmentInTransit = "IN_TRANSIT";

    public string Status { get; set; } = StatusSubmitted;
    public string ShipmentStatus { get; set; } = ShipmentAwaiting;
    public DateOnly? ExpectedDeliveryDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? ClosedByUserId { get; set; }
    public string? CloseReason { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Incoming of a variant = sum(Ordered - Received - Closed) over its lines (<see cref="ProcurementSql.IncomingByVariant"/>).</summary>
public class PurchaseOrderLineRow
{
    public long Id { get; set; }
    public long PurchaseOrderId { get; set; }
    public int VariantId { get; set; }
    public long ProcurementRequestId { get; set; }
    public Quantity OrderedQuantity { get; set; }
    public Quantity ReceivedQuantity { get; set; }
    public Quantity ClosedQuantity { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Append-only (trigger + SELECT/INSERT grants). One confirm POST = one receipt (ADR-050 P2).</summary>
public class GoodsReceiptRow
{
    public long Id { get; set; }
    public long PurchaseOrderId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public Guid ReceivedByUserId { get; set; }
    public string? Note { get; set; }
}

/// <summary>Accepted goes into the warehouse (one PURCHASE_RECEIPT movement, ReferenceId = receipt id, ReferenceLineId = this line id); rejected never enters stock.</summary>
public class GoodsReceiptLineRow
{
    public long Id { get; set; }
    public long GoodsReceiptId { get; set; }
    public long PurchaseOrderLineId { get; set; }
    public Quantity AcceptedQuantity { get; set; }
    public Quantity RejectedQuantity { get; set; }
    public string? RejectReason { get; set; }
}

/// <summary>The one SQL definition of Incoming (ADR-050 invariants). GET and the evaluator both read this; never re-derive it elsewhere.</summary>
public static class ProcurementSql
{
    /// <summary>Per-variant Incoming = sum(Ordered - Received - Closed); a variant without open lines is absent (read as 0).</summary>
    public const string IncomingByVariant =
        "SELECT [VariantId], SUM([OrderedQuantity] - [ReceivedQuantity] - [ClosedQuantity]) AS [Incoming] FROM [dbo].[PurchaseOrderLines] GROUP BY [VariantId]";
}
