using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.Stock;

// Wire shapes of contract 0.5.0 (camelCase by the HTTP JSON options). Quantities and enums are the contract's strings; instants are UTC
// DateTime so they serialise with "Z" (ADR-032); the ETag is a header, never a body member. Nulls are emitted (the key is always present).

internal sealed record LocationBalanceDto(string OnHand, string Reserved, string Available);

internal sealed record VariantStockDto(LocationBalanceDto Shelf, LocationBalanceDto Warehouse, LocationBalanceDto InTransit, string Total, string Committed);

internal sealed record StockBalanceItemDto(
    int VariantId, string Sku, bool IsActive, StockUnitSummary Unit, ProductFamilySummary ProductFamily, VariantStockDto Stock,
    string? ShelfMinimum, string? WarehouseMinimum, string WarehouseProjected);

internal sealed record MovementReferenceDto(string Type, long Id, long? LineId);

internal sealed record StockMovementDto(
    long MovementId, string MovementType, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, string From, string To, string Quantity,
    MovementReferenceDto Reference, long? ReversalOfMovementId, UserSummary CreatedBy, DateTime OccurredAt);

internal sealed record StockMovementPageDto(IReadOnlyList<StockMovementDto> Items, string? NextCursor);

internal sealed record OpeningBalanceLineDto(
    long LineId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Location, string Quantity);

/// <summary>Contract 0.5.1: one entry of the 409 OPENING_BALANCE_EXISTS <c>conflicts</c> array.</summary>
public sealed record OpeningBalanceConflictDto(int VariantId, string Location);

internal sealed record OpeningBalanceDto(
    long OpeningBalanceId, string Status, IReadOnlyList<OpeningBalanceLineDto> Lines, DateTime CreatedAt, UserSummary CreatedBy,
    DateTime? PostedAt, UserSummary? PostedBy, DateTime? CancelledAt, UserSummary? CancelledBy);

internal sealed record OpeningBalanceListItemDto(
    long OpeningBalanceId, string Status, int LineCount, DateTime CreatedAt, UserSummary CreatedBy, DateTime? PostedAt);

internal sealed record SaleLineDto(
    long LineId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Quantity, decimal UnitPrice);

internal sealed record SaleDto(
    long SaleId, string Status, IReadOnlyList<SaleLineDto> Lines, DateTime CreatedAt, UserSummary CreatedBy,
    DateTime? CancelledAt, UserSummary? CancelledBy, string? CancelReason);

internal sealed record SaleListItemDto(long SaleId, string Status, int LineCount, DateTime CreatedAt, UserSummary CreatedBy, DateTime? CancelledAt);

internal sealed record StockCountLineDto(
    long LineId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Location,
    string SystemQuantity, string CountedQuantity, string Reason, string? Note);

internal sealed record StockCountDto(
    long StockCountId, string Status, IReadOnlyList<StockCountLineDto> Lines, DateTime CreatedAt, UserSummary CreatedBy, DateTime? ClosedAt, UserSummary? ClosedBy);

internal sealed record StockCountListItemDto(long StockCountId, string Status, int LineCount, DateTime CreatedAt, UserSummary CreatedBy, DateTime? ClosedAt);

internal sealed record ReplenishmentEventDto(
    long EventId, string Type, string? OldQuantity, string? NewQuantity, UserSummary? Actor, DateTime OccurredAt, string? Reason, long? ShipmentId);

internal sealed record ReplenishmentShipmentDto(
    long ShipmentId, string Quantity, string Status, DateTime ShippedAt, UserSummary ShippedBy, string? ReceivedQuantity, string? DiscrepancyQuantity);

/// <summary>Contract 0.5.11 <c>ReplenishmentShipmentDetail</c>: list item, read and the answer of receive and resolve. <c>ETag</c> is also the response header.</summary>
internal sealed record ReplenishmentShipmentDetailDto(
    long ShipmentId, long ReplenishmentRequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, string Quantity, string Status,
    DateTime ShippedAt, UserSummary ShippedBy, string? ReceivedQuantity, string? DiscrepancyQuantity, DateTime? ReceivedAt, UserSummary? ReceivedBy,
    string? Resolution, string? ResolutionReason, DateTime? ResolvedAt, UserSummary? ResolvedBy, string Etag);

