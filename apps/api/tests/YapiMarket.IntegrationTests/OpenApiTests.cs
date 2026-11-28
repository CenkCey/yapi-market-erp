using System.Net;
using System.Text.Json;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class OpenApiTests(ApiFixture fx)
{
    private async Task<JsonElement> DocAsync()
    {
        var client = ApiFixture.NewClient(fx.DevFactory);
        var response = await client.GetAsync("/openapi/v1.json"); // anonymous, Development only
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static JsonElement Resolve(JsonElement doc, JsonElement node)
    {
        while (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("$ref", out var r))
        {
            var path = r.GetString()!.TrimStart('#', '/').Split('/');
            node = doc;
            foreach (var p in path) node = node.GetProperty(p);
        }

        return node;
    }

    private static JsonElement Operation(JsonElement doc, string path) => doc.GetProperty("paths").GetProperty(path).GetProperty("get");

    [Fact]
    public async Task Operation_ids_and_methods_match_the_contract()
    {
        var doc = await DocAsync();
        var expected = new Dictionary<string, (string Method, string Id)[]>
        {
            ["/api/v1/variants/{variantId}"] = [("get", "getVariantById"), ("put", "updateVariant")],
            ["/api/v1/variants/{variantId}/activate"] = [("post", "activateVariant")],
            ["/api/v1/variants/{variantId}/deactivate"] = [("post", "deactivateVariant")],
            ["/api/v1/variants/{variantId}/attributes"] = [("put", "replaceVariantAttributes")],
            ["/api/v1/variants/{variantId}/shelf-assignment"] = [("put", "replaceVariantShelfAssignment")],
            ["/api/v1/variants/{variantId}/shelf-assignments"] = [("get", "listVariantShelfAssignments")],
            ["/api/v1/variants/{variantId}/stock-policy"] = [("put", "replaceVariantStockPolicy")],
            ["/api/v1/shelves"] = [("get", "listShelves"), ("post", "createShelf")],
            ["/api/v1/shelves/{shelfId}"] = [("put", "updateShelf")],
            ["/api/v1/shelves/{shelfId}/deactivate"] = [("post", "deactivateShelf")],
            ["/api/v1/product-families"] = [("post", "createProductFamily")],
            ["/api/v1/product-families/{productFamilyId}"] = [("get", "getProductFamilyById"), ("put", "updateProductFamily")],
            ["/api/v1/product-families/{productFamilyId}/variants"] = [("post", "createVariant")],
            ["/api/v1/brands/{brandId}"] = [("put", "updateBrand")],
            ["/api/v1/variants"] = [("get", "listVariants")],
            ["/api/v1/categories"] = [("get", "listCategories"), ("post", "createCategory")],
            ["/api/v1/categories/{categoryId}"] = [("get", "getCategoryById"), ("put", "updateCategory")],
            ["/api/v1/categories/{categoryId}/attributes"] = [("post", "createAttributeDefinition")],
            ["/api/v1/attribute-definitions/{attributeDefinitionId}"] = [("put", "updateAttributeDefinition")],
            ["/api/v1/attribute-definitions/{attributeDefinitionId}/options"] = [("put", "replaceAttributeOptions")],
            ["/api/v1/brands"] = [("get", "listBrands"), ("post", "createBrand")],
            ["/api/v1/units"] = [("get", "listUnits")],
            ["/api/v1/suppliers"] = [("get", "listSuppliers"), ("post", "createSupplier")],
            ["/api/v1/suppliers/{supplierId}"] = [("get", "getSupplierById"), ("put", "updateSupplier")],
            ["/api/v1/suppliers/{supplierId}/deactivate"] = [("post", "deactivateSupplier")],
            ["/api/v1/variants/{variantId}/suppliers"] = [("get", "listVariantSuppliers"), ("put", "replaceVariantSuppliers")],
            ["/api/v1/auth/csrf"] = [("get", "getCsrfToken")],
            ["/api/v1/auth/login"] = [("post", "login")],
            ["/api/v1/auth/logout"] = [("post", "logout")],
            ["/api/v1/auth/token"] = [("post", "issueToken")],
            ["/api/v1/auth/token/refresh"] = [("post", "refreshToken")],
            ["/api/v1/auth/token/revoke"] = [("post", "revokeToken")],
            ["/api/v1/auth/me"] = [("get", "getCurrentUser")],
            ["/api/v1/auth/password"] = [("post", "changeOwnPassword")],
            ["/api/v1/users"] = [("get", "listUsers"), ("post", "createUser")],
            ["/api/v1/users/{userId}"] = [("get", "getUser"), ("put", "updateUser")],
            ["/api/v1/users/{userId}/roles"] = [("put", "replaceUserRoles")],
            ["/api/v1/users/{userId}/deactivate"] = [("post", "deactivateUser")],
            ["/api/v1/users/{userId}/reactivate"] = [("post", "reactivateUser")],
            ["/api/v1/users/{userId}/reset-password"] = [("post", "resetUserPassword")],
            ["/api/v1/users/{userId}/revoke-sessions"] = [("post", "revokeUserSessions")],
            ["/api/v1/support-requests"] = [("get", "listSupportRequests"), ("post", "createSupportRequest")],
            ["/api/v1/support-requests/{supportRequestId}"] = [("get", "getSupportRequest")],
            ["/api/v1/support-requests/{supportRequestId}/messages"] = [("post", "addSupportMessage")],
            ["/api/v1/support-requests/{supportRequestId}/close"] = [("post", "closeSupportRequest")],
            ["/api/v1/support-actions"] = [("get", "listSupportActions")],
            ["/api/v1/stock/balances"] = [("get", "getStockBalances")],
            ["/api/v1/stock/movements"] = [("get", "getStockMovements")],
            ["/api/v1/opening-balances"] = [("get", "listOpeningBalances"), ("post", "createOpeningBalance")],
            ["/api/v1/opening-balances/{openingBalanceId}"] = [("get", "getOpeningBalance")],
            ["/api/v1/opening-balances/{openingBalanceId}/lines"] = [("put", "replaceOpeningBalanceLines")],
            ["/api/v1/opening-balances/{openingBalanceId}/post"] = [("post", "postOpeningBalance")],
            ["/api/v1/opening-balances/{openingBalanceId}/cancel"] = [("post", "cancelOpeningBalance")],
            ["/api/v1/sales"] = [("get", "listSales"), ("post", "createSale")],
            ["/api/v1/sales/{saleId}"] = [("get", "getSale")],
            ["/api/v1/sales/{saleId}/cancel"] = [("post", "cancelSale")],
            ["/api/v1/stock-counts"] = [("get", "listStockCounts"), ("post", "createStockCount")],
            ["/api/v1/stock-counts/{stockCountId}"] = [("get", "getStockCount")],
            ["/api/v1/stock-counts/{stockCountId}/approve"] = [("post", "approveStockCount")],
            ["/api/v1/stock-counts/{stockCountId}/reject"] = [("post", "rejectStockCount")],
            ["/api/v1/stock-counts/{stockCountId}/cancel"] = [("post", "cancelStockCount")],
            ["/api/v1/replenishment-requests"] = [("get", "listReplenishmentRequests")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}"] = [("get", "getReplenishmentRequest")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}/quantity"] = [("put", "changeReplenishmentQuantity")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}/cancel"] = [("post", "cancelReplenishmentRequest")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}/prepare"] = [("post", "prepareReplenishmentRequest")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}/hold"] = [("post", "holdReplenishmentRequest")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}/shipments"] = [("post", "createReplenishmentShipment")],
            ["/api/v1/replenishment-requests/{replenishmentRequestId}/cancel-remainder"] = [("post", "cancelReplenishmentRemainder")],
            ["/api/v1/procurement-requests"] = [("get", "listProcurementRequests")],
            ["/api/v1/procurement-requests/{procurementRequestId}"] = [("get", "getProcurementRequest")],
            ["/api/v1/procurement-requests/{procurementRequestId}/quantity"] = [("put", "changeProcurementQuantity")],
            ["/api/v1/procurement-requests/{procurementRequestId}/supplier"] = [("put", "changeProcurementSupplier")],
            ["/api/v1/procurement-requests/{procurementRequestId}/reject"] = [("post", "rejectProcurementRequest")],
            ["/api/v1/purchase-orders"] = [("get", "listPurchaseOrders"), ("post", "createPurchaseOrder")],
            ["/api/v1/purchase-orders/{purchaseOrderId}"] = [("get", "getPurchaseOrder")],
            ["/api/v1/purchase-orders/{purchaseOrderId}/close"] = [("post", "closePurchaseOrder")],
            ["/api/v1/purchase-orders/{purchaseOrderId}/receipts"] = [("post", "createGoodsReceipt")],
            ["/api/v1/purchase-orders/{purchaseOrderId}/shipment"] = [("put", "setPurchaseOrderShipment")],
            ["/api/v1/dashboard/summary"] = [("get", "getDashboardSummary")],
            ["/api/v1/reports/sales/summary"] = [("get", "getSalesSummaryReport")],
            ["/api/v1/reports/sales/top-variants"] = [("get", "getTopVariantsReport")],
            ["/api/v1/reports/sales/by-group"] = [("get", "getSalesByGroupReport")],
            ["/api/v1/reports/shelf-cover"] = [("get", "getShelfCoverReport")],
            ["/api/v1/audit-events"] = [("get", "listAuditEvents")],
            ["/api/v1/replenishment-shipments"] = [("get", "listReplenishmentShipments")],
            ["/api/v1/replenishment-shipments/{replenishmentShipmentId}"] = [("get", "getReplenishmentShipment")],
            ["/api/v1/replenishment-shipments/{replenishmentShipmentId}/receive"] = [("post", "receiveReplenishmentShipment")],
            ["/api/v1/replenishment-shipments/{replenishmentShipmentId}/resolve"] = [("post", "resolveReplenishmentShipment")],
        };
        var paths = doc.GetProperty("paths");
        Assert.Equal(expected.Keys.Order(), paths.EnumerateObject().Select(p => p.Name).Order());
        foreach (var (path, operations) in expected)
        {
            var item = paths.GetProperty(path);
            Assert.Equal(operations.Select(o => o.Method).Order(), item.EnumerateObject().Select(p => p.Name).Order());
            foreach (var (method, id) in operations)
            {
                Assert.Equal(id, item.GetProperty(method).GetProperty("operationId").GetString());
            }
        }
    }

    [Fact]
    public async Task VariantId_path_parameter_is_int32_1_to_max_even_though_bound_as_string()
    {
        var doc = await DocAsync();
        var p = Operation(doc, "/api/v1/variants/{variantId}").GetProperty("parameters").EnumerateArray().Single();
        Assert.Equal("variantId", p.GetProperty("name").GetString());
        Assert.Equal("path", p.GetProperty("in").GetString());
        Assert.True(p.GetProperty("required").GetBoolean());
        var schema = Resolve(doc, p.GetProperty("schema"));
        Assert.Equal("integer", schema.GetProperty("type").GetString());
        Assert.Equal("int32", schema.GetProperty("format").GetString());
        Assert.Equal(1, schema.GetProperty("minimum").GetInt64());
        Assert.Equal(2147483647, schema.GetProperty("maximum").GetInt64());
    }

    [Fact]
    public async Task List_parameters_have_contract_types_and_bounds()
    {
        var doc = await DocAsync();
        var ps = Operation(doc, "/api/v1/variants").GetProperty("parameters").EnumerateArray()
            .ToDictionary(p => p.GetProperty("name").GetString()!);
        Assert.Equal(["brandId", "categoryId", "isActive", "page", "pageSize", "productFamilyId", "sort"], ps.Keys.Order());
        Assert.All(ps.Values, p => Assert.Equal("query", p.GetProperty("in").GetString()));
        Assert.All(ps.Values, p => Assert.False(p.TryGetProperty("required", out var r) && r.GetBoolean()));

        var page = ps["page"].GetProperty("schema");
        Assert.Equal((1, 2147483647L, 1), (page.GetProperty("minimum").GetInt32(), page.GetProperty("maximum").GetInt64(), page.GetProperty("default").GetInt32()));
        var size = ps["pageSize"].GetProperty("schema");
        Assert.Equal((1, 100, 25), (size.GetProperty("minimum").GetInt32(), size.GetProperty("maximum").GetInt32(), size.GetProperty("default").GetInt32()));
        foreach (var name in new[] { "categoryId", "brandId", "productFamilyId" })
        {
            var s = ps[name].GetProperty("schema");
            Assert.Equal("integer", s.GetProperty("type").GetString());
            Assert.Equal("int32", s.GetProperty("format").GetString());
            Assert.Equal(1, s.GetProperty("minimum").GetInt32());
        }

        Assert.Equal("boolean", ps["isActive"].GetProperty("schema").GetProperty("type").GetString());
        var sort = Resolve(doc, ps["sort"].GetProperty("schema"));
        Assert.Equal(
            ["-productFamilyName", "-salesPrice", "-sku", "-variantId", "productFamilyName", "salesPrice", "sku", "variantId"],
            sort.GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("variantId", sort.GetProperty("default").GetString());
    }

    [Theory]
    [InlineData("/api/v1/categories", "name", new[] { "name", "-name", "categoryId", "-categoryId" })]
    [InlineData("/api/v1/brands", "name", new[] { "name", "-name", "brandId", "-brandId" })]
    [InlineData("/api/v1/units", "code", new[] { "code", "-code", "name", "-name", "unitId", "-unitId" })]
    public async Task Option_list_sort_enums_and_defaults(string path, string defaultSort, string[] values)
    {
        var doc = await DocAsync();
        var ps = Operation(doc, path).GetProperty("parameters").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        Assert.Equal(["page", "pageSize", "sort"], ps.Keys.Order());
        var sort = Resolve(doc, ps["sort"].GetProperty("schema"));
        Assert.Equal(values.Order(StringComparer.Ordinal), sort.GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal(defaultSort, sort.GetProperty("default").GetString());
    }

    [Fact]
    public async Task Responses_security_and_media_types_match_the_contract()
    {
        var doc = await DocAsync();
        foreach (var (path, expectNotFound) in new[]
                 {
                     ("/api/v1/variants/{variantId}", true), ("/api/v1/variants", false), ("/api/v1/categories", false),
                     ("/api/v1/brands", false), ("/api/v1/units", false),
                 })
        {
            var op = Operation(doc, path);
            var responses = op.GetProperty("responses");
            var codes = responses.EnumerateObject().Select(r => r.Name).Order().ToArray();
            Assert.Equal(expectNotFound ? ["200", "400", "401", "403", "404", "default"] : ["200", "400", "401", "403", "default"], codes);

            Assert.True(responses.GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
            Assert.True(responses.GetProperty("200").GetProperty("headers").TryGetProperty("Cache-Control", out _));
            foreach (var code in codes.Where(c => c != "200"))
            {
                var content = responses.GetProperty(code).GetProperty("content");
                Assert.Equal(["application/problem+json"], content.EnumerateObject().Select(c => c.Name).ToArray());
            }

            Assert.True(responses.GetProperty("401").GetProperty("headers").TryGetProperty("WWW-Authenticate", out _));

            var schemes = op.GetProperty("security").EnumerateArray().Select(s => s.EnumerateObject().Single().Name).Order().ToArray();
            Assert.Equal(["bearerAuth", "cookieAuth"], schemes);
            Assert.Equal("Catalog.Read", op.GetProperty("x-required-permission").GetString());
        }

        var components = doc.GetProperty("components");
        var cookie = components.GetProperty("securitySchemes").GetProperty("cookieAuth");
        Assert.Equal(("apiKey", "cookie"), (cookie.GetProperty("type").GetString(), cookie.GetProperty("in").GetString()));
        var bearer = components.GetProperty("securitySchemes").GetProperty("bearerAuth");
        Assert.Equal(("http", "bearer"), (bearer.GetProperty("type").GetString(), bearer.GetProperty("scheme").GetString()));
    }

    [Fact]
    public async Task Schemas_money_amount_nullable_brand_and_page_shapes()
    {
        var doc = await DocAsync();
        var schemas = doc.GetProperty("components").GetProperty("schemas");

        var money = schemas.GetProperty("MoneyAmount");
        Assert.Equal("string", money.GetProperty("type").GetString());
        Assert.Equal(@"^(0|[1-9][0-9]{0,15})\.[0-9]{2}$", money.GetProperty("pattern").GetString());

        foreach (var name in new[] { "ProductVariantDetail", "ProductVariantListItem" })
        {
            var props = schemas.GetProperty(name).GetProperty("properties");
            Assert.Equal("#/components/schemas/MoneyAmount", props.GetProperty("salesPrice").GetProperty("$ref").GetString());
            var required = schemas.GetProperty(name).GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray();
            Assert.Equal(name == "ProductVariantDetail" ? ["attributeValues", "isActive", "productFamily", "salesPrice", "shelfAssignment", "sku", "stock", "stockPolicy", "unit", "variantId"] : ["isActive", "productFamily", "salesPrice", "sku", "unit", "variantId"], required);
        }

        // brand is required-as-key and nullable: oneOf [null, BrandSummary] (or equivalent)
        var family = schemas.GetProperty("ProductFamilySummary");
        Assert.Contains(family.GetProperty("required").EnumerateArray(), e => e.GetString() == "brand");
        var brandText = family.GetProperty("properties").GetProperty("brand").ToString();
        Assert.Contains("null", brandText);
        Assert.Contains("BrandSummary", brandText);

        foreach (var page in new[] { "ProductVariantPage", "CategoryPage", "BrandPage", "UnitPage" })
        {
            var s = schemas.GetProperty(page);
            Assert.Equal(["items", "page", "pageSize", "totalCount"],
                s.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray());
        }

        var problem = schemas.GetProperty("ProblemDetails").GetProperty("properties");
        foreach (var p in new[] { "type", "title", "status", "detail", "instance", "traceId", "code", "errors" })
        {
            Assert.True(problem.TryGetProperty(p, out _), p);
        }
    }
}
