using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the seven supplier operations of contract 0.5.12 (ADR-050 S1) and their schemas. Same technique as
/// <see cref="CatalogWriteContract"/>: handlers return <c>IResult</c>, so everything the ADR-034 comparison checks is declared here.
/// </summary>
internal static class SupplierContract
{
    private const string EtagPattern = "^\"[!#-~]{1,128}\"$";

    private static readonly HashSet<string> Operations =
    [
        CatalogWriteEndpoints.ListSuppliers, CatalogWriteEndpoints.GetSupplierById, CatalogWriteEndpoints.CreateSupplier, CatalogWriteEndpoints.UpdateSupplier,
        CatalogWriteEndpoints.DeactivateSupplier, CatalogWriteEndpoints.ListVariantSuppliers, CatalogWriteEndpoints.ReplaceVariantSuppliers,
    ];

    public static bool IsSupplierOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        static OpenApiSchema Closed(OpenApiSchema schema)
        {
            schema.AdditionalPropertiesAllowed = false;
            return schema;
        }

        var bool_ = new OpenApiSchema { Type = JsonSchemaType.Boolean };
        s["SupplierRequest"] = Closed(Obj(["code", "name", "contactName", "phone", "email", "address"],
            ("code", Str(1, 32)), ("name", Str(1, 200)), ("contactName", Nullable(Str(null, 100))), ("phone", Nullable(Str(null, 50))),
            ("email", Nullable(Str(null, 254))), ("address", Nullable(Str(null, 500)))));
        s["Supplier"] = Obj(["supplierId", "code", "name", "contactName", "phone", "email", "address", "isActive", "etag"],
            ("supplierId", R("EntityId")), ("code", Str(1, 32)), ("name", Str(1, 200)), ("contactName", Nullable(Str(null, 100))), ("phone", Nullable(Str(null, 50))),
            ("email", Nullable(Str(null, 254))), ("address", Nullable(Str(null, 500))), ("isActive", bool_), ("etag", R("EntityTag")));
        s["SupplierSummary"] = Obj(["supplierId", "code", "name", "isActive"],
            ("supplierId", R("EntityId")), ("code", Str()), ("name", Str()), ("isActive", bool_));
        s["SupplierSort"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "code", "-code", "name", "-name", "supplierId", "-supplierId" }.Select(v => (JsonNode)JsonValue.Create(v)!).ToList(),
            Default = JsonValue.Create("code"),
        };
        s["SupplierPage"] = Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("Supplier") }),
            ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", "2147483647")), ("pageSize", Int("int32", "1", "100")));
        s["VariantSupplierInput"] = Closed(Obj(["supplierId", "isDefault"], ("supplierId", R("EntityId")), ("isDefault", bool_)));
        s["ReplaceVariantSuppliersRequest"] = Closed(Obj(["suppliers"],
            ("suppliers", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 50, Items = R("VariantSupplierInput") })));
        s["VariantSupplier"] = Obj(["supplier", "isDefault"], ("supplier", R("SupplierSummary")), ("isDefault", bool_));
        s["VariantSupplierList"] = Obj(["items"], ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("VariantSupplier") }));
    }

    private static OpenApiParameter Query(string name, IOpenApiSchema schema) =>
        new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema };

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var list = id == CatalogWriteEndpoints.ListSuppliers;
        var read = id is CatalogWriteEndpoints.ListSuppliers or CatalogWriteEndpoints.GetSupplierById or CatalogWriteEndpoints.ListVariantSuppliers;
        var create = id == CatalogWriteEndpoints.CreateSupplier;
        var state = id == CatalogWriteEndpoints.DeactivateSupplier;
        var variantOp = id is CatalogWriteEndpoints.ListVariantSuppliers or CatalogWriteEndpoints.ReplaceVariantSuppliers;
        var update = !read && !create && !state;
        var hasBody = create || update;

        operation.Tags = new HashSet<OpenApiTagReference> { new(read ? "Catalog" : "CatalogWrite", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(read ? Permissions.CatalogRead : Permissions.SupplierManage))),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        if (variantOp)
        {
            parameters.Add(new OpenApiParameter { Name = "variantId", In = ParameterLocation.Path, Required = true, Schema = R("VariantId") });
        }
        else if (!list && !create)
        {
            parameters.Add(new OpenApiParameter { Name = "supplierId", In = ParameterLocation.Path, Required = true, Schema = R("EntityId") });
        }

        if (!read) parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
        if (update || state) parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: EtagPattern)));
        if (list)
        {
            parameters.Add(Query("page", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "2147483647", Default = JsonValue.Create(1) }));
            parameters.Add(Query("pageSize", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "100", Default = JsonValue.Create(25) }));
            parameters.Add(Query("sort", R("SupplierSort")));
            parameters.Add(Query("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }));
        }

        operation.Parameters = parameters;

        // ---- request body ----
        operation.RequestBody = !hasBody
            ? null
            : new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = R(id == CatalogWriteEndpoints.ReplaceVariantSuppliers ? "ReplaceVariantSuppliersRequest" : "SupplierRequest") },
                },
            };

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
            if (create) okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = Str(format: "uri-reference") }));
        }

        responses[create ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new() { Schema = R(list ? "SupplierPage" : variantOp ? "VariantSupplierList" : "Supplier") },
            },
        };

        responses["400"] = Problem("Invalid path, query, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission, or an invalid antiforgery token (CSRF_TOKEN_INVALID). Never a redirect.");
        if (!list && !create)
        {
            responses["404"] = Problem("The addressed resource does not exist (VARIANT_NOT_FOUND for variants, NOT_FOUND for suppliers).");
        }

        if (!read)
        {
            responses["409"] = Problem("STALE_VERSION or DUPLICATE_VALUE (first failing check).");
            if (hasBody) responses["415"] = Problem("The request Content-Type is not application/json.");
            if (update || state) responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.",
                ("Retry-After", new OpenApiHeader { Schema = Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }
}