internal sealed record ReplenishmentRequestDto(
    long ReplenishmentRequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Status, string Quantity,
    string InitialQuantity, string TriggerType, long? TriggerReferenceId, string ShelfQuantityAtTrigger, string ShelfMinimumAtTrigger, DateTime CreatedAt,
    DateTime? CancelledAt, UserSummary? CancelledBy, string? CancelReason, string Reserved, string Shipped, string Remaining, string Cancelled, DateTime? PreparedAt, UserSummary? PreparedBy,
    IReadOnlyList<ReplenishmentShipmentDto> Shipments, bool MayNoLongerBeNeeded, IReadOnlyList<ReplenishmentEventDto> Events);

internal sealed record ReplenishmentRequestListItemDto(
    long ReplenishmentRequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Status, string Quantity,
    string TriggerType, DateTime CreatedAt, DateTime? CancelledAt);

/// <summary>Contract 0.5.13 <c>ProcurementNeed</c>: the derived warehouse figures. <c>Projected</c> is signed.</summary>
internal sealed record ProcurementNeedDto(string OnHand, string Reserved, string Committed, string Incoming, string Projected, string? WarehouseMinimum, string? TargetStock);

internal sealed record ProcurementEventDto(
    long EventId, string Type, string? OldQuantity, string? NewQuantity, SupplierSummary? OldSupplier, SupplierSummary? NewSupplier, string? Reason, long? PurchaseOrderId,
    UserSummary? Actor, DateTime OccurredAt);

internal sealed record ProcurementRequestDto(
    long ProcurementRequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Status, string Quantity, string SuggestedQuantity,
    SupplierSummary? Supplier, string TriggerType, long? TriggerReferenceId, string ProjectedAtTrigger, string MinimumAtTrigger, ProcurementNeedDto Need, DateTime CreatedAt,
    DateTime? ConvertedAt, UserSummary? ConvertedBy, DateTime? RejectedAt, UserSummary? RejectedBy, string? RejectReason, IReadOnlyList<ProcurementEventDto> Events);

internal sealed record ProcurementRequestListItemDto(
    long ProcurementRequestId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Status, string Quantity, string SuggestedQuantity,
    SupplierSummary? Supplier, string TriggerType, DateTime CreatedAt, string Etag);

internal sealed record PurchaseOrderLineDto(
    long LineId, int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, long ProcurementRequestId, string OrderedQuantity, string ReceivedQuantity,
    string ClosedQuantity, string OpenQuantity);

/// <summary>Contract 0.5.14 <c>PurchaseOrder</c>: the answer of create (201), close (200) and the read. <c>Etag</c> is also the response header.</summary>
internal sealed record PurchaseOrderDto(
    long PurchaseOrderId, SupplierSummary Supplier, string Status, IReadOnlyList<PurchaseOrderLineDto> Lines, DateTime CreatedAt, UserSummary CreatedBy,
    DateTime? ClosedAt, UserSummary? ClosedBy, string? CloseReason, string Etag, string ShipmentStatus, string? ExpectedDeliveryDate);

internal sealed record PurchaseOrderListItemDto(
    long PurchaseOrderId, SupplierSummary Supplier, string Status, int LineCount, DateTime CreatedAt, UserSummary CreatedBy, DateTime? ClosedAt, string Etag,
    string ShipmentStatus, string? ExpectedDeliveryDate);

/// <summary><c>getVariantById</c> response since 0.5.0: the catalog detail plus <c>stock</c>.</summary>
internal sealed record ProductVariantDetailDto(
    int VariantId, string Sku, decimal SalesPrice, bool IsActive, UnitSummary Unit, ProductFamilySummary ProductFamily, VariantStockDto Stock,
    IReadOnlyList<AttributeValue> AttributeValues, ShelfSummary? ShelfAssignment, StockPolicyView StockPolicy);

internal static class StockDtos
{
    public static LocationBalanceDto Map(LocationBalance b) => new(b.OnHand.ToString(), b.Reserved.ToString(), b.Available.ToString());

    public static VariantStockDto Map(VariantStock s) => new(Map(s.Shelf), Map(s.Warehouse), Map(s.InTransit), s.Total.ToString(), s.Committed.ToString());

    public static StockBalanceItemDto Map(StockBalanceItem i) => new(i.VariantId, i.Sku, i.IsActive, i.Unit, i.ProductFamily, Map(i.Stock),
        i.ShelfMinimum?.ToString(), i.WarehouseMinimum?.ToString(), Signed(i.WarehouseProjected));

