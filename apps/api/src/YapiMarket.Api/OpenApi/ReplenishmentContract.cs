using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the twelve replenishment operations (contract 0.5.9, 0.5.10 and 0.5.11, ADR-049 amendments 1 to 3, slices S1 to S3). Minimal-API handlers return <c>IResult</c>, so
/// everything the ADR-034 comparison checks is declared here explicitly, table-driven, and compared against docs/contracts/openapi.yaml by the conformance test.
/// </summary>
internal static class ReplenishmentContract
{
    private const string Max53 = "9007199254740991";

    private static readonly HashSet<string> Operations =
    [
        ReplenishmentEndpoints.ListReplenishmentRequests, ReplenishmentEndpoints.GetReplenishmentRequest,
        ReplenishmentEndpoints.ChangeReplenishmentQuantity, ReplenishmentEndpoints.CancelReplenishmentRequest,
        ReplenishmentEndpoints.PrepareReplenishmentRequest, ReplenishmentEndpoints.HoldReplenishmentRequest, ReplenishmentEndpoints.CreateReplenishmentShipment,
        ReplenishmentEndpoints.CancelReplenishmentRemainder, ReplenishmentEndpoints.ListReplenishmentShipments, ReplenishmentEndpoints.GetReplenishmentShipment,
        ReplenishmentEndpoints.ReceiveReplenishmentShipment, ReplenishmentEndpoints.ResolveReplenishmentShipment,
    ];

    public static bool IsReplenishmentOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    private static JsonNode Node(string value) => JsonValue.Create(value)!;

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => StockContract.Ref(document, name);

        s["ReplenishmentRequestId"] = StockContract.Int("int64", "1", Max53);
        s["ReplenishmentStatus"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = Enum.GetValues<ReplenishmentStatus>().Select(x => Node(ReplenishmentStatuses.ToWire(x))).ToList(),
        };
        s["ReplenishmentTriggerType"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = Enum.GetValues<ReplenishmentTriggerType>().Where(ReplenishmentTriggerTypes.IsShelfTrigger).Select(x => Node(ReplenishmentTriggerTypes.ToWire(x))).ToList(),
        };
        s["ReplenishmentEventType"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = Enum.GetValues<ReplenishmentEventType>().Select(x => Node(ReplenishmentEventTypes.ToWire(x))).ToList(),
        };

        s["ReplenishmentEvent"] = StockContract.Obj(["eventId", "type", "oldQuantity", "newQuantity", "actor", "occurredAt", "reason", "shipmentId"],
            ("eventId", StockContract.Int("int64", "1", Max53)), ("type", R("ReplenishmentEventType")),
            ("oldQuantity", StockContract.Nullable(R("Quantity"))), ("newQuantity", StockContract.Nullable(R("Quantity"))),
            ("actor", StockContract.Nullable(R("UserSummary"))), ("occurredAt", StockContract.Str(format: "date-time")),
            ("reason", StockContract.Nullable(StockContract.Str(1, StockLimits.MaxCancelReasonLength))),
            ("shipmentId", StockContract.Nullable(R("ReplenishmentShipmentId"))));

