using System.Net;
using System.Text.Json;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class VariantByIdTests(ApiFixture fx)
{
    private HttpClient Client() => fx.ClientWithBearer("Shelf");

    [Fact]
    public async Task Active_variant_returns_200_with_contract_shape()
    {
        var id = fx.VariantIdsBySku["CIM-PC-42-50KG"];
        var response = await Client().GetAsync($"/api/v1/variants/{id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());

        var root = (await ApiFixture.JsonAsync(response)).RootElement;
        Assert.Equal(id, root.GetProperty("variantId").GetInt32());
        Assert.Equal("CIM-PC-42-50KG", root.GetProperty("sku").GetString());
        Assert.Equal(JsonValueKind.String, root.GetProperty("salesPrice").ValueKind);
        Assert.Equal("215.50", root.GetProperty("salesPrice").GetString());
        Assert.True(root.GetProperty("isActive").GetBoolean());
        Assert.Equal("BAG", root.GetProperty("unit").GetProperty("code").GetString());
        Assert.Equal("Çuval", root.GetProperty("unit").GetProperty("name").GetString());
        var family = root.GetProperty("productFamily");
        Assert.Equal("Portland Çimento", family.GetProperty("name").GetString());
        Assert.Equal("Nuh Çimento", family.GetProperty("brand").GetProperty("name").GetString());
        Assert.Equal("Çimento", family.GetProperty("category").GetProperty("name").GetString());
        Assert.True(family.GetProperty("productFamilyId").GetInt32() >= 1);
    }

    [Fact]
    public async Task Inactive_variant_is_returned_with_200()
    {
        var id = fx.VariantIdsBySku["BOY-IC-KIRIK-BEYAZ-7.5L"];
        var response = await Client().GetAsync($"/api/v1/variants/{id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = (await ApiFixture.JsonAsync(response)).RootElement;
        Assert.False(root.GetProperty("isActive").GetBoolean());
        Assert.Equal("949.25", root.GetProperty("salesPrice").GetString());
    }

    [Fact]
    public async Task Brandless_family_serializes_brand_as_explicit_null()
    {
        var id = fx.VariantIdsBySku["VDA-AHS-4X40"];
        var response = await Client().GetAsync($"/api/v1/variants/{id}");

        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"brand\":null", raw);
        var family = JsonDocument.Parse(raw).RootElement.GetProperty("productFamily");
        Assert.True(family.TryGetProperty("brand", out var brand));
        Assert.Equal(JsonValueKind.Null, brand.ValueKind);
        Assert.Equal("96.40", JsonDocument.Parse(raw).RootElement.GetProperty("salesPrice").GetString());
    }

    [Fact]
    public async Task Price_with_trailing_zero_and_small_value_keep_two_decimals()
    {
        var id = fx.VariantIdsBySku["KUM-DOKME-INSAAT"];
        var root = (await ApiFixture.JsonAsync(await Client().GetAsync($"/api/v1/variants/{id}"))).RootElement;
        Assert.Equal("1.85", root.GetProperty("salesPrice").GetString());

        var other = fx.VariantIdsBySku["BOY-IC-BEYAZ-2.5L"];
        var root2 = (await ApiFixture.JsonAsync(await Client().GetAsync($"/api/v1/variants/{other}"))).RootElement;
        Assert.Equal("389.00", root2.GetProperty("salesPrice").GetString());
    }

    [Fact]
    public async Task Unknown_variant_is_404_VARIANT_NOT_FOUND()
    {
        var response = await Client().GetAsync("/api/v1/variants/2147483647");
        var root = await ProblemAssert.ProblemAsync(response, HttpStatusCode.NotFound, "VARIANT_NOT_FOUND");
        Assert.Equal("/api/v1/variants/2147483647", root.GetProperty("instance").GetString());
        Assert.False(root.TryGetProperty("errors", out _));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("99999999999999999999")]
    [InlineData("1.5")]
    [InlineData("1e3")]
    [InlineData("+5")]
    [InlineData("%205")]
    [InlineData("5%20")]
    [InlineData("0x10")]
    [InlineData("00000000000000000000")]
    public async Task Malformed_variant_id_is_400_never_404(string raw)
    {
        var response = await Client().GetAsync("/api/v1/variants/" + raw);
        var root = await ProblemAssert.ValidationAsync(response, "variantId");
        Assert.StartsWith("/api/v1/variants/", root.GetProperty("instance").GetString());
    }

    [Fact]
    public async Task Leading_zeros_are_accepted()
    {
        var id = fx.VariantIdsBySku["CIM-PC-42-50KG"];
        var response = await Client().GetAsync($"/api/v1/variants/{id.ToString().PadLeft(12, '0')}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(id, (await ApiFixture.JsonAsync(response)).RootElement.GetProperty("variantId").GetInt32());
    }

    [Fact]
    public async Task Html_accept_header_is_ignored()
    {
        var client = Client();
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        var response = await client.GetAsync("/api/v1/variants/abc");
        await ProblemAssert.ValidationAsync(response, "variantId");
    }
}
