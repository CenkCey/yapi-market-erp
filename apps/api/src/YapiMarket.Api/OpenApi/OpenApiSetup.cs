using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Api.OpenApi;

/// <summary>
/// Runtime OpenAPI document (Development only endpoint). The approved docs/contracts/openapi.yaml (0.4.0 since ERP-009 P3) stays the source of truth;
/// these transformers make the semantically compared items match it (ADR-034 clarification): parameter types and bounds
/// (variantId is integer int32 1..2147483647 although bound as a string), MoneyAmount, nullable brand, response codes and media
/// types, and security per operation.
/// </summary>
public static class OpenApiSetup
{
    public const string MoneyPattern = @"^(0|[1-9][0-9]{0,15})\.[0-9]{2}$";

    public static IServiceCollection AddCatalogOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.CreateSchemaReferenceId = type =>
            {
                var t = type.Type;
                if (t == typeof(ProblemBody))
                {
                    return "ProblemDetails";
                }

                if (t == typeof(ProductVariantDetailDto))
                {
                    return "ProductVariantDetail"; // since 0.5.0 the detail carries `stock`
                }

                if (t == typeof(StockPolicyView)) return "StockPolicy"; // 0.5.5
                if (t == typeof(ShelfDto)) return "Shelf";
                if (t == typeof(ShelfAssignmentDto)) return "ShelfAssignment";
                if (t == typeof(ShelfAssignmentListDto)) return "ShelfAssignmentList";

                if (t == typeof(BrandListItemDto))
                {
                    return "BrandListItem"; // since 0.5.2 the brand row carries `etag`
                }

                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(PagedResult<>))
                {
                    var item = t.GetGenericArguments()[0];
                    if (item == typeof(ProductVariantListItem)) return "ProductVariantPage";
                    if (item == typeof(CategoryListItem)) return "CategoryPage";
                    if (item == typeof(BrandListItemDto)) return "BrandPage";
                    if (item == typeof(UnitListItem)) return "UnitPage";
                    if (item == typeof(ShelfDto)) return "ShelfPage";
                }

