using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-055 S4: one audit row per effective catalog write, in the write's own transaction, none on no-op or refusal (real HTTP, LocalDB).</summary>
[Trait("Category", "LocalDb")]
public class CatalogAuditApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static JsonElement Root(Reply r) => JsonDocument.Parse(r.Body).RootElement;

    private sealed record Row(string EventType, string? Actor, string Changes);

    private async Task<List<Row>> RowsAsync(string entityType, int id)
    {
        await using var db = fx.Db.CreateContext();
        var rows = await db.AuditEvents.AsNoTracking().Where(e => e.EntityType == entityType && e.EntityId == id.ToString()).OrderBy(e => e.Id).ToListAsync(Ct);
        return rows.Select(e => new Row(e.EventType, e.ActorUserId?.ToString("D"), e.Changes)).ToList();
    }

    private static string Changes(params (string Field, string? Old, string? New)[] c) =>
        JsonSerializer.Serialize(c.Select(x => new { field = x.Field, old = x.Old, @new = x.New }));

    private async Task<string> ActorAsync(string role) => (await fx.SharedMobileAsync(role)).User.Id.ToString("D");

    private async Task<(int Id, string ETag, string Sku, int Unit)> NewVariantAsync(HttpClient manager, string price = "10.00")
    {
        await using var db = fx.Db.CreateContext();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(Ct);
        var family = Root(await Send(manager, Request(HttpMethod.Post, "/api/v1/product-families", new { name = "Aile", categoryId = fx.CategoryIdsByName.Values.First(), brandId = (int?)null })))
            .GetProperty("productFamilyId").GetInt32();
        var sku = "AU-" + Guid.NewGuid().ToString("N")[..12];
        var r = await Send(manager, Request(HttpMethod.Post, $"/api/v1/product-families/{family}/variants", new { sku, unitId = unit, salesPrice = price }));
        Assert.Equal("201", r.Summary);
        return (Root(r).GetProperty("variantId").GetInt32(), r.ETag!, sku, unit);
    }

    [Fact]
    public async Task Create_variant_appends_nothing_price_change_appends_one_row_and_noop_none()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager);
        Assert.Empty(await RowsAsync("Variant", v.Id));
        var path = $"/api/v1/variants/{v.Id}";

        var same = await Send(manager, Request(HttpMethod.Put, path, new { sku = v.Sku, unitId = v.Unit, salesPrice = "10.00" }, ifMatch: v.ETag));
        Assert.Equal("200", same.Summary);
        Assert.Empty(await RowsAsync("Variant", v.Id)); // no-op update: nothing appended

        var changed = await Send(manager, Request(HttpMethod.Put, path, new { sku = v.Sku, unitId = v.Unit, salesPrice = "12.50" }, ifMatch: same.ETag));
        Assert.Equal("200", changed.Summary);
        var row = Assert.Single(await RowsAsync("Variant", v.Id));
        Assert.Equal("VariantPriceChanged", row.EventType);
        Assert.Equal(await ActorAsync(AuthRoles.Manager), row.Actor);
        Assert.Equal(Changes(("salesPrice", "10.00", "12.50")), row.Changes);

        // a refused write (stale ETag, validation, duplicate SKU) adds nothing
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, new { sku = v.Sku, unitId = v.Unit, salesPrice = "99.00" }, ifMatch: v.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { sku = v.Sku, unitId = v.Unit, salesPrice = "0.00" }, ifMatch: changed.ETag))).Summary);
        var other = await NewVariantAsync(manager);
        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Put, path, new { sku = other.Sku, unitId = v.Unit, salesPrice = "77.00" }, ifMatch: changed.ETag))).Summary);
        Assert.Single(await RowsAsync("Variant", v.Id));
        Assert.Empty(await RowsAsync("Variant", other.Id));
    }

    [Fact]
    public async Task Unit_change_appends_unit_codes_and_price_plus_unit_appends_one_row_each()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager);
        int other;
        string oldCode, newCode;
        await using (var db = fx.Db.CreateContext())
        {
            var units = await db.Units.AsNoTracking().OrderBy(u => u.Id).ToListAsync(Ct);
            other = units.First(u => u.Id != v.Unit).Id;
            oldCode = units.Single(u => u.Id == v.Unit).Code;
            newCode = units.Single(u => u.Id == other).Code;
        }

        var r = await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", new { sku = v.Sku, unitId = other, salesPrice = "11.00" }, ifMatch: v.ETag));
        Assert.Equal("200", r.Summary);
        var rows = await RowsAsync("Variant", v.Id);
        Assert.Equal(["VariantPriceChanged", "VariantUnitChanged"], rows.Select(x => x.EventType).Order().ToArray());
        Assert.Equal(Changes(("unit", oldCode, newCode)), rows.Single(x => x.EventType == "VariantUnitChanged").Changes);
        Assert.Equal(Changes(("salesPrice", "10.00", "11.00")), rows.Single(x => x.EventType == "VariantPriceChanged").Changes);
    }

    [Fact]
    public async Task Stock_policy_audits_only_the_changed_fields_and_nothing_when_identical()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{v.Id}/stock-policy";
        object Policy(string? a, string? b, string? c, string? d) => new { shelfMinimum = a, shelfRequestQuantity = b, warehouseMinimum = c, targetStock = d };

        var first = await Send(manager, Request(HttpMethod.Put, path, Policy("10.000", "30.000", "100.000", "400.000"), ifMatch: v.ETag));
        Assert.Equal("200", first.Summary);
        var again = await Send(manager, Request(HttpMethod.Put, path, Policy("10.000", "30.000", "100.000", "400.000"), ifMatch: first.ETag));
        Assert.Equal("200", again.Summary);
        var second = await Send(manager, Request(HttpMethod.Put, path, Policy("10.000", null, "100.000", "450.000"), ifMatch: again.ETag));
        Assert.Equal("200", second.Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, Policy("1.000", "0.000", null, null), ifMatch: second.ETag))).Summary);

        var rows = await RowsAsync("Variant", v.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("StockPolicyChanged", r.EventType));
        Assert.Equal(Changes(("shelfMinimum", null, "10.000"), ("shelfRequestQuantity", null, "30.000"), ("warehouseMinimum", null, "100.000"), ("targetStock", null, "400.000")), rows[0].Changes);
        Assert.Equal(Changes(("shelfRequestQuantity", "30.000", null), ("targetStock", "400.000", "450.000")), rows[1].Changes);
        var managerId = await ActorAsync(AuthRoles.Manager);
        Assert.All(rows, r => Assert.Equal(managerId, r.Actor));
    }

    [Fact]
    public async Task Unit_change_refused_with_409_in_use_appends_nothing()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager);
        int other;
        await using (var db = fx.Db.CreateContext()) other = (await db.Units.AsNoTracking().Select(u => u.Id).ToListAsync(Ct)).First(u => u != v.Unit);
        await fx.CreateDraftAsync(manager, Line(v.Id, "WAREHOUSE", "5.000")); // a DRAFT opening line blocks the unit change
        Assert.Equal("409 IN_USE", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}", new { sku = v.Sku, unitId = other, salesPrice = "15.00" }, ifMatch: v.ETag))).Summary);
        Assert.Empty(await RowsAsync("Variant", v.Id));
    }

    [Fact]
    public async Task Clearing_all_four_policy_fields_audits_each_as_set_to_null()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{v.Id}/stock-policy";
        var set = await Send(manager, Request(HttpMethod.Put, path, new { shelfMinimum = "1.000", shelfRequestQuantity = "2.000", warehouseMinimum = "3.000", targetStock = "4.000" }, ifMatch: v.ETag));
        Assert.Equal("200", set.Summary);
        var clear = await Send(manager, Request(HttpMethod.Put, path, new { shelfMinimum = (string?)null, shelfRequestQuantity = (string?)null, warehouseMinimum = (string?)null, targetStock = (string?)null }, ifMatch: set.ETag));
        Assert.Equal("200", clear.Summary);
        var rows = await RowsAsync("Variant", v.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal(Changes(("shelfMinimum", "1.000", null), ("shelfRequestQuantity", "2.000", null), ("warehouseMinimum", "3.000", null), ("targetStock", "4.000", null)), rows[1].Changes);
    }

    [Fact]
    public async Task Activation_toggle_appends_one_row_and_a_repeat_none()
    {
        var manager = fx.Manager();
        var v = await NewVariantAsync(manager);
        var path = $"/api/v1/variants/{v.Id}";
        var off = await Send(manager, Request(HttpMethod.Post, path + "/deactivate", ifMatch: v.ETag));
        Assert.Equal("200", off.Summary);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, path + "/deactivate", ifMatch: off.ETag))).Summary); // no-op
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Post, path + "/activate", ifMatch: v.ETag))).Summary);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, path + "/activate", ifMatch: off.ETag))).Summary);

        var rows = await RowsAsync("Variant", v.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("VariantActivationChanged", r.EventType));
        Assert.Equal(Changes(("isActive", "true", "false")), rows[0].Changes);
        Assert.Equal(Changes(("isActive", "false", "true")), rows[1].Changes);
    }

    [Fact]
    public async Task Supplier_create_update_deactivate_are_audited_with_changed_fields_only_and_email_never()
    {
        var purchasing = fx.ClientWithBearer(AuthRoles.Purchasing);
        var code = "AU-" + Guid.NewGuid().ToString("N")[..12];
        object Body(string name, string? email, string? contact = "Ayse", string? phone = "555", string? address = "Ankara") => new { code, name, contactName = contact, phone, email, address };

        var created = await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body("Firma", "a@b.example")));
        Assert.Equal("201", created.Summary);
        var id = Root(created).GetProperty("supplierId").GetInt32();
        var actor = await ActorAsync(AuthRoles.Purchasing);

        var upd = await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/suppliers/{id}", Body("Firma", "a@b.example"), ifMatch: created.ETag));
        Assert.Equal("200", upd.Summary); // identical: no row
        var renamed = await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/suppliers/{id}", Body("Yeni Ad", "c@d.example", "Ayse2", null, "Izmir"), ifMatch: upd.ETag));
        Assert.Equal("200", renamed.Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/suppliers/{id}", Body("X", null), ifMatch: created.ETag))).Summary);
        var off = await Send(purchasing, Request(HttpMethod.Post, $"/api/v1/suppliers/{id}/deactivate", ifMatch: renamed.ETag));
        Assert.Equal("200", off.Summary);
        Assert.Equal("200", (await Send(purchasing, Request(HttpMethod.Post, $"/api/v1/suppliers/{id}/deactivate", ifMatch: off.ETag))).Summary); // no-op

        var rows = await RowsAsync("Supplier", id);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => { Assert.Equal("SupplierChanged", r.EventType); Assert.Equal(actor, r.Actor); Assert.DoesNotContain("example", r.Changes); });
        Assert.Equal(Changes(("code", null, code), ("name", null, "Firma"), ("contactName", null, "set"), ("phone", null, "set"), ("address", null, "set")), rows[0].Changes);
        Assert.Equal(Changes(("name", "Firma", "Yeni Ad"), ("contactName", "set", "changed"), ("phone", "set", "cleared"), ("address", "set", "changed")), rows[1].Changes);
        Assert.All(rows, r => { foreach (var pii in new[] { "Ayse", "Ayse2", "555", "Ankara", "Izmir" }) Assert.DoesNotContain(pii, r.Changes); });
        Assert.Equal(Changes(("isActive", "true", "false")), rows[2].Changes);

        // a duplicate code refuses the create: no row for any id
        Assert.Equal("409 DUPLICATE_VALUE", (await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers", Body("Zwei", null)))).Summary);
        Assert.Equal(3, (await RowsAsync("Supplier", id)).Count); // the refused create never got an id: nothing was added for this supplier

        // an e-mail-only update appends nothing
        var emailOnly = await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/suppliers/{id}", Body("Yeni Ad", "z@y.example", "Ayse2", null, "Izmir"), ifMatch: off.ETag));
        Assert.Equal("200", emailOnly.Summary);
        Assert.Equal(3, (await RowsAsync("Supplier", id)).Count);
    }

    [Fact]
    public async Task Variant_supplier_mapping_replace_appends_one_row_with_supplier_ids_and_none_when_unchanged()
    {
        var manager = fx.Manager();
        var purchasing = fx.ClientWithBearer(AuthRoles.Purchasing);
        var v = await NewVariantAsync(manager);
        async Task<int> NewSupplierAsync() => Root(await Send(purchasing, Request(HttpMethod.Post, "/api/v1/suppliers",
            new { code = "AU-" + Guid.NewGuid().ToString("N")[..12], name = "F", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null }))).GetProperty("supplierId").GetInt32();
        var a = await NewSupplierAsync();
        var b = await NewSupplierAsync();
        Task<Reply> Replace(string etag, params (int Id, bool Default)[] items) => Send(purchasing, Request(HttpMethod.Put, $"/api/v1/variants/{v.Id}/suppliers",
            new { suppliers = items.Select(i => new { supplierId = i.Id, isDefault = i.Default }).ToArray() }, ifMatch: etag));

        var first = await Replace(v.ETag, (b, false), (a, true));
        Assert.Equal("200", first.Summary);
        var same = await Replace(first.ETag!, (a, true), (b, false));
        Assert.Equal("200", same.Summary); // same set and default: no row
        var second = await Replace(same.ETag!, (a, false));
        Assert.Equal("200", second.Summary);
        Assert.Equal("409 STALE_VERSION", (await Replace(v.ETag, (b, true))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Replace(second.ETag!, (a, true), (a, false))).Summary);

        var rows = await RowsAsync("Variant", v.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("SupplierMappingReplaced", r.EventType));
        Assert.Equal(Changes(("suppliers", "", $"{a}*,{b}")), rows[0].Changes);
        Assert.Equal(Changes(("suppliers", $"{a}*,{b}", $"{a}")), rows[1].Changes);
        Assert.Equal(await ActorAsync(AuthRoles.Purchasing), rows[0].Actor);
    }
}
