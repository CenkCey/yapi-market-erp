using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the five procurement request operations of contract 0.5.13 (ADR-050 slice S2) and their schemas. Same technique as
/// <see cref="ReplenishmentContract"/>: minimal-API handlers return <c>IResult</c>, so everything the ADR-034 comparison checks is declared here, table-driven, and
/// compared against docs/contracts/openapi.yaml by the conformance test.
/// </summary>
internal static class ProcurementContract
{
    private const string Max53 = "9007199254740991";
    private const string EtagPattern = "^\"[!#-~]{1,128}\"$";

    private static readonly HashSet<string> Operations =
    [
        ProcurementEndpoints.ListProcurementRequests, ProcurementEndpoints.GetProcurementRequest, ProcurementEndpoints.ChangeProcurementQuantity,
        ProcurementEndpoints.ChangeProcurementSupplier, ProcurementEndpoints.RejectProcurementRequest,
    ];

    public static bool IsProcurementOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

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
        var bool_ = new OpenApiSchema { Type = JsonSchemaType.Boolean };
        OpenApiSchema DateTime_() => Str(format: "date-time");

        s["ProcurementRequestId"] = Int("int64", "1", Max53);
        s["ProcurementStatus"] = EnumOf(Enum.GetValues<ProcurementStatus>().Select(ProcurementStatuses.ToWire));
        s["ProcurementEventType"] = EnumOf(Enum.GetValues<ProcurementEventType>().Select(ProcurementEventTypes.ToWire));
        s["ProcurementTriggerType"] = EnumOf(Enum.GetValues<ReplenishmentTriggerType>().Select(ReplenishmentTriggerTypes.ToWire));
        s["SignedQuantity"] = Str(pattern: @"^-?(0|[1-9][0-9]{0,14})\.[0-9]{3}$");

        s["ProcurementNeed"] = Obj(["onHand", "reserved", "committed", "incoming", "projected", "warehouseMinimum", "targetStock"],
            ("onHand", R("Quantity")), ("reserved", R("Quantity")), ("committed", R("Quantity")), ("incoming", R("Quantity")), ("projected", R("SignedQuantity")),
            ("warehouseMinimum", Nullable(R("Quantity"))), ("targetStock", Nullable(R("Quantity"))));

        s["ProcurementEvent"] = Obj(["eventId", "type", "oldQuantity", "newQuantity", "oldSupplier", "newSupplier", "reason", "purchaseOrderId", "actor", "occurredAt"],
            ("eventId", Int("int64", "1", Max53)), ("type", R("ProcurementEventType")),
            ("oldQuantity", Nullable(R("Quantity"))), ("newQuantity", Nullable(R("Quantity"))),
            ("oldSupplier", Nullable(R("SupplierSummary"))), ("newSupplier", Nullable(R("SupplierSummary"))),
            ("reason", Nullable(Str(1, StockLimits.MaxCancelReasonLength))), ("purchaseOrderId", Nullable(Int("int64", "1", Max53))),
            ("actor", Nullable(R("UserSummary"))), ("occurredAt", DateTime_()));