                return OpenApiOptions.CreateDefaultSchemaReferenceId(type);
            };
            options.AddDocumentTransformer(new CatalogContractTransformer());
        });
        return services;
    }

    private sealed class CatalogContractTransformer : IOpenApiDocumentTransformer
    {
        public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
        {
            document.Info.Title = "Yapı Market ERP API";
            document.Info.Version = "0.5.23";

            document.Components ??= new OpenApiComponents();
            document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["cookieAuth"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Cookie,
                Name = AuthConstants.CookieName,
            };
            document.Components.SecuritySchemes["bearerAuth"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
            };

            document.Components.Schemas["MoneyAmount"] = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Pattern = MoneyPattern,
            };
            document.Components.Schemas["VariantId"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Integer,
                Format = "int32",
                Minimum = "1",
                Maximum = "2147483647",
            };

            foreach (var name in new[] { "ProductVariantDetail", "ProductVariantListItem" })
            {
                if (document.Components.Schemas.TryGetValue(name, out var s) && s.Properties is { } props)
                {
                    props["salesPrice"] = new OpenApiSchemaReference("MoneyAmount", document);
                    props["variantId"] = new OpenApiSchemaReference("VariantId", document);
                }
            }

            ApplySchemaConstraints(document);
            StockContract.AddSchemas(document);
            SalesContract.AddSchemas(document);
            StockCountContract.AddSchemas(document);
            ReplenishmentContract.AddSchemas(document);
            CatalogWriteContract.AddSchemas(document);
            SupplierContract.AddSchemas(document);
            ProcurementContract.AddSchemas(document);
            PurchaseOrderContract.AddSchemas(document);
            DashboardContract.AddSchemas(document);
            AuditContract.AddSchemas(document);
            ReportContract.AddSchemas(document);
            UserContract.AddSchemas(document);
            SupportContract.AddSchemas(document);
            AddStockToVariantDetail(document);
            AuthContract.AddSchemas(document);

            document.Security =
            [
                Requirement(document, "cookieAuth"),
                Requirement(document, "bearerAuth"),
            ];

            foreach (var (path, item) in document.Paths)
            {
                if (item.Operations is null)
                {
                    continue;
                }

                foreach (var (_, operation) in item.Operations)
                {
                    ShapeOperation(document, operation);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Adds the bounds the approved contract declares on response schemas (string lengths from CatalogLimits per ADR-037,
        /// id minimums, page bounds) and publishes ProblemDetails/ErrorCode exactly as contracted.
        /// </summary>
        private static void ApplySchemaConstraints(OpenApiDocument document)
        {
            var schemas = document.Components!.Schemas!;

            void Text(string schema, string prop, int max)
            {
                var p = (OpenApiSchema)schemas[schema].Properties![prop];
                p.MinLength = 1;
                p.MaxLength = max;
            }

            void Int(string schema, string prop, string min, string? max = null)
            {
                var p = (OpenApiSchema)schemas[schema].Properties![prop];
                p.Minimum = min;
                if (max is not null) p.Maximum = max;
            }

            foreach (var name in new[] { "ProductVariantDetail", "ProductVariantListItem" })
            {
                Text(name, "sku", CatalogLimits.SkuMaxLength);
            }

            Int("ProductFamilySummary", "productFamilyId", "1");
            Text("ProductFamilySummary", "name", CatalogLimits.ProductFamilyNameMaxLength);

            foreach (var name in new[] { "BrandSummary", "BrandListItem" })
            {
                Int(name, "brandId", "1");
                Text(name, "name", CatalogLimits.BrandNameMaxLength);
            }

            foreach (var name in new[] { "CategorySummary", "CategoryListItem" })
            {
                Int(name, "categoryId", "1");
                Text(name, "name", CatalogLimits.CategoryNameMaxLength);
            }

            Int("CategoryListItem", "familyCount", "0");

            foreach (var name in new[] { "UnitSummary", "UnitListItem" })
            {
                Int(name, "unitId", "1");
                Text(name, "code", CatalogLimits.UnitCodeMaxLength);
                Text(name, "name", CatalogLimits.UnitNameMaxLength);
            }

            foreach (var name in new[] { "ProductVariantPage", "CategoryPage", "BrandPage", "UnitPage" })
            {
                Int(name, "totalCount", "0");
                Int(name, "page", "1", "2147483647");
                Int(name, "pageSize", "1", "100");
            }

            var codes = new List<JsonNode>();
            foreach (var code in ErrorCodes.All) codes.Add(JsonValue.Create(code)!);
            schemas["ErrorCode"] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = codes };

            schemas["ProblemDetails"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Required = new HashSet<string> { "type", "title", "status", "detail", "traceId", "code" },
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["type"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uri-reference" },
                    ["title"] = new OpenApiSchema { Type = JsonSchemaType.String },
                    ["status"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                    ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String },
                    ["instance"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uri-reference" },
                    ["traceId"] = new OpenApiSchema { Type = JsonSchemaType.String },
                    ["code"] = new OpenApiSchemaReference("ErrorCode", document),
                    ["errors"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        AdditionalProperties = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Array,
                            Items = new OpenApiSchema { Type = JsonSchemaType.String },
                        },
                    },
                },
            };
        }

        /// <summary>0.5.0: <c>ProductVariantDetail.stock</c> is required and refers to <c>VariantStock</c> (the list item gains no stock).</summary>
        private static void AddStockToVariantDetail(OpenApiDocument document)
        {
            var detail = (OpenApiSchema)document.Components!.Schemas!["ProductVariantDetail"];
            detail.Properties!["stock"] = new OpenApiSchemaReference("VariantStock", document);
            detail.Required ??= new HashSet<string>();
            detail.Required.Add("stock");
        }

        private static OpenApiSecurityRequirement Requirement(OpenApiDocument document, string scheme) =>
            new() { [new OpenApiSecuritySchemeReference(scheme, document)] = [] };

        private static void ShapeOperation(OpenApiDocument document, OpenApiOperation operation)
        {
            if (StockContract.IsStockOperation(operation.OperationId))
            {
                StockContract.Shape(document, operation);
                return;
            }

            if (SalesContract.IsSalesOperation(operation.OperationId))
            {
                SalesContract.Shape(document, operation);
                return;
            }

            if (StockCountContract.IsStockCountOperation(operation.OperationId))
            {
                StockCountContract.Shape(document, operation);
                return;
            }

            if (ReplenishmentContract.IsReplenishmentOperation(operation.OperationId))
            {
                ReplenishmentContract.Shape(document, operation);
                return;
            }

            if (DashboardContract.IsDashboardOperation(operation.OperationId))
            {
                DashboardContract.Shape(document, operation);
                return;
            }

            if (ReportContract.IsReportOperation(operation.OperationId))
            {
                ReportContract.Shape(document, operation);
                return;
            }

            if (AuditContract.IsAuditOperation(operation.OperationId))
            {
                AuditContract.Shape(document, operation);
                return;
            }

            if (PurchaseOrderContract.IsPurchaseOrderOperation(operation.OperationId))
            {
                PurchaseOrderContract.Shape(document, operation);
                return;
            }

            if (ProcurementContract.IsProcurementOperation(operation.OperationId))
            {
                ProcurementContract.Shape(document, operation);
                return;
            }

            if (SupplierContract.IsSupplierOperation(operation.OperationId))
            {
                SupplierContract.Shape(document, operation);
                return;
            }

            if (CatalogWriteContract.IsCatalogWriteOperation(operation.OperationId))
            {
                CatalogWriteContract.Shape(document, operation);
                return;
            }

            if (UserContract.IsUserOperation(operation.OperationId))
            {
                UserContract.Shape(document, operation);
                return;
            }

            if (SupportContract.IsSupportOperation(operation.OperationId))
            {
                SupportContract.Shape(document, operation);
                return;
            }

            if (AuthContract.IsAuthOperation(operation.OperationId))
            {
                AuthContract.Shape(document, operation);
                return;
            }

            operation.Tags = new HashSet<OpenApiTagReference> { new("Catalog", document) };
            operation.Security =
            [
                Requirement(document, "cookieAuth"),
                Requirement(document, "bearerAuth"),
            ];
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            operation.Extensions["x-required-permission"] = new JsonNodeExtension(JsonValue.Create(Permissions.CatalogRead));

            var parameters = new List<IOpenApiParameter>();
            switch (operation.OperationId)
            {
                case CatalogEndpoints.GetVariantById:
                    parameters.Add(new OpenApiParameter
                    {
                        Name = "variantId",
                        In = ParameterLocation.Path,
                        Required = true,
                        Schema = new OpenApiSchemaReference("VariantId", document),
                    });
                    break;
                case CatalogEndpoints.ListVariants:
                    parameters.Add(PageParam());
                    parameters.Add(PageSizeParam());
                    parameters.Add(SortParam(document, "VariantSort", "variantId",
                        ["variantId", "sku", "productFamilyName", "salesPrice"]));
                    parameters.Add(IdParam("categoryId"));
                    parameters.Add(IdParam("brandId"));
                    parameters.Add(IdParam("productFamilyId"));
                    parameters.Add(new OpenApiParameter
                    {
                        Name = "isActive",
                        In = ParameterLocation.Query,
                        Required = false,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                    });
                    break;
                case CatalogEndpoints.ListCategories:
                    parameters.AddRange([PageParam(), PageSizeParam(), SortParam(document, "CategorySort", "name", ["name", "categoryId"])]);
                    break;
                case CatalogEndpoints.ListBrands:
                    parameters.AddRange([PageParam(), PageSizeParam(), SortParam(document, "BrandSort", "name", ["name", "brandId"])]);
                    break;
                case CatalogEndpoints.ListShelves:
                    parameters.AddRange([PageParam(), PageSizeParam(), SortParam(document, "ShelfSort", "code", ["code", "shelfId"])]);
                    parameters.Add(new OpenApiParameter
                    {
                        Name = "isActive",
                        In = ParameterLocation.Query,
                        Required = false,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                    });
                    break;
                case CatalogEndpoints.ListVariantShelfAssignments:
                    parameters.Add(new OpenApiParameter
                    {
                        Name = "variantId",
                        In = ParameterLocation.Path,
                        Required = true,
                        Schema = new OpenApiSchemaReference("VariantId", document),
                    });
                    break;
                case CatalogEndpoints.ListUnits:
                    parameters.AddRange([PageParam(), PageSizeParam(), SortParam(document, "UnitSort", "code", ["code", "name", "unitId"])]);
                    break;
            }

            operation.Parameters = parameters;

            // Fill the standard problem responses (400/401/403/404/default) with the contract's media type and headers.
            operation.Responses ??= new OpenApiResponses();
            var problemSchema = new OpenApiSchemaReference("ProblemDetails", document);
            OpenApiResponse Problem(string description) => new()
            {
                Description = description,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    [Problems.ContentType] = new() { Schema = problemSchema },
                },
            };

            if (operation.Responses.TryGetValue("200", out var ok) && ok is OpenApiResponse okResponse)
            {
                okResponse.Headers ??= new Dictionary<string, IOpenApiHeader>();
                okResponse.Headers["Cache-Control"] = AuthContract.NoStoreHeader();
                if (operation.OperationId == CatalogEndpoints.GetVariantById)
                {
                    okResponse.Headers["ETag"] = new OpenApiHeader { Schema = StockContract.Str(pattern: "^\"[!#-~]{1,128}\"$") }; // 0.5.2: variant-wide ETag
                }
            }

            operation.Responses["400"] = Problem("Invalid path or query parameter.");
            var unauthenticated = Problem("No valid session cookie or bearer token. Never a redirect.");
            unauthenticated.Headers = new Dictionary<string, IOpenApiHeader>
            {
                ["WWW-Authenticate"] = new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } },
            };
            operation.Responses["401"] = unauthenticated;
            operation.Responses["403"] = Problem("Authenticated but lacking Catalog.Read. Never a redirect.");
            if (operation.OperationId is CatalogEndpoints.GetVariantById or CatalogEndpoints.ListVariantShelfAssignments)
            {
                operation.Responses["404"] = Problem("No variant with this VariantId exists.");
            }

            operation.Responses["default"] = Problem("Unknown route (404 NOT_FOUND), wrong method (405 METHOD_NOT_ALLOWED) or unexpected failure (500 INTERNAL_ERROR).");
        }

        private static OpenApiParameter PageParam() => new()
        {
            Name = "page",
            In = ParameterLocation.Query,
            Required = false,
            Schema = new OpenApiSchema
            {
                Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "2147483647", Default = JsonValue.Create(1),
            },
        };

        private static OpenApiParameter PageSizeParam() => new()
        {
            Name = "pageSize",
            In = ParameterLocation.Query,
            Required = false,
            Schema = new OpenApiSchema
            {
                Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1", Maximum = "100", Default = JsonValue.Create(25),
            },
        };

        private static OpenApiParameter IdParam(string name) => new()
        {
            Name = name,
            In = ParameterLocation.Query,
            Required = false,
            Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Minimum = "1" },
        };

        private static OpenApiParameter SortParam(OpenApiDocument document, string schemaName, string defaultValue, string[] fields)
        {
            var values = new List<JsonNode>();
            foreach (var f in fields)
            {
                values.Add(JsonValue.Create(f)!);
                values.Add(JsonValue.Create("-" + f)!);
            }

            document.Components!.Schemas![schemaName] = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum = values,
                Default = JsonValue.Create(defaultValue),
            };
            return new OpenApiParameter
            {
                Name = "sort",
                In = ParameterLocation.Query,
                Required = false,
                Schema = new OpenApiSchemaReference(schemaName, document),
            };
        }
    }
}
