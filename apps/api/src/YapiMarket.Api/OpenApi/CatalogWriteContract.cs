using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using static YapiMarket.Api.OpenApi.StockContract;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI shape of the catalog write operations of contract 0.5.2 (S1) , 0.5.3 (S2: categories, attribute definitions) and 0.5.4 (S3: variant attribute values) (ADR-047) and their schemas. Minimal-API handlers return
/// <c>IResult</c>, so everything the ADR-034 comparison checks is declared here explicitly (same technique as <see cref="StockContract"/>).
/// </summary>
internal static class CatalogWriteContract
{
    private const string EtagPattern = "^\"[!#-~]{1,128}\"$";
    private const string MaxId = "2147483647";

    private static readonly HashSet<string> Operations =
    [
        CatalogWriteEndpoints.CreateBrand, CatalogWriteEndpoints.UpdateBrand, CatalogWriteEndpoints.CreateProductFamily,
        CatalogWriteEndpoints.GetProductFamilyById, CatalogWriteEndpoints.UpdateProductFamily, CatalogWriteEndpoints.CreateVariant,
        CatalogWriteEndpoints.UpdateVariant, CatalogWriteEndpoints.ActivateVariant, CatalogWriteEndpoints.DeactivateVariant,
        CatalogWriteEndpoints.CreateCategory, CatalogWriteEndpoints.GetCategoryById, CatalogWriteEndpoints.UpdateCategory,
        CatalogWriteEndpoints.CreateAttributeDefinition, CatalogWriteEndpoints.UpdateAttributeDefinition, CatalogWriteEndpoints.ReplaceAttributeOptions,
        CatalogWriteEndpoints.ReplaceVariantAttributes, CatalogWriteEndpoints.CreateShelf, CatalogWriteEndpoints.UpdateShelf,
        CatalogWriteEndpoints.DeactivateShelf, CatalogWriteEndpoints.ReplaceVariantShelfAssignment, CatalogWriteEndpoints.ReplaceVariantStockPolicy,
    ];

    public static bool IsCatalogWriteOperation(string? operationId) => operationId is not null && Operations.Contains(operationId);

    private static OpenApiSchema EntityId() => Int("int32", "1", MaxId);

    public static void AddSchemas(OpenApiDocument document)
    {
        var s = document.Components!.Schemas!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        static OpenApiSchema Closed(OpenApiSchema schema)
        {
            schema.AdditionalPropertiesAllowed = false;
            return schema;
        }

        s["EntityId"] = EntityId();
        s["EntityTag"] = Str(pattern: EtagPattern);
        s["BrandListItem"] = Obj(["brandId", "name", "etag"], ("brandId", Int("int32", "1")), ("name", Str(1, 100)), ("etag", R("EntityTag")));
        s["BrandRequest"] = Closed(Obj(["name"], ("name", Str(1, 100))));
        s["ProductFamilyRequest"] = Closed(Obj(["name", "categoryId", "brandId"],
            ("name", Str(1, 200)), ("categoryId", R("EntityId")), ("brandId", Nullable(R("EntityId")))));
        s["ProductFamilyDetail"] = Obj(["productFamilyId", "name", "brand", "category", "etag"],
            ("productFamilyId", R("EntityId")), ("name", Str(1, 200)), ("brand", Nullable(R("BrandSummary"))), ("category", R("CategorySummary")), ("etag", R("EntityTag")));
        foreach (var name in new[] { "CreateVariantRequest", "UpdateVariantRequest" })
        {
            s[name] = Closed(Obj(["sku", "unitId", "salesPrice"], ("sku", Str(1, 64)), ("unitId", R("EntityId")), ("salesPrice", R("MoneyAmount")),
                ("attributeValues", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 100, Items = R("AttributeValueInput") })));
        }

        // 0.5.5: shelfId is a member of the create body only.
        s["CreateVariantRequest"].Properties!["shelfId"] = Nullable(R("EntityId"));

