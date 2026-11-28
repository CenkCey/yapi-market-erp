using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>Operation names (contract operationIds) used as the idempotency operation scope.</summary>
public static class StockOperations
{
    public const string PostOpeningBalance = "postOpeningBalance";
    public const string CreateSale = "createSale";
    public const string CancelSale = "cancelSale";
    public const string CreateStockCount = "createStockCount";
    public const string ApproveStockCount = "approveStockCount";
    public const string PrepareReplenishmentRequest = "prepareReplenishmentRequest";
    public const string HoldReplenishmentRequest = "holdReplenishmentRequest";
    public const string CreateReplenishmentShipment = "createReplenishmentShipment";
    public const string ReceiveReplenishmentShipment = "receiveReplenishmentShipment";
    public const string ResolveReplenishmentShipment = "resolveReplenishmentShipment";
    public const string CancelReplenishmentRemainder = "cancelReplenishmentRemainder";
    public const string CreatePurchaseOrder = "createPurchaseOrder";
    public const string ClosePurchaseOrder = "closePurchaseOrder";
    public const string CreateGoodsReceipt = "createGoodsReceipt";
}

/// <summary>Opening-balance document id rules for the path parameter (contract <c>OpeningBalanceIdPath</c>).</summary>
public static class DocumentIdRules
{
    /// <summary>ASCII digits only, leading zeros accepted, no sign/space/point/exponent, value 1..9007199254740991. Anything else is 400, never 404.</summary>
    public static bool TryParse(string? text, out long id)
    {
        id = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 64)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > StockLimits.MaxDocumentId)
        {
            return false;
        }

        id = parsed;
        return true;
    }
}

/// <summary>Idempotency-Key header rules (ADR-040 D6, contract <c>IdempotencyKeyHeader</c>): 1..128 visible ASCII characters, no space.</summary>
public static class IdempotencyKeyRules
{
    public const int MaxLength = 128;

