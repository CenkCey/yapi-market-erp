using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>Catalog slice S3 (contract 0.5.4, ADR-047) over real HTTP and LocalDB: replaceVariantAttributes, A1, A2, usage guards, concurrency.</summary>
[Trait("Category", "LocalDb")]
public class CatalogVariantAttributeApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static JsonElement Root(Reply r) => JsonDocument.Parse(r.Body).RootElement;

    private static string Unique(string p) => p + " " + Guid.NewGuid().ToString("N")[..10];

    private static string NewSku() => "S3-" + Guid.NewGuid().ToString("N")[..12];

    private static object V(int def, int? option, string? value) => new { attributeDefinitionId = def, optionId = option, value };

    private async Task<int> UnitAsync()
    {
        await using var db = fx.Db.CreateContext();
        return await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(Ct);
    }

    private sealed record Setup(int CategoryId, int FamilyId, int TextDef, int OptionDef, int OptionId, int InactiveOptionId, int VariantId, string ETag);

    private async Task<Setup> NewAsync(HttpClient manager, bool requiredText = false)
    {
        var categoryId = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = Unique("Kat") }))).GetProperty("categoryId").GetInt32();
        var text = Root(await Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{categoryId}/attributes",
            new { key = "renk", name = "Renk", type = "TEXT", isRequired = requiredText }))).GetProperty("attributeDefinitionId").GetInt32();
        var option = Root(await Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{categoryId}/attributes",
            new
            {
                key = "agirlik", name = "Agirlik", type = "OPTION", isRequired = false,
                options = new object[] { new { optionId = (int?)null, value = "25 kg", isActive = true }, new { optionId = (int?)null, value = "Eski", isActive = false } },
            })));
        var options = option.GetProperty("options").EnumerateArray().ToArray();
        var familyId = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "Aile", categoryId, brandId = (int?)null })))
            .GetProperty("productFamilyId").GetInt32();
        var created = await CreateVariantAsync(manager, familyId, requiredText ? [V(text, null, "Gri")] : null);
        Assert.Equal("201", created.Summary);
        return new Setup(categoryId, familyId, text, option.GetProperty("attributeDefinitionId").GetInt32(),
            options[0].GetProperty("optionId").GetInt32(), options[1].GetProperty("optionId").GetInt32(), Root(created).GetProperty("variantId").GetInt32(), created.ETag!);
    }

    private async Task<Reply> CreateVariantAsync(HttpClient manager, int familyId, object[]? values)
    {
        var unit = await UnitAsync();
        object body = values is null
            ? new { sku = NewSku(), unitId = unit, salesPrice = "10.00" }
            : new { sku = NewSku(), unitId = unit, salesPrice = "10.00", attributeValues = values };
        return await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{familyId}/variants", body));
    }

    private async Task<Reply> UpdateVariantAsync(HttpClient manager, int variantId, string etag, object[]? values = null)
    {
        var unit = await UnitAsync();
        object body = values is null
            ? new { sku = NewSku(), unitId = unit, salesPrice = "11.00" }
            : new { sku = NewSku(), unitId = unit, salesPrice = "11.00", attributeValues = values };
        return await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{variantId}", body, ifMatch: etag));
    }

    private static string? DefinitionTag(Reply category, int definitionId) =>
        Root(category).GetProperty("attributes").EnumerateArray().First(a => a.GetProperty("attributeDefinitionId").GetInt32() == definitionId).GetProperty("etag").GetString();

    [Fact]
    public async Task Replace_bumps_the_etag_returns_values_in_definition_order_and_getVariantById_shows_them()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var path = $"/api/v1/variants/{s.VariantId}/attributes";

        var ok = await Send(manager, Request(HttpMethod.Put, path, new { values = new[] { V(s.OptionDef, s.OptionId, null), V(s.TextDef, null, " Gri ") } }, ifMatch: s.ETag));
        Assert.Equal("200", ok.Summary);
        Assert.NotEqual(s.ETag, ok.ETag);
        var values = Root(ok).GetProperty("attributeValues").EnumerateArray().ToArray();
        Assert.Equal([s.TextDef, s.OptionDef], values.Select(v => v.GetProperty("attributeDefinitionId").GetInt32()));
        Assert.Equal("Gri", values[0].GetProperty("value").GetString());
        Assert.Equal("TEXT", values[0].GetProperty("type").GetString());
        Assert.Equal("25 kg", values[1].GetProperty("value").GetString());
        Assert.Equal(s.OptionId, values[1].GetProperty("optionId").GetInt32());

        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{s.VariantId}"));
        Assert.Equal(ok.ETag, get.ETag);
        Assert.Equal(2, Root(get).GetProperty("attributeValues").GetArrayLength());

        var cleared = await Send(manager, Request(HttpMethod.Put, path, new { values = Array.Empty<object>() }, ifMatch: ok.ETag));
        Assert.Equal("200", cleared.Summary);
        Assert.Equal(0, Root(cleared).GetProperty("attributeValues").GetArrayLength());
        Assert.NotEqual(ok.ETag, cleared.ETag);
    }

    [Fact]
    public async Task Replace_stale_428_404_400_and_a_repeat_or_foreign_definition_or_inactive_option()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var path = $"/api/v1/variants/{s.VariantId}/attributes";
        var body = new { values = new[] { V(s.TextDef, null, "a") } };

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, body))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, body, ifMatch: "\"stale\""))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/2000000000/attributes", body, ifMatch: s.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/abc/attributes", body, ifMatch: s.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { values = "x" }, ifMatch: s.ETag))).Summary);

        var bad = await Send(manager, Request(HttpMethod.Put, path,
            new { values = new[] { V(s.TextDef, null, "a"), V(s.TextDef, null, "b"), V(999999, null, "c"), V(s.OptionDef, s.InactiveOptionId, null) } }, ifMatch: s.ETag));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        var keys = Root(bad).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["values[1].attributeDefinitionId", "values[2].attributeDefinitionId", "values[3].optionId"], keys);
    }

    [Fact]
    public async Task A1_required_attribute_is_enforced_on_create_update_and_replace()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager, requiredText: true);

        var createMissing = await CreateVariantAsync(manager, s.FamilyId, null);
        Assert.Equal("400 VALIDATION_FAILED", createMissing.Summary);
        Assert.True(Root(createMissing).GetProperty("errors").TryGetProperty("attributeValues", out _));

        var replaceMissing = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{s.VariantId}/attributes", new { values = Array.Empty<object>() }, ifMatch: s.ETag));
        Assert.Equal("400 VALIDATION_FAILED", replaceMissing.Summary);
        Assert.True(Root(replaceMissing).GetProperty("errors").TryGetProperty("values", out _));

        var update = await UpdateVariantAsync(manager, s.VariantId, s.ETag); // omitted attributeValues keeps the stored value
        Assert.Equal("200", update.Summary);
        Assert.Equal(1, Root(update).GetProperty("attributeValues").GetArrayLength());

        var clear = await UpdateVariantAsync(manager, s.VariantId, update.ETag!, []);
        Assert.Equal("400 VALIDATION_FAILED", clear.Summary);
        Assert.True(Root(clear).GetProperty("errors").TryGetProperty("attributeValues", out _));

        // a required attribute added AFTER the variant exists is enforced at its next edit (A1)
        Assert.Equal("201", (await Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{s.CategoryId}/attributes",
            new { key = "spaeter", name = "Sp", type = "TEXT", isRequired = true }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await UpdateVariantAsync(manager, s.VariantId, update.ETag!)).Summary);
    }

    [Fact]
    public async Task A2_category_change_type_change_and_used_option_removal_are_409_IN_USE_while_values_exist()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var set = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{s.VariantId}/attributes",
            new { values = new[] { V(s.TextDef, null, "Gri"), V(s.OptionDef, s.OptionId, null) } }, ifMatch: s.ETag));
        Assert.Equal("200", set.Summary);

        var otherCat = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = Unique("Kat2") }))).GetProperty("categoryId").GetInt32();
        var family = await Send(manager, Request(HttpMethod.Get, $"/api/v1/product-families/{s.FamilyId}"));
        Assert.Equal("409 IN_USE", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{s.FamilyId}",
            new { name = "Aile", categoryId = otherCat, brandId = (int?)null }, ifMatch: family.ETag))).Summary);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{s.FamilyId}",
            new { name = "Aile 2", categoryId = s.CategoryId, brandId = (int?)null }, ifMatch: family.ETag))).Summary);

        var category = await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{s.CategoryId}"));
        Assert.Equal("409 IN_USE", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{s.TextDef}",
            new { name = "Renk", type = "NUMBER", isRequired = false }, ifMatch: DefinitionTag(category, s.TextDef)))).Summary);

        var optionTag = DefinitionTag(category, s.OptionDef);
        Assert.Equal("409 IN_USE", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{s.OptionDef}/options",
            new { options = new object[] { new { optionId = (int?)s.InactiveOptionId, value = "Eski", isActive = false } } }, ifMatch: optionTag))).Summary);
        var deactivate = await Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{s.OptionDef}/options",
            new { options = new object[] { new { optionId = (int?)s.OptionId, value = "25 kg", isActive = false }, new { optionId = (int?)s.InactiveOptionId, value = "Eski", isActive = false } } }, ifMatch: optionTag));
        Assert.Equal("200", deactivate.Summary); // used options are deactivated, not deleted

        var cleared = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{s.VariantId}/attributes", new { values = Array.Empty<object>() }, ifMatch: set.ETag));
        Assert.Equal("200", cleared.Summary);
        var familyNow = await Send(manager, Request(HttpMethod.Get, $"/api/v1/product-families/{s.FamilyId}"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{s.FamilyId}",
            new { name = "Aile 2", categoryId = otherCat, brandId = (int?)null }, ifMatch: familyNow.ETag))).Summary);
    }

    [Fact]
    public async Task Concurrent_replaces_with_the_same_if_match_exactly_one_wins_the_rest_are_409_STALE_VERSION()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var path = $"/api/v1/variants/{s.VariantId}/attributes";
        var texts = Enumerable.Range(1, 6).Select(i => "v" + i).ToArray();

        var replies = await Task.WhenAll(texts.Select(t =>
            Task.Run(() => Send(manager, Request(HttpMethod.Put, path, new { values = new[] { V(s.TextDef, null, t) } }, ifMatch: s.ETag)), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(texts.Length - 1, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        var winner = texts[Array.FindIndex(replies, r => r.Summary == "200")];
        var get = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{s.VariantId}")));
        Assert.Equal(winner, get.GetProperty("attributeValues").EnumerateArray().Single().GetProperty("value").GetString());
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM VariantAttributeValues WHERE VariantId = {s.VariantId}"));
    }

    [Fact]
    public async Task A_value_write_racing_a_definition_type_change_never_leaves_a_text_value_under_a_NUMBER_definition()
    {
        var manager = fx.Manager();
        for (var round = 0; round < 4; round++)
        {
            var s = await NewAsync(manager);
            var tag = DefinitionTag(await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{s.CategoryId}")), s.TextDef);

            var write = Task.Run(() => Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{s.VariantId}/attributes", new { values = new[] { V(s.TextDef, null, "abc") } }, ifMatch: s.ETag)), Ct);
            var change = Task.Run(() => Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{s.TextDef}", new { name = "Renk", type = "NUMBER", isRequired = false }, ifMatch: tag)), Ct);
            var replies = await Task.WhenAll(write, change);

            Assert.Contains(replies[0].Summary, new[] { "200", "400 VALIDATION_FAILED" });
            Assert.Contains(replies[1].Summary, new[] { "200", "409 IN_USE" });
            Assert.False(replies[0].Summary == "200" && replies[1].Summary == "200", "text value stored and type changed to NUMBER");
        }
    }

    [Fact]
    public async Task A_stored_value_on_a_deactivated_option_must_change_at_the_next_replace()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var path = $"/api/v1/variants/{s.VariantId}/attributes";
        var set = await Send(manager, Request(HttpMethod.Put, path, new { values = new[] { V(s.OptionDef, s.OptionId, null) } }, ifMatch: s.ETag));
        Assert.Equal("200", set.Summary);
        var tag = DefinitionTag(await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{s.CategoryId}")), s.OptionDef);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{s.OptionDef}/options",
            new { options = new object[] { new { optionId = (int?)s.OptionId, value = "25 kg", isActive = false }, new { optionId = (int?)s.InactiveOptionId, value = "Eski", isActive = false } } }, ifMatch: tag))).Summary);

        var again = await Send(manager, Request(HttpMethod.Put, path, new { values = new[] { V(s.OptionDef, s.OptionId, null) } }, ifMatch: set.ETag));
        Assert.Equal("400 VALIDATION_FAILED", again.Summary);
        Assert.True(Root(again).GetProperty("errors").TryGetProperty("values[0].optionId", out _));
    }

    [Theory]
    [InlineData("NUMBER", "12.50", true)]
    [InlineData("NUMBER", "-3", true)]
    [InlineData("NUMBER", "1e3", false)]
    [InlineData("NUMBER", "012", false)]
    [InlineData("BOOLEAN", "true", true)]
    [InlineData("BOOLEAN", "false", true)]
    [InlineData("BOOLEAN", "True", false)]
    [InlineData("BOOLEAN", "yes", false)]
    public async Task Number_and_boolean_values_valid_and_invalid_and_number_is_stored_as_submitted(string type, string value, bool valid)
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var def = Root(await Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{s.CategoryId}/attributes",
            new { key = "t" + Guid.NewGuid().ToString("N")[..8], name = "T", type, isRequired = false }))).GetProperty("attributeDefinitionId").GetInt32();

        var reply = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{s.VariantId}/attributes", new { values = new[] { V(def, null, value) } }, ifMatch: s.ETag));

        if (valid)
        {
            Assert.Equal("200", reply.Summary);
            Assert.Equal(value, Root(reply).GetProperty("attributeValues").EnumerateArray().Single().GetProperty("value").GetString());
        }
        else
        {
            Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
            Assert.True(Root(reply).GetProperty("errors").TryGetProperty("values[0].value", out _));
        }
    }

    [Fact]
    public async Task Item_cap_100_and_body_shape_errors()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var path = $"/api/v1/variants/{s.VariantId}/attributes";

        var over = await Send(manager, Request(HttpMethod.Put, path, new { values = Enumerable.Range(1, 101).Select(i => V(i, null, "x")).ToArray() }, ifMatch: s.ETag));
        Assert.Equal("400 VALIDATION_FAILED", over.Summary);
        Assert.True(Root(over).GetProperty("errors").TryGetProperty("values", out _));
        var atCap = await Send(manager, Request(HttpMethod.Put, path, new { values = Enumerable.Range(1, 100).Select(i => V(i, null, "x")).ToArray() }, ifMatch: s.ETag));
        Assert.Equal("400 VALIDATION_FAILED", atCap.Summary); // 100 is accepted by the shape check; the definitions are unknown
        Assert.False(Root(atCap).GetProperty("errors").TryGetProperty("values", out _));

        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { }, ifMatch: s.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { values = Array.Empty<object>(), extra = 1 }, ifMatch: s.ETag))).Summary);
        var shape = await Send(manager, Request(HttpMethod.Put, path, new { values = new object[] { new { attributeDefinitionId = "a", value = 5, bogus = 1 }, 7 } }, ifMatch: s.ETag));
        var errors = Root(shape).GetProperty("errors").EnumerateObject().Select(e => e.Name).ToArray();
        Assert.Contains("values[0].attributeDefinitionId", errors);
        Assert.Contains("values[0].value", errors);
        Assert.Contains("values[0].optionId", errors); // missing
        Assert.Contains("values[0].bogus", errors);
        Assert.Contains("values[1]", errors);
    }

    [Fact]
    public async Task Replace_is_403_for_non_managers_and_needs_the_csrf_header_on_the_cookie_channel()
    {
        var manager = fx.Manager();
        var s = await NewAsync(manager);
        var path = $"/api/v1/variants/{s.VariantId}/attributes";
        var body = new { values = Array.Empty<object>() };

        foreach (var role in AuthRoles.All.Where(r => r != AuthRoles.Manager))
        {
            Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Put, path, body, ifMatch: s.ETag))).Summary);
        }

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Put, path, body, ifMatch: s.ETag))).Summary);
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Request(HttpMethod.Put, path, body, ifMatch: s.ETag))).Summary);
        Assert.Equal("200", (await Send(web.Client, Request(HttpMethod.Put, path, body, ifMatch: s.ETag, xsrf: web.Xsrf))).Summary);
    }
}
