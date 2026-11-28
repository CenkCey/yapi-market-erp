using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>Runtime OpenAPI shape of <c>getDashboardSummary</c> (contract 0.5.17, 0.5.18), compared against docs/contracts/openapi.yaml by the conformance test.</summary>
internal static class DashboardContract
{
    public static bool IsDashboardOperation(string? operationId) => operationId == DashboardEndpoints.GetDashboardSummary;

    public static void AddSchemas(OpenApiDocument document)
    {
        var names = new[] { "criticalShelfSkus", "criticalWarehouseSkus", "openReplenishmentRequests", "pendingProcurementRequests", "openPurchaseOrders", "expectedReceipts", "todaySalesCount" };
        var props = new List<(string, IOpenApiSchema)> { ("storeDate", Str(format: "date")) };
        props.AddRange(names.Select(n => (n, (IOpenApiSchema)Int("int32", "0"))));
        props.Add(("todaySalesTotal", Ref(document, "MoneyAmount")));
        props.Add(("urgent", Ref(document, "DashboardUrgent")));
        props.Add(("recentMovements", new OpenApiSchema { Type = JsonSchemaType.Array, Items = Ref(document, "StockMovement") }));
        var kinds = new[] { "REPLENISHMENT_DISCREPANCY", "RECEIPT_OVERDUE", "STOCK_COUNT_APPROVAL", "REPLENISHMENT_TO_RECEIVE", "REPLENISHMENT_TO_PREPARE", "PROCUREMENT_APPROVAL", "RECEIPT_EXPECTED" };
        document.Components!.Schemas!["DashboardUrgentKind"] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = kinds.Select(k => (System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(k)!).ToList() };
        document.Components!.Schemas!["DashboardUrgentItem"] = Obj(["kind", "targetId", "variantId", "sku", "label", "since"],
            ("kind", Ref(document, "DashboardUrgentKind")), ("targetId", Int("int64", "1", "9007199254740991")), ("variantId", Nullable(Ref(document, "VariantId"))),
            ("sku", Nullable(Str(1, 64))), ("label", Nullable(Str(1))), ("since", Str(format: "date-time")));
        document.Components!.Schemas!["DashboardUrgent"] = Obj(["items", "totalCount"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 20, Items = Ref(document, "DashboardUrgentItem") }),
            ("totalCount", Int("int32", "0")));
        document.Components!.Schemas!["DashboardSummary"] = Obj(props.Select(p => p.Item1).ToArray(), props.ToArray());
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = Ref(document, "ProblemDetails") } },
        };

        operation.Tags = new HashSet<OpenApiTagReference> { new("Stock", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonValue.Create(Permissions.StockRead)!)),
        };
        operation.Parameters = new List<IOpenApiParameter>();
        operation.RequestBody = null;
        operation.Responses = new OpenApiResponses
        {
            ["200"] = new OpenApiResponse
            {
                Description = "The dashboard counts.",
                Headers = new Dictionary<string, IOpenApiHeader> { ["Cache-Control"] = AuthContract.NoStoreHeader() },
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = Ref(document, "DashboardSummary") } },
            },
            ["401"] = Problem("No valid session cookie or bearer token. Never a redirect.", ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } })),
            ["403"] = Problem("Authenticated but lacking a required permission (FORBIDDEN). Never a redirect."),
            ["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR)."),
        };
    }
}