        // ---- 0.5.3 (S2) ----
        var keyPattern = "^[a-z][a-z0-9_]{0,49}$";
        s["AttributeType"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "TEXT", "NUMBER", "BOOLEAN", "OPTION" }.Select(v => (JsonNode)JsonValue.Create(v)!).ToList(),
        };
        s["AttributeOption"] = Obj(["optionId", "value", "isActive"],
            ("optionId", R("EntityId")), ("value", Str(1, 100)), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }));
        s["AttributeDefinition"] = Obj(["attributeDefinitionId", "categoryId", "key", "name", "type", "isRequired", "options", "etag"],
            ("attributeDefinitionId", R("EntityId")), ("categoryId", R("EntityId")), ("key", Str(pattern: keyPattern)), ("name", Str(1, 100)),
            ("type", R("AttributeType")), ("isRequired", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("options", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("AttributeOption") }), ("etag", R("EntityTag")));
        s["AttributeOptionInput"] = Closed(Obj(["optionId", "value", "isActive"],
            ("optionId", Nullable(R("EntityId"))), ("value", Str(1, 100)), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean })));
        s["CreateAttributeDefinitionRequest"] = Closed(Obj(["key", "name", "type", "isRequired"],
            ("key", Str(pattern: keyPattern)), ("name", Str(1, 100)), ("type", R("AttributeType")),
            ("isRequired", new OpenApiSchema { Type = JsonSchemaType.Boolean }),
            ("options", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 200, Items = R("AttributeOptionInput") })));
        s["UpdateAttributeDefinitionRequest"] = Closed(Obj(["name", "type", "isRequired"],
            ("name", Str(1, 100)), ("type", R("AttributeType")), ("isRequired", new OpenApiSchema { Type = JsonSchemaType.Boolean })));
        s["ReplaceAttributeOptionsRequest"] = Closed(Obj(["options"],
            ("options", new OpenApiSchema { Type = JsonSchemaType.Array, MinItems = 1, MaxItems = 200, Items = R("AttributeOptionInput") })));
        s["CategoryRequest"] = Closed(Obj(["name"], ("name", Str(1, 100))));
        s["CategoryDetail"] = Obj(["categoryId", "name", "attributes", "etag"],
            ("categoryId", R("EntityId")), ("name", Str(1, 100)),
            ("attributes", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("AttributeDefinition") }), ("etag", R("EntityTag")));

        // ---- 0.5.4 (S3) ----
        s["AttributeValueInput"] = Closed(Obj(["attributeDefinitionId", "optionId", "value"],
            ("attributeDefinitionId", R("EntityId")), ("optionId", Nullable(R("EntityId"))), ("value", Nullable(Str(1, 200)))));
        s["AttributeValue"] = Obj(["attributeDefinitionId", "key", "name", "type", "optionId", "value"],
            ("attributeDefinitionId", R("EntityId")), ("key", Str()), ("name", Str()), ("type", R("AttributeType")),
            ("optionId", Nullable(R("EntityId"))), ("value", Nullable(Str())));
        s["ReplaceVariantAttributesRequest"] = Closed(Obj(["values"],
            ("values", new OpenApiSchema { Type = JsonSchemaType.Array, MaxItems = 100, Items = R("AttributeValueInput") })));

        // ---- 0.5.5 (S4) ----
        s["ShelfRequest"] = Closed(Obj(["code", "name"], ("code", Str(1, 32)), ("name", Str(1, 100))));
        s["ShelfSummary"] = Obj(["shelfId", "code", "name", "isActive"],
            ("shelfId", R("EntityId")), ("code", Str()), ("name", Str()), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }));
        s["Shelf"] = Obj(["shelfId", "code", "name", "isActive", "etag"],
            ("shelfId", R("EntityId")), ("code", Str(1, 32)), ("name", Str(1, 100)), ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }), ("etag", R("EntityTag")));
        s["ShelfSort"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = new[] { "code", "-code", "shelfId", "-shelfId" }.Select(v => (JsonNode)JsonValue.Create(v)!).ToList(),
            Default = JsonValue.Create("code"),
        };
        s["ShelfPage"] = Obj(["items", "totalCount", "page", "pageSize"],
            ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("Shelf") }),
            ("totalCount", Int("int32", "0")), ("page", Int("int32", "1", MaxId)), ("pageSize", Int("int32", "1", "100")));
        s["ShelfAssignmentRequest"] = Closed(Obj(["shelfId"], ("shelfId", Nullable(R("EntityId")))));
        s["ShelfAssignment"] = Obj(["shelf", "assignedAt", "endedAt"],
            ("shelf", R("ShelfSummary")), ("assignedAt", Str(format: "date-time")), ("endedAt", Nullable(Str(format: "date-time"))));
        s["ShelfAssignmentList"] = Obj(["items"], ("items", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("ShelfAssignment") }));

        // ---- 0.5.5 (S5) ----
        foreach (var name in new[] { "StockPolicy", "StockPolicyRequest" })
        {
            var policy = Obj(["shelfMinimum", "shelfRequestQuantity", "warehouseMinimum", "targetStock"],
                ("shelfMinimum", Nullable(R("Quantity"))), ("shelfRequestQuantity", Nullable(R("Quantity"))),
                ("warehouseMinimum", Nullable(R("Quantity"))), ("targetStock", Nullable(R("Quantity"))));
            s[name] = name == "StockPolicyRequest" ? Closed(policy) : policy;
        }

        s["VariantCatalogDetail"] = Obj(["variantId", "sku", "salesPrice", "isActive", "unit", "productFamily", "attributeValues", "shelfAssignment", "stockPolicy"],
            ("variantId", R("VariantId")), ("sku", Str(1, 64)), ("salesPrice", R("MoneyAmount")),
            ("isActive", new OpenApiSchema { Type = JsonSchemaType.Boolean }), ("unit", R("UnitSummary")), ("productFamily", R("ProductFamilySummary")),
            ("attributeValues", new OpenApiSchema { Type = JsonSchemaType.Array, Items = R("AttributeValue") }),
            ("shelfAssignment", Nullable(R("ShelfSummary"))), ("stockPolicy", R("StockPolicy")));
    }

    public static void Shape(OpenApiDocument document, OpenApiOperation operation)
    {
        var id = operation.OperationId!;
        OpenApiSchemaReference R(string name) => Ref(document, name);
        OpenApiSecurityRequirement Scheme(string name) => new() { [new OpenApiSecuritySchemeReference(name, document)] = [] };

        var read = id is CatalogWriteEndpoints.GetProductFamilyById or CatalogWriteEndpoints.GetCategoryById;
        var create = id is CatalogWriteEndpoints.CreateBrand or CatalogWriteEndpoints.CreateProductFamily or CatalogWriteEndpoints.CreateVariant
            or CatalogWriteEndpoints.CreateCategory or CatalogWriteEndpoints.CreateAttributeDefinition or CatalogWriteEndpoints.CreateShelf;
        var state = id is CatalogWriteEndpoints.ActivateVariant or CatalogWriteEndpoints.DeactivateVariant or CatalogWriteEndpoints.DeactivateShelf;
        var update = !read && !create && !state;
        var variantOp = id is CatalogWriteEndpoints.UpdateVariant or CatalogWriteEndpoints.ReplaceVariantAttributes or CatalogWriteEndpoints.ActivateVariant or CatalogWriteEndpoints.DeactivateVariant
            or CatalogWriteEndpoints.ReplaceVariantShelfAssignment or CatalogWriteEndpoints.ReplaceVariantStockPolicy;
        var hasBody = create || update;

        operation.Tags = new HashSet<OpenApiTagReference> { new(read ? "Catalog" : "CatalogWrite", document) };
        operation.Security = [Scheme("cookieAuth"), Scheme("bearerAuth")];
        operation.Extensions = new Dictionary<string, IOpenApiExtension>
        {
            ["x-required-permission"] = new JsonNodeExtension(new JsonArray(JsonValue.Create(read ? Permissions.CatalogRead : Permissions.CatalogManage))),
        };

        // ---- parameters ----
        var parameters = new List<IOpenApiParameter>();
        var pathName = id switch
        {
            CatalogWriteEndpoints.CreateBrand or CatalogWriteEndpoints.CreateProductFamily or CatalogWriteEndpoints.CreateCategory or CatalogWriteEndpoints.CreateShelf => null,
            CatalogWriteEndpoints.UpdateShelf or CatalogWriteEndpoints.DeactivateShelf => "shelfId",
            CatalogWriteEndpoints.UpdateBrand => "brandId",
            CatalogWriteEndpoints.GetCategoryById or CatalogWriteEndpoints.UpdateCategory or CatalogWriteEndpoints.CreateAttributeDefinition => "categoryId",
            CatalogWriteEndpoints.UpdateAttributeDefinition or CatalogWriteEndpoints.ReplaceAttributeOptions => "attributeDefinitionId",
            CatalogWriteEndpoints.CreateVariant or CatalogWriteEndpoints.GetProductFamilyById or CatalogWriteEndpoints.UpdateProductFamily => "productFamilyId",
            _ => "variantId",
        };
        if (pathName is not null)
        {
            parameters.Add(new OpenApiParameter { Name = pathName, In = ParameterLocation.Path, Required = true, Schema = R(variantOp ? "VariantId" : "EntityId") });
        }

        if (!read)
        {
            parameters.Add(Header(AuthConstants.XsrfHeaderName, false, new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = AuthConstants.XsrfHeaderMaxLength }));
        }

        if (update || state)
        {
            parameters.Add(Header(StockHeaders.IfMatchName, true, Str(pattern: EtagPattern)));
        }

        operation.Parameters = parameters;

        // ---- request body ----
        var bodySchema = id switch
        {
            CatalogWriteEndpoints.CreateBrand or CatalogWriteEndpoints.UpdateBrand => "BrandRequest",
            CatalogWriteEndpoints.CreateProductFamily or CatalogWriteEndpoints.UpdateProductFamily => "ProductFamilyRequest",
            CatalogWriteEndpoints.CreateVariant => "CreateVariantRequest",
            CatalogWriteEndpoints.UpdateVariant => "UpdateVariantRequest",
            CatalogWriteEndpoints.CreateCategory or CatalogWriteEndpoints.UpdateCategory => "CategoryRequest",
            CatalogWriteEndpoints.CreateAttributeDefinition => "CreateAttributeDefinitionRequest",
            CatalogWriteEndpoints.UpdateAttributeDefinition => "UpdateAttributeDefinitionRequest",
            CatalogWriteEndpoints.ReplaceAttributeOptions => "ReplaceAttributeOptionsRequest",
            CatalogWriteEndpoints.ReplaceVariantAttributes => "ReplaceVariantAttributesRequest",
            CatalogWriteEndpoints.CreateShelf or CatalogWriteEndpoints.UpdateShelf => "ShelfRequest",
            CatalogWriteEndpoints.ReplaceVariantShelfAssignment => "ShelfAssignmentRequest",
            CatalogWriteEndpoints.ReplaceVariantStockPolicy => "StockPolicyRequest",
            _ => null,
        };
        operation.RequestBody = bodySchema is null
            ? null
            : new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(bodySchema) } },
            };

        // ---- responses ----
        var responses = operation.Responses = new OpenApiResponses();
        OpenApiResponse Problem(string description, params (string Name, OpenApiHeader Header)[] headers) => new()
        {
            Description = description,
            Headers = headers.Length == 0 ? null : headers.ToDictionary(h => h.Name, h => (IOpenApiHeader)h.Header),
            Content = new Dictionary<string, OpenApiMediaType> { [Problems.ContentType] = new() { Schema = R("ProblemDetails") } },
        };

        var okHeaders = new List<(string, OpenApiHeader)>
        {
            ("ETag", new OpenApiHeader { Schema = Str(pattern: EtagPattern) }),
            ("Cache-Control", AuthContract.NoStoreHeader()),
        };
        if (id is CatalogWriteEndpoints.CreateProductFamily or CatalogWriteEndpoints.CreateVariant or CatalogWriteEndpoints.CreateCategory)
        {
            okHeaders.Insert(0, ("Location", new OpenApiHeader { Schema = Str(format: "uri-reference") }));
        }

        var okSchema = id switch
        {
            CatalogWriteEndpoints.CreateBrand or CatalogWriteEndpoints.UpdateBrand => "BrandListItem",
            CatalogWriteEndpoints.CreateProductFamily or CatalogWriteEndpoints.GetProductFamilyById or CatalogWriteEndpoints.UpdateProductFamily => "ProductFamilyDetail",
            CatalogWriteEndpoints.CreateCategory or CatalogWriteEndpoints.GetCategoryById or CatalogWriteEndpoints.UpdateCategory => "CategoryDetail",
            CatalogWriteEndpoints.CreateAttributeDefinition or CatalogWriteEndpoints.UpdateAttributeDefinition or CatalogWriteEndpoints.ReplaceAttributeOptions => "AttributeDefinition",
            CatalogWriteEndpoints.CreateShelf or CatalogWriteEndpoints.UpdateShelf or CatalogWriteEndpoints.DeactivateShelf => "Shelf",
            _ => "VariantCatalogDetail",
        };
        responses[create ? "201" : "200"] = new OpenApiResponse
        {
            Description = "Success.",
            Headers = okHeaders.ToDictionary(h => h.Item1, h => (IOpenApiHeader)h.Item2),
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = R(okSchema) } },
        };

        responses["400"] = Problem("Invalid path, header or body (VALIDATION_FAILED).");
        responses["401"] = Problem("No valid session cookie or bearer token. Never a redirect.",
            ("WWW-Authenticate", new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }));
        responses["403"] = Problem("Authenticated but lacking a required permission, or an invalid antiforgery token (CSRF_TOKEN_INVALID). Never a redirect.");
        if (!create || id is CatalogWriteEndpoints.CreateVariant or CatalogWriteEndpoints.CreateAttributeDefinition)
        {
            responses["404"] = Problem("The addressed resource does not exist (VARIANT_NOT_FOUND for variants, NOT_FOUND otherwise).");
        }

        if (!read)
        {
            responses["409"] = Problem("STALE_VERSION, DUPLICATE_VALUE or IN_USE (first failing check).");
        }

        if (hasBody)
        {
            responses["415"] = Problem("The request Content-Type is not application/json.");
        }

        if (update || state)
        {
            responses["428"] = Problem("The If-Match header is missing (PRECONDITION_REQUIRED).");
        }

        if (!read)
        {
            responses["503"] = Problem("A lock was not granted in time (SERVICE_BUSY). Nothing was written; retry after Retry-After seconds.",
                ("Retry-After", new OpenApiHeader { Schema = Int("int32", "1") }));
        }

        responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
    }
}
