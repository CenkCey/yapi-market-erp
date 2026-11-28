using System.Text.Json.Nodes;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

/// <summary>Proves the response-body validator itself (it must reject real violations, or the "body matches the schema" tests would pass vacuously). No database needed.</summary>
public class SchemaCheckSelfTests
{
    private const string Valid = """
        {"replenishmentRequestId":7,"variantId":3,"sku":"S-1","productFamilyName":"Cement","isActive":true,"status":"PREPARING","quantity":"20.000","initialQuantity":"20.000",
         "triggerType":"SALE","triggerReferenceId":5,"shelfQuantityAtTrigger":"3.000","shelfMinimumAtTrigger":"3.000","createdAt":"2026-11-16T10:00:00Z","cancelledAt":null,
         "cancelledBy":null,"cancelReason":null,"reserved":"20.000","shipped":"0.000","remaining":"20.000","cancelled":"0.000","preparedAt":"2026-11-16T10:05:00Z",
         "preparedBy":{"userId":"2f0a3f3e-0c3c-4b9a-9d3b-1c1f6f1a7e11","displayName":"Ayse"},"shipments":[],"mayNoLongerBeNeeded":false,
         "unit":{"unitId":1,"code":"ADET","name":"Adet","allowsFractionalQuantity":false},
         "events":[{"eventId":1,"type":"CREATED","oldQuantity":null,"newQuantity":"20.000","actor":null,"occurredAt":"2026-11-16T10:00:00Z","reason":null,"shipmentId":null}]}
        """;

    private static JsonObject Body() => JsonNode.Parse(Valid)!.AsObject();

    private static async Task<IReadOnlyList<string>> Check(JsonObject body, string schema = "ReplenishmentRequest") =>
        await SchemaCheck.ValidateAsync(schema, body.ToJsonString());

    [Fact]
    public async Task A_conforming_body_has_no_violations()
    {
        Assert.Empty(await Check(Body()));
    }

    [Fact]
    public async Task A_missing_required_member_is_reported_with_its_path()
    {
        var body = Body();
        body.Remove("mayNoLongerBeNeeded");
        body["events"]![0]!.AsObject().Remove("shipmentId");

        var errors = await Check(body);

        Assert.Contains(errors, e => e.Contains("'mayNoLongerBeNeeded'"));
        Assert.Contains(errors, e => e.Contains("$.events[0]") && e.Contains("'shipmentId'"));
    }

    [Fact]
    public async Task A_wrong_type_enum_pattern_or_nullability_is_reported()
    {
        var body = Body();
        body["status"] = "DONE"; // not in the enum
        body["quantity"] = "20"; // not a canonical Quantity
        body["variantId"] = "3"; // string instead of integer
        body["isActive"] = null; // not nullable
        body["reserved"] = 20; // number instead of string

        var errors = await Check(body);

        Assert.Contains(errors, e => e.StartsWith("$.status"));
        Assert.Contains(errors, e => e.StartsWith("$.quantity"));
        Assert.Contains(errors, e => e.StartsWith("$.variantId"));
        Assert.Contains(errors, e => e.StartsWith("$.isActive"));
        Assert.Contains(errors, e => e.StartsWith("$.reserved"));
    }

    [Fact]
    public async Task Nested_array_items_and_a_non_object_body_are_checked()
    {
        var body = Body();
        body["events"]![0]!["type"] = "NOPE";
        Assert.Contains(await Check(body), e => e.StartsWith("$.events[0].type"));

        Assert.NotEmpty(await SchemaCheck.ValidateAsync("ReplenishmentRequest", "[]"));
        Assert.Empty(await SchemaCheck.ValidateAsync("ReplenishmentRequest", Valid.Replace("\"sku\":\"S-1\"", "\"sku\":\"S-1\",\"futureMember\":1"))); // open objects tolerate unknown members
    }
}