    public static StockMovementDto Map(StockMovementItem m) => new(
        m.MovementId, MovementTypes.ToWire(m.MovementType), m.VariantId, m.Sku, m.ProductFamilyName, m.Unit,
        StockLocations.ToWire(m.From), StockLocations.ToWire(m.To), m.Quantity.ToString(),
        new MovementReferenceDto(MovementReferenceTypes.ToWire(m.Reference.Type), m.Reference.Id, m.Reference.LineId),
        m.ReversalOfMovementId, m.CreatedBy, m.OccurredAt.UtcDateTime);

    public static ProductVariantDetailDto Map(ProductVariantDetail v, VariantStock stock) =>
        new(v.VariantId, v.Sku, v.SalesPrice, v.IsActive, v.Unit, v.ProductFamily, Map(stock), v.AttributeValues, v.ShelfAssignment, v.StockPolicy);

    public static OpeningBalanceDto Map(OpeningBalanceDetail d) => new(
        d.OpeningBalanceId,
        OpeningBalanceStatuses.ToWire(d.Status),
        d.Lines.Select(l => new OpeningBalanceLineDto(
            l.LineId, l.VariantId, l.Sku, l.ProductFamilyName, l.Unit, l.IsActive, StockLocations.ToWire(l.Location), l.Quantity.ToString())).ToList(),
        d.CreatedAt.UtcDateTime,
        d.CreatedBy,
        d.PostedAt?.UtcDateTime,
        d.PostedBy,
        d.CancelledAt?.UtcDateTime,
        d.CancelledBy);

    public static SaleDto Map(SaleDetail d) => new(
        d.SaleId,
        SaleStatuses.ToWire(d.Status),
        d.Lines.Select(l => new SaleLineDto(l.LineId, l.VariantId, l.Sku, l.ProductFamilyName, l.Unit, l.IsActive, l.Quantity.ToString(), l.UnitPrice)).ToList(),
        d.CreatedAt.UtcDateTime,
        d.CreatedBy,
        d.CancelledAt?.UtcDateTime,
        d.CancelledBy,
        d.CancelReason);

    public static SaleListItemDto Map(SaleListItem i) => new(
        i.SaleId, SaleStatuses.ToWire(i.Status), i.LineCount, i.CreatedAt.UtcDateTime, i.CreatedBy, i.CancelledAt?.UtcDateTime);

    public static StockCountDto Map(StockCountDetail d) => new(
        d.StockCountId,
        StockCountStatuses.ToWire(d.Status),
        d.Lines.Select(l => new StockCountLineDto(
            l.LineId, l.VariantId, l.Sku, l.ProductFamilyName, l.Unit, l.IsActive, StockLocations.ToWire(l.Location),
            l.SystemQuantity.ToString(), l.CountedQuantity.ToString(), StockCountReasons.ToWire(l.Reason), l.Note)).ToList(),
        d.CreatedAt.UtcDateTime,
        d.CreatedBy,
        d.ClosedAt?.UtcDateTime,
        d.ClosedBy);

    public static StockCountListItemDto Map(StockCountListItem i) => new(
        i.StockCountId, StockCountStatuses.ToWire(i.Status), i.LineCount, i.CreatedAt.UtcDateTime, i.CreatedBy, i.ClosedAt?.UtcDateTime);

    public static ReplenishmentRequestDto Map(ReplenishmentRequestDetail d) => new(
        d.RequestId, d.VariantId, d.Sku, d.ProductFamilyName, d.Unit, d.IsActive, ReplenishmentStatuses.ToWire(d.Status), d.Quantity.ToString(),
        d.InitialQuantity.ToString(), ReplenishmentTriggerTypes.ToWire(d.TriggerType), d.TriggerReferenceId, d.ShelfQuantityAtTrigger.ToString(),
        d.ShelfMinimumAtTrigger.ToString(), d.CreatedAt.UtcDateTime, d.CancelledAt?.UtcDateTime, d.CancelledBy, d.CancelReason,
        d.Reserved.ToString(), d.Shipped.ToString(), d.Remaining.ToString(), d.Cancelled.ToString(), d.PreparedAt?.UtcDateTime, d.PreparedBy,
        d.Shipments.Select(s => new ReplenishmentShipmentDto(
            s.ShipmentId, s.Quantity.ToString(), s.Status, s.ShippedAt.UtcDateTime, s.ShippedBy, s.ReceivedQuantity?.ToString(), s.DiscrepancyQuantity?.ToString())).ToList(),
        d.MayNoLongerBeNeeded,
        d.Events.Select(e => new ReplenishmentEventDto(
            e.EventId, ReplenishmentEventTypes.ToWire(e.Type), e.OldQuantity?.ToString(), e.NewQuantity?.ToString(), e.Actor, e.OccurredAt.UtcDateTime, e.Reason, e.ShipmentId)).ToList());