        s["ReplenishmentShipmentId"] = StockContract.Int("int64", "1", Max53);
        s["ReplenishmentShipmentStatus"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = ReplenishmentEndpoints.ShipmentStatuses.Select(Node).ToList(),
        };
        s["ReplenishmentShipmentResolution"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = Enum.GetValues<ShipmentResolution>().Select(x => Node(ShipmentResolutions.ToWire(x))).ToList(),
        };
        s["ReplenishmentShipment"] = StockContract.Obj(["shipmentId", "quantity", "status", "shippedAt", "shippedBy", "receivedQuantity", "discrepancyQuantity"],
            ("shipmentId", R("ReplenishmentShipmentId")), ("quantity", R("Quantity")), ("status", R("ReplenishmentShipmentStatus")),
            ("shippedAt", StockContract.Str(format: "date-time")), ("shippedBy", R("UserSummary")),
            ("receivedQuantity", StockContract.Nullable(R("Quantity"))), ("discrepancyQuantity", StockContract.Nullable(R("Quantity"))));
        s["ReplenishmentShipmentDetail"] = StockContract.Obj(
            ["shipmentId", "replenishmentRequestId", "variantId", "sku", "productFamilyName", "unit", "quantity", "status", "shippedAt", "shippedBy", "receivedQuantity",
                "discrepancyQuantity", "receivedAt", "receivedBy", "resolution", "resolutionReason", "resolvedAt", "resolvedBy", "etag"],
            ("shipmentId", R("ReplenishmentShipmentId")), ("replenishmentRequestId", R("ReplenishmentRequestId")), ("variantId", R("VariantId")), ("sku", StockContract.Str(1, 64)),
            ("productFamilyName", StockContract.Str(1)), ("unit", R("UnitSummary")), ("quantity", R("Quantity")), ("status", R("ReplenishmentShipmentStatus")),
            ("shippedAt", StockContract.Str(format: "date-time")), ("shippedBy", R("UserSummary")),
            ("receivedQuantity", StockContract.Nullable(R("Quantity"))), ("discrepancyQuantity", StockContract.Nullable(R("Quantity"))),
            ("receivedAt", StockContract.Nullable(StockContract.Str(format: "date-time"))), ("receivedBy", StockContract.Nullable(R("UserSummary"))),
            ("resolution", StockContract.Nullable(R("ReplenishmentShipmentResolution"))),
            ("resolutionReason", StockContract.Nullable(StockContract.Str(1, StockLimits.MaxCancelReasonLength))),
            ("resolvedAt", StockContract.Nullable(StockContract.Str(format: "date-time"))), ("resolvedBy", StockContract.Nullable(R("UserSummary"))),
            ("etag", R("EntityTag")));
        s["ReplenishmentShipmentSort"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "shippedAt", "replenishmentShipmentId", "status" }.SelectMany(f => new[] { f, "-" + f }).Select(Node).ToList(),
        };
        s["ReplenishmentShipmentPage"] = StockContract.Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ReplenishmentShipmentDetail") }),
            ("totalCount", StockContract.Int("int32", "0")),
            ("page", StockContract.Int("int32", "1", "2147483647")),
            ("pageSize", StockContract.Int("int32", "1", "100")));

        s["ReplenishmentRequest"] = StockContract.Obj(
            ["replenishmentRequestId", "variantId", "sku", "productFamilyName", "unit", "isActive", "status", "quantity", "initialQuantity", "triggerType",
                "triggerReferenceId", "shelfQuantityAtTrigger", "shelfMinimumAtTrigger", "createdAt", "cancelledAt", "cancelledBy", "cancelReason", "reserved", "shipped", "remaining",
                "cancelled", "preparedAt", "preparedBy", "shipments", "mayNoLongerBeNeeded", "events"],
            ("replenishmentRequestId", R("ReplenishmentRequestId")), ("variantId", R("VariantId")), ("sku", StockContract.Str(1, 64)),
            ("productFamilyName", StockContract.Str(1)), ("unit", R("UnitSummary")), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("status", R("ReplenishmentStatus")), ("quantity", R("Quantity")), ("initialQuantity", R("Quantity")), ("triggerType", R("ReplenishmentTriggerType")),
            ("triggerReferenceId", StockContract.Nullable(StockContract.Int("int64", "1", Max53))),
            ("shelfQuantityAtTrigger", R("Quantity")), ("shelfMinimumAtTrigger", R("Quantity")),
            ("createdAt", StockContract.Str(format: "date-time")), ("cancelledAt", StockContract.Nullable(StockContract.Str(format: "date-time"))),
            ("cancelledBy", StockContract.Nullable(R("UserSummary"))), ("cancelReason", StockContract.Nullable(StockContract.Str(1, StockLimits.MaxCancelReasonLength))),
            ("reserved", R("Quantity")), ("shipped", R("Quantity")), ("remaining", R("Quantity")), ("cancelled", R("Quantity")),
            ("preparedAt", StockContract.Nullable(StockContract.Str(format: "date-time"))), ("preparedBy", StockContract.Nullable(R("UserSummary"))),
            ("shipments", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ReplenishmentShipment") }),
            ("mayNoLongerBeNeeded", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("events", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ReplenishmentEvent") }));

        s["ReplenishmentRequestListItem"] = StockContract.Obj(
            ["replenishmentRequestId", "variantId", "sku", "productFamilyName", "unit", "isActive", "status", "quantity", "triggerType", "createdAt", "cancelledAt"],
            ("replenishmentRequestId", R("ReplenishmentRequestId")), ("variantId", R("VariantId")), ("sku", StockContract.Str(1, 64)),
            ("productFamilyName", StockContract.Str(1)), ("unit", R("UnitSummary")), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("status", R("ReplenishmentStatus")), ("quantity", R("Quantity")), ("triggerType", R("ReplenishmentTriggerType")),
            ("createdAt", StockContract.Str(format: "date-time")), ("cancelledAt", StockContract.Nullable(StockContract.Str(format: "date-time"))));

        s["ReplenishmentRequestSort"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "createdAt", "replenishmentRequestId", "status" }.SelectMany(f => new[] { f, "-" + f }).Select(Node).ToList(),
        };
        s["ReplenishmentRequestPage"] = StockContract.Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ReplenishmentRequestListItem") }),
            ("totalCount", StockContract.Int("int32", "0")),
            ("page", StockContract.Int("int32", "1", "2147483647")),
            ("pageSize", StockContract.Int("int32", "1", "100")));

        var change = StockContract.Obj(["quantity"], ("quantity", R("Quantity")));
        change.AdditionalPropertiesAllowed = false;
        s["ChangeReplenishmentQuantityRequest"] = change;
        var cancel = StockContract.Obj(["reason"], ("reason", StockContract.Str(1, StockLimits.MaxCancelReasonLength)));
        cancel.AdditionalPropertiesAllowed = false;
        s["CancelReplenishmentRequestRequest"] = cancel;
        var hold = StockContract.Obj(["reason"], ("reason", StockContract.Str(1, StockLimits.MaxCancelReasonLength)));
        hold.AdditionalPropertiesAllowed = false;
        s["HoldReplenishmentRequestRequest"] = hold;
        var ship = StockContract.Obj(["quantity"], ("quantity", R("Quantity")));
        ship.AdditionalPropertiesAllowed = false;
        s["CreateReplenishmentShipmentRequest"] = ship;
        var receive = StockContract.Obj(["receivedQuantity"], ("receivedQuantity", R("Quantity")));
        receive.AdditionalPropertiesAllowed = false;
        s["ReceiveReplenishmentShipmentRequest"] = receive;
        var resolve = StockContract.Obj(["resolution", "reason"],
            ("resolution", R("ReplenishmentShipmentResolution")), ("reason", StockContract.Str(1, StockLimits.MaxCancelReasonLength)));
        resolve.AdditionalPropertiesAllowed = false;
        s["ResolveReplenishmentShipmentRequest"] = resolve;
        var cancelRemainder = StockContract.Obj(["reason"], ("reason", StockContract.Str(1, StockLimits.MaxCancelReasonLength)));
        cancelRemainder.AdditionalPropertiesAllowed = false;
        s["CancelReplenishmentRemainderRequest"] = cancelRemainder;
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => StockContract.Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var requestList = id == ReplenishmentEndpoints.ListReplenishmentRequests;
        var shipmentList = id == ReplenishmentEndpoints.ListReplenishmentShipments;
        var list = requestList || shipmentList;
        var change = id == ReplenishmentEndpoints.ChangeReplenishmentQuantity;
        var cancel = id == ReplenishmentEndpoints.CancelReplenishmentRequest;
        var prepare = id == ReplenishmentEndpoints.PrepareReplenishmentRequest;
        var hold = id == ReplenishmentEndpoints.HoldReplenishmentRequest;
        var ship = id == ReplenishmentEndpoints.CreateReplenishmentShipment;
        var cancelRemainder = id == ReplenishmentEndpoints.CancelReplenishmentRemainder;
        var receive = id == ReplenishmentEndpoints.ReceiveReplenishmentShipment;
        var resolve = id == ReplenishmentEndpoints.ResolveReplenishmentShipment;
        var shipmentItem = id == ReplenishmentEndpoints.GetReplenishmentShipment || receive || resolve; // answers a shipment, path id is a shipment id
        var fulfil = prepare || hold || ship;
        var idempotent = fulfil || cancelRemainder || receive || resolve; // Idempotency-Key + If-Match
        var write = change || cancel || idempotent;
        var body = change || cancel || hold || ship || cancelRemainder || receive || resolve;

        operation.Tags = new HashSet<OpenApiTagReference> { new("Replenishment", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        var permission = fulfil ? Permissions.ReplenishmentFulfil
            : cancelRemainder ? Permissions.ReplenishmentCancelRemainder
            : receive ? Permissions.ReplenishmentReceive
            : resolve ? Permissions.DiscrepancyResolve
            : write ? Permissions.ReplenishmentEdit
            : Permissions.StockRead;
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(permission)!)),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (shipmentItem)
        {
            parameters.Add(new OpenApiParameter { Name = StockHeaders.ReplenishmentShipmentIdName, In = ParameterLocation.Path, Required = true, Schema = R("ReplenishmentShipmentId") });
        }
        else if (!list)
        {
            parameters.Add(new OpenApiParameter { Name = StockHeaders.ReplenishmentRequestIdName, In = ParameterLocation.Path, Required = true, Schema = R("ReplenishmentRequestId") });
        }

        if (write)
        {
            parameters.Add(StockContract.Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
            if (idempotent)
            {
                parameters.Add(StockContract.Header(StockHeaders.IdempotencyKeyName, true, StockContract.Str(1, 128, "^[!-~]{1,128}$")));
            }

            parameters.Add(StockContract.Header(StockHeaders.IfMatchName, true, StockContract.Str(pattern: "^\"[!#-~]{1,128}\"$")));
        }

        if (list)
        {
            parameters.AddRange([
                Query("page", StockContract.Int("int32", "1", "2147483647")), Query("pageSize", StockContract.Int("int32", "1", "100")),
                Query("sort", R(shipmentList ? "ReplenishmentShipmentSort" : "ReplenishmentRequestSort")),
                Query("status", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R(shipmentList ? "ReplenishmentShipmentStatus" : "ReplenishmentStatus") }),
                Query("variantId", R("VariantId"))]);
            if (shipmentList)
            {
                parameters.Add(Query("requestId", R("ReplenishmentRequestId")));
            }
        }

        operation.Parameters = parameters;

        // ---- request body (writes only) ----
        var bodySchema = change ? "ChangeReplenishmentQuantityRequest" : hold ? "HoldReplenishmentRequestRequest" : ship ? "CreateReplenishmentShipmentRequest"
            : receive ? "ReceiveReplenishmentShipmentRequest" : resolve ? "ResolveReplenishmentShipmentRequest" : cancelRemainder ? "CancelReplenishmentRemainderRequest"
            : "CancelReplenishmentRequestRequest";
        operation.RequestBody = body
            ? new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(bodySchema) } },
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
            okHeaders.Insert(0, ("ETag", new OpenApiHeader { Schema = StockContract.Str(pattern: "^\"[!#-~]{1,128}\"$") }));
        }

        responses[ship ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new()
                {
                    Schema = R(shipmentList ? "ReplenishmentShipmentPage" : requestList ? "ReplenishmentRequestPage" : shipmentItem ? "ReplenishmentShipmentDetail" : "ReplenishmentRequest"),
                },
            },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission (FORBIDDEN, CSRF_TOKEN_INVALID). Never a redirect.");
        if (!list)
        {
            responses["404"] = Problem(shipmentItem ? "No replenishment shipment with this id (NOT_FOUND)." : "No replenishment request with this id (NOT_FOUND).");
        }

        if (write)
        {
            responses["409"] = Problem(change
                ? "STALE_VERSION, REQUEST_LOCKED, INVALID_STATE_TRANSITION or FRACTION_NOT_ALLOWED (first failing check)."
                : prepare ? "IDEMPOTENCY_KEY_REUSED, STALE_VERSION, INVALID_STATE_TRANSITION or INSUFFICIENT_STOCK (first failing check)."
                : hold ? "IDEMPOTENCY_KEY_REUSED, STALE_VERSION or INVALID_STATE_TRANSITION (first failing check)."
                : ship ? "IDEMPOTENCY_KEY_REUSED, STALE_VERSION, INVALID_STATE_TRANSITION, FRACTION_NOT_ALLOWED or QUANTITY_EXCEEDS_RESERVED (first failing check)."
                : receive ? "IDEMPOTENCY_KEY_REUSED, STALE_VERSION, INVALID_STATE_TRANSITION, FRACTION_NOT_ALLOWED or QUANTITY_EXCEEDS_SHIPPED (first failing check)."
                : resolve || cancelRemainder ? "IDEMPOTENCY_KEY_REUSED, STALE_VERSION or INVALID_STATE_TRANSITION (first failing check)."
                : "STALE_VERSION, REQUEST_LOCKED or INVALID_STATE_TRANSITION (first failing check).");
            if (body)
            {
                responses["415"] = Problem("The request Content-Type is not application/json.");
            }

            responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.",
                ("Retry-After", new OpenApiHeader { Schema = StockContract.Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };
}
