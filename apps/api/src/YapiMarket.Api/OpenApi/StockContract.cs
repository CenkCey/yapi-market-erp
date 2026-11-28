using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the eight stock operations (contract 0.5.0 draft, S3-C): parameters, request bodies, responses (including the 503 of the
/// four writes), headers, security and the stock schemas. Minimal-API handlers return <c>IResult</c>, so everything the ADR-034 comparison checks is
/// declared here explicitly, table-driven, and compared against the draft by the conformance test.
/// </summary>
internal static class StockContract
{
    private const string Max53 = "9007199254740991";

    private static readonly HashSet<string> Operations =
    [
        StockEndpoints.GetStockBalances, StockEndpoints.GetStockMovements, StockEndpoints.ListOpeningBalances, StockEndpoints.GetOpeningBalance,
        StockEndpoints.CreateOpeningBalance, StockEndpoints.ReplaceOpeningBalanceLines, StockEndpoints.PostOpeningBalance, StockEndpoints.CancelOpeningBalance,
    ];

    public static bool IsStockOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    // ---------- schema builders ----------

    internal static OpenApiSchema Str(int? min = null, int? max = null, string? pattern = null, string? format = null) =>
        new() { Type = JsonSchemaType.String, MinLength = min, MaxLength = max, Pattern = pattern, Format = format };

    internal static OpenApiSchema Int(string format, string? min = null, string? max = null) =>
        new() { Type = JsonSchemaType.Integer, Format = format, Minimum = min, Maximum = max };

    private static OpenApiSchema Int64Id() => Int("int64", "1", Max53);

    private static OpenApiSchema Enum(params string[] values) =>
        new() { Type = JsonSchemaType.String, Enum = values.Select(v => (JsonNode)JsonValue.Create(v)!).ToList() };

    internal static OpenApiSchema Obj(string[] required, params (string Name, IOpenApiSchema Schema)[] properties) => new()
    {
        Type = JsonSchemaType.Object,
        Required = new HashSet<string>(required),
        Properties = properties.ToDictionary(p => p.Name, p => p.Schema),
    };

    internal static OpenApiSchema Nullable(IOpenApiSchema inner) => new() { OneOf = [inner, new OpenApiSchema { Type = JsonSchemaType.Null }] };

    private static OpenApiSchema Page(OpenApiDocument d, string itemSchema) =>
        Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = Ref(d, itemSchema) }),
            ("totalCount", Int("int32", "0")),
            ("page", Int("int32", "1", "2147483647")),
            ("pageSize", Int("int32", "1", "100")));

    internal static OpenApiSchemaReference Ref(OpenApiDocument d, string name) => new(name, d);

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        var movementLocations = StockLocations.All.Select(l => l.WireCode).ToArray();

        s["Quantity"] = Str(pattern: @"^(0|[1-9][0-9]{0,14})\.[0-9]{3}$");
        s["StockLocationCode"] = Enum(movementLocations);
        s["OpeningLocationCode"] = Enum(StockLocations.All.Where(l => StockLocations.IsOpeningTarget(l.Code)).Select(l => l.WireCode).ToArray());
        s["LocationBalance"] = Obj(["onHand", "reserved", "available"],
            ("onHand", R("Quantity")), ("reserved", R("Quantity")), ("available", R("Quantity")));
        s["VariantStock"] = Obj(["shelf", "warehouse", "inTransit", "total", "committed"],
            ("shelf", R("LocationBalance")), ("warehouse", R("LocationBalance")), ("inTransit", R("LocationBalance")), ("total", R("Quantity")), ("committed", R("Quantity"))); // 0.5.10 adds committed (ADR-049 D5)
        s["BelowMinimumKind"] = Enum("shelf", "warehouse"); // 0.5.18
        s["StockBalanceItem"] = Obj(["variantId", "sku", "isActive", "unit", "productFamily", "stock", "shelfMinimum", "warehouseMinimum", "warehouseProjected"],
            ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("unit", R("UnitSummary")), ("productFamily", R("ProductFamilySummary")), ("stock", R("VariantStock")),
            ("shelfMinimum", Nullable(R("Quantity"))), ("warehouseMinimum", Nullable(R("Quantity"))), ("warehouseProjected", R("SignedQuantity"))); // 0.5.18 (ADR-051)
        s["StockBalanceSort"] = Enum(SortValues("variantId", "sku", "productFamilyName", "shelfOnHand", "warehouseOnHand", "totalOnHand"));
        s["StockBalancePage"] = Page(document, "StockBalanceItem");

        s["MovementType"] = Enum("OPENING", "SALE", "SALE_REVERSAL", "ADJUSTMENT", "TRANSFER_DISPATCH", "TRANSFER_RECEIPT", "TRANSFER_RETURN", "TRANSFER_LOSS", "PURCHASE_RECEIPT"); // 0.5.13 PURCHASE_RECEIPT (ADR-050); 0.5.6 adds SALE, SALE_REVERSAL, 0.5.7 ADJUSTMENT (ADR-048 D1), 0.5.10 TRANSFER_DISPATCH, 0.5.11 TRANSFER_RECEIPT, TRANSFER_RETURN, TRANSFER_LOSS (ADR-049)
        s["MovementReferenceType"] = Enum("OPENING_BALANCE", "SALE", "STOCK_COUNT", "REPLENISHMENT_SHIPMENT", "GOODS_RECEIPT"); // 0.5.13 GOODS_RECEIPT; 0.5.6 adds SALE, 0.5.7 STOCK_COUNT, 0.5.10 REPLENISHMENT_SHIPMENT
        s["MovementReference"] = Obj(["type", "id", "lineId"],
            ("type", R("MovementReferenceType")), ("id", Int64Id()), ("lineId", Nullable(Int64Id())));
        s["UserSummary"] = Obj(["userId", "displayName"], ("userId", Str(format: "uuid")), ("displayName", Str(1, 100)));
        s["StockMovement"] = Obj(
            ["movementId", "movementType", "variantId", "sku", "productFamilyName", "unit", "from", "to", "quantity", "reference", "reversalOfMovementId", "createdBy", "occurredAt"],
            ("movementId", Int64Id()), ("movementType", R("MovementType")), ("variantId", R("VariantId")), ("sku", Str(1, 64)),
            ("productFamilyName", Str(1)), ("unit", R("UnitSummary")), ("from", R("StockLocationCode")), ("to", R("StockLocationCode")), ("quantity", R("Quantity")),
            ("reference", R("MovementReference")), ("reversalOfMovementId", Nullable(Int64Id())), ("createdBy", R("UserSummary")),
            ("occurredAt", Str(format: "date-time")));
        s["StockMovementPage"] = Obj(["items", "nextCursor"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 100, Items = R("StockMovement") }),
            ("nextCursor", Nullable(Str(1, 512))));

        s["OpeningBalanceId"] = Int64Id();
        s["OpeningBalanceStatus"] = Enum("DRAFT", "POSTED", "CANCELLED");
        var lineInput = Obj(["variantId", "location", "quantity"],
            ("variantId", R("VariantId")), ("location", R("OpeningLocationCode")), ("quantity", R("Quantity")));
        lineInput.AdditionalPropertiesAllowed = false;
        s["OpeningBalanceLineInput"] = lineInput;
        s["OpeningBalanceLine"] = Obj(["lineId", "variantId", "sku", "productFamilyName", "unit", "isActive", "location", "quantity"],
            ("lineId", Int64Id()), ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("productFamilyName", Str(1)),
            ("unit", R("UnitSummary")), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("location", R("OpeningLocationCode")), ("quantity", R("Quantity")));
        // 0.5.1 (ADR-046 R3): the 409 body of postOpeningBalance extends ProblemDetails; the generic ProblemDetails schema is untouched.
        s["OpeningBalanceConflict"] = Obj(["variantId", "location"], ("variantId", R("VariantId")), ("location", R("OpeningLocationCode")));
        s["OpeningBalanceExistsProblem"] = new OpenApiSchema
        {
            AllOf =
            [
                R("ProblemDetails"),
                Obj([], ("conflicts", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 1000, Items = R("OpeningBalanceConflict") })),
            ],
        };
        foreach (var name in new[] { "CreateOpeningBalanceRequest", "ReplaceOpeningBalanceLinesRequest" })
        {
            var request = Obj(["lines"], ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MinItems = 1, MaxItems = 1000, Items = R("OpeningBalanceLineInput") }));
            request.AdditionalPropertiesAllowed = false;
            s[name] = request;
        }

        s["OpeningBalance"] = Obj(
            ["openingBalanceId", "status", "lines", "createdAt", "createdBy", "postedAt", "postedBy", "cancelledAt", "cancelledBy"],
            ("openingBalanceId", R("OpeningBalanceId")), ("status", R("OpeningBalanceStatus")),
            ("lines", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 1000, Items = R("OpeningBalanceLine") }),
            ("createdAt", Str(format: "date-time")), ("createdBy", R("UserSummary")),
            ("postedAt", Nullable(Str(format: "date-time"))), ("postedBy", Nullable(R("UserSummary"))),
            ("cancelledAt", Nullable(Str(format: "date-time"))), ("cancelledBy", Nullable(R("UserSummary"))));
        s["OpeningBalanceListItem"] = Obj(["openingBalanceId", "status", "lineCount", "createdAt", "createdBy", "postedAt"],
            ("openingBalanceId", R("OpeningBalanceId")), ("status", R("OpeningBalanceStatus")), ("lineCount", Int("int32", "0", "1000")),
            ("createdAt", Str(format: "date-time")), ("createdBy", R("UserSummary")), ("postedAt", Nullable(Str(format: "date-time"))));
        s["OpeningBalanceSort"] = Enum(SortValues("createdAt", "openingBalanceId", "status"));
        s["OpeningBalancePage"] = Page(document, "OpeningBalanceListItem");
    }

    private static string[] SortValues(params string[] fields) => fields.SelectMany(f => new[] { f, "-" + f }).ToArray();

    // ---------- operations ----------

    internal static OpenApiParameter Header(string name, bool required, OpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Header, Required = required, Schema = schema };

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var write = id is StockEndpoints.CreateOpeningBalance or StockEndpoints.ReplaceOpeningBalanceLines
            or StockEndpoints.PostOpeningBalance or StockEndpoints.CancelOpeningBalance;
        var documentOp = id is StockEndpoints.GetOpeningBalance or StockEndpoints.ReplaceOpeningBalanceLines
            or StockEndpoints.PostOpeningBalance or StockEndpoints.CancelOpeningBalance;

        operation.Tags = new HashSet<OpenApiTagReference> { new(id is StockEndpoints.GetStockBalances or StockEndpoints.GetStockMovements ? "Stock" : "OpeningBalance", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(write ? Permissions.OpeningBalancePost : Permissions.StockRead))),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (documentOp)
        {
            parameters.Add(new OpenApiParameter { Name = StockHeaders.PathIdName, In = ParameterLocation.Path, Required = true, Schema = R("OpeningBalanceId") });
        }

        if (write)
        {
            parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
        }

        if (id == StockEndpoints.PostOpeningBalance)
        {
            parameters.Add(Header(StockHeaders.IdempotencyKeyName, true, Str(1, 128, "^[!-~]{1,128}$")));
        }

        if (id is StockEndpoints.ReplaceOpeningBalanceLines or StockEndpoints.PostOpeningBalance or StockEndpoints.CancelOpeningBalance)
        {
            parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: "^\"[!#-~]{1,128}\"$")));
        }

        OpenApiParameter Page() => Query("page", Int("int32", "1", "2147483647"));
        OpenApiParameter PageSize() => Query("pageSize", Int("int32", "1", "100"));
        switch (id)
        {
            case StockEndpoints.GetStockBalances:
                parameters.AddRange([Page(), PageSize(), Query("sort", R("StockBalanceSort")), Query("categoryId", Int("int32", "1")),
                    Query("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }), Query("belowMinimum", R("BelowMinimumKind"))]);
                break;
            case StockEndpoints.GetStockMovements:
                parameters.AddRange([Query("cursor", Str(1, 512)), PageSize(), Query("variantId", R("VariantId")),
                    Query("location", R("StockLocationCode")), Query("movementType", R("MovementType"))]);
                break;
            case StockEndpoints.ListOpeningBalances:
                parameters.AddRange([Page(), PageSize(), Query("sort", R("OpeningBalanceSort")), Query("status", R("OpeningBalanceStatus"))]);
                break;
        }

        operation.Parameters = parameters;

        // ---- request body ----
        operation.RequestBody = id is StockEndpoints.CreateOpeningBalance or StockEndpoints.ReplaceOpeningBalanceLines
            ? new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = R(id == StockEndpoints.CreateOpeningBalance ? "CreateOpeningBalanceRequest" : "ReplaceOpeningBalanceLinesRequest") },
                },
            }
            : null;

        // ---- responses ----
        var responses = operation.Responses = new OpenApiResponses();
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => ProblemOf(description, "ProblemDetails", headers);
        OpenApiResponse ProblemOf(string description, string schema, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = R(schema) } },
        };

        var noStore = ("Cache-Control", AuthContract.NoStoreHeader());
        var okHeaders = new List<(string, OpenApiHeader)> { noStore };
        if (documentOp || id == StockEndpoints.CreateOpeningBalance)
        {
            okHeaders.Insert(0, ("ETag", new OpenApiHeader { Schema = Str(pattern: "^\"[!#-~]{1,128}\"$") }));
        }

        if (id == StockEndpoints.CreateOpeningBalance)
        {
            okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = Str(format: "uri-reference") }));
        }

        var okSchema = id switch
        {
            StockEndpoints.GetStockBalances => "StockBalancePage",
            StockEndpoints.GetStockMovements => "StockMovementPage",
            StockEndpoints.ListOpeningBalances => "OpeningBalancePage",
            _ => "OpeningBalance",
        };
        responses[id == StockEndpoints.CreateOpeningBalance ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(okSchema) } },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission. Never a redirect.");
        if (documentOp)
        {
            responses["404"] = Problem("No opening-balance document with this id (NOT_FOUND).");
        }

        if (id == StockEndpoints.PostOpeningBalance)
        {
            responses["409"] = ProblemOf("STALE_VERSION, INVALID_STATE_TRANSITION, IDEMPOTENCY_KEY_REUSED or OPENING_BALANCE_EXISTS (first failing check).", "OpeningBalanceExistsProblem");
        }
        else if (id is StockEndpoints.ReplaceOpeningBalanceLines or StockEndpoints.CancelOpeningBalance)
        {
            responses["409"] = Problem("STALE_VERSION or INVALID_STATE_TRANSITION (first failing check).");
        }

        if (id is StockEndpoints.CreateOpeningBalance or StockEndpoints.ReplaceOpeningBalanceLines)
        {
            responses["415"] = Problem("The request Content-Type is not application/json.");
        }

        if (id is StockEndpoints.ReplaceOpeningBalanceLines or StockEndpoints.PostOpeningBalance or StockEndpoints.CancelOpeningBalance)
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
