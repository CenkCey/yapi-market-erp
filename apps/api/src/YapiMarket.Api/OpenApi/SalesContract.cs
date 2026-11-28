using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the four sale operations (contract 0.5.6, ADR-048 D7). Minimal-API handlers return <c>IResult</c>, so everything the ADR-034
/// comparison checks is declared here explicitly, table-driven, and compared against docs/contracts/openapi.yaml by the conformance test.
/// </summary>
internal static class SalesContract
{
    private const string Max53 = "9007199254740991";

    private static readonly HashSet<string> Operations =
        [SalesEndpoints.CreateSale, SalesEndpoints.ListSales, SalesEndpoints.GetSale, SalesEndpoints.CancelSale];

    public static bool IsSalesOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => StockContract.Ref(document, name);

        s["SaleId"] = StockContract.Int("int64", "1", Max53);
        s["SaleStatus"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "COMPLETED", "CANCELLED" }.Select(v => (JsonNode)JsonValue.Create(v)!).ToList(),
        };

        var lineInput = StockContract.Obj(["variantId", "quantity"], ("variantId", R("VariantId")), ("quantity", R("Quantity")));
        lineInput.AdditionalPropertiesAllowed = false;
        s["SaleLineInput"] = lineInput;

        var create = StockContract.Obj(["lines"],
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MinItems = StockLimits.MinSaleLines, MaxItems = StockLimits.MaxSaleLines, Items = R("SaleLineInput") }));
        create.AdditionalPropertiesAllowed = false;
        s["CreateSaleRequest"] = create;

        var cancel = StockContract.Obj(["reason"], ("reason", StockContract.Str(1, StockLimits.MaxCancelReasonLength)));
        cancel.AdditionalPropertiesAllowed = false;
        s["CancelSaleRequest"] = cancel;

        s["SaleLine"] = StockContract.Obj(
            ["lineId", "variantId", "sku", "productFamilyName", "unit", "isActive", "quantity", "unitPrice"],
            ("lineId", StockContract.Int("int64", "1", Max53)), ("variantId", R("VariantId")), ("sku", StockContract.Str(1, 64)),
            ("productFamilyName", StockContract.Str(1)), ("unit", R("UnitSummary")), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("quantity", R("Quantity")), ("unitPrice", R("MoneyAmount")));
        s["Sale"] = StockContract.Obj(
            ["saleId", "status", "lines", "createdAt", "createdBy", "cancelledAt", "cancelledBy", "cancelReason"],
            ("saleId", R("SaleId")), ("status", R("SaleStatus")),
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = StockLimits.MaxSaleLines, Items = R("SaleLine") }),
            ("createdAt", StockContract.Str(format: "date-time")), ("createdBy", R("UserSummary")),
            ("cancelledAt", StockContract.Nullable(StockContract.Str(format: "date-time"))), ("cancelledBy", StockContract.Nullable(R("UserSummary"))),
            ("cancelReason", StockContract.Nullable(StockContract.Str(1, StockLimits.MaxCancelReasonLength))));
        s["SaleListItem"] = StockContract.Obj(["saleId", "status", "lineCount", "createdAt", "createdBy", "cancelledAt"],
            ("saleId", R("SaleId")), ("status", R("SaleStatus")), ("lineCount", StockContract.Int("int32", "1", StockLimits.MaxSaleLines.ToString())),
            ("createdAt", StockContract.Str(format: "date-time")), ("createdBy", R("UserSummary")),
            ("cancelledAt", StockContract.Nullable(StockContract.Str(format: "date-time"))));
        s["SaleSort"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "createdAt", "saleId", "status" }.SelectMany(f => new[] { f, "-" + f }).Select(v => (JsonNode)JsonValue.Create(v)!).ToList(),
        };
        s["SalePage"] = StockContract.Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("SaleListItem") }),
            ("totalCount", StockContract.Int("int32", "0")),
            ("page", StockContract.Int("int32", "1", "2147483647")),
            ("pageSize", StockContract.Int("int32", "1", "100")));
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => StockContract.Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var create = id == SalesEndpoints.CreateSale;
        var cancel = id == SalesEndpoints.CancelSale;
        var write = create || cancel;
        var documentOp = id is SalesEndpoints.GetSale or SalesEndpoints.CancelSale;

        operation.Tags = new HashSet<OpenApiTagReference> { new("Sales", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        var permission = create ? Permissions.SalesCreate : cancel ? Permissions.SalesCancel : Permissions.StockRead;
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(permission))),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (documentOp)
        {
            parameters.Add(new OpenApiParameter { Name = StockHeaders.SaleIdName, In = ParameterLocation.Path, Required = true, Schema = R("SaleId") });
        }

        if (write)
        {
            parameters.Add(StockContract.Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
            parameters.Add(StockContract.Header(StockHeaders.IdempotencyKeyName, true, StockContract.Str(1, 128, "^[!-~]{1,128}$")));
        }

        if (cancel)
        {
            parameters.Add(StockContract.Header(StockHeaders.IfMatchName, true, StockContract.Str(pattern: "^\"[!#-~]{1,128}\"$")));
        }

        if (id == SalesEndpoints.ListSales)
        {
            parameters.AddRange([
                Query("page", StockContract.Int("int32", "1", "2147483647")), Query("pageSize", StockContract.Int("int32", "1", "100")),
                Query("sort", R("SaleSort")), Query("status", R("SaleStatus")),
                Query("from", StockContract.Str(format: "date")), Query("to", StockContract.Str(format: "date"))]);
        }

        operation.Parameters = parameters;

        // ---- request body ----
        operation.RequestBody = write
            ? new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(create ? "CreateSaleRequest" : "CancelSaleRequest") } },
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
                ["application/json"] = new() { Schema = R(id == SalesEndpoints.ListSales ? "SalePage" : "Sale") },
            },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission. Never a redirect.");
        if (documentOp)
        {
            responses["404"] = Problem("No sale with this id (NOT_FOUND).");
        }

        if (create)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, VARIANT_INACTIVE, FRACTION_NOT_ALLOWED or INSUFFICIENT_STOCK (first failing check).");
        }
        else if (cancel)
        {
            responses["409"] = Problem("IDEMPOTENCY_KEY_REUSED, STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
        }

        if (write)
        {
            responses["415"] = Problem("The request Content-Type is not application/json.");
        }

        if (cancel)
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
