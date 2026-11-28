using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-050 slice S1 (contract 0.5.12) over real HTTP and LocalDB: suppliers, the variant-supplier list, roles, CSRF, preconditions, concurrency.</summary>
[Trait("Category", "LocalDb")]
public class SupplierApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static JsonElement Root(Reply r) => JsonDocument.Parse(r.Body).RootElement;

    private static string Code() => "TED-" + Guid.NewGuid().ToString("N")[..12];

    private static object Body(string? code = null, string name = "Firma", string? contact = null, string? phone = null, string? email = null, string? address = null) =>
        new { code = code ?? Code(), name, contactName = contact, phone, email, address };

    private async Task<(int Id, string ETag)> NewSupplierAsync(HttpClient client, string? code = null)
    {
        var r = await Send(client, Request(HttpMethod.Post, "/api/v1/suppliers", Body(code)));
        Assert.Equal("201", r.Summary);
        return (Root(r).GetProperty("supplierId").GetInt32(), r.ETag!);
    }

    private async Task<(int Id, string ETag)> NewVariantAsync(HttpClient manager)
    {
        var category = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = "Kat " + Guid.NewGuid().ToString("N")[..10] }))).GetProperty("categoryId").GetInt32();
        var family = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "Aile", categoryId = category, brandId = (int?)null }))).GetProperty("productFamilyId").GetInt32();
        int unit;
        await using (var db = fx.Db.CreateContext()) unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(Ct);
        var r = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{family}/variants", new { sku = "S1-" + Guid.NewGuid().ToString("N")[..12], unitId = unit, salesPrice = "10.00" }));
        Assert.Equal("201", r.Summary);
        return (Root(r).GetProperty("variantId").GetInt32(), r.ETag!);
    }

    private Task<Reply> ReplaceAsync(HttpClient c, int variantId, string? etag, params (int SupplierId, bool IsDefault)[] items) =>
        Send(c, Request(HttpMethod.Put, $"/api/v1/variants/{variantId}/suppliers",
            new { suppliers = items.Select(i => new { supplierId = i.SupplierId, isDefault = i.IsDefault }).ToArray() }, ifMatch: etag));

    private Task<Reply> DeactivateAsync(HttpClient c, int id, string? etag) =>
        Send(c, Request(HttpMethod.Post, $"/api/v1/suppliers/{id}/deactivate", null, ifMatch: etag));

    // ---------- suppliers ----------

    [Fact]
    public async Task Create_get_update_deactivate_and_list_suppliers_with_etags_duplicates_and_filters()
    {
        var purchasing = fx.ClientWithBearer(AuthRoles.Purchasing);
        var code = Code();
        var created = await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body(code, " Anadolu ", " Ayse ", "  ", "a@b.example", null)));
        Assert.Equal("201", created.Summary);
        var json = Root(created);
        var id = json.GetProperty("supplierId").GetInt32();
        Assert.Equal($"/api/v1/suppliers/{id}", created.Location);
        Assert.Equal("Anadolu", json.GetProperty("name").GetString());
        Assert.Equal("Ayse", json.GetProperty("contactName").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("phone").ValueKind); // blank = none
        Assert.Equal(JsonValueKind.Null, json.GetProperty("address").ValueKind);
        Assert.True(json.GetProperty("isActive").GetBoolean());
        Assert.Equal(created.ETag, json.GetProperty("etag").GetString());

        var got = await Send(purchasing, Request(HttpMethod.Get, $"/api/v1/suppliers/{id}"));
        Assert.Equal("200", got.Summary);
        Assert.Equal(created.ETag, got.ETag);
        Assert.Equal("404 NOT_FOUND", (await Send(purchasing, Request(HttpMethod.Get, "/api/v1/suppliers/2000000000"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Get, "/api/v1/suppliers/abc"))).Summary);

        Assert.Equal("409 DUPLICATE_VALUE", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body(code.ToLowerInvariant())))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body(new string('c', 33))))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body(name: "  ")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body(email: new string('e', 255))))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", new { code = "x", name = "y" }))).Summary); // members are all required
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", new { code = "x", name = "y", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null, extra = 1 }))).Summary);

        var other = await NewSupplierAsync(purchasing);
        var path = $"/api/v1/suppliers/{id}";
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(purchasing, Request(HttpMethod.Put, path, Body(code)))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(purchasing, Request(HttpMethod.Put, path, Body(code), ifMatch: "\"stale\""))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(purchasing, Request(HttpMethod.Put, "/api/v1/suppliers/2000000000", Body(code), ifMatch: created.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Put, "/api/v1/suppliers/abc", Body(code), ifMatch: created.ETag))).Summary);
        var otherCode = Root(await Send(purchasing, Request(HttpMethod.Get, $"/api/v1/suppliers/{other.Id}"))).GetProperty("code").GetString();
        Assert.Equal("409 DUPLICATE_VALUE", (await Send(purchasing, Request(HttpMethod.Put, path, Body(otherCode), ifMatch: created.ETag))).Summary);

        var updated = await Send(purchasing, Request(HttpMethod.Put, path, Body(code, "Yeni ad", address: "Ankara"), ifMatch: created.ETag));
        Assert.Equal("200", updated.Summary);
        Assert.NotEqual(created.ETag, updated.ETag);
        Assert.Equal("Ankara", Root(updated).GetProperty("address").GetString());
        Assert.Equal(JsonValueKind.Null, Root(updated).GetProperty("contactName").ValueKind); // full replacement

        Assert.Equal("428 PRECONDITION_REQUIRED", (await DeactivateAsync(purchasing, other.Id, null)).Summary);
        Assert.Equal("409 STALE_VERSION", (await DeactivateAsync(purchasing, other.Id, created.ETag)).Summary);
        var deactivated = await DeactivateAsync(purchasing, other.Id, other.ETag);
        Assert.Equal("200", deactivated.Summary);
        Assert.False(Root(deactivated).GetProperty("isActive").GetBoolean());
        var again = await DeactivateAsync(purchasing, other.Id, deactivated.ETag);
        Assert.Equal(deactivated.ETag, again.ETag); // no-op
        Assert.Equal("200", (await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/suppliers/{other.Id}", Body(otherCode, "Pasif ama duzenlenir"), ifMatch: again.ETag))).Summary);

        var inactive = Root(await Send(purchasing, Request(HttpMethod.Get, "/api/v1/suppliers?isActive=false&pageSize=100"))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("supplierId").GetInt32()).ToArray();
        Assert.Contains(other.Id, inactive);
        Assert.DoesNotContain(id, inactive);
        var page = Root(await Send(purchasing, Request(HttpMethod.Get, "/api/v1/suppliers?sort=-supplierId&pageSize=1&page=1")));
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());
        Assert.Equal(other.Id, page.GetProperty("items")[0].GetProperty("supplierId").GetInt32());
        Assert.True(page.GetProperty("totalCount").GetInt32() >= 2);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Get, "/api/v1/suppliers?sort=phone"))).Summary);
    }

    [Fact]
    public async Task Reads_are_open_to_every_role_writes_need_Supplier_Manage_and_cookies_need_csrf()
    {
        var manager = fx.Manager();
        var supplier = await NewSupplierAsync(manager);
        var variant = await NewVariantAsync(manager);
        foreach (var role in AuthRoles.All)
        {
            var c = fx.ClientWithBearer(role);
            Assert.Equal("200", (await Send(c, Request(HttpMethod.Get, "/api/v1/suppliers"))).Summary);
            Assert.Equal("200", (await Send(c, Request(HttpMethod.Get, $"/api/v1/suppliers/{supplier.Id}"))).Summary);
            Assert.Equal("200", (await Send(c, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/suppliers"))).Summary);
        }

        foreach (var role in AuthRoles.All.Where(r => r is not (AuthRoles.Manager or AuthRoles.Purchasing)))
        {
            var c = fx.ClientWithBearer(role);
            Assert.Equal("403 FORBIDDEN", (await Send(c, Request(HttpMethod.Post, "/api/v1/suppliers", Body()))).Summary);
            Assert.Equal("403 FORBIDDEN", (await Send(c, Request(HttpMethod.Put, $"/api/v1/suppliers/{supplier.Id}", Body(), ifMatch: supplier.ETag))).Summary);
            Assert.Equal("403 FORBIDDEN", (await DeactivateAsync(c, supplier.Id, supplier.ETag)).Summary);
            Assert.Equal("403 FORBIDDEN", (await ReplaceAsync(c, variant.Id, variant.ETag)).Summary);
        }

        // Purchasing maps suppliers although it lacks Catalog.Manage (the variant edit itself stays Manager only).
        var purchasing = fx.ClientWithBearer(AuthRoles.Purchasing);
        Assert.Equal("200", (await ReplaceAsync(purchasing, variant.Id, variant.ETag, (supplier.Id, true))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/brands", new { name = "x" }))).Summary);

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, "/api/v1/suppliers"))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Post, "/api/v1/suppliers", Body()))).Summary);
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Purchasing]));
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Request(HttpMethod.Post, "/api/v1/suppliers", Body()))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Request(HttpMethod.Put, $"/api/v1/variants/{variant.Id}/suppliers", new { suppliers = Array.Empty<object>() }, ifMatch: variant.ETag))).Summary);
        Assert.Equal("201", (await Send(web.Client, Request(HttpMethod.Post, "/api/v1/suppliers", Body(), xsrf: web.Xsrf))).Summary);
    }

    // ---------- variant suppliers ----------

    [Fact]
    public async Task Replace_variant_suppliers_changes_the_variant_etag_replaces_the_list_and_enforces_its_rules()
    {
        var manager = fx.Manager();
        var a = await NewSupplierAsync(manager, "A-" + Guid.NewGuid().ToString("N")[..8]);
        var b = await NewSupplierAsync(manager, "B-" + Guid.NewGuid().ToString("N")[..8]);
        var variant = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{variant.Id}/suppliers";

        var empty = await Send(manager, Request(HttpMethod.Get, path));
        Assert.Equal("200", empty.Summary);
        Assert.Equal(variant.ETag, empty.ETag);
        Assert.Equal(0, Root(empty).GetProperty("items").GetArrayLength());

        var first = await ReplaceAsync(manager, variant.Id, variant.ETag, (b.Id, false), (a.Id, true));
        Assert.Equal("200", first.Summary);
        Assert.NotEqual(variant.ETag, first.ETag);
        var items = Root(first).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(a.Id, items[0].GetProperty("supplier").GetProperty("supplierId").GetInt32()); // by code: A- before B-
        Assert.True(items[0].GetProperty("isDefault").GetBoolean());
        Assert.False(items[1].GetProperty("isDefault").GetBoolean());
        Assert.Equal(first.ETag, (await Send(manager, Request(HttpMethod.Get, path))).ETag);
        Assert.Equal(first.ETag, (await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}"))).ETag); // the variant-wide tag

        Assert.Equal("409 STALE_VERSION", (await ReplaceAsync(manager, variant.Id, variant.ETag, (a.Id, false))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await ReplaceAsync(manager, variant.Id, null, (a.Id, false))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await ReplaceAsync(manager, 2000000000, first.ETag, (a.Id, false))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Get, "/api/v1/variants/2000000000/suppliers"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, "/api/v1/variants/abc/suppliers"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await ReplaceAsync(manager, variant.Id, first.ETag, (a.Id, true), (a.Id, false))).Summary); // twice
        Assert.Equal("400 VALIDATION_FAILED", (await ReplaceAsync(manager, variant.Id, first.ETag, (a.Id, true), (b.Id, true))).Summary); // two defaults
        Assert.Equal("400 VALIDATION_FAILED", (await ReplaceAsync(manager, variant.Id, first.ETag, (2000000000, false))).Summary); // unknown supplier
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { suppliers = new[] { new { supplierId = a.Id } } }, ifMatch: first.ETag))).Summary); // isDefault missing
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { suppliers = new object[] { 1 } }, ifMatch: first.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { items = Array.Empty<object>() }, ifMatch: first.ETag))).Summary);
        Assert.Equal(first.ETag, (await Send(manager, Request(HttpMethod.Get, path))).ETag); // nothing was written by the failures

        // A deactivated supplier may stay mapped but cannot be newly mapped.
        var c = await NewSupplierAsync(manager);
        var gone = await DeactivateAsync(manager, b.Id, b.ETag);
        Assert.Equal("200", gone.Summary);
        var dead = await DeactivatedNewAsync(manager);
        Assert.Equal("400 VALIDATION_FAILED", (await ReplaceAsync(manager, variant.Id, first.ETag, (a.Id, true), (b.Id, false), (c.Id, false), (dead, false))).Summary);
        var kept = await ReplaceAsync(manager, variant.Id, first.ETag, (b.Id, true), (c.Id, false));
        Assert.Equal("200", kept.Summary);
        Assert.False(Root(kept).GetProperty("items")[0].GetProperty("supplier").GetProperty("isActive").GetBoolean());
        Assert.True(Root(kept).GetProperty("items")[0].GetProperty("isDefault").GetBoolean());

        var cleared = await ReplaceAsync(manager, variant.Id, kept.ETag);
        Assert.Equal("200", cleared.Summary);
        Assert.Equal(0, Root(cleared).GetProperty("items").GetArrayLength());
    }

    private async Task<int> DeactivatedNewAsync(HttpClient manager)
    {
        var s = await NewSupplierAsync(manager);
        Assert.Equal("200", (await DeactivateAsync(manager, s.Id, s.ETag)).Summary);
        return s.Id;
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Concurrent_creates_with_one_code_give_one_201_and_the_rest_409()
    {
        var manager = fx.Manager();
        var code = Code();
        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Send(manager, Request(HttpMethod.Post, "/api/v1/suppliers", Body(code)))));
        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.Equal(7, replies.Count(r => r.Summary == "409 DUPLICATE_VALUE"));
        await using var db = fx.Db.CreateContext();
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM [dbo].[Suppliers] WHERE [Code] = {code}").SingleAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_replacements_with_the_same_if_match_exactly_one_wins_and_at_most_one_default_remains()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager);
        var suppliers = new[] { await NewSupplierAsync(manager), await NewSupplierAsync(manager), await NewSupplierAsync(manager) };

        var replies = await Task.WhenAll(suppliers.Select(s => ReplaceAsync(manager, variant.Id, variant.ETag, (s.Id, true))));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(2, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        var final = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/suppliers"))).GetProperty("items");
        Assert.Equal(1, final.GetArrayLength());
        Assert.True(final[0].GetProperty("isDefault").GetBoolean());
    }

    [Fact]
    public async Task Update_and_deactivate_with_the_same_if_match_succeed_exactly_once_and_the_loser_is_409_STALE_VERSION()
    {
        var manager = fx.Manager();
        for (var i = 0; i < 4; i++)
        {
            var code = Code();
            var supplier = await NewSupplierAsync(manager, code);
            var update = Send(manager, Request(HttpMethod.Put, $"/api/v1/suppliers/{supplier.Id}", Body(code, "Yeni"), ifMatch: supplier.ETag));
            var replies = i % 2 == 0
                ? await Task.WhenAll(update, DeactivateAsync(manager, supplier.Id, supplier.ETag))
                : (await Task.WhenAll(DeactivateAsync(manager, supplier.Id, supplier.ETag), update)).Reverse().ToArray();

            Assert.Single(replies, r => r.Summary == "200");
            Assert.Single(replies, r => r.Summary == "409 STALE_VERSION");
            var final = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/suppliers/{supplier.Id}")));
            Assert.Equal(replies[1].Summary == "200", !final.GetProperty("isActive").GetBoolean()); // deactivate won iff the supplier is inactive
            Assert.Equal(replies[0].Summary == "200", final.GetProperty("name").GetString() == "Yeni");
        }
    }

    [Fact]
    public async Task Supplier_writes_with_a_non_json_body_are_415_before_the_400_and_404_checks()
    {
        var manager = fx.Manager();
        static HttpContent Text() => new StringContent("x", System.Text.Encoding.UTF8, "text/plain");
        var variant = await NewVariantAsync(manager);

        var create = Request(HttpMethod.Post, "/api/v1/suppliers");
        create.Content = Text();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, create)).Summary);
        var update = Request(HttpMethod.Put, "/api/v1/suppliers/abc", ifMatch: "bad");
        update.Content = Text();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, update)).Summary);
        var replace = Request(HttpMethod.Put, $"/api/v1/variants/{variant.Id}/suppliers", ifMatch: variant.ETag);
        replace.Content = Text();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, replace)).Summary);
        var missing = Request(HttpMethod.Put, "/api/v1/variants/2000000000/suppliers", ifMatch: variant.ETag);
        missing.Content = Text();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, missing)).Summary);
        Assert.Equal(variant.ETag, (await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/suppliers"))).ETag);
    }

    [Fact]
    public async Task A_variant_accepts_50_suppliers_and_refuses_51_without_writing()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager);
        var ids = (await Task.WhenAll(Enumerable.Range(0, 51).Select(_ => NewSupplierAsync(manager)))).Select(s => s.Id).ToArray();

        var tooMany = await ReplaceAsync(manager, variant.Id, variant.ETag, ids.Select((id, i) => (id, i == 0)).ToArray());
        Assert.Equal("400 VALIDATION_FAILED", tooMany.Summary);
        Assert.True(Root(tooMany).GetProperty("errors").TryGetProperty("suppliers", out _));
        Assert.Equal(variant.ETag, (await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/suppliers"))).ETag); // nothing written

        var fifty = await ReplaceAsync(manager, variant.Id, variant.ETag, ids.Take(50).Select((id, i) => (id, i == 0)).ToArray());
        Assert.Equal("200", fifty.Summary);
        Assert.Equal(50, Root(fifty).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Mapping_a_supplier_while_it_is_deactivated_never_leaves_an_inactive_new_mapping()
    {
        var manager = fx.Manager();
        for (var i = 0; i < 4; i++)
        {
            var supplier = await NewSupplierAsync(manager);
            var variant = await NewVariantAsync(manager);
            var replies = await Task.WhenAll(ReplaceAsync(manager, variant.Id, variant.ETag, (supplier.Id, false)), DeactivateAsync(manager, supplier.Id, supplier.ETag));

            Assert.Equal("200", replies[1].Summary); // the supplier lock is taken after the variant lock by the mapper; both orders end consistent
            Assert.Contains(replies[0].Summary, new[] { "200", "400 VALIDATION_FAILED" });
            var mapped = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/suppliers"))).GetProperty("items").GetArrayLength();
            Assert.Equal(replies[0].Summary == "200" ? 1 : 0, mapped);
        }
    }
}
