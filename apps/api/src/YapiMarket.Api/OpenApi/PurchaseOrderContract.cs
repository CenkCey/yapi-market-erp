using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the five purchase order operations of contract 0.5.15 (ADR-050 slices S3 and S4) and their schemas. Same technique as <see cref="ProcurementContract"/>:
/// everything the ADR-034 comparison checks is declared here, table-driven, and compared against docs/contracts/openapi.yaml by the conformance test.
/// </summary>
internal static class PurchaseOrderContract
{
    private const string Max53 = "9007199254740991";
    private const string EtagPattern = "^\"[!#-~]{1,128}\"$";

    private static readonly HashSet<string> Operations =
    [
        PurchaseOrderEndpoints.CreatePurchaseOrder, PurchaseOrderEndpoints.ListPurchaseOrders, PurchaseOrderEndpoints.GetPurchaseOrder, PurchaseOrderEndpoints.ClosePurchaseOrder, PurchaseOrderEndpoints.CreateGoodsReceipt,
        PurchaseOrderEndpoints.SetPurchaseOrderShipment,
    ];

    public static bool IsPurchaseOrderOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    private static JsonNode Node(string value) => JsonValue.Create(value)!;

    private static OpenApiSchema EnumOf(IEnumerable<string> values) => new() { Type = JsonSchemaType.String, Enum = values.Select(Node).ToList() };

    private static OpenApiSchema Closed(OpenApiSchema schema)
    {
        schema.AdditionalPropertiesAllowed = false;
        return schema;
    }

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSchema DateTime_() => Str(format: "date-time");

        s["PurchaseOrderId"] = Int("int64", "1", Max53);
        s["PurchaseOrderStatus"] = EnumOf(Enum.GetValues<PurchaseOrderStatus>().Select(PurchaseOrderStatuses.ToWire));

        s["PurchaseOrderLine"] = Obj(
            ["lineId", "variantId", "sku", "productFamilyName", "unit", "procurementRequestId", "orderedQuantity", "receivedQuantity", "closedQuantity", "openQuantity"],
            ("lineId", Int("int64", "1", Max53)), ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("productFamilyName", Str(1)), ("unit", R("UnitSummary")),
            ("procurementRequestId", R("ProcurementRequestId")), ("orderedQuantity", R("Quantity")), ("receivedQuantity", R("Quantity")),
            ("closedQuantity", R("Quantity")), ("openQuantity", R("Quantity")));

