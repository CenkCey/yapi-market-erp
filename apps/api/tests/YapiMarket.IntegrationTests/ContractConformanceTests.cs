using System.Net;
using System.Text.Json.Nodes;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-034: the runtime-generated OpenAPI document must be semantically equal to the approved docs/contracts/openapi.yaml.</summary>
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class ContractConformanceTests(ApiFixture fx)
{
    public static string FindContractPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                var path = Path.Combine(dir.FullName, "docs", "contracts", "openapi.yaml");
                return File.Exists(path)
                    ? path
                    : throw new FileNotFoundException("Contract not found next to global.json: " + path);
            }
        }

        throw new FileNotFoundException("global.json not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public async Task Runtime_openapi_document_is_semantically_equal_to_the_approved_contract()
    {
        var contract = await OpenApiSemantics.LoadAsync(await File.ReadAllTextAsync(FindContractPath()), "yaml");

        var response = await ApiFixture.NewClient(fx.DevFactory).GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var runtime = await OpenApiSemantics.LoadAsync(await response.Content.ReadAsStringAsync(), "json");

        // Sanity: the facts really cover the contract (guards against an empty comparison passing).
        var facts = OpenApiSemantics.Collect(contract);
        Assert.Contains("GET /api/v1/variants/{variantId}", facts.Keys);
        Assert.True(facts.Count > 300, "contract facts: " + facts.Count);
        Assert.Contains("POST /api/v1/opening-balances/{openingBalanceId}/post response[503]", facts.Keys);
        Assert.Equal("9007199254740991", facts["POST /api/v1/opening-balances/{openingBalanceId}/post param[path:openingBalanceId].schema.maximum"]);

        var diffs = OpenApiSemantics.Diff(contract, runtime).ToList();
        Assert.True(diffs.Count == 0, $"{diffs.Count} difference(s) between contract and runtime:{Environment.NewLine}"
            + string.Join(Environment.NewLine, diffs));

        // Contract 0.5.1 (ADR-046): the version (not part of the semantic facts), and proof that the comparison really sees the additions.
        Assert.Equal("0.5.23", contract["info"]!["version"]!.GetValue<string>());
        Assert.Equal("0.5.23", runtime["info"]!["version"]!.GetValue<string>());
        Assert.Contains("GET /api/v1/reports/sales/summary", facts.Keys); // 0.5.22 (ADR-056 S1)
        Assert.Contains("GET /api/v1/reports/sales/top-variants", facts.Keys);
        Assert.Contains("GET /api/v1/reports/sales/by-group", facts.Keys);
        Assert.Contains("GET /api/v1/reports/shelf-cover", facts.Keys);
        Assert.Contains("Reports.View", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        Assert.Contains("POST /api/v1/users/{userId}/reset-password", facts.Keys); // 0.5.21 (ADR-055 S2)
        Assert.Contains("POST /api/v1/auth/password", facts.Keys);
        Assert.Contains("PUT /api/v1/users/{userId}/roles response[409]", facts.Keys);
        Assert.Contains("mustChangePassword", facts["GET /api/v1/auth/me response[200] content[application/json].schema.required"].Split(','));
        Assert.Contains("GET /api/v1/audit-events", facts.Keys); // 0.5.20 (ADR-055 S1)
        Assert.Contains("Audit.View", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        Assert.Contains("PUT /api/v1/purchase-orders/{purchaseOrderId}/shipment", facts.Keys); // 0.5.16 (S5a)
        Assert.Contains("GET /api/v1/dashboard/summary", facts.Keys); // 0.5.17 (S5b)
        // Contract 0.5.15 (ADR-050 S4): the goods receipt operation, and GoodsReceipt.Confirm are really compared.
        Assert.Contains("POST /api/v1/purchase-orders/{purchaseOrderId}/receipts", facts.Keys);
        Assert.Contains("GoodsReceipt.Confirm", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        // Contract 0.5.14 (ADR-050 S3): the purchase order operations and PO.CloseShort are really compared.
        Assert.Contains("POST /api/v1/purchase-orders", facts.Keys);
        Assert.Contains("POST /api/v1/purchase-orders/{purchaseOrderId}/close", facts.Keys);
        Assert.Contains("GET /api/v1/purchase-orders/{purchaseOrderId}", facts.Keys);
        Assert.Contains("PO.CloseShort", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        // Contract 0.5.13 (ADR-050 S2): the procurement operations, the new permission and the new enum values are really compared.
        Assert.Contains("GET /api/v1/procurement-requests", facts.Keys);
        Assert.Contains("PUT /api/v1/procurement-requests/{procurementRequestId}/supplier", facts.Keys);
        Assert.Contains("POST /api/v1/procurement-requests/{procurementRequestId}/reject", facts.Keys);
        Assert.Contains("Procurement.Approve", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        // Contract 0.5.12 (ADR-050 S1): the supplier operations are really compared.
        Assert.Contains("PUT /api/v1/variants/{variantId}/suppliers", facts.Keys);
        Assert.Contains("GET /api/v1/suppliers", facts.Keys);
        Assert.Contains("POST /api/v1/suppliers/{supplierId}/deactivate", facts.Keys);
        Assert.Contains("Supplier.Manage", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        // Contract 0.5.5 (ADR-047 S4): the shelf operations are really compared.
        Assert.Contains("PUT /api/v1/variants/{variantId}/shelf-assignment", facts.Keys);
        Assert.Contains("PUT /api/v1/variants/{variantId}/stock-policy", facts.Keys);
        Assert.Contains("GET /api/v1/shelves", facts.Keys);
        Assert.Contains("POST /api/v1/shelves/{shelfId}/deactivate", facts.Keys);
        // Contract 0.5.2 (ADR-047 S1): the catalog writes and the ETag on getVariantById are really compared.
        // Contract 0.5.4 (ADR-047 S3): replaceVariantAttributes is really compared.
        Assert.Contains("PUT /api/v1/variants/{variantId}/attributes", facts.Keys);
        Assert.Contains("PUT /api/v1/variants/{variantId}", facts.Keys);
        Assert.Contains("POST /api/v1/product-families/{productFamilyId}/variants response[201] header[location]", facts.Keys);
        Assert.Contains("GET /api/v1/variants/{variantId} response[200] header[etag]", facts.Keys);
        Assert.Contains("etag", facts["GET /api/v1/brands response[200] content[application/json].schema.items[].required"].Split(','));
        Assert.Contains("Catalog.Manage", facts["GET /api/v1/auth/me response[200] content[application/json].schema.permissions[].enum"].Split('|'));
        Assert.Contains("unit", facts["GET /api/v1/stock/movements response[200] content[application/json].schema.items[].required"].Split(','));
        var lineRequired = facts.Single(kv => kv.Key.StartsWith("GET /api/v1/opening-balances/{openingBalanceId} response[200]", StringComparison.Ordinal)
            && kv.Key.EndsWith(".lines[].required", StringComparison.Ordinal)).Value.Split(',');
        Assert.Contains("unit", lineRequired);
        Assert.Contains("isActive", lineRequired);
        var conflictFacts = facts.Where(kv => kv.Key.StartsWith("POST /api/v1/opening-balances/{openingBalanceId}/post response[409]", StringComparison.Ordinal)
            && kv.Key.Contains(".allOf[", StringComparison.Ordinal)).Select(kv => kv.Value).ToList();
        Assert.Equal(2, conflictFacts.Count);
        Assert.Contains(conflictFacts, f => f.Contains("conflicts.maxItems=1000", StringComparison.Ordinal) && f.Contains("location.enum=SHELF_AREA|WAREHOUSE", StringComparison.Ordinal));
        // the generic ProblemDetails schema stays the body of every other error response, with no `conflicts`
        Assert.Equal("code,detail,errors,instance,status,title,traceId,type", facts["GET /api/v1/stock/balances response[400] content[application/problem+json].schema.properties"]);
    }
}

/// <summary>Proves the comparer itself: nullable forms are equivalent, real differences are reported with a path. No database needed.</summary>
public class OpenApiSemanticsSelfTests
{
    private const string Base = """
        {"openapi":"3.1.0","info":{"title":"t","version":"1"},"paths":{"/x":{"get":{"operationId":"getX","parameters":[
          {"name":"id","in":"query","schema":{"type":"integer","format":"int32","minimum":1}}],
          "responses":{"200":{"description":"d","content":{"application/json":{"schema":{"$ref":"#/components/schemas/A"}}}}}}}},
         "components":{"schemas":{"A":{"type":"object","required":["n"],"properties":{
           "n":{"type":"string","minLength":1,"maxLength":5},"b":{"oneOf":[{"$ref":"#/components/schemas/B"},{"type":"null"}]}}},
           "B":{"type":"object","properties":{"v":{"type":"integer"}}}}}}
        """;

    private static async Task<IReadOnlyList<string>> DiffAsync(string a, string b) =>
        OpenApiSemantics.Diff(await OpenApiSemantics.LoadAsync(a, "json"), await OpenApiSemantics.LoadAsync(b, "json"));

    [Fact]
    public async Task Identical_documents_have_no_differences() => Assert.Empty(await DiffAsync(Base, Base));

    [Fact]
    public async Task Nullable_forms_and_oneOf_order_are_equivalent()
    {
        var variant = Base.Replace("""{"oneOf":[{"$ref":"#/components/schemas/B"},{"type":"null"}]}""",
            """{"oneOf":[{"type":"null"},{"$ref":"#/components/schemas/B"}]}""");
        Assert.Empty(await DiffAsync(Base, variant));
        var typeArray = Base.Replace("""{"type":"string","minLength":1,"maxLength":5}""", """{"type":["string","null"],"minLength":1,"maxLength":5}""");
        var diffs = await DiffAsync(Base, typeArray);
        Assert.Single(diffs); // only n's nullability differs
        Assert.Contains(".n.nullable", diffs[0]);
    }

    [Fact]
    public async Task AllOf_members_are_compared_in_any_order_and_a_changed_member_is_reported()
    {
        const string withAllOf = """
            {"openapi":"3.1.0","info":{"title":"t","version":"1"},"paths":{"/x":{"get":{"operationId":"getX",
              "responses":{"409":{"description":"d","content":{"application/problem+json":{"schema":{"allOf":[
                {"$ref":"#/components/schemas/B"},{"type":"object","properties":{"c":{"type":"array","maxItems":1000,"items":{"type":"string"}}}}]}}}}}}}},
             "components":{"schemas":{"B":{"type":"object","properties":{"v":{"type":"integer"}}}}}}
            """;
        var reordered = withAllOf.Replace("""{"$ref":"#/components/schemas/B"},{"type":"object","properties":{"c":{"type":"array","maxItems":1000,"items":{"type":"string"}}}}""",
            """{"type":"object","properties":{"c":{"type":"array","maxItems":1000,"items":{"type":"string"}}}},{"$ref":"#/components/schemas/B"}""");

        Assert.Empty(await DiffAsync(withAllOf, reordered));
        Assert.NotEmpty(await DiffAsync(withAllOf, withAllOf.Replace("\"maxItems\":1000", "\"maxItems\":999")));
        Assert.NotEmpty(await DiffAsync(withAllOf, withAllOf.Replace("\"v\":{\"type\":\"integer\"}", "\"w\":{\"type\":\"integer\"}")));
    }

    [Fact]
    public async Task Descriptions_and_extensions_are_ignored()
    {
        var variant = Base.Replace("\"operationId\":\"getX\"", "\"operationId\":\"getX\",\"summary\":\"s\",\"x-foo\":1");
        Assert.Empty(await DiffAsync(Base, variant));
    }

    private const string Secured = """
        {"openapi":"3.1.0","info":{"title":"t","version":"1"},"security":[{"cookieAuth":[]}],
         "paths":{"/x":{"post":{"operationId":"postX",SECURITY"requestBody":{"required":true,"content":{"application/json":{"schema":{"type":"object","additionalProperties":false,"properties":{"a":{"type":"string","const":"v"}}}}}},
          "responses":{"204":{"description":"d","headers":{"Cache-Control":{"schema":{"type":"string","const":"no-store"}}}}}}}},
         "components":{"securitySchemes":{"cookieAuth":{"type":"apiKey","in":"cookie","name":"c"}}}}
        """;

    private static string WithSecurity(string security) => Secured.Replace("SECURITY", security);

    [Fact]
    public async Task Effective_operation_security_distinguishes_anonymous_from_inherited()
    {
        var inherited = WithSecurity("");
        var anonymous = WithSecurity("\"security\":[],");
        var explicitSame = WithSecurity("\"security\":[{\"cookieAuth\":[]}],");

        Assert.Empty(await DiffAsync(inherited, explicitSame)); // missing = root requirement
        var diffs = await DiffAsync(inherited, anonymous);
        Assert.Contains(diffs, d => d.Contains("POST /x security"));
        Assert.Empty(await DiffAsync(anonymous, anonymous));
    }

    [Theory]
    [InlineData("\"const\":\"no-store\"", "\"const\":\"no-cache\"", "const")]
    [InlineData("\"const\":\"v\"", "\"const\":\"w\"", "const")]
    [InlineData("\"additionalProperties\":false", "\"additionalProperties\":true", "additionalProperties")]
    [InlineData("\"required\":true", "\"required\":false", "requestBody")]
    public async Task Const_additional_properties_and_request_body_differences_are_reported(string from, string to, string fragment)
    {
        var baseline = WithSecurity("");
        var diffs = await DiffAsync(baseline, baseline.Replace(from, to));
        Assert.NotEmpty(diffs);
        Assert.Contains(diffs, d => d.Contains(fragment));
    }

    [Theory]
    [InlineData("\"maxLength\":5", "\"maxLength\":6", "maxLength")]
    [InlineData("\"minimum\":1", "\"minimum\":0", "minimum")]
    [InlineData("\"required\":[\"n\"]", "\"required\":[]", "required")]
    [InlineData("\"format\":\"int32\"", "\"format\":\"int64\"", "format")]
    [InlineData("\"operationId\":\"getX\"", "\"operationId\":\"getY\"", "operationId")]
    [InlineData("\"in\":\"query\"", "\"in\":\"header\"", "param")]
    [InlineData("\"200\"", "\"201\"", "response")]
    [InlineData("application/json", "application/xml", "content")]
    public async Task Real_differences_are_reported_with_a_location(string from, string to, string expectedFragment)
    {
        var diffs = await DiffAsync(Base, Base.Replace(from, to));
        Assert.NotEmpty(diffs);
        Assert.Contains(diffs, d => d.Contains(expectedFragment));
    }
}
