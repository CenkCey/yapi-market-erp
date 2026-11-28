using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the six stock count operations (contract 0.5.7, ADR-024, ADR-048 D7). Minimal-API handlers return <c>IResult</c>, so everything the ADR-034
/// comparison checks is declared here explicitly, table-driven, and compared against docs/contracts/openapi.yaml by the conformance test.
/// </summary>
internal static class StockCountContract
{
    private const string Max53 = "9007199254740991";

    private static readonly HashSet<string> Operations =
    [
        StockCountEndpoints.CreateStockCount, StockCountEndpoints.ListStockCounts, StockCountEndpoints.GetStockCount,
        StockCountEndpoints.ApproveStockCount, StockCountEndpoints.RejectStockCount, StockCountEndpoints.CancelStockCount,
    ];

    public static bool IsStockCountOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    private static JsonNode Node(string value) => JsonValue.Create(value)!;

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => StockContract.Ref(document, name);

        s["StockCountId"] = StockContract.Int("int64", "1", Max53);
        s["StockCountStatus"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "SUBMITTED", "APPROVED", "REJECTED", "CANCELLED" }.Select(Node).ToList(),
        };
        s["CountLocationCode"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "SHELF_AREA", "WAREHOUSE" }.Select(Node).ToList(),
        };
        s["StockCountReason"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "COUNT", "DAMAGE", "LOSS", "ENTRY_ERROR", "OTHER" }.Select(Node).ToList(),
        };

        var lineInput = StockContract.Obj(["variantId", "location", "countedQuantity", "reason"],
            ("variantId", R("VariantId")), ("location", R("CountLocationCode")), ("countedQuantity", R("Quantity")), ("reason", R("StockCountReason")),
            ("note", StockContract.Str()));
        lineInput.AdditionalPropertiesAllowed = false;
        s["StockCountLineInput"] = lineInput;

        var create = StockContract.Obj(["lines"],
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MinItems = StockLimits.MinCountLines, MaxItems = StockLimits.MaxCountLines, Items = R("StockCountLineInput") }));
        create.AdditionalPropertiesAllowed = false;
        s["CreateStockCountRequest"] = create;

        s["StockCountLine"] = StockContract.Obj(
            ["lineId", "variantId", "sku", "productFamilyName", "unit", "isActive", "location", "systemQuantity", "countedQuantity", "reason", "note"],
            ("lineId", StockContract.Int("int64", "1", Max53)), ("variantId", R("VariantId")), ("sku", StockContract.Str(1, 64)),
            ("productFamilyName", StockContract.Str(1)), ("unit", R("UnitSummary")), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("location", R("CountLocationCode")), ("systemQuantity", R("Quantity")), ("countedQuantity", R("Quantity")), ("reason", R("StockCountReason")),
            ("note", StockContract.Nullable(StockContract.Str(1, StockLimits.MaxCountNoteLength))));
        s["StockCount"] = StockContract.Obj(
            ["stockCountId", "status", "lines", "createdAt", "createdBy", "closedAt", "closedBy"],
            ("stockCountId", R("StockCountId")), ("status", R("StockCountStatus")),
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = StockLimits.MaxCountLines, Items = R("StockCountLine") }),
            ("createdAt", StockContract.Str(format: "date-time")), ("createdBy", R("UserSummary")),
            ("closedAt", StockContract.Nullable(StockContract.Str(format: "date-time"))), ("closedBy", StockContract.Nullable(R("UserSummary"))));
        s["StockCountListItem"] = StockContract.Obj(["stockCountId", "status", "lineCount", "createdAt", "createdBy", "closedAt"],
            ("stockCountId", R("StockCountId")), ("status", R("StockCountStatus")),
            ("lineCount", StockContract.Int("int32", "1", StockLimits.MaxCountLines.ToString())),
            ("createdAt", StockContract.Str(format: "date-time")), ("createdBy", R("UserSummary")),
            ("closedAt", StockContract.Nullable(StockContract.Str(format: "date-time"))));
        s["StockCountSort"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "createdAt", "stockCountId", "status" }.SelectMany(f => new[] { f, "-" + f }).Select(Node).ToList(),
        };
        s["StockCountPage"] = StockContract.Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("StockCountListItem") }),
            ("totalCount", StockContract.Int("int32", "0")),
            ("page", StockContract.Int("int32", "1", "2147483647")),
            ("pageSize", StockContract.Int("int32", "1", "100")));
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => StockContract.Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var create = id == StockCountEndpoints.CreateStockCount;
        var approve = id == StockCountEndpoints.ApproveStockCount;
        var reject = id == StockCountEndpoints.RejectStockCount;
        var cancel = id == StockCountEndpoints.CancelStockCount;
        var list = id == StockCountEndpoints.ListStockCounts;
        var write = create || approve || reject || cancel;
        var documentOp = !create && !list;
        var ifMatch = approve || reject || cancel;
        var idempotent = create || approve;

        operation.Tags = new HashSet<OpenApiTagReference> { new("StockCounts", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        var permissions = create || cancel
            ? new[] { Permissions.StockCountShelf, Permissions.StockCountWarehouse }
            : approve || reject ? new[] { Permissions.StockAdjustApprove } : new[] { Permissions.StockRead };
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(permissions.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray())),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (documentOp)
        {
            parameters.Add(new OpenApiParameter { Name = StockHeaders.StockCountIdName, In = ParameterLocation.Path, Required = true, Schema = R("StockCountId") });
        }

        if (write)
        {
            parameters.Add(StockContract.Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
        }

        if (idempotent)
        {
            parameters.Add(StockContract.Header(StockHeaders.IdempotencyKeyName, true, StockContract.Str(1, 128, "^[!-~]{1,128}$")));
        }

        if (ifMatch)
        {
            parameters.Add(StockContract.Header(StockHeaders.IfMatchName, true, StockContract.Str(pattern: "^\"[!#-~]{1,128}\"$")));
        }

        if (list)
        {
            parameters.AddRange([
                Query("page", StockContract.Int("int32", "1", "2147483647")), Query("pageSize", StockContract.Int("int32", "1", "100")),
                Query("sort", R("StockCountSort")), Query("status", R("StockCountStatus")),
                Query("createdBy", new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create("me")!] })]);
        }

        operation.Parameters = parameters;

        // ---- request body (create only) ----
        operation.RequestBody = create
            ? new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R("CreateStockCountRequest") } },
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
        if (documentOp || create)
        {
            okHeaders.Insert(0, ("ETag", new OpenApiHeader { Schema = StockContract.Str(pattern: "^\"[!#-~]{1,128}\"$") }));
        }

        if (create)
        {
            okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = StockContract.Str(format: "uri-reference") }));
        }

        responses[create ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new() { Schema = R(list ? "StockCountPage" : "StockCount") },
            },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem(approve || reject
            ? "Authenticated but lacking a required permission (FORBIDDEN, CSRF_TOKEN_INVALID) or the counter deciding their own count (FOUR_EYES_REQUIRED). Never a redirect."
            : "Authenticated but lacking a required permission (FORBIDDEN, CSRF_TOKEN_INVALID). Never a redirect.");
        if (documentOp)
        {
            responses["404"] = Problem("No stock count with this id (NOT_FOUND).");
        }

        if (create)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, FRACTION_NOT_ALLOWED or COUNT_PENDING (first failing check).");
        }
        else if (approve)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, STALE_VERSION, INVALID_STATE_TRANSITION or INSUFFICIENT_STOCK (first failing check).");
        }
        else if (reject || cancel)
        {
            responses["409"] = Problem("STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
        }

        if (create)
        {
            responses["415"] = Problem("The request Content-Type is not application/json.");
        }

        if (ifMatch)
        {
            responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
        }

        if (write)
        {
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.",
                ("Retry-After", new OpenApiHeader { Schema = StockContract.Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };
}
