using System.Net;
using System.Text.Json;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class ListTests(ApiFixture fx)
{
    private HttpClient Client() => fx.ClientWithBearer("Sales");

    private async Task<JsonElement> GetOkAsync(string url)
    {
        var response = await Client().GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        return (await ApiFixture.JsonAsync(response)).RootElement.Clone();
    }

    private static int[] VariantIds(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("variantId").GetInt32()).ToArray();

    [Fact]
    public async Task Variant_list_defaults()
    {
        var page = await GetOkAsync("/api/v1/variants");
        Assert.Equal(8, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(25, page.GetProperty("pageSize").GetInt32());
        var ids = VariantIds(page);
        Assert.Equal(8, ids.Length);
        Assert.Equal(ids.Order().ToArray(), ids); // default variantId ascending
        Assert.Contains(page.GetProperty("items").EnumerateArray(), i => !i.GetProperty("isActive").GetBoolean()); // both statuses
        var first = page.GetProperty("items")[0];
        Assert.Equal(JsonValueKind.String, first.GetProperty("salesPrice").ValueKind);
        Assert.Equal(JsonValueKind.Object, first.GetProperty("unit").ValueKind);
        Assert.True(first.GetProperty("productFamily").TryGetProperty("brand", out _));
    }

    [Fact]
    public async Task Variant_paging()
    {
        var p1 = await GetOkAsync("/api/v1/variants?page=1&pageSize=3");
        var p3 = await GetOkAsync("/api/v1/variants?page=3&pageSize=3");
        Assert.Equal(3, VariantIds(p1).Length);
        Assert.Equal(2, VariantIds(p3).Length);
        Assert.Equal(8, p3.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, p3.GetProperty("page").GetInt32());
        Assert.Equal(3, p3.GetProperty("pageSize").GetInt32());
    }

    [Theory]
    [InlineData("page=2147483647&pageSize=100")]
    [InlineData("page=2147483647&pageSize=1")]
    [InlineData("page=5")]
    public async Task Page_beyond_last_is_200_empty_with_real_total(string query)
    {
        var page = await GetOkAsync("/api/v1/variants?" + query);
        Assert.Equal(0, page.GetProperty("items").GetArrayLength());
        Assert.Equal(8, page.GetProperty("totalCount").GetInt32());
    }

    [Theory]
    [InlineData("variantId", false)]
    [InlineData("-variantId", true)]
    [InlineData("sku", false)]
    [InlineData("-sku", true)]
    [InlineData("productFamilyName", false)]
    [InlineData("-productFamilyName", true)]
    [InlineData("salesPrice", false)]
    [InlineData("-salesPrice", true)]
    public async Task Variant_sort_whitelist_is_accepted(string sort, bool descending)
    {
        var page = await GetOkAsync("/api/v1/variants?sort=" + Uri.EscapeDataString(sort));
        var items = page.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(8, items.Length);
        if (sort.TrimStart('-') == "salesPrice")
        {
            var prices = items.Select(i => decimal.Parse(i.GetProperty("salesPrice").GetString()!, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(descending ? prices.OrderDescending().ToArray() : prices.Order().ToArray(), prices);
        }
        else if (sort.TrimStart('-') == "variantId")
        {
            var ids = VariantIds(page);
            Assert.Equal(descending ? ids.OrderDescending().ToArray() : ids.Order().ToArray(), ids);
        }
    }

    [Fact]
    public async Task Sort_by_family_name_ties_are_broken_by_variant_id_ascending()
    {
        var page = await GetOkAsync("/api/v1/variants?sort=-productFamilyName");
        var rows = page.GetProperty("items").EnumerateArray()
            .Select(i => (Family: i.GetProperty("productFamily").GetProperty("productFamilyId").GetInt32(), Id: i.GetProperty("variantId").GetInt32()))
            .ToArray();
        foreach (var group in rows.GroupBy(r => r.Family))
        {
            var ids = group.Select(g => g.Id).ToArray();
            Assert.Equal(ids.Order().ToArray(), ids);
        }
    }

    [Theory]
    [InlineData("color")]
    [InlineData("-color")]
    [InlineData("")]
    [InlineData("SKU")]
    [InlineData("variantid")]
    [InlineData("+sku")]
    [InlineData("--sku")]
    [InlineData("sku,-variantId")]
    [InlineData("name")]
    public async Task Invalid_variant_sort_is_400(string sort)
    {
        var response = await Client().GetAsync("/api/v1/variants?sort=" + Uri.EscapeDataString(sort));
        await ProblemAssert.ValidationAsync(response, "sort");
    }

    [Theory]
    [InlineData("pageSize=0", "pageSize")]
    [InlineData("pageSize=101", "pageSize")]
    [InlineData("pageSize=-1", "pageSize")]
    [InlineData("pageSize=abc", "pageSize")]
    [InlineData("pageSize=", "pageSize")]
    [InlineData("pageSize=2147483648", "pageSize")]
    [InlineData("page=0", "page")]
    [InlineData("page=-1", "page")]
    [InlineData("page=2147483648", "page")]
    [InlineData("page=abc", "page")]
    [InlineData("page=", "page")]
    [InlineData("page=1.5", "page")]
    [InlineData("categoryId=", "categoryId")]
    [InlineData("categoryId=0", "categoryId")]
    [InlineData("categoryId=abc", "categoryId")]
    [InlineData("categoryId=2147483648", "categoryId")]
    [InlineData("brandId=", "brandId")]
    [InlineData("brandId=-3", "brandId")]
    [InlineData("productFamilyId=", "productFamilyId")]
    [InlineData("productFamilyId=1e3", "productFamilyId")]
    [InlineData("isActive=", "isActive")]
    [InlineData("isActive=yes", "isActive")]
    [InlineData("isActive=1", "isActive")]
    [InlineData("isActive=0", "isActive")]
    public async Task Invalid_query_values_are_400_with_the_contract_key(string query, string key)
    {
        var response = await Client().GetAsync("/api/v1/variants?" + query);
        await ProblemAssert.ValidationAsync(response, key);
    }

    [Fact]
    public async Task Several_invalid_values_are_reported_together()
    {
        var response = await Client().GetAsync("/api/v1/variants?pageSize=0&sort=color&isActive=maybe&page=0");
        await ProblemAssert.ValidationAsync(response, "pageSize", "sort", "isActive", "page");
    }

    [Fact]
    public async Task Duplicate_scalar_parameter_is_400()
    {
        await ProblemAssert.ValidationAsync(await Client().GetAsync("/api/v1/variants?page=1&page=2"), "page");
    }

    [Theory]
    [InlineData("page=%202")]
    [InlineData("page=2%20")]
    [InlineData("page=%2B2")]
    [InlineData("page=002")]
    public async Task Tolerated_integer_forms_are_accepted(string query)
    {
        var page = await GetOkAsync("/api/v1/variants?pageSize=3&" + query);
        Assert.Equal(2, page.GetProperty("page").GetInt32());
        Assert.Equal(3, VariantIds(page).Length);
    }

    [Theory]
    [InlineData("true", 7)]
    [InlineData("TRUE", 7)]
    [InlineData("True", 7)]
    [InlineData("false", 1)]
    [InlineData("False", 1)]
    public async Task IsActive_filter_is_case_insensitive(string value, int expected)
    {
        var page = await GetOkAsync("/api/v1/variants?isActive=" + value);
        Assert.Equal(expected, page.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Filters_combine_and_nonexistent_ids_give_empty_pages()
    {
        var cimento = fx.CategoryIdsByName["Çimento"];
        var nuh = fx.BrandIdsByName["Nuh Çimento"];
        var bosch = fx.BrandIdsByName["Bosch"];

        Assert.Equal(2, (await GetOkAsync($"/api/v1/variants?categoryId={cimento}")).GetProperty("totalCount").GetInt32());
        Assert.Equal(2, (await GetOkAsync($"/api/v1/variants?brandId={nuh}&categoryId={cimento}")).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await GetOkAsync($"/api/v1/variants?brandId={bosch}&categoryId={cimento}")).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await GetOkAsync("/api/v1/variants?categoryId=999999")).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await GetOkAsync("/api/v1/variants?productFamilyId=999999")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Unknown_query_parameters_are_ignored()
    {
        var page = await GetOkAsync("/api/v1/variants?foo=bar&q=cement&pageSize=2");
        Assert.Equal(2, VariantIds(page).Length);
        Assert.Equal(8, page.GetProperty("totalCount").GetInt32());
    }

    // ---- categories / brands / units ----

    [Fact]
    public async Task Categories_shape_and_default_sort()
    {
        var page = await GetOkAsync("/api/v1/categories");
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        var items = page.GetProperty("items").EnumerateArray().ToArray();
        Assert.All(items, i =>
        {
            Assert.True(i.GetProperty("categoryId").GetInt32() >= 1);
            Assert.False(string.IsNullOrEmpty(i.GetProperty("name").GetString()));
        });
        var names = items.Select(i => i.GetProperty("name").GetString()!).ToArray();
        Assert.Equal("Agrega", names[0]); // name ascending under the DB collation
        Assert.Equal(25, page.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task Brands_shape_and_descending_sort()
    {
        var asc = await GetOkAsync("/api/v1/brands?sort=name");
        var desc = await GetOkAsync("/api/v1/brands?sort=-name");
        Assert.Equal(3, asc.GetProperty("totalCount").GetInt32());
        var a = asc.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("brandId").GetInt32()).ToArray();
        var d = desc.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("brandId").GetInt32()).ToArray();
        Assert.Equal(a.Reverse().ToArray(), d);
        var byId = await GetOkAsync("/api/v1/brands?sort=-brandId");
        var ids = byId.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("brandId").GetInt32()).ToArray();
        Assert.Equal(ids.OrderDescending().ToArray(), ids);
    }

    [Fact]
    public async Task Units_shape_and_default_sort_by_code()
    {
        var page = await GetOkAsync("/api/v1/units");
        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        var codes = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToArray();
        Assert.Equal(["BAG", "KG", "M", "PCS"], codes);
        Assert.All(page.GetProperty("items").EnumerateArray(), i =>
        {
            Assert.True(i.GetProperty("unitId").GetInt32() >= 1);
            Assert.False(string.IsNullOrEmpty(i.GetProperty("name").GetString()));
        });
    }

    [Theory]
    [InlineData("/api/v1/categories")]
    [InlineData("/api/v1/brands")]
    [InlineData("/api/v1/units")]
    public async Task Option_lists_validate_paging_and_sort(string path)
    {
        await ProblemAssert.ValidationAsync(await Client().GetAsync(path + "?pageSize=101"), "pageSize");
        await ProblemAssert.ValidationAsync(await Client().GetAsync(path + "?page=0"), "page");
        await ProblemAssert.ValidationAsync(await Client().GetAsync(path + "?sort=sku"), "sort");
        Assert.Equal(0, (await GetOkAsync(path + "?page=2147483647&pageSize=100")).GetProperty("items").GetArrayLength());
        // Parameters of other resources are unknown here and ignored, not errors.
        Assert.Equal(HttpStatusCode.OK, (await Client().GetAsync(path + "?categoryId=")).StatusCode);
    }

    [Fact]
    public async Task Unit_sort_whitelist()
    {
        foreach (var sort in new[] { "code", "-code", "name", "-name", "unitId", "-unitId" })
        {
            Assert.Equal(HttpStatusCode.OK, (await Client().GetAsync("/api/v1/units?sort=" + sort)).StatusCode);
        }

        await ProblemAssert.ValidationAsync(await Client().GetAsync("/api/v1/units?sort=salesPrice"), "sort");
    }
}
