using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>Catalog slices S4 and S5 (contract 0.5.5, ADR-047) over real HTTP and LocalDB: shelves, variant shelf assignment, stock policy, usage guards, concurrency.</summary>
[Trait("Category", "LocalDb")]
public class CatalogShelfApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static JsonElement Root(Reply r) => JsonDocument.Parse(r.Body).RootElement;

    private static string Code() => "R-" + Guid.NewGuid().ToString("N")[..12];

    private async Task<int> UnitAsync(bool fractions)
    {
        await using var db = fx.Db.CreateContext();
        return await db.Units.AsNoTracking().Where(u => u.AllowsFractionalQuantity == fractions).OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(Ct);
    }

    private async Task<(int Id, string ETag)> NewShelfAsync(HttpClient manager, string? code = null)
    {
        var r = await Send(manager, Request(HttpMethod.Post, "/api/v1/shelves", new { code = code ?? Code(), name = "Raf" }));
        Assert.Equal("201", r.Summary);
        return (Root(r).GetProperty("shelfId").GetInt32(), r.ETag!);
    }

    private async Task<(int Id, string ETag)> NewVariantAsync(HttpClient manager, object? shelfId = null, bool fractions = true)
    {
        var category = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = "Kat " + Guid.NewGuid().ToString("N")[..10] }))).GetProperty("categoryId").GetInt32();
        var family = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "Aile", categoryId = category, brandId = (int?)null }))).GetProperty("productFamilyId").GetInt32();
        var unit = await UnitAsync(fractions);
        object body = shelfId is null
            ? new { sku = "S4-" + Guid.NewGuid().ToString("N")[..12], unitId = unit, salesPrice = "10.00" }
            : new { sku = "S4-" + Guid.NewGuid().ToString("N")[..12], unitId = unit, salesPrice = "10.00", shelfId };
        var r = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{family}/variants", body));
        Assert.Equal("201", r.Summary);
        return (Root(r).GetProperty("variantId").GetInt32(), r.ETag!);
    }

    private Task<Reply> AssignAsync(HttpClient c, int variantId, string etag, int? shelfId) =>
        Send(c, Request(HttpMethod.Put, $"/api/v1/variants/{variantId}/shelf-assignment", new { shelfId }, ifMatch: etag));

    private Task<Reply> DeactivateShelfAsync(HttpClient c, int shelfId, string etag) =>
        Send(c, Request(HttpMethod.Post, $"/api/v1/shelves/{shelfId}/deactivate", null, ifMatch: etag));

    // ---------- shelves ----------

    [Fact]
    public async Task Create_update_and_list_shelves_with_etags_duplicates_and_filters()
    {
        var manager = fx.Manager();
        var code = Code();
        var created = await Send(manager, Request(HttpMethod.Post, "/api/v1/shelves", new { code, name = " Koridor A " }));
        Assert.Equal("201", created.Summary);
        Assert.Null(created.Location);
        Assert.Equal("Koridor A", Root(created).GetProperty("name").GetString());
        Assert.True(Root(created).GetProperty("isActive").GetBoolean());
        Assert.Equal(created.ETag, Root(created).GetProperty("etag").GetString());
        var id = Root(created).GetProperty("shelfId").GetInt32();

        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Post, "/api/v1/shelves", new { code = code.ToLowerInvariant(), name = "x" }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/shelves", new { code = new string('c', 33), name = "x" }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/shelves", new { code = "x" }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/shelves", new { code = "x", name = "y", extra = 1 }))).Summary);

        var path = $"/api/v1/shelves/{id}";
        var other = await NewShelfAsync(manager);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, new { code, name = "Yeni" }))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, new { code, name = "Yeni" }, ifMatch: "\"stale\""))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/shelves/2000000000", new { code, name = "Yeni" }, ifMatch: created.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, "/api/v1/shelves/abc", new { code, name = "Yeni" }, ifMatch: created.ETag))).Summary);
        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Put, path, new { code = Root(await Send(manager, Request(HttpMethod.Get, "/api/v1/shelves?isActive=true&pageSize=100&sort=-shelfId")))
            .GetProperty("items").EnumerateArray().First(i => i.GetProperty("shelfId").GetInt32() == other.Id).GetProperty("code").GetString(), name = "Yeni" }, ifMatch: created.ETag))).Summary);

        var updated = await Send(manager, Request(HttpMethod.Put, path, new { code, name = "Yeni" }, ifMatch: created.ETag));
        Assert.Equal("200", updated.Summary);
        Assert.NotEqual(created.ETag, updated.ETag);

        var deactivated = await DeactivateShelfAsync(manager, other.Id, other.ETag);
        Assert.Equal("200", deactivated.Summary);
        Assert.False(Root(deactivated).GetProperty("isActive").GetBoolean());
        var again = await DeactivateShelfAsync(manager, other.Id, deactivated.ETag!);
        Assert.Equal("200", again.Summary); // no-op
        Assert.Equal(deactivated.ETag, again.ETag);

        var inactive = Root(await Send(manager, Request(HttpMethod.Get, "/api/v1/shelves?isActive=false&pageSize=100"))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("shelfId").GetInt32()).ToArray();
        Assert.Contains(other.Id, inactive);
        Assert.DoesNotContain(id, inactive);
        var page = Root(await Send(manager, Request(HttpMethod.Get, "/api/v1/shelves?sort=-shelfId&pageSize=1&page=1")));
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());
        Assert.True(page.GetProperty("totalCount").GetInt32() >= 2);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, "/api/v1/shelves?sort=name"))).Summary);
    }

    [Fact]
    public async Task Shelf_reads_are_open_to_every_role_and_writes_are_manager_only_with_csrf_on_cookies()
    {
        var manager = fx.Manager();
        var shelf = await NewShelfAsync(manager);
        foreach (var role in AuthRoles.All)
        {
            Assert.Equal("200", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, "/api/v1/shelves"))).Summary);
        }

        foreach (var role in AuthRoles.All.Where(r => r != AuthRoles.Manager))
        {
            var c = fx.ClientWithBearer(role);
            Assert.Equal("403 FORBIDDEN", (await Send(c, Request(HttpMethod.Post, "/api/v1/shelves", new { code = Code(), name = "x" }))).Summary);
            Assert.Equal("403 FORBIDDEN", (await Send(c, Request(HttpMethod.Put, $"/api/v1/shelves/{shelf.Id}", new { code = Code(), name = "x" }, ifMatch: shelf.ETag))).Summary);
            Assert.Equal("403 FORBIDDEN", (await DeactivateShelfAsync(c, shelf.Id, shelf.ETag)).Summary);
        }

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, "/api/v1/shelves"))).Summary);
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Request(HttpMethod.Post, "/api/v1/shelves", new { code = Code(), name = "x" }))).Summary);
        Assert.Equal("201", (await Send(web.Client, Request(HttpMethod.Post, "/api/v1/shelves", new { code = Code(), name = "x" }, xsrf: web.Xsrf))).Summary);
    }

    // ---------- assignment ----------

    [Fact]
    public async Task Assignment_changes_the_variant_etag_closes_the_previous_row_and_shows_in_the_detail_and_history()
    {
        var manager = fx.Manager();
        var a = await NewShelfAsync(manager);
        var b = await NewShelfAsync(manager);
        var variant = await NewVariantAsync(manager); // A4: no shelf at creation

        var detail = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}"));
        Assert.Equal(JsonValueKind.Null, Root(detail).GetProperty("shelfAssignment").ValueKind);
        Assert.Equal(0, Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/shelf-assignments"))).GetProperty("items").GetArrayLength());

        var first = await AssignAsync(manager, variant.Id, variant.ETag, a.Id);
        Assert.Equal("200", first.Summary);
        Assert.NotEqual(variant.ETag, first.ETag);
        Assert.Equal(a.Id, Root(first).GetProperty("shelfAssignment").GetProperty("shelfId").GetInt32());
        var second = await AssignAsync(manager, variant.Id, first.ETag!, b.Id);
        Assert.Equal("200", second.Summary);

        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}"));
        Assert.Equal(second.ETag, get.ETag);
        Assert.Equal(b.Id, Root(get).GetProperty("shelfAssignment").GetProperty("shelfId").GetInt32());

        var history = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/shelf-assignments"))).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([b.Id, a.Id], history.Select(h => h.GetProperty("shelf").GetProperty("shelfId").GetInt32()));
        Assert.Equal(JsonValueKind.Null, history[0].GetProperty("endedAt").ValueKind);
        Assert.EndsWith("Z", history[1].GetProperty("endedAt").GetString());

        var cleared = await AssignAsync(manager, variant.Id, second.ETag!, null);
        Assert.Equal("200", cleared.Summary);
        Assert.Equal(JsonValueKind.Null, Root(cleared).GetProperty("shelfAssignment").ValueKind);
        Assert.Equal(2, Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/shelf-assignments"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Assignment_errors_stale_428_404_inactive_or_unknown_shelf_and_history_404()
    {
        var manager = fx.Manager();
        var shelf = await NewShelfAsync(manager);
        var inactive = await NewShelfAsync(manager);
        Assert.Equal("200", (await DeactivateShelfAsync(manager, inactive.Id, inactive.ETag)).Summary);
        var variant = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{variant.Id}/shelf-assignment";

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, new { shelfId = shelf.Id }))).Summary);
        Assert.Equal("409 STALE_VERSION", (await AssignAsync(manager, variant.Id, "\"stale\"", shelf.Id)).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await AssignAsync(manager, 2000000000, variant.ETag, shelf.Id)).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/abc/shelf-assignment", new { shelfId = shelf.Id }, ifMatch: variant.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { }, ifMatch: variant.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { shelfId = "x" }, ifMatch: variant.ETag))).Summary);
        foreach (var bad in new[] { inactive.Id, 2000000000 })
        {
            var r = await AssignAsync(manager, variant.Id, variant.ETag, bad);
            Assert.Equal("400 VALIDATION_FAILED", r.Summary);
            Assert.True(Root(r).GetProperty("errors").TryGetProperty("shelfId", out _));
        }

        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Get, "/api/v1/variants/2000000000/shelf-assignments"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, "/api/v1/variants/abc/shelf-assignments"))).Summary);
        foreach (var role in AuthRoles.All.Where(r => r != AuthRoles.Manager))
        {
            Assert.Equal("403 FORBIDDEN", (await AssignAsync(fx.ClientWithBearer(role), variant.Id, variant.ETag, shelf.Id)).Summary);
            Assert.Equal("200", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/shelf-assignments"))).Summary);
        }
    }

    [Fact]
    public async Task Create_variant_with_a_shelf_assigns_it_and_rejects_an_inactive_or_unknown_shelf()
    {
        var manager = fx.Manager();
        var shelf = await NewShelfAsync(manager);
        var inactive = await NewShelfAsync(manager);
        await DeactivateShelfAsync(manager, inactive.Id, inactive.ETag);

        var variant = await NewVariantAsync(manager, shelf.Id);
        var get = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}")));
        Assert.Equal(shelf.Id, get.GetProperty("shelfAssignment").GetProperty("shelfId").GetInt32());
        Assert.Equal(1, Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/shelf-assignments"))).GetProperty("items").GetArrayLength());

        var unit = await UnitAsync(true);
        var family = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new
        {
            name = "A", categoryId = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = "K " + Guid.NewGuid().ToString("N")[..10] }))).GetProperty("categoryId").GetInt32(), brandId = (int?)null,
        }))).GetProperty("productFamilyId").GetInt32();
        foreach (var bad in new[] { inactive.Id, 2000000000 })
        {
            var r = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{family}/variants", new { sku = "S4-" + Guid.NewGuid().ToString("N")[..12], unitId = unit, salesPrice = "1.00", shelfId = bad }));
            Assert.Equal("400 VALIDATION_FAILED", r.Summary);
            Assert.True(Root(r).GetProperty("errors").TryGetProperty("shelfId", out _));
        }
    }

    [Fact]
    public async Task Deactivating_a_shelf_is_in_use_while_an_active_variant_is_assigned_and_activation_needs_an_active_shelf()
    {
        var manager = fx.Manager();
        var shelf = await NewShelfAsync(manager);
        var variant = await NewVariantAsync(manager, shelf.Id);

        Assert.Equal("409 IN_USE", (await DeactivateShelfAsync(manager, shelf.Id, shelf.ETag)).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Post, $"/api/v1/shelves/{shelf.Id}/deactivate", null))).Summary);
        Assert.Equal("409 STALE_VERSION", (await DeactivateShelfAsync(manager, shelf.Id, "\"stale\"")).Summary);

        // OQ-8: an inactive variant does not block; after that the variant cannot be activated while its shelf is inactive.
        var off = await Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{variant.Id}/deactivate", null, ifMatch: variant.ETag));
        Assert.Equal("200", off.Summary);
        var shelfNow = Root(await Send(manager, Request(HttpMethod.Get, "/api/v1/shelves?pageSize=100&sort=-shelfId"))).GetProperty("items").EnumerateArray().First(i => i.GetProperty("shelfId").GetInt32() == shelf.Id).GetProperty("etag").GetString();
        Assert.Equal("200", (await DeactivateShelfAsync(manager, shelf.Id, shelfNow!)).Summary);

        var on = await Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{variant.Id}/activate", null, ifMatch: off.ETag));
        Assert.Equal("409 IN_USE", on.Summary);
        Assert.Contains("inactive", Root(on).GetProperty("detail").GetString());

        // Reassigning to an active shelf lets it activate; clearing the shelf does too (A4).
        var other = await NewShelfAsync(manager);
        var assigned = await AssignAsync(manager, variant.Id, off.ETag!, other.Id);
        Assert.Equal("200", assigned.Summary);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{variant.Id}/activate", null, ifMatch: assigned.ETag))).Summary);
    }

    [Fact]
    public async Task Concurrent_shelf_deactivation_and_assignment_never_leave_an_active_variant_on_an_inactive_shelf()
    {
        var manager = fx.Manager();
        for (var i = 0; i < 4; i++)
        {
            var shelf = await NewShelfAsync(manager);
            var variant = await NewVariantAsync(manager);
            var replies = await Task.WhenAll(AssignAsync(manager, variant.Id, variant.ETag, shelf.Id), DeactivateShelfAsync(manager, shelf.Id, shelf.ETag));

            Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "200", "400 VALIDATION_FAILED", "409 IN_USE" }));
            var state = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}")));
            if (state.GetProperty("shelfAssignment").ValueKind != JsonValueKind.Null && state.GetProperty("isActive").GetBoolean())
            {
                Assert.True(state.GetProperty("shelfAssignment").GetProperty("isActive").GetBoolean());
            }
        }
    }

    [Fact]
    public async Task Concurrent_assignments_with_the_same_if_match_exactly_one_wins()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager);
        var shelves = new[] { await NewShelfAsync(manager), await NewShelfAsync(manager), await NewShelfAsync(manager) };

        var replies = await Task.WhenAll(shelves.Select(s => AssignAsync(manager, variant.Id, variant.ETag, s.Id)));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(2, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        Assert.Equal(1, Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}/shelf-assignments"))).GetProperty("items").EnumerateArray().Count(i => i.GetProperty("endedAt").ValueKind == JsonValueKind.Null));
    }

    // ---------- stock policy ----------

    private static object Policy(string? shelfMin = null, string? request = null, string? warehouseMin = null, string? target = null) =>
        new { shelfMinimum = shelfMin, shelfRequestQuantity = request, warehouseMinimum = warehouseMin, targetStock = target };

    [Fact]
    public async Task Stock_policy_is_saved_bumps_the_variant_etag_and_is_returned_by_both_variant_reads()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{variant.Id}/stock-policy";

        var initial = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}"))).GetProperty("stockPolicy");
        Assert.All(initial.EnumerateObject(), p => Assert.Equal(JsonValueKind.Null, p.Value.ValueKind)); // A5: all unset

        var ok = await Send(manager, Request(HttpMethod.Put, path, Policy("10.000", "30.000", "100.000", "400.000"), ifMatch: variant.ETag));
        Assert.Equal("200", ok.Summary);
        Assert.NotEqual(variant.ETag, ok.ETag);
        Assert.Equal("30.000", Root(ok).GetProperty("stockPolicy").GetProperty("shelfRequestQuantity").GetString());
        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}"));
        Assert.Equal(ok.ETag, get.ETag);
        Assert.Equal("400.000", Root(get).GetProperty("stockPolicy").GetProperty("targetStock").GetString());

        var cleared = await Send(manager, Request(HttpMethod.Put, path, Policy(), ifMatch: ok.ETag));
        Assert.Equal("200", cleared.Summary);
        Assert.Equal(JsonValueKind.Null, Root(cleared).GetProperty("stockPolicy").GetProperty("targetStock").ValueKind);
    }

    [Fact]
    public async Task Stock_policy_validation_stale_428_404_and_fraction_rules()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager);
        var whole = await NewVariantAsync(manager, fractions: false);
        var path = $"/api/v1/variants/{variant.Id}/stock-policy";

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, Policy()))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, Policy(), ifMatch: "\"stale\""))).Summary);
        Assert.Equal("404 VARIANT_NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/2000000000/stock-policy", Policy(), ifMatch: variant.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, "/api/v1/variants/abc/stock-policy", Policy(), ifMatch: variant.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { shelfMinimum = "1.000" }, ifMatch: variant.ETag))).Summary); // all four members are required keys
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { shelfMinimum = 1, shelfRequestQuantity = (string?)null, warehouseMinimum = (string?)null, targetStock = (string?)null }, ifMatch: variant.ETag))).Summary);

        var bad = await Send(manager, Request(HttpMethod.Put, path, Policy("10", "0.000", "100.000", "99.000"), ifMatch: variant.ETag));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        Assert.Equal(["shelfMinimum", "shelfRequestQuantity", "targetStock"], Root(bad).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order());

        var fraction = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{whole.Id}/stock-policy", Policy("1.500"), ifMatch: whole.ETag));
        Assert.Equal("400 VALIDATION_FAILED", fraction.Summary);
        Assert.True(Root(fraction).GetProperty("errors").TryGetProperty("shelfMinimum", out _));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{whole.Id}/stock-policy", Policy("2.000"), ifMatch: whole.ETag))).Summary);
    }

    [Fact]
    public async Task Stock_policy_is_manager_only_and_concurrent_writes_with_one_if_match_have_one_winner()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{variant.Id}/stock-policy";

        foreach (var role in AuthRoles.All.Where(r => r != AuthRoles.Manager))
        {
            Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Put, path, Policy(), ifMatch: variant.ETag))).Summary);
        }

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Put, path, Policy(), ifMatch: variant.ETag))).Summary);
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Request(HttpMethod.Put, path, Policy(), ifMatch: variant.ETag))).Summary);

        var replies = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Send(manager, Request(HttpMethod.Put, path, Policy(shelfMin: $"{i}.000"), ifMatch: variant.ETag))));
        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(3, replies.Count(r => r.Summary == "409 STALE_VERSION"));
    }

    // ---------- Review round: policy vs unit, more concurrency ----------

    [Fact]
    public async Task A_unit_change_to_a_unit_without_fractions_is_409_IN_USE_while_the_policy_holds_fractions()
    {
        var manager = fx.Manager();
        var variant = await NewVariantAsync(manager); // fractional unit
        var wholeUnit = await UnitAsync(false);
        var policy = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{variant.Id}/stock-policy", Policy("2.500"), ifMatch: variant.ETag));
        var sku = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}"))).GetProperty("sku").GetString();
        object Body() => new { sku, unitId = wholeUnit, salesPrice = "10.00" };

        var blocked = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{variant.Id}", Body(), ifMatch: policy.ETag));
        Assert.Equal("409 IN_USE", blocked.Summary);
        Assert.Contains("stock policy", Root(blocked).GetProperty("detail").GetString());

        var fixedPolicy = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{variant.Id}/stock-policy", Policy("2.000"), ifMatch: policy.ETag));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{variant.Id}", Body(), ifMatch: fixedPolicy.ETag))).Summary);
    }

    [Fact]
    public async Task Concurrent_variant_activation_and_shelf_deactivation_allow_exactly_one_to_win()
    {
        var manager = fx.Manager();
        for (var i = 0; i < 4; i++)
        {
            var shelf = await NewShelfAsync(manager);
            var variant = await NewVariantAsync(manager, shelf.Id);
            var off = await Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{variant.Id}/deactivate", null, ifMatch: variant.ETag));
            Assert.Equal("200", off.Summary);

            var replies = await Task.WhenAll(
                Send(manager, Request(HttpMethod.Post, $"/api/v1/variants/{variant.Id}/activate", null, ifMatch: off.ETag)),
                DeactivateShelfAsync(manager, shelf.Id, shelf.ETag));

            Assert.Contains((replies[0].Summary, replies[1].Summary), new[] { ("200", "409 IN_USE"), ("409 IN_USE", "200") });
            var state = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{variant.Id}")));
            Assert.False(state.GetProperty("isActive").GetBoolean() && !state.GetProperty("shelfAssignment").GetProperty("isActive").GetBoolean());
        }
    }

    [Fact]
    public async Task Concurrent_variant_create_with_a_shelf_and_shelf_deactivation_allow_exactly_one_to_win()
    {
        var manager = fx.Manager();
        var unit = await UnitAsync(true);
        for (var i = 0; i < 4; i++)
        {
            var shelf = await NewShelfAsync(manager);
            var category = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = "K " + Guid.NewGuid().ToString("N")[..10] }))).GetProperty("categoryId").GetInt32();
            var family = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "A", categoryId = category, brandId = (int?)null }))).GetProperty("productFamilyId").GetInt32();
            var sku = "S4-" + Guid.NewGuid().ToString("N")[..12];

            var replies = await Task.WhenAll(
                Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{family}/variants", new { sku, unitId = unit, salesPrice = "1.00", shelfId = shelf.Id })),
                DeactivateShelfAsync(manager, shelf.Id, shelf.ETag));

            Assert.Contains((replies[0].Summary, replies[1].Summary), new[] { ("201", "409 IN_USE"), ("400 VALIDATION_FAILED", "200") });
            if (replies[0].Summary == "201")
            {
                var state = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{Root(replies[0]).GetProperty("variantId").GetInt32()}")));
                Assert.True(state.GetProperty("shelfAssignment").GetProperty("isActive").GetBoolean());
            }
        }
    }
}