    public static ReplenishmentShipmentDetailDto Map(ReplenishmentShipmentDetail d) => new(
        d.ShipmentId, d.RequestId, d.VariantId, d.Sku, d.ProductFamilyName, d.Unit, d.Quantity.ToString(), d.Status, d.ShippedAt.UtcDateTime, d.ShippedBy,
        d.ReceivedQuantity?.ToString(), d.DiscrepancyQuantity?.ToString(), d.ReceivedAt?.UtcDateTime, d.ReceivedBy, d.Resolution, d.ResolutionReason,
        d.ResolvedAt?.UtcDateTime, d.ResolvedBy, d.ETag.ToHeaderValue());

    public static ReplenishmentRequestListItemDto Map(ReplenishmentRequestListItem i) => new(
        i.RequestId, i.VariantId, i.Sku, i.ProductFamilyName, i.Unit, i.IsActive, ReplenishmentStatuses.ToWire(i.Status), i.Quantity.ToString(),
        ReplenishmentTriggerTypes.ToWire(i.TriggerType), i.CreatedAt.UtcDateTime, i.CancelledAt?.UtcDateTime);

    private static string Signed(decimal value) => value.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);

    public static ProcurementRequestDto Map(ProcurementRequestDetail d) => new(
        d.RequestId, d.VariantId, d.Sku, d.ProductFamilyName, d.Unit, d.IsActive, ProcurementStatuses.ToWire(d.Status), d.Quantity.ToString(), d.SuggestedQuantity.ToString(),
        d.Supplier, ReplenishmentTriggerTypes.ToWire(d.TriggerType), d.TriggerReferenceId, Signed(d.ProjectedAtTrigger), d.MinimumAtTrigger.ToString(),
        new ProcurementNeedDto(d.Need.OnHand.ToString(), d.Need.Reserved.ToString(), d.Need.Committed.ToString(), d.Need.Incoming.ToString(), Signed(d.Need.Projected),
            d.Need.WarehouseMinimum?.ToString(), d.Need.TargetStock?.ToString()),
        d.CreatedAt.UtcDateTime, d.ConvertedAt?.UtcDateTime, d.ConvertedBy, d.RejectedAt?.UtcDateTime, d.RejectedBy, d.RejectReason,
        d.Events.Select(e => new ProcurementEventDto(
            e.EventId, ProcurementEventTypes.ToWire(e.Type), e.OldQuantity?.ToString(), e.NewQuantity?.ToString(), e.OldSupplier, e.NewSupplier, e.Reason, e.PurchaseOrderId,
            e.Actor, e.OccurredAt.UtcDateTime)).ToList());

    public static ProcurementRequestListItemDto Map(ProcurementRequestListItem i) => new(
        i.RequestId, i.VariantId, i.Sku, i.ProductFamilyName, i.Unit, i.IsActive, ProcurementStatuses.ToWire(i.Status), i.Quantity.ToString(), i.SuggestedQuantity.ToString(),
        i.Supplier, ReplenishmentTriggerTypes.ToWire(i.TriggerType), i.CreatedAt.UtcDateTime, i.ETag.ToHeaderValue());

    public static PurchaseOrderDto Map(PurchaseOrderDetail d) => new(
        d.PurchaseOrderId, d.Supplier, PurchaseOrderStatuses.ToWire(d.Status),
        d.Lines.Select(l => new PurchaseOrderLineDto(
            l.LineId, l.VariantId, l.Sku, l.ProductFamilyName, l.Unit, l.ProcurementRequestId, l.Ordered.ToString(), l.Received.ToString(), l.Closed.ToString(), l.Open.ToString())).ToList(),
        d.CreatedAt.UtcDateTime, d.CreatedBy, d.ClosedAt?.UtcDateTime, d.ClosedBy, d.CloseReason, d.ETag.ToHeaderValue(),
        d.ShipmentStatus, Date(d.ExpectedDeliveryDate));

    private static string? Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public static PurchaseOrderListItemDto Map(PurchaseOrderListItem i) => new(
        i.PurchaseOrderId, i.Supplier, PurchaseOrderStatuses.ToWire(i.Status), i.LineCount, i.CreatedAt.UtcDateTime, i.CreatedBy, i.ClosedAt?.UtcDateTime, i.ETag.ToHeaderValue(),
        i.ShipmentStatus, Date(i.ExpectedDeliveryDate));

    public static OpeningBalanceListItemDto Map(OpeningBalanceListItem i) => new(
        i.OpeningBalanceId, OpeningBalanceStatuses.ToWire(i.Status), i.LineCount, i.CreatedAt.UtcDateTime, i.CreatedBy, i.PostedAt?.UtcDateTime);
}