    public static bool IsValid(string? key)
    {
        if (key is null || key.Length is < 1 or > MaxLength)
        {
            return false;
        }

        foreach (var c in key)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Request hash for idempotent POSTs (ADR-040 D6): SHA-256 (lower-case hex) over a canonical JSON document
/// <c>{"v":1,"operation":"...","path":{...sorted by name, ordinal...}}</c>. The operation and the path parameters are the whole
/// request for a body-less POST (post/cancel: the body is ignored, so it is not part of the hash; neither are headers such as
/// <c>If-Match</c>, so a retry carrying another ETag still replays). Numeric ids must be passed canonically (parsed, so <c>0501</c> equals <c>501</c>);
/// <see cref="ForOpeningBalanceAction"/> does that. An operation that has a body needs a new hash version that adds the canonical body.
/// </summary>
public static class RequestHash
{
    public const int Version = 1;

    public static string Compute(string operation, IReadOnlyDictionary<string, string>? pathParameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);

        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteString("operation", operation);
            writer.WriteStartObject("path");
            if (pathParameters is not null)
            {
                foreach (var pair in pathParameters.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(pair.Key, pair.Value);
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    /// <summary>
    /// Hash version 2 (operations WITH a body, ADR-048 D5): <c>{"v":2,"operation":"...","path":{...},"body":{...}}</c>. The body is written by the caller in a
    /// canonical form (sorted collections, canonical quantity strings, trimmed text) so a retry with the same intent hashes the same.
    /// </summary>
    public static string ComputeWithBody(string operation, IReadOnlyDictionary<string, string>? pathParameters, Action<Utf8JsonWriter> writeBody)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        ArgumentNullException.ThrowIfNull(writeBody);

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 2);
            writer.WriteString("operation", operation);
            writer.WriteStartObject("path");
            if (pathParameters is not null)
            {
                foreach (var pair in pathParameters.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(pair.Key, pair.Value);
                }
            }

            writer.WriteEndObject();
            writer.WriteStartObject("body");
            writeBody(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    /// <summary>Hash of <c>createSale</c>: the lines ordered by variantId (the order in the request does not matter), quantity as its canonical string.</summary>
    public static string ForSaleCreate(IReadOnlyList<SaleLineInput> lines) =>
        ComputeWithBody(StockOperations.CreateSale, null, w =>
        {
            w.WriteStartArray("lines");
            foreach (var line in lines.OrderBy(l => l.VariantId))
            {
                w.WriteStartObject();
                w.WriteNumber("variantId", line.VariantId);
                w.WriteString("quantity", line.Quantity.ToString());
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

    /// <summary>Hash of <c>cancelSale</c>: the sale id and the trimmed reason (the <c>If-Match</c> header is not part of it).</summary>
    public static string ForSaleCancel(long saleId, string trimmedReason) =>
        ComputeWithBody(StockOperations.CancelSale, new Dictionary<string, string> { ["saleId"] = saleId.ToString(CultureInfo.InvariantCulture) },
            w => w.WriteString("reason", trimmedReason));

    /// <summary>
    /// Hash of <c>createStockCount</c>: the lines ordered by variant and location (request order does not matter), quantity as its canonical string, reason as its wire
    /// code, note trimmed (null when empty).
    /// </summary>
    public static string ForStockCountCreate(IReadOnlyList<StockCountLineInput> lines) =>
        ComputeWithBody(StockOperations.CreateStockCount, null, w =>
        {
            w.WriteStartArray("lines");
            foreach (var line in lines.OrderBy(l => l.VariantId).ThenBy(l => l.Location))
            {
                w.WriteStartObject();
                w.WriteNumber("variantId", line.VariantId);
                w.WriteString("location", StockLocations.ToWire(line.Location));
                w.WriteString("countedQuantity", line.CountedQuantity.ToString());
                w.WriteString("reason", StockCountReasons.ToWire(line.Reason));
                w.WriteString("note", line.Note);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

    /// <summary>Hash of <c>approveStockCount</c> (no body): operation and count id.</summary>
    public static string ForStockCountApprove(long stockCountId) =>
        Compute(StockOperations.ApproveStockCount, new Dictionary<string, string>
        {
            ["stockCountId"] = stockCountId.ToString(CultureInfo.InvariantCulture),
        });

    /// <summary>Hash of <c>prepareReplenishmentRequest</c> (no body): operation and request id.</summary>
    public static string ForReplenishmentPrepare(long requestId) =>
        Compute(StockOperations.PrepareReplenishmentRequest, new Dictionary<string, string> { ["replenishmentRequestId"] = requestId.ToString(CultureInfo.InvariantCulture) });

    /// <summary>Hash of <c>holdReplenishmentRequest</c>: the request id and the trimmed reason (the <c>If-Match</c> header is not part of it).</summary>
    public static string ForReplenishmentHold(long requestId, string trimmedReason) =>
        ComputeWithBody(StockOperations.HoldReplenishmentRequest, new Dictionary<string, string> { ["replenishmentRequestId"] = requestId.ToString(CultureInfo.InvariantCulture) },
            w => w.WriteString("reason", trimmedReason));

    /// <summary>Hash of <c>createReplenishmentShipment</c>: the request id and the quantity as its canonical string.</summary>
    public static string ForReplenishmentShip(long requestId, Quantity quantity) =>
        ComputeWithBody(StockOperations.CreateReplenishmentShipment, new Dictionary<string, string> { ["replenishmentRequestId"] = requestId.ToString(CultureInfo.InvariantCulture) },
            w => w.WriteString("quantity", quantity.ToString()));

    /// <summary>Hash of <c>receiveReplenishmentShipment</c>: the shipment id and the received quantity as its canonical string.</summary>
    public static string ForReplenishmentReceive(long shipmentId, Quantity receivedQuantity) =>
        ComputeWithBody(StockOperations.ReceiveReplenishmentShipment, new Dictionary<string, string> { ["replenishmentShipmentId"] = shipmentId.ToString(CultureInfo.InvariantCulture) },
            w => w.WriteString("receivedQuantity", receivedQuantity.ToString()));

    /// <summary>Hash of <c>resolveReplenishmentShipment</c>: the shipment id, the resolution wire value and the trimmed reason.</summary>
    public static string ForReplenishmentResolve(long shipmentId, ShipmentResolution resolution, string trimmedReason) =>
        ComputeWithBody(StockOperations.ResolveReplenishmentShipment, new Dictionary<string, string> { ["replenishmentShipmentId"] = shipmentId.ToString(CultureInfo.InvariantCulture) },
            w =>
            {
                w.WriteString("resolution", ShipmentResolutions.ToWire(resolution));
                w.WriteString("reason", trimmedReason);
            });

    /// <summary>Hash of <c>cancelReplenishmentRemainder</c>: the request id and the trimmed reason.</summary>
    public static string ForReplenishmentCancelRemainder(long requestId, string trimmedReason) =>
        ComputeWithBody(StockOperations.CancelReplenishmentRemainder, new Dictionary<string, string> { ["replenishmentRequestId"] = requestId.ToString(CultureInfo.InvariantCulture) },
            w => w.WriteString("reason", trimmedReason));

    /// <summary>
    /// Hash of <c>createPurchaseOrder</c>: the supplier and the lines ordered by procurement request id (request order does not matter), quantity as its canonical string and
    /// the version (request ETag) as sent.
    /// </summary>
    public static string ForPurchaseOrderCreate(int supplierId, IReadOnlyList<PurchaseOrderLineInput> lines) =>
        ComputeWithBody(StockOperations.CreatePurchaseOrder, null, w =>
        {
            w.WriteNumber("supplierId", supplierId);
            w.WriteStartArray("lines");
            foreach (var line in lines.OrderBy(l => l.ProcurementRequestId))
            {
                w.WriteStartObject();
                w.WriteNumber("procurementRequestId", line.ProcurementRequestId);
                w.WriteString("quantity", line.Quantity.ToString());
                w.WriteString("version", line.Version.ToHeaderValue());
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

    /// <summary>Hash of <c>closePurchaseOrder</c>: the order id and the trimmed reason (the <c>If-Match</c> header is not part of it).</summary>
    public static string ForPurchaseOrderClose(long purchaseOrderId, string trimmedReason) =>
        ComputeWithBody(StockOperations.ClosePurchaseOrder, new Dictionary<string, string> { ["purchaseOrderId"] = purchaseOrderId.ToString(CultureInfo.InvariantCulture) },
            w => w.WriteString("reason", trimmedReason));

    /// <summary>
    /// Hash of <c>createGoodsReceipt</c>: the order id, the trimmed note and the lines ordered by line id (request order does not matter); quantities in canonical form, the trimmed
    /// reject reason. The <c>If-Match</c> header is not part of it.
    /// </summary>
    public static string ForGoodsReceipt(long purchaseOrderId, string? trimmedNote, IReadOnlyList<GoodsReceiptLineInput> lines) =>
        ComputeWithBody(StockOperations.CreateGoodsReceipt, new Dictionary<string, string> { ["purchaseOrderId"] = purchaseOrderId.ToString(CultureInfo.InvariantCulture) }, w =>
        {
            if (trimmedNote is null) w.WriteNull("note");
            else w.WriteString("note", trimmedNote);
            w.WriteStartArray("lines");
            foreach (var line in lines.OrderBy(l => l.LineId))
            {
                w.WriteStartObject();
                w.WriteNumber("lineId", line.LineId);
                w.WriteString("acceptedQuantity", line.Accepted.ToString());
                w.WriteString("rejectedQuantity", line.Rejected.ToString());
                if (line.RejectReason is null) w.WriteNull("rejectReason");
                else w.WriteString("rejectReason", line.RejectReason);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

    /// <summary>Hash of a body-less opening-balance action (<c>postOpeningBalance</c>).</summary>
    public static string ForOpeningBalanceAction(string operation, long openingBalanceId) =>
        Compute(operation, new Dictionary<string, string>
        {
            ["openingBalanceId"] = openingBalanceId.ToString(CultureInfo.InvariantCulture),
        });
}
