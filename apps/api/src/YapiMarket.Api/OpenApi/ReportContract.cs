using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>Runtime OpenAPI shape of the sales reports R1 to R3 (contract 0.5.22, ADR-056), compared against docs/contracts/openapi.yaml by the conformance test.</summary>
internal static class ReportContract
{
    private static readonly HashSet<string> Operations =
        [ReportEndpoints.GetSalesSummaryReport, ReportEndpoints.GetTopVariantsReport, ReportEndpoints.GetSalesByGroupReport, ReportEndpoints.GetShelfCoverReport];

    public static bool IsReportOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    private static OpenApiSchema Enum(params string[] values) =>
        new() { Type = JsonSchemaType.String, Enum = values.Select(v => (JsonNode)JsonValue.Create(v)!).ToList() };

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSchema Count() => Int("int32", "0");

        s["SalesSummaryTotals"] = Obj(["completedCount", "completedLineCount", "completedTotal", "cancelledCount", "cancelledTotal", "cancelRate"],
            ("completedCount", Count()), ("completedLineCount", Count()), ("completedTotal", R("MoneyAmount")),
            ("cancelledCount", Count()), ("cancelledTotal", R("MoneyAmount")),
            ("cancelRate", new OpenApiSchema { Type = JsonSchemaType.Number, Format = "double", Minimum = "0", Maximum = "1" }));
        s["SalesSummaryBucket"] = Obj(["bucketStart", "completedCount", "completedLineCount", "completedTotal", "cancelledCount", "cancelledTotal"],
            ("bucketStart", Str(format: "date")), ("completedCount", Count()), ("completedLineCount", Count()), ("completedTotal", R("MoneyAmount")),
            ("cancelledCount", Count()), ("cancelledTotal", R("MoneyAmount")));
        s["SalesSummaryReport"] = Obj(["from", "to", "granularity", "totals", "buckets"],
            ("from", Str(format: "date")), ("to", Str(format: "date")), ("granularity", Enum("day", "week", "month")),
            ("totals", R("SalesSummaryTotals")), ("buckets", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("SalesSummaryBucket") }));

        s["TopVariantItem"] = Obj(["variantId", "sku", "productFamilyName", "unit", "isActive", "quantity", "revenue", "saleCount"],
            ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("productFamilyName", Str(1)), ("unit", R("UnitSummary")),
            ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }), ("quantity", R("Quantity")), ("revenue", R("MoneyAmount")), ("saleCount", Int("int32", "1")));
        s["TopVariantsReport"] = Obj(["from", "to", "sort", "items"],
            ("from", Str(format: "date")), ("to", Str(format: "date")), ("sort", Enum("-quantity", "-revenue")),
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 100, Items = R("TopVariantItem") }));

        s["SalesGroupItem"] = Obj(["id", "name", "revenue", "saleCount", "lineCount"],
            ("id", Nullable(Int("int32", "1"))), ("name", Nullable(Str(1))), ("revenue", R("MoneyAmount")), ("saleCount", Int("int32", "1")), ("lineCount", Int("int32", "1")));
        s["SalesByGroupReport"] = Obj(["from", "to", "dimension", "items"],
            ("from", Str(format: "date")), ("to", Str(format: "date")), ("dimension", Enum("category", "brand")),
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("SalesGroupItem") }));

        s["ShelfCoverItem"] = Obj(["variantId", "sku", "productFamilyName", "unit", "shelfOnHand", "soldQuantity", "averagePerDay", "daysOfCover", "shelfMinimum"],
            ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("productFamilyName", Str(1)), ("unit", R("UnitSummary")), ("shelfOnHand", R("Quantity")), ("soldQuantity", R("Quantity")),
            ("averagePerDay", Nullable(R("Quantity"))), ("daysOfCover", Nullable(new OpenApiSchema { Type = JsonSchemaType.Number, Format = "double", Minimum = "0" })),
            ("shelfMinimum", Nullable(R("Quantity"))));
        s["ShelfCoverPage"] = Obj(["from", "to", "elapsedDays", "items", "totalCount", "page", "pageSize"],
            ("from", Str(format: "date")), ("to", Str(format: "date")), ("elapsedDays", Int("int32", "0")),
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ShelfCoverItem") }),
            ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", "2147483647")), ("pageSize", Int("int32", "1", "100")));
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = Ref(document, "ProblemDetails") } },
        };

        OpenApiParameter Query(string name, bool required, IOpenApiSchema schema) => new() { Name = name, In = ParameterLocation.Query, Required = required, Schema = schema };

        operation.Tags = new HashSet<OpenApiTagReference> { new("Reports", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(Permissions.ReportsView)!)),
        };

        var parameters = new List<IOpenApiParameter> { Query("from", true, Str(format: "date")), Query("to", true, Str(format: "date")) };
        string schema;
        string description;
        switch (id)
        {
            case ReportEndpoints.GetSalesSummaryReport:
                parameters.Add(Query("granularity", false, Enum("day", "week", "month")));
                schema = "SalesSummaryReport";
                description = "The sales summary, totals and one bucket per day, week or month.";
                break;
            case ReportEndpoints.GetTopVariantsReport:
                parameters.AddRange([
                    Query("sort", false, Enum("-quantity", "-revenue")), Query("categoryId", false, Int("int32", "1", "2147483647")),
                    Query("brandId", false, Int("int32", "1", "2147483647")), Query("limit", false, Int("int32", "1", "100"))]);
                schema = "TopVariantsReport";
                description = "The best selling variants of the range.";
                break;
            case ReportEndpoints.GetShelfCoverReport:
                parameters.AddRange([
                    Query("categoryId", false, Int("int32", "1", "2147483647")), Query("page", false, Int("int32", "1", "2147483647")), Query("pageSize", false, Int("int32", "1", "100")),
                    Query("sort", false, Enum("daysOfCover", "-daysOfCover", "soldQuantity", "-soldQuantity", "sku", "-sku"))]);
                schema = "ShelfCoverPage";
                description = "One page of the shelf cover of the active variants.";
                break;
            default:
                parameters.Add(Query("dimension", true, Enum("category", "brand")));
                schema = "SalesByGroupReport";
                description = "Revenue per category or brand.";
                break;
        }

        operation.Parameters = parameters;
        operation.RequestBody = null;
        operation.Responses = new OpenApiResponses
        {
            ["200"] = new OpenApiResponse
            {
                Description = description,
                Headers = new Dictionary<string, IOpenApiHeader> { ["Cache-Control"] = AuthContract.NoStoreHeader() },
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = Ref(document, schema) } },
            },
            ["400"] = Problem("Invalid or missing query parameter (VALIDATION_FAILED)."),
            ["401"] = Problem("No valid session cookie or bearer token. Never a redirect.", ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } })),
            ["403"] = Problem("Authenticated but lacking a required permission (FORBIDDEN). Never a redirect."),
            ["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR)."),
        };
    }
}