        s["ProcurementRequest"] = Obj(
            ["procurementRequestId", "variantId", "sku", "productFamilyName", "unit", "isActive", "status", "quantity", "suggestedQuantity", "supplier", "triggerType",
                "triggerReferenceId", "projectedAtTrigger", "minimumAtTrigger", "need", "createdAt", "convertedAt", "convertedBy", "rejectedAt", "rejectedBy", "rejectReason", "events"],
            ("procurementRequestId", R("ProcurementRequestId")), ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("productFamilyName", Str(1)),
            ("unit", R("UnitSummary")), ("isActive", bool_), ("status", R("ProcurementStatus")), ("quantity", R("Quantity")), ("suggestedQuantity", R("Quantity")),
            ("supplier", Nullable(R("SupplierSummary"))), ("triggerType", R("ProcurementTriggerType")),
            ("triggerReferenceId", Nullable(Int("int64", "1", Max53))), ("projectedAtTrigger", R("SignedQuantity")), ("minimumAtTrigger", R("Quantity")),
            ("need", R("ProcurementNeed")), ("createdAt", DateTime_()),
            ("convertedAt", Nullable(DateTime_())), ("convertedBy", Nullable(R("UserSummary"))),
            ("rejectedAt", Nullable(DateTime_())), ("rejectedBy", Nullable(R("UserSummary"))), ("rejectReason", Nullable(Str(1, StockLimits.MaxCancelReasonLength))),
            ("events", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ProcurementEvent") }));

        s["ProcurementRequestListItem"] = Obj(
            ["procurementRequestId", "variantId", "sku", "productFamilyName", "unit", "isActive", "status", "quantity", "suggestedQuantity", "supplier", "triggerType", "createdAt", "etag"],
            ("procurementRequestId", R("ProcurementRequestId")), ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("productFamilyName", Str(1)),
            ("unit", R("UnitSummary")), ("isActive", bool_), ("status", R("ProcurementStatus")), ("quantity", R("Quantity")), ("suggestedQuantity", R("Quantity")),
            ("supplier", Nullable(R("SupplierSummary"))), ("triggerType", R("ProcurementTriggerType")), ("createdAt", DateTime_()), ("etag", R("EntityTag")));

        s["ProcurementRequestSort"] = EnumOf(new[] { "createdAt", "procurementRequestId", "status" }.SelectMany(f => new[] { f, "-" + f }));
        s["ProcurementRequestPage"] = Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ProcurementRequestListItem") }),
            ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", "2147483647")), ("pageSize", Int("int32", "1", "100")));

        s["ChangeProcurementQuantityRequest"] = Closed(Obj(["quantity"], ("quantity", R("Quantity"))));
        s["ChangeProcurementSupplierRequest"] = Closed(Obj(["supplierId"], ("supplierId", Nullable(R("EntityId")))));
        s["RejectProcurementRequestRequest"] = Closed(Obj(["reason"], ("reason", Str(1, StockLimits.MaxCancelReasonLength))));
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var list = id == ProcurementEndpoints.ListProcurementRequests;
        var write = id is ProcurementEndpoints.ChangeProcurementQuantity or ProcurementEndpoints.ChangeProcurementSupplier or ProcurementEndpoints.RejectProcurementRequest;

        operation.Tags = new HashSet<OpenApiTagReference> { new("Procurement", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(write ? Permissions.ProcurementApprove : Permissions.StockRead)!)),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (!list)
        {
            parameters.Add(new OpenApiParameter { Name = ProcurementEndpoints.RequestIdName, In = ParameterLocation.Path, Required = true, Schema = R("ProcurementRequestId") });
        }

        if (write)
        {
            parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
            parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: EtagPattern)));
        }

        if (list)
        {
            parameters.AddRange([
                Query("page", Int("int32", "1", "2147483647")), Query("pageSize", Int("int32", "1", "100")), Query("sort", R("ProcurementRequestSort")),
                Query("status", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ProcurementStatus") }), Query("variantId", R("VariantId"))]);
        }

        operation.Parameters = parameters;

        // ---- request body (writes only) ----
        operation.RequestBody = write
            ? new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new()
                    {
                        Schema = R(id == ProcurementEndpoints.ChangeProcurementQuantity ? "ChangeProcurementQuantityRequest"
                            : id == ProcurementEndpoints.ChangeProcurementSupplier ? "ChangeProcurementSupplierRequest" : "RejectProcurementRequestRequest"),
                    },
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

        responses["200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(list ? "ProcurementRequestPage" : "ProcurementRequest") } },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission (FORBIDDEN, CSRF_TOKEN_INVALID). Never a redirect.");
        if (!list)
        {
            responses["404"] = Problem("No procurement request with this id (NOT_FOUND).");
        }

        if (write)
        {
            responses["409"] = Problem(id == ProcurementEndpoints.ChangeProcurementQuantity
                ? "STALE_VERSION, INVALID_STATE_TRANSITION or FRACTION_NOT_ALLOWED (first failing check)."
                : id == ProcurementEndpoints.ChangeProcurementSupplier
                    ? "STALE_VERSION, INVALID_STATE_TRANSITION, SUPPLIER_NOT_MAPPED or SUPPLIER_INACTIVE (first failing check)."
                    : "STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
            responses["415"] = Problem("The request Content-Type is not application/json.");
            responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.",
                ("Retry-After", new OpenApiHeader { Schema = Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }
}
