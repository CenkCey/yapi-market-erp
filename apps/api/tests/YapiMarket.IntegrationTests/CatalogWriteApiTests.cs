using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// Catalog write slice S1 (contract 0.5.2, ADR-047) over real HTTP and LocalDB: the nine operations, the check order, ETag / If-Match, the
/// DUPLICATE_VALUE / IN_USE mapping, 503 SERVICE_BUSY, the role matrix and the concurrency scenarios (stale ETag, duplicate SKU, unit change
/// versus an opening-balance post). Own fixture = own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class CatalogWriteApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string Sku() => "S1-" + Guid.NewGuid().ToString("N")[..12];

    private static JsonElement Root(Reply r) => JsonDocument.Parse(r.Body).RootElement;

    private async Task<int[]> UnitsAsync()
    {
        await using var db = fx.Db.CreateContext();
        return await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).ToArrayAsync(Ct);
    }

    private async Task<int> NewFamilyAsync(HttpClient manager, string name = "Aile")
    {
        var reply = await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families",
            new { name, categoryId = fx.CategoryIdsByName.Values.First(), brandId = (int?)null }));
        Assert.Equal("201", reply.Summary);
        return Root(reply).GetProperty("productFamilyId").GetInt32();
    }

    private async Task<(int Id, string ETag, string Sku)> NewVariantAsync(HttpClient manager, int familyId, int? unitId = null, string price = "10.00")
    {
        var sku = Sku();
        var reply = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{familyId}/variants",
            new { sku, unitId = unitId ?? (await UnitsAsync())[0], salesPrice = price }));
        Assert.Equal("201", reply.Summary);
        return (Root(reply).GetProperty("variantId").GetInt32(), reply.ETag!, sku);
    }

    private static object VariantBody(string sku, int unitId, string price) => new { sku, unitId, salesPrice = price };

    // ---------- brands ----------

    [Fact]
    public async Task Brand_create_list_etag_rename_stale_missing_if_match_and_duplicate()
    {
        var manager = fx.Manager();
        var name = "Marka " + Guid.NewGuid().ToString("N")[..8];
        var created = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = "  " + name + "  " }));
        Assert.Equal("201", created.Summary);
        Assert.NotNull(created.ETag);
        var brand = Root(created);
        Assert.Equal(name, brand.GetProperty("name").GetString()); // trimmed
        Assert.Equal(created.ETag, brand.GetProperty("etag").GetString());
        var id = brand.GetProperty("brandId").GetInt32();

        // the list carries the same etag
        var list = Root(await Send(manager, Request(HttpMethod.Get, "/api/v1/brands?pageSize=100")));
        Assert.Equal(created.ETag, list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("brandId").GetInt32() == id).GetProperty("etag").GetString());

        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = name.ToUpperInvariant() }))).Summary);

        var renamed = await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{id}", new { name = name + " 2" }, ifMatch: created.ETag));
        Assert.Equal("200", renamed.Summary);
        Assert.NotEqual(created.ETag, renamed.ETag);
        Assert.Equal(renamed.ETag, Root(renamed).GetProperty("etag").GetString());

        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{id}", new { name = name + " 3" }, ifMatch: created.ETag))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{id}", new { name = name + " 3" }))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/brands/2000000000", new { name = "x" }))).Summary); // 404 before 428
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/brands/2000000000", new { name = "x" }, ifMatch: created.ETag))).Summary);

        // semantic 400 only after the stale check: stale + blank name is 409, current + blank name is 400
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{id}", new { name = " " }, ifMatch: created.ETag))).Summary);
        var blank = await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{id}", new { name = " " }, ifMatch: renamed.ETag));
        Assert.Equal("400 VALIDATION_FAILED", blank.Summary);
        Assert.True(Root(blank).GetProperty("errors").TryGetProperty("name", out _));

        // renaming onto an existing name is a duplicate
        var other = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = name + " other" }));
        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{id}", new { name = name + " other" }, ifMatch: renamed.ETag))).Summary);
        Assert.Equal("201", other.Summary);
    }

    // ---------- families ----------

    [Fact]
    public async Task Family_create_get_update_with_location_etag_and_validation()
    {
        var manager = fx.Manager();
        var categoryId = fx.CategoryIdsByName.Values.First();
        var brandId = fx.BrandIdsByName.Values.First();

        var created = await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = " Gri Çimento ", categoryId, brandId }));
        Assert.Equal("201", created.Summary);
        var family = Root(created);
        var id = family.GetProperty("productFamilyId").GetInt32();
        Assert.Equal($"/api/v1/product-families/{id}", created.Location);
        Assert.Equal("Gri Çimento", family.GetProperty("name").GetString());
        Assert.Equal(brandId, family.GetProperty("brand").GetProperty("brandId").GetInt32());
        Assert.Equal(created.ETag, family.GetProperty("etag").GetString());

        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/product-families/{id}"));
        Assert.Equal("200", get.Summary);
        Assert.Equal(created.ETag, get.ETag);
        Assert.Equal(created.Body, get.Body);

        var updated = await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{id}", new { name = "Beyaz Çimento", categoryId, brandId = (int?)null }, ifMatch: created.ETag));
        Assert.Equal("200", updated.Summary);
        Assert.NotEqual(created.ETag, updated.ETag);
        Assert.Equal(JsonValueKind.Null, Root(updated).GetProperty("brand").ValueKind); // the key stays, value null
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{id}", new { name = "x", categoryId, brandId = (int?)null }, ifMatch: created.ETag))).Summary);

        var bad = await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{id}", new { name = "x", categoryId = 2000000000, brandId = 2000000000 }, ifMatch: updated.ETag));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        var errors = Root(bad).GetProperty("errors");
        Assert.True(errors.TryGetProperty("categoryId", out _) && errors.TryGetProperty("brandId", out _));
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = new string('x', 201), categoryId, brandId = (int?)null }))).Summary);

        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Get, "/api/v1/product-families/2000000000"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, "/api/v1/product-families/abc"))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/product-families/2000000000", new { name = "x", categoryId, brandId = (int?)null }, ifMatch: created.ETag))).Summary);
    }

    // ---------- variants: create ----------

    [Fact]
    public async Task Variant_create_returns_location_etag_zero_balances_and_is_readable_with_the_same_etag()
    {
        var manager = fx.Manager();
        var familyId = await NewFamilyAsync(manager);
        var units = await UnitsAsync();
        var sku = Sku();

        var created = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{familyId}/variants", VariantBody(" " + sku + " ", units[0], "245.50")));
        Assert.Equal("201", created.Summary);
        var body = Root(created);
        var id = body.GetProperty("variantId").GetInt32();
        Assert.Equal($"/api/v1/variants/{id}", created.Location);
        Assert.Equal(sku, body.GetProperty("sku").GetString());
        Assert.Equal("245.50", body.GetProperty("salesPrice").GetString());
        Assert.True(body.GetProperty("isActive").GetBoolean());
        Assert.False(body.TryGetProperty("stock", out _)); // VariantCatalogDetail: no stock block

        // three zero balance rows in the same transaction (closes ADR-042 D-3)
        Assert.Equal(3, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockBalances WHERE VariantId = {id} AND OnHand = 0 AND Reserved = 0"));

        // getVariantById: 200 with stock zeros and the very same ETag
        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{id}"));
        Assert.Equal("200", get.Summary);
        Assert.Equal(created.ETag, get.ETag);
        Assert.Equal("0.000", Root(get).GetProperty("stock").GetProperty("total").GetString());
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Variant_create_validation_duplicate_and_parent_errors()
    {
        var manager = fx.Manager();
        var familyId = await NewFamilyAsync(manager);
        var unit = (await UnitsAsync())[0];
        var path = $"/api/v1/product-families/{familyId}/variants";
        var existing = await NewVariantAsync(manager, familyId);

        // 409 DUPLICATE_VALUE, case-insensitive, and nothing was created (also no orphan balances)
        var dup = await Send(manager, Request(HttpMethod.Post, path, VariantBody(existing.Sku.ToLowerInvariant(), unit, "1.00")));
        Assert.Equal("409 DUPLICATE_VALUE", dup.Summary);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM ProductVariants WHERE Sku = '{existing.Sku}'"));

        foreach (var price in new[] { "0.00", "-1.00", "10", "10.5", "1e2", "01.00", " 5.00" })
        {
            var reply = await Send(manager, Request(HttpMethod.Post, path, VariantBody(Sku(), unit, price)));
            Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
            Assert.True(Root(reply).GetProperty("errors").TryGetProperty("salesPrice", out _), price);
        }

        var badUnit = await Send(manager, Request(HttpMethod.Post, path, VariantBody(Sku(), 2000000000, "1.00")));
        Assert.True(Root(badUnit).GetProperty("errors").TryGetProperty("unitId", out _));
        var badSku = await Send(manager, Request(HttpMethod.Post, path, VariantBody(new string('x', 65), unit, "1.00")));
        Assert.True(Root(badSku).GetProperty("errors").TryGetProperty("sku", out _));

        // shape: unknown member, missing member, wrong type, duplicate member, malformed JSON
        foreach (var json in new[]
                 {
                     "{\"sku\":\"a\",\"unitId\":1,\"salesPrice\":\"1.00\",\"colour\":null}", "{\"sku\":\"a\",\"unitId\":1}", "{\"sku\":1,\"unitId\":1,\"salesPrice\":\"1.00\"}",
                     "{\"sku\":\"a\",\"sku\":\"b\",\"unitId\":1,\"salesPrice\":\"1.00\"}", "{\"sku\":", "[]", "{\"sku\":\"a\",\"unitId\":1,\"salesPrice\":1.00}",
                 })
        {
            var request = Request(HttpMethod.Post, path);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, request)).Summary);
        }

        // 404 for an unknown parent comes after 400, 409 duplicates last
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families/2000000000/variants", VariantBody(Sku(), unit, "1.00")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families/2000000000/variants", VariantBody(Sku(), unit, "0.00")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families/abc/variants", VariantBody(Sku(), unit, "1.00")))).Summary);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- variants: update, unit change ----------

    [Fact]
    public async Task Variant_update_changes_sku_and_price_bumps_the_etag_even_for_an_identical_body_and_rejects_stale_and_missing_if_match()
    {
        var manager = fx.Manager();
        var familyId = await NewFamilyAsync(manager);
        var unit = (await UnitsAsync())[0];
        var v = await NewVariantAsync(manager, familyId, unit);
        var path = $"/api/v1/variants/{v.Id}";

        var newSku = Sku();
        var updated = await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku, unit, "99.90"), ifMatch: v.ETag));
        Assert.Equal("200", updated.Summary);
        Assert.NotEqual(v.ETag, updated.ETag);
        Assert.Equal(newSku, Root(updated).GetProperty("sku").GetString());
        Assert.Equal("99.90", Root(updated).GetProperty("salesPrice").GetString());
        Assert.Equal(updated.ETag, (await Send(manager, Request(HttpMethod.Get, path))).ETag);

        // an identical body is still a successful update with a NEW tag (contract: the variant-wide ETag changes on every successful update)
        var same = await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku, unit, "99.90"), ifMatch: updated.ETag));
        Assert.Equal("200", same.Summary);
        Assert.NotEqual(updated.ETag, same.ETag);
        Assert.Equal(same.ETag, (await Send(manager, Request(HttpMethod.Get, path))).ETag);

        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku, unit, "1.00"), ifMatch: v.ETag))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku, unit, "1.00")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku, unit, "1.00"), ifMatch: "W/\"x\""))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/2000000000", VariantBody(newSku, unit, "1.00"), ifMatch: v.ETag))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/2000000000", VariantBody(newSku, unit, "1.00")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/0", VariantBody(newSku, unit, "1.00"), ifMatch: v.ETag))).Summary);

        // semantic 400 after the stale check; duplicate SKU of ANOTHER variant is 409, own SKU in another case is fine
        var other = await NewVariantAsync(manager, familyId, unit);
        var dup = await Send(manager, Request(HttpMethod.Put, path, VariantBody(other.Sku, unit, "1.00"), ifMatch: same.ETag));
        Assert.Equal("409 DUPLICATE_VALUE", dup.Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku, unit, "0.00"), ifMatch: same.ETag))).Summary);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(newSku.ToLowerInvariant(), unit, "1.00"), ifMatch: same.ETag))).Summary);
    }

    [Fact]
    public async Task Unit_change_is_allowed_without_movements_and_409_IN_USE_with_a_draft_line_or_movements()
    {
        var manager = fx.Manager();
        var units = await UnitsAsync();
        var familyId = await NewFamilyAsync(manager);
        var v = await NewVariantAsync(manager, familyId, units[0]);
        var path = $"/api/v1/variants/{v.Id}";

        // a DRAFT opening line blocks the change
        var draft = await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "5.000"));
        var blocked = await Send(manager, Request(HttpMethod.Put, path, VariantBody(v.Sku, units[1], "10.00"), ifMatch: v.ETag));
        Assert.Equal("409 IN_USE", blocked.Summary);
        Assert.Equal(units[0], await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT UnitId FROM ProductVariants WHERE VariantId = {v.Id}"));

        // changing sku/price only is allowed with a draft
        var priceOnly = await Send(manager, Request(HttpMethod.Put, path, VariantBody(v.Sku, units[0], "11.00"), ifMatch: v.ETag));
        Assert.Equal("200", priceOnly.Summary);

        // a cancelled draft no longer blocks
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag))).Summary);
        var changed = await Send(manager, Request(HttpMethod.Put, path, VariantBody(v.Sku, units[1], "11.00"), ifMatch: priceOnly.ETag));
        Assert.Equal("200", changed.Summary);
        Assert.Equal(units[1], Root(changed).GetProperty("unit").GetProperty("unitId").GetInt32());

        // movements block it for good
        var posted = await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "2.000"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(posted.Id, "post"), ifMatch: posted.ETag, key: "k-" + Guid.NewGuid()))).Summary);
        var refused = await Send(manager, Request(HttpMethod.Put, path, VariantBody(v.Sku, units[0], "11.00"), ifMatch: (await Send(manager, Request(HttpMethod.Get, path))).ETag));
        Assert.Equal("409 IN_USE", refused.Summary);

        // unknown unit is 400 (before the IN_USE check), STALE_VERSION wins over everything semantic
        var current = (await Send(manager, Request(HttpMethod.Get, path))).ETag;
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(v.Sku, 2000000000, "11.00"), ifMatch: current))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, VariantBody(v.Sku, units[0], "11.00"), ifMatch: v.ETag))).Summary);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- activate / deactivate ----------

    [Fact]
    public async Task Activate_and_deactivate_toggle_with_new_etags_noop_when_unchanged_and_guard_if_match()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager, await NewFamilyAsync(manager));
        var path = $"/api/v1/variants/{v.Id}";

        var off = await Send(manager, Request(HttpMethod.Post, path + "/deactivate", ifMatch: v.ETag));
        Assert.Equal("200", off.Summary);
        Assert.False(Root(off).GetProperty("isActive").GetBoolean());
        Assert.NotEqual(v.ETag, off.ETag);
        Assert.False(Root(await Send(manager, Request(HttpMethod.Get, path))).GetProperty("isActive").GetBoolean()); // still readable, never 404

        var offAgain = await Send(manager, Request(HttpMethod.Post, path + "/deactivate", ifMatch: off.ETag));
        Assert.Equal("200", offAgain.Summary);
        Assert.Equal(off.ETag, offAgain.ETag); // no-op: current representation and tag

        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Post, path + "/activate", ifMatch: v.ETag))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Post, path + "/activate"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, path + "/activate", ifMatch: "*"))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Post, "/api/v1/variants/2000000000/activate", ifMatch: v.ETag))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Post, "/api/v1/variants/2000000000/activate"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/variants/x/activate", ifMatch: v.ETag))).Summary);

        var on = await Send(manager, Request(HttpMethod.Post, path + "/activate", ifMatch: off.ETag));
        Assert.Equal("200", on.Summary);
        Assert.True(Root(on).GetProperty("isActive").GetBoolean());
        Assert.NotEqual(off.ETag, on.ETag);

        // a body and any Content-Type are ignored on the state changes (no 415)
        var withBody = Request(HttpMethod.Post, path + "/deactivate", ifMatch: on.ETag);
        withBody.Content = new StringContent("not json", Encoding.UTF8, "text/plain");
        Assert.Equal("200", (await Send(manager, withBody)).Summary);
    }

    // ---------- authorization and pipeline order ----------

    public static TheoryData<string> Roles => new(AuthRoles.All);

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task Role_matrix_only_the_manager_writes_everybody_reads_the_family(string role)
    {
        var manager = fx.Manager();
        var familyId = await NewFamilyAsync(manager);
        var v = await NewVariantAsync(manager, familyId);
        var unit = (await UnitsAsync())[0];
        var client = fx.ClientWithBearer(role);
        var isManager = role == AuthRoles.Manager;
        var brand = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = "RM-" + Guid.NewGuid().ToString("N")[..10] }));
        var brandId = Root(brand).GetProperty("brandId").GetInt32();
        var familyETag = (await Send(manager, Request(HttpMethod.Get, $"/api/v1/product-families/{familyId}"))).ETag;

        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, $"/api/v1/product-families/{familyId}"))).Summary);

        var replies = new List<Reply>
        {
            await Send(client, Request(HttpMethod.Post, "/api/v1/brands", new { name = "R-" + Guid.NewGuid().ToString("N")[..10] })),
            await Send(client, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "x", categoryId = fx.CategoryIdsByName.Values.First(), brandId = (int?)null })),
            await Send(client, Request(HttpMethod.Post, $"/api/v1/product-families/{familyId}/variants", VariantBody(Sku(), unit, "1.00"))),
            await Send(client, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", VariantBody(v.Sku, unit, "2.00"), ifMatch: v.ETag)),
            await Send(client, Request(HttpMethod.Put, $"/api/v1/brands/{brandId}", new { name = "RM2-" + Guid.NewGuid().ToString("N")[..10] }, ifMatch: brand.ETag)),
            await Send(client, Request(HttpMethod.Put, $"/api/v1/product-families/{familyId}", new { name = "Renamed", categoryId = fx.CategoryIdsByName.Values.First(), brandId = (int?)null }, ifMatch: familyETag)),
        };
        // deactivate then activate: the manager continues with the tag of the previous answer, everybody else with the original one
        replies.Add(await Send(client, Request(HttpMethod.Post, $"/api/v1/variants/{v.Id}/deactivate", ifMatch: isManager ? replies[3].ETag : v.ETag)));
        replies.Add(await Send(client, Request(HttpMethod.Post, $"/api/v1/variants/{v.Id}/activate", ifMatch: isManager ? replies[6].ETag : v.ETag)));
        if (isManager)
        {
            Assert.Equal(["201", "201", "201", "200", "200", "200", "200", "200"], replies.Select(r => r.Summary));
        }
        else
        {
            Assert.All(replies, r => Assert.Equal("403 FORBIDDEN", r.Summary)); // the variant is untouched
            Assert.Equal(v.ETag, (await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v.Id}"))).ETag);
        }
    }

    [Fact]
    public async Task Pipeline_order_401_then_csrf_then_403_then_415_then_400_then_404()
    {
        var unit = (await UnitsAsync())[0];
        static HttpContent Text() => new StringContent("x", Encoding.UTF8, "text/plain");

        var anonymous = Request(HttpMethod.Post, "/api/v1/brands");
        anonymous.Content = Text();
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), anonymous)).Summary);

        var shelf = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var noToken = Request(HttpMethod.Put, "/api/v1/variants/1");
        noToken.Content = Text();
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(shelf.Client, noToken)).Summary);
        var shelfToken = Request(HttpMethod.Put, "/api/v1/variants/1", xsrf: shelf.Xsrf);
        shelfToken.Content = Text();
        Assert.Equal("403 FORBIDDEN", (await Send(shelf.Client, shelfToken)).Summary);

        // a manager on the cookie channel: CSRF header works, then 415 beats 400 and 404
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        var wrongType = Request(HttpMethod.Put, "/api/v1/variants/abc", xsrf: web.Xsrf, ifMatch: "bad");
        wrongType.Content = Text();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(web.Client, wrongType)).Summary);
        var created = await Send(web.Client, Request(HttpMethod.Post, "/api/v1/brands", new { name = "Web " + Guid.NewGuid().ToString("N")[..8] }, xsrf: web.Xsrf));
        Assert.Equal("201", created.Summary);

        // 400 (path id, If-Match format, body shape) beats 404; all keys named in one answer
        var manager = fx.Manager();
        var bad = await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/abc", new { sku = "a", unitId = 1, salesPrice = "1.00", extra = 1 }, ifMatch: "bad"));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        var keys = Root(bad).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["If-Match", "extra", "variantId"], keys);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/2000000000", new { sku = "a" }, ifMatch: created.ETag))).Summary);

        // a body over 65536 bytes is 400 (there is no 413)
        var huge = Request(HttpMethod.Post, "/api/v1/brands");
        huge.Content = new StringContent("{\"name\":\"" + new string('x', 70_000) + "\"}", Encoding.UTF8, "application/json");
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, huge)).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Put, "/api/v1/variants/1", VariantBody("a", unit, "1.00")))).Summary);
    }

    [Fact]
    public async Task Me_lists_Catalog_Manage_for_the_manager_only()
    {
        async Task<string[]> PermissionsAsync(string role)
        {
            var reply = await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, "/api/v1/auth/me"));
            return Root(reply).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToArray();
        }

        Assert.Contains("Catalog.Manage", await PermissionsAsync(AuthRoles.Manager));
        foreach (var role in AuthRoles.All.Where(r => r != AuthRoles.Manager))
        {
            Assert.DoesNotContain("Catalog.Manage", await PermissionsAsync(role));
        }
    }

    // ---------- 503 SERVICE_BUSY ----------

    [Fact]
    public async Task A_held_variant_row_lock_makes_the_update_503_SERVICE_BUSY_with_Retry_After_and_nothing_changes()
    {
        var manager = fx.Manager();
        var unit = (await UnitsAsync())[0];
        var v = await NewVariantAsync(manager, await NewFamilyAsync(manager), unit);

        Reply busy;
        await using (await HeldLock.VariantRowAsync(fx, v.Id, Ct))
        {
            busy = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", VariantBody(v.Sku, unit, "77.00"), ifMatch: v.ETag));
        }

        Assert.Equal("503 SERVICE_BUSY", busy.Summary);
        Assert.Equal("1", busy.RetryAfter);
        Assert.Equal("10.00", Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v.Id}"))).GetProperty("salesPrice").GetString());
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", VariantBody(v.Sku, unit, "77.00"), ifMatch: v.ETag))).Summary); // retry works
    }

    [Fact]
    public async Task A_held_family_row_lock_makes_createVariant_503_and_a_held_variant_row_lock_makes_activate_503()
    {
        var manager = fx.Manager();
        var unit = (await UnitsAsync())[0];
        var familyId = await NewFamilyAsync(manager);
        var v = await NewVariantAsync(manager, familyId, unit);
        var sku = Sku();

        Reply create;
        await using (await HeldLock.FamilyRowAsync(fx, familyId, Ct))
        {
            create = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{familyId}/variants", VariantBody(sku, unit, "3.00")));
        }

        Assert.Equal("503 SERVICE_BUSY", create.Summary);
        Assert.Equal("1", create.RetryAfter);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM ProductVariants WHERE Sku = '{sku}'"));

        Reply toggle;
        await using (await HeldLock.VariantRowAsync(fx, v.Id, Ct))
        {
            toggle = await Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{v.Id}/deactivate", ifMatch: v.ETag));
        }

        Assert.Equal("503 SERVICE_BUSY", toggle.Summary);
        Assert.Equal("1", toggle.RetryAfter);
        Assert.True(Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v.Id}"))).GetProperty("isActive").GetBoolean());
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{v.Id}/deactivate", ifMatch: v.ETag))).Summary); // retry works
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task A_held_brand_or_family_row_lock_makes_their_updates_503_SERVICE_BUSY_and_changes_nothing()
    {
        var manager = fx.Manager();
        var categoryId = fx.CategoryIdsByName.Values.First();
        var brand = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = "Busy " + Guid.NewGuid().ToString("N")[..8] }));
        var brandId = Root(brand).GetProperty("brandId").GetInt32();
        var family = await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "Busy", categoryId, brandId = (int?)null }));
        var familyId = Root(family).GetProperty("productFamilyId").GetInt32();

        Reply brandReply;
        await using (await HeldLock.BrandRowAsync(fx, brandId, Ct))
        {
            brandReply = await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{brandId}", new { name = "Renamed" }, ifMatch: brand.ETag));
        }

        Reply familyReply;
        await using (await HeldLock.FamilyRowAsync(fx, familyId, Ct))
        {
            familyReply = await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{familyId}", new { name = "Renamed", categoryId, brandId = (int?)null }, ifMatch: family.ETag));
        }

        Assert.Equal("503 SERVICE_BUSY", brandReply.Summary);
        Assert.Equal("503 SERVICE_BUSY", familyReply.Summary);
        Assert.Equal("1", brandReply.RetryAfter);
        Assert.Equal("1", familyReply.RetryAfter);
        Assert.Equal(brand.ETag, (await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{brandId}", new { name = Root(brand).GetProperty("name").GetString() }, ifMatch: brand.ETag))).ETag); // unchanged, retry works
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{familyId}", new { name = "Renamed", categoryId, brandId = (int?)null }, ifMatch: family.ETag))).Summary);
    }

    [Fact]
    public async Task Brand_create_validation_blank_too_long_and_unknown_member()
    {
        var manager = fx.Manager();

        foreach (var name in new[] { "", "   " })
        {
            var blank = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name }));
            Assert.Equal("400 VALIDATION_FAILED", blank.Summary);
            Assert.True(Root(blank).GetProperty("errors").TryGetProperty("name", out _));
        }

        var tooLong = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = new string('b', 101) }));
        Assert.Equal("400 VALIDATION_FAILED", tooLong.Summary);
        Assert.True(Root(tooLong).GetProperty("errors").TryGetProperty("name", out _));
        Assert.Equal("201", (await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = "B" + new string('b', 99) }))).Summary); // exactly 100

        var unknown = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = "Unknown member", extra = 1 }));
        Assert.Equal("400 VALIDATION_FAILED", unknown.Summary);
        Assert.True(Root(unknown).GetProperty("errors").TryGetProperty("extra", out _));
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { }))).Summary); // missing member
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = 5 }))).Summary); // wrong type
    }

    [Fact]
    public async Task Identical_brand_and_family_updates_keep_the_etag_and_a_changed_value_changes_it()
    {
        var manager = fx.Manager();
        var categoryId = fx.CategoryIdsByName.Values.First();
        var brand = await Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name = "Same " + Guid.NewGuid().ToString("N")[..8] }));
        var brandId = Root(brand).GetProperty("brandId").GetInt32();
        var sameBrand = await Send(manager, Request(HttpMethod.Put, $"/api/v1/brands/{brandId}", new { name = Root(brand).GetProperty("name").GetString() }, ifMatch: brand.ETag));
        Assert.Equal("200", sameBrand.Summary);
        Assert.Equal(brand.ETag, sameBrand.ETag);

        var family = await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "Same", categoryId, brandId = (int?)null }));
        var familyId = Root(family).GetProperty("productFamilyId").GetInt32();
        var sameFamily = await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{familyId}", new { name = "Same", categoryId, brandId = (int?)null }, ifMatch: family.ETag));
        Assert.Equal("200", sameFamily.Summary);
        Assert.Equal(family.ETag, sameFamily.ETag);
        var changed = await Send(manager, Request(HttpMethod.Put, $"/api/v1/product-families/{familyId}", new { name = "Other", categoryId, brandId = (int?)null }, ifMatch: family.ETag));
        Assert.NotEqual(family.ETag, changed.ETag);
    }

    // ---------- concurrency (ADR-016, LocalDB) ----------

    [Fact]
    public async Task Concurrent_updates_with_the_same_if_match_exactly_one_wins_the_rest_are_409_STALE_VERSION()
    {
        var manager = fx.Manager();
        var unit = (await UnitsAsync())[0];
        var v = await NewVariantAsync(manager, await NewFamilyAsync(manager), unit);
        var prices = Enumerable.Range(1, 6).Select(i => $"{i}0.00").ToArray();

        var replies = await Task.WhenAll(prices.Select(p =>
            Task.Run(() => Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", VariantBody(v.Sku, unit, p), ifMatch: v.ETag)), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(prices.Length - 1, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        var winner = prices[Array.FindIndex(replies, r => r.Summary == "200")];
        var current = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v.Id}"));
        Assert.Equal(winner, Root(current).GetProperty("salesPrice").GetString());
        Assert.Equal(replies.Single(r => r.Summary == "200").ETag, current.ETag);
    }

    [Fact]
    public async Task Concurrent_creates_of_the_same_sku_exactly_one_201_the_rest_409_DUPLICATE_VALUE_and_no_orphan_rows()
    {
        var manager = fx.Manager();
        var unit = (await UnitsAsync())[0];
        var families = new[] { await NewFamilyAsync(manager, "F1"), await NewFamilyAsync(manager, "F2") };
        var sku = Sku();

        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{families[i % 2]}/variants", VariantBody(sku, unit, "5.00"))), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.Equal(7, replies.Count(r => r.Summary == "409 DUPLICATE_VALUE"));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM ProductVariants WHERE Sku = '{sku}'"));
        await StockScenario.AssertIntegrityAsync(fx); // every variant still has its three balance rows
    }

    [Fact]
    public async Task Concurrent_brand_creates_with_the_same_name_exactly_one_201()
    {
        var manager = fx.Manager();
        var name = "Race " + Guid.NewGuid().ToString("N")[..8];

        var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => Send(manager, Request(HttpMethod.Post, "/api/v1/brands", new { name })), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.Equal(5, replies.Count(r => r.Summary == "409 DUPLICATE_VALUE"));
    }

    private async Task<(int Fractional, int Integral)> FractionalAndIntegralUnitsAsync()
    {
        await using var db = fx.Db.CreateContext();
        var fractional = await db.Units.AsNoTracking().Where(u => u.AllowsFractionalQuantity).OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(Ct);
        var integral = await db.Units.AsNoTracking().Where(u => !u.AllowsFractionalQuantity).OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(Ct);
        return (fractional, integral);
    }

    /// <summary>The invariant of the L5 fix: no OPENING movement with a fraction exists for a variant whose unit does not allow fractions.</summary>
    private Task<int> FractionalMovementsOnIntegralUnitsAsync() => StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
        "SELECT COUNT(*) FROM StockMovements m JOIN ProductVariants v ON v.VariantId = m.VariantId JOIN Units u ON u.Id = v.UnitId WHERE u.AllowsFractionalQuantity = 0 AND m.Quantity <> FLOOR(m.Quantity)");

    [Fact]
    public async Task Post_re_checks_fractions_against_the_committed_unit_409_FRACTION_NOT_ALLOWED_and_writes_nothing()
    {
        var manager = fx.Manager();
        var (fractional, integral) = await FractionalAndIntegralUnitsAsync();
        var v = await NewVariantAsync(manager, await NewFamilyAsync(manager), fractional);
        var draft = await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "1.500")); // valid while the unit allows fractions

        // The unit changes behind the draft's back (the window the draft check cannot close: the draft committed just after the IN_USE check).
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET UnitId = {integral} WHERE VariantId = {v.Id}");

        var key = "frac-" + Guid.NewGuid();
        var refused = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        Assert.Equal("409 FRACTION_NOT_ALLOWED", refused.Summary);
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, [v.Id]));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key)); // rolled back: the key stays usable
        Assert.Equal("DRAFT", await StockScenario.StatusAsync(manager, draft.Id));

        // INVALID_STATE_TRANSITION still comes first, and OPENING_BALANCE_EXISTS never masks the fraction error
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: (await Send(manager, Request(HttpMethod.Get, Path(draft.Id)))).ETag, key: "frac-" + Guid.NewGuid()))).Summary);

        // an integral line of the same variant posts fine
        var ok = await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "2.000"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(ok.Id, "post"), ifMatch: ok.ETag, key: "frac-" + Guid.NewGuid()))).Summary);
        Assert.Equal(0, await FractionalMovementsOnIntegralUnitsAsync());
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Fraction_error_beats_an_existing_opening_balance_for_the_same_target()
    {
        var manager = fx.Manager();
        var (fractional, integral) = await FractionalAndIntegralUnitsAsync();
        var v = await NewVariantAsync(manager, await NewFamilyAsync(manager), fractional);
        var fractionalDraft = await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "1.500"));
        var opened = await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "2.000"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(opened.Id, "post"), ifMatch: opened.ETag, key: "masks-" + Guid.NewGuid()))).Summary); // WAREHOUSE of v is now opened
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET UnitId = {integral} WHERE VariantId = {v.Id}");

        var refused = await Send(manager, Request(HttpMethod.Post, Path(fractionalDraft.Id, "post"), ifMatch: fractionalDraft.ETag, key: "masks-" + Guid.NewGuid()));

        Assert.Equal("409 FRACTION_NOT_ALLOWED", refused.Summary); // not OPENING_BALANCE_EXISTS
        Assert.Equal(1, await StockScenario.MovementCountAsync(fx, [v.Id]));
        Assert.Equal(0, await FractionalMovementsOnIntegralUnitsAsync());
    }

    [Fact]
    public async Task Unit_change_from_fractional_to_integral_racing_a_fractional_draft_and_post_never_leaves_a_fractional_movement()
    {
        var manager = fx.Manager();
        var (fractional, integral) = await FractionalAndIntegralUnitsAsync();
        var familyId = await NewFamilyAsync(manager);
        var variants = new List<(int Id, string ETag, string Sku)>();
        for (var i = 0; i < 8; i++) variants.Add(await NewVariantAsync(manager, familyId, fractional));

        // Per variant: (a) the unit change F -> I and (b) create a FRACTIONAL draft for it and post it, started together.
        var outcomes = await Task.WhenAll(variants.Select(v => Task.Run(async () =>
        {
            var change = Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", VariantBody(v.Sku, integral, "10.00"), ifMatch: v.ETag));
            var flow = Task.Run(async () =>
            {
                var created = await Send(manager, Request(HttpMethod.Post, Documents, Lines(Line(v.Id, "WAREHOUSE", "1.500"))));
                if (created.Status != HttpStatusCode.Created) return (Create: created.Summary, Post: "-");
                var posted = await Send(manager, Request(HttpMethod.Post, Path(Root(created).GetProperty("openingBalanceId").GetInt64(), "post"), ifMatch: created.ETag, key: "race-" + Guid.NewGuid()));
                return (Create: created.Summary, Post: posted.Summary);
            }, Ct);
            return (v.Id, Change: (await change).Summary, Flow: await flow);
        }, Ct)));

        // Legal outcomes depend on who got the locks first; the invariant below must hold for each of them.
        foreach (var o in outcomes)
        {
            var changed = o.Change == "200";
            if (changed)
            {
                Assert.True(o.Flow.Create == "400 VALIDATION_FAILED" || o.Flow.Post == "409 FRACTION_NOT_ALLOWED", $"variant {o.Id}: {o}");
            }
            else
            {
                Assert.Equal("409 IN_USE", o.Change); // the fractional draft (or its posted movement) was there first
                Assert.Equal("201", o.Flow.Create);
            }

            // summaries look like "500 INTERNAL_ERROR": match the status prefix, never the whole string
            foreach (var summary in new[] { o.Change, o.Flow.Create, o.Flow.Post })
            {
                Assert.DoesNotMatch(@"^50d", summary);
            }
        }

        Assert.Equal(0, await FractionalMovementsOnIntegralUnitsAsync());
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Concurrent_unit_changes_of_a_variant_without_stock_exactly_one_wins()
    {
        var manager = fx.Manager();
        var units = await UnitsAsync();
        var v = await NewVariantAsync(manager, await NewFamilyAsync(manager), units[0]);

        var replies = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            Task.Run(() => Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", VariantBody(v.Sku, units[1 + i % (units.Length - 1)], "10.00"), ifMatch: v.ETag)), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(4, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        await StockScenario.AssertIntegrityAsync(fx);
    }
}