        s["PurchaseOrder"] = Obj(
            ["purchaseOrderId", "supplier", "status", "lines", "createdAt", "createdBy", "closedAt", "closedBy", "closeReason", "etag", "shipmentStatus", "expectedDeliveryDate"],
            ("purchaseOrderId", R("PurchaseOrderId")), ("supplier", R("SupplierSummary")), ("status", R("PurchaseOrderStatus")),
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = StockLimits.MaxSaleLines, Items = R("PurchaseOrderLine") }),
            ("createdAt", DateTime_()), ("createdBy", R("UserSummary")),
            ("closedAt", Nullable(DateTime_())), ("closedBy", Nullable(R("UserSummary"))), ("closeReason", Nullable(Str(1, StockLimits.MaxCancelReasonLength))),
            ("etag", R("EntityTag")), ("shipmentStatus", R("PurchaseOrderShipmentStatus")), ("expectedDeliveryDate", Nullable(Str(format: "date"))));

        s["PurchaseOrderShipmentStatus"] = EnumOf(PurchaseOrderShipmentStatuses.All);
        s["SetPurchaseOrderShipmentRequest"] = Closed(Obj(["shipmentStatus"],
            ("shipmentStatus", R("PurchaseOrderShipmentStatus")), ("expectedDeliveryDate", Nullable(Str(format: "date")))));

        s["PurchaseOrderListItem"] = Obj(["purchaseOrderId", "supplier", "status", "lineCount", "createdAt", "createdBy", "closedAt", "etag", "shipmentStatus", "expectedDeliveryDate"],
            ("purchaseOrderId", R("PurchaseOrderId")), ("supplier", R("SupplierSummary")), ("status", R("PurchaseOrderStatus")),
            ("lineCount", Int("int32", "1", StockLimits.MaxSaleLines.ToString())), ("createdAt", DateTime_()), ("createdBy", R("UserSummary")),
            ("closedAt", Nullable(DateTime_())), ("etag", R("EntityTag")), ("shipmentStatus", R("PurchaseOrderShipmentStatus")), ("expectedDeliveryDate", Nullable(Str(format: "date"))));

        s["PurchaseOrderSort"] = EnumOf(new[] { "createdAt", "purchaseOrderId", "status" }.SelectMany(f => new[] { f, "-" + f }));
        s["PurchaseOrderPage"] = Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("PurchaseOrderListItem") }),
            ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", "2147483647")), ("pageSize", Int("int32", "1", "100")));

        s["PurchaseOrderLineInput"] = Closed(Obj(["procurementRequestId", "quantity", "version"],
            ("procurementRequestId", R("ProcurementRequestId")), ("quantity", R("Quantity")), ("version", R("EntityTag"))));
        s["CreatePurchaseOrderRequest"] = Closed(Obj(["supplierId", "lines"],
            ("supplierId", R("EntityId")),
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MinItems = StockLimits.MinSaleLines, MaxItems = StockLimits.MaxSaleLines, Items = R("PurchaseOrderLineInput") })));
        s["ClosePurchaseOrderRequest"] = Closed(Obj(["reason"], ("reason", Str(1, StockLimits.MaxCancelReasonLength))));
        s["GoodsReceiptLineInput"] = Closed(Obj(["lineId", "acceptedQuantity", "rejectedQuantity"],
            ("lineId", Int("int64", "1", Max53)), ("acceptedQuantity", R("Quantity")), ("rejectedQuantity", R("Quantity")), ("rejectReason", Str(1, StockLimits.MaxCancelReasonLength))));
        s["CreateGoodsReceiptRequest"] = Closed(Obj(["lines"],
            ("note", Str(1, StockLimits.MaxCancelReasonLength)),
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MinItems = StockLimits.MinSaleLines, MaxItems = StockLimits.MaxSaleLines, Items = R("GoodsReceiptLineInput") })));
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var create = id == PurchaseOrderEndpoints.CreatePurchaseOrder;
        var close = id == PurchaseOrderEndpoints.ClosePurchaseOrder;
        var receipt = id == PurchaseOrderEndpoints.CreateGoodsReceipt;
        var list = id == PurchaseOrderEndpoints.ListPurchaseOrders;
        var shipment = id == PurchaseOrderEndpoints.SetPurchaseOrderShipment;
        var write = create || close || receipt || shipment;
        var permission = create || shipment ? Permissions.ProcurementApprove : close ? Permissions.PoCloseShort : receipt ? Permissions.GoodsReceiptConfirm : Permissions.StockRead;

        operation.Tags = new HashSet<OpenApiTagReference> { new("Procurement", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(permission)!)),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (!list && !create)
        {
            parameters.Add(new OpenApiParameter { Name = PurchaseOrderEndpoints.OrderIdName, In = ParameterLocation.Path, Required = true, Schema = R("PurchaseOrderId") });
        }

        if (write)
        {
            parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
            if (!shipment)
            {
                parameters.Add(Header(StockHeaders.IdempotencyKeyName, true, Str(1, 128, "^[!-~]{1,128}$")));
            }
        }

        if (close || receipt || shipment)
        {
            parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: EtagPattern)));
        }

        if (list)
        {
            parameters.AddRange([
                Query("page", Int("int32", "1", "2147483647")), Query("pageSize", Int("int32", "1", "100")), Query("sort", R("PurchaseOrderSort")),
                Query("status", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("PurchaseOrderStatus") }), Query("supplierId", R("EntityId"))]);
        }

        operation.Parameters = parameters;

        // ---- request body (writes only) ----
        operation.RequestBody = write
            ? new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = R(create ? "CreatePurchaseOrderRequest" : receipt ? "CreateGoodsReceiptRequest" : shipment ? "SetPurchaseOrderShipmentRequest" : "ClosePurchaseOrderRequest") },
                },
            }
            : null;

        // ---- responses ----
        var responses = operation.Responses = new OpenApiResponses();
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = R("ProblemDetails") } },
        };

        var okHeaders = new List<(string, OpenApiHeader)> { ("Cache-Control", AuthContract.NoStoreHeader()) };
        if (!list)
        {
            okHeaders.Insert(0, ("ETag", new OpenApiHeader { Schema = Str(pattern: EtagPattern) }));
        }

        if (create)
        {
            okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = Str(format: "uri-reference") }));
        }

        responses[create || receipt ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(list ? "PurchaseOrderPage" : "PurchaseOrder") } },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission (FORBIDDEN, CSRF_TOKEN_INVALID). Never a redirect.");
        if (!list && !create)
        {
            responses["404"] = Problem("No purchase order with this id (NOT_FOUND).");
        }

        if (create)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, STALE_VERSION, INVALID_STATE_TRANSITION, VARIANT_INACTIVE, FRACTION_NOT_ALLOWED, SUPPLIER_NOT_MAPPED or SUPPLIER_INACTIVE (first failing check).");
        }
        else if (receipt)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, STALE_VERSION, INVALID_STATE_TRANSITION, FRACTION_NOT_ALLOWED or QUANTITY_EXCEEDS_ORDERED (first failing check).");
        }
        else if (close)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
        }
        else if (shipment)
        {
            responses["409"] = Problem("STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
        }

        if (write)
        {
            responses["415"] = Problem("The request Content-Type is not application/json.");
        }

        if (close || receipt || shipment)
        {
            responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
        }

        if (write)
        {
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.",
                ("Retry-After", new OpenApiHeader { Schema = Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }
}