/// <summary>
/// Builds the stored/served response of an opening-balance document with the SAME <see cref="JsonSerializerOptions"/> instance the HTTP
/// pipeline uses (<c>ConfigureHttpJsonOptions</c>), so the body stored by a post, the replay and a later GET are the same bytes.
/// The ETag is the header value of the document's current version.
/// </summary>
public sealed class StoredResponseFactory(IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json) : IStoredResponseFactory
{
    /// <summary>The same media type the framework writes for JSON results, so GET and POST carry an identical header.</summary>
    public const string JsonContentType = "application/json; charset=utf-8";

    public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => ForDocument(document, StatusCodes.Status200OK);

    public StoredResponse ForSale(SaleDetail sale, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(sale);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(sale), json.Value.SerializerOptions), sale.ETag.ToHeaderValue());
    }

    public StoredResponse ForStockCount(StockCountDetail count, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(count);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(count), json.Value.SerializerOptions), count.ETag.ToHeaderValue());
    }

    /// <summary>The request with its events (status 200 for the read and for the edit and cancel answers) and its <see cref="ReplenishmentRequestDetail.ETag"/>.</summary>
    public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(request), json.Value.SerializerOptions), request.ETag.ToHeaderValue());
    }

    /// <summary>The procurement request (ADR-050 S2) and its <see cref="ProcurementRequestDetail.ETag"/>; not idempotent, so not part of <see cref="IStoredResponseFactory"/>.</summary>
    public StoredResponse ForProcurement(ProcurementRequestDetail request, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(request), json.Value.SerializerOptions), request.ETag.ToHeaderValue());
    }

    public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(order), json.Value.SerializerOptions), order.ETag.ToHeaderValue());
    }

    public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(shipment);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(shipment), json.Value.SerializerOptions), shipment.ETag.ToHeaderValue());
    }

    public StoredResponse ForDocument(OpeningBalanceDetail document, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new StoredResponse(
            statusCode, JsonContentType, JsonSerializer.Serialize(StockDtos.Map(document), json.Value.SerializerOptions), document.ETag.ToHeaderValue());
    }
}

/// <summary>Writes a <see cref="StoredResponse"/> verbatim: status, content type, ETag header and the body bytes. Nothing is re-serialised.</summary>
internal sealed class StoredResult(StoredResponse response, string? location = null) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var bytes = Encoding.UTF8.GetBytes(response.Body);
        httpContext.Response.StatusCode = response.StatusCode;
        httpContext.Response.ContentType = response.ContentType;
        httpContext.Response.ContentLength = bytes.Length;
        if (response.ETag is not null)
        {
            httpContext.Response.Headers.ETag = response.ETag;
        }

        if (location is not null)
        {
            httpContext.Response.Headers.Location = location;
        }

        await httpContext.Response.Body.WriteAsync(bytes, httpContext.RequestAborted);
    }
}

/// <summary>
/// Cursor integrity (contract: a tampered or foreign cursor is 400, a key-ring rotation restarts the list) with the ASP.NET Core Data
/// Protection key ring. Never throws on bad input.
/// </summary>
public sealed class DataProtectionCursorProtector(IDataProtectionProvider provider) : ICursorProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("YapiMarket.StockMovementCursor.v1");

    public byte[] Protect(byte[] payload) => _protector.Protect(payload);

    public bool TryUnprotect(byte[] protectedPayload, out byte[] payload)
    {
        try
        {
            payload = _protector.Unprotect(protectedPayload);
            return true;
        }
        catch (CryptographicException)
        {
            payload = [];
            return false;
        }
    }
}
