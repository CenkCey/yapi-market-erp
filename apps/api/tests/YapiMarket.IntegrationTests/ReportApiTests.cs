using System.Globalization;
using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-056 S1 (contract 0.5.22): sales reports R1 to R3 and the <c>listSales</c> date filters. Each class owns its database; every test uses its own date window
/// in 2026 (sales are moved there with a raw UPDATE of <c>CreatedAt</c>) so tests never see each other's sales.
/// </summary>
[Trait("Category", "LocalDb")]
public class ReportApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Summary = "/api/v1/reports/sales/summary";
    private const string Top = "/api/v1/reports/sales/top-variants";
    private const string ByGroup = "/api/v1/reports/sales/by-group";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewKey() => "rep-" + Guid.NewGuid();

    private static string Num(decimal v) => v.ToString(CultureInfo.InvariantCulture);

    private Task<Reply> GetAs(string role, string path) => Reply.SendAsync(fx.ClientWithBearer(role), Request(HttpMethod.Get, path), Ct);

    private async Task<JsonElement> OkAsync(string path, string schema)
    {
        var reply = await GetAs(AuthRoles.Manager, path);
        Assert.Equal("200", reply.Summary);
        var errors = await SchemaCheck.ValidateAsync(schema, reply.Body);
        Assert.True(errors.Count == 0, string.Join("; ", errors));
        return JsonDocument.Parse(reply.Body).RootElement.Clone();
    }

    private async Task StockAsync(int variantId, string shelf)
    {
        var draft = await fx.CreateDraftAsync(fx.Manager(), Line(variantId, "SHELF_AREA", shelf));
        Assert.Equal(HttpStatusCode.OK, (await fx.Manager().SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()))).StatusCode);
    }

    private Task Sql(string sql) => StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, sql);

    private Task PriceAsync(int variantId, string price) => Sql($"UPDATE ProductVariants SET SalesPrice = {price} WHERE VariantId = {variantId}");

    /// <summary>Posts a sale through the API and moves its <c>CreatedAt</c> to <paramref name="createdAtUtc"/> (null = leave it at now).</summary>
    private async Task<long> SaleAsync(int variantId, string quantity, string? createdAtUtc)
    {
        var reply = await Reply.SendAsync(fx.Manager(),
            Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId, quantity } } }, key: NewKey()), Ct);
        Assert.Equal("201", reply.Summary);
        var id = JsonDocument.Parse(reply.Body).RootElement.GetProperty("saleId").GetInt64();
        if (createdAtUtc is not null)
        {
            await Sql($"UPDATE Sales SET CreatedAt = '{createdAtUtc.Replace("Z", "+00:00", StringComparison.Ordinal)}' WHERE SaleId = {id}");
        }

        return id;
    }

    private async Task CancelAsync(long saleId)
    {
        var etag = (await Reply.SendAsync(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/sales/{saleId}"), Ct)).ETag!;
        Assert.Equal("200", (await Reply.SendAsync(fx.Manager(),
            Request(HttpMethod.Post, $"/api/v1/sales/{saleId}/cancel", new { reason = "Test" }, ifMatch: etag, key: NewKey()), Ct)).Summary);
    }

    private async Task<int> VariantAsync(string price, bool fractional = false, string shelf = "500.000")
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, shelf);
        await PriceAsync(v, price);
        return v;
    }

    private static JsonElement Bucket(JsonElement report, string start) =>
        report.GetProperty("buckets").EnumerateArray().Single(b => b.GetProperty("bucketStart").GetString() == start);

    // ---- authorization and validation ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Anonymous_gets_401_roleless_and_other_roles_403_and_manager_and_purchasing_read()
    {
        foreach (var path in new[] { $"{Summary}?from=2026-01-01&to=2026-01-02", $"{Top}?from=2026-01-01&to=2026-01-02", $"{ByGroup}?from=2026-01-01&to=2026-01-02&dimension=brand" })
        {
            Assert.Equal("401 UNAUTHENTICATED", (await Reply.SendAsync(fx.Anonymous(), Request(HttpMethod.Get, path), Ct)).Summary);
            var roleless = await fx.SignInMobileAsync(await fx.CreateUserAsync([]));
            var client = ApiFixture.NewClient(fx.Factory, handleCookies: false);
            client.DefaultRequestHeaders.Authorization = new("Bearer", roleless.AccessToken);
            Assert.Equal("403 FORBIDDEN", (await Reply.SendAsync(client, Request(HttpMethod.Get, path), Ct)).Summary);
            foreach (var role in new[] { AuthRoles.Warehouse, AuthRoles.Shelf, AuthRoles.Sales })
            {
                Assert.Equal("403 FORBIDDEN", (await GetAs(role, path)).Summary);
            }

            foreach (var role in new[] { AuthRoles.Manager, AuthRoles.Purchasing })
            {
                Assert.Equal("200", (await GetAs(role, path)).Summary);
            }
        }
    }

    [Fact]
    public async Task Check_order_is_401_then_403_then_400()
    {
        Assert.Equal("401 UNAUTHENTICATED", (await Reply.SendAsync(fx.Anonymous(), Request(HttpMethod.Get, $"{Summary}?from=bad"), Ct)).Summary);
        Assert.Equal("403 FORBIDDEN", (await GetAs(AuthRoles.Shelf, $"{Summary}?from=bad")).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await GetAs(AuthRoles.Purchasing, $"{Summary}?from=bad")).Summary);
    }

    [Theory]
    [InlineData(Summary, "")]
    [InlineData(Summary, "?from=2026-01-01")]
    [InlineData(Summary, "?to=2026-01-02")]
    [InlineData(Summary, "?from=2026-1-1&to=2026-01-02")]
    [InlineData(Summary, "?from=2026-01-01T00:00:00Z&to=2026-01-02")]
    [InlineData(Summary, "?from=2026-01-02&to=2026-01-02")]
    [InlineData(Summary, "?from=2026-01-03&to=2026-01-02")]
    [InlineData(Summary, "?from=2026-01-01&to=2027-01-03")]
    [InlineData(Summary, "?from=2026-01-01&from=2026-01-02&to=2026-01-05")]
    [InlineData(Summary, "?from=2026-01-01&to=2026-01-02&granularity=Day")]
    [InlineData(Summary, "?from=2026-01-01&to=2026-01-02&granularity=year")]
    [InlineData(Summary, "?from=2026-01-01&to=2026-01-02&granularity=")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&limit=101")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&limit=0")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&limit=abc")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&sort=quantity")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&sort=-price")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&categoryId=0")]
    [InlineData(Top, "?from=2026-01-01&to=2026-01-02&brandId=x")]
    [InlineData(ByGroup, "?from=2026-01-01&to=2026-01-02")]
    [InlineData(ByGroup, "?from=2026-01-01&to=2026-01-02&dimension=Category")]
    [InlineData(ByGroup, "?from=2026-01-01&to=2026-01-02&dimension=family")]
    public async Task Bad_or_missing_parameters_are_400_validation_failed(string path, string query) =>
        Assert.Equal("400 VALIDATION_FAILED", (await GetAs(AuthRoles.Manager, path + query)).Summary);

    [Fact]
    public async Task Range_of_366_days_is_accepted_and_returns_every_day_bucket()
    {
        var report = await OkAsync($"{Summary}?from=2025-01-01&to=2026-01-02", "SalesSummaryReport"); // 366 days
        Assert.Equal(366, report.GetProperty("buckets").GetArrayLength());
        Assert.Equal("2025-01-01", report.GetProperty("buckets")[0].GetProperty("bucketStart").GetString());
        Assert.Equal("2026-01-01", report.GetProperty("buckets")[365].GetProperty("bucketStart").GetString());
    }

    // ---- R1 ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Day_boundary_20_59_59Z_is_day_D_and_21_00_00Z_is_day_D_plus_1_and_empty_buckets_are_zero()
    {
        var v = await VariantAsync("10.00");
        await SaleAsync(v, "1.000", "2026-03-10T20:59:59Z");
        await SaleAsync(v, "2.000", "2026-03-10T21:00:00Z");
        await SaleAsync(v, "1.000", "2026-03-09T20:59:59Z"); // 2026-03-09 store day
        var report = await OkAsync($"{Summary}?from=2026-03-08&to=2026-03-12&granularity=day", "SalesSummaryReport");

        Assert.Equal(["2026-03-08", "2026-03-09", "2026-03-10", "2026-03-11"], report.GetProperty("buckets").EnumerateArray().Select(b => b.GetProperty("bucketStart").GetString()));
        Assert.Equal(("0", "0.00"), (Bucket(report, "2026-03-08").GetProperty("completedCount").ToString(), Bucket(report, "2026-03-08").GetProperty("completedTotal").GetString()));
        Assert.Equal(("1", "10.00"), (Bucket(report, "2026-03-09").GetProperty("completedCount").ToString(), Bucket(report, "2026-03-09").GetProperty("completedTotal").GetString()));
        Assert.Equal(("1", "10.00"), (Bucket(report, "2026-03-10").GetProperty("completedCount").ToString(), Bucket(report, "2026-03-10").GetProperty("completedTotal").GetString()));
        var d11 = Bucket(report, "2026-03-11");
        Assert.Equal(("1", "1", "20.00"), (d11.GetProperty("completedCount").ToString(), d11.GetProperty("completedLineCount").ToString(), d11.GetProperty("completedTotal").GetString()));
        var totals = report.GetProperty("totals");
        Assert.Equal(("3", "3", "40.00", "0", "0.00"), (totals.GetProperty("completedCount").ToString(), totals.GetProperty("completedLineCount").ToString(),
            totals.GetProperty("completedTotal").GetString(), totals.GetProperty("cancelledCount").ToString(), totals.GetProperty("cancelledTotal").GetString()));
        Assert.Equal(0d, totals.GetProperty("cancelRate").GetDouble());

        // the same instants against the list filter: store day 03-10 holds exactly the 20:59:59Z sale
        var list = await GetAs(AuthRoles.Shelf, "/api/v1/sales?from=2026-03-10&to=2026-03-11&pageSize=100");
        Assert.Equal("200", list.Summary);
        Assert.Equal(1, JsonDocument.Parse(list.Body).RootElement.GetProperty("totalCount").GetInt32());
        var two = await GetAs(AuthRoles.Shelf, "/api/v1/sales?from=2026-03-10&to=2026-03-12");
        Assert.Equal(2, JsonDocument.Parse(two.Body).RootElement.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_cancelled_sale_is_not_completed_and_is_counted_on_its_creation_day_with_cancel_rate()
    {
        var v = await VariantAsync("10.00");
        await SaleAsync(v, "1.000", "2026-04-05T09:00:00Z");
        await CancelAsync(await SaleAsync(v, "3.000", "2026-04-05T10:00:00Z")); // cancelled now, created on 04-05

        var report = await OkAsync($"{Summary}?from=2026-04-05&to=2026-04-06", "SalesSummaryReport");
        var day = report.GetProperty("buckets")[0];
        Assert.Equal(("1", "10.00", "1", "30.00"), (day.GetProperty("completedCount").ToString(), day.GetProperty("completedTotal").GetString(),
            day.GetProperty("cancelledCount").ToString(), day.GetProperty("cancelledTotal").GetString()));
        Assert.Equal(0.5d, report.GetProperty("totals").GetProperty("cancelRate").GetDouble());
        Assert.Equal(("1", "1"), (report.GetProperty("totals").GetProperty("completedCount").ToString(), report.GetProperty("totals").GetProperty("cancelledCount").ToString()));

        var top = await OkAsync($"{Top}?from=2026-04-05&to=2026-04-06", "TopVariantsReport");
        Assert.Equal(("1.000", "10.00", 1), (top.GetProperty("items")[0].GetProperty("quantity").GetString(), top.GetProperty("items")[0].GetProperty("revenue").GetString(),
            top.GetProperty("items")[0].GetProperty("saleCount").GetInt32()));
    }

    [Fact]
    public async Task Weeks_start_on_Monday_months_on_the_first_and_empty_buckets_are_filled()
    {
        var v = await VariantAsync("10.00");
        await SaleAsync(v, "1.000", "2026-05-10T12:00:00Z"); // Sunday: the week of Monday 05-04
        await SaleAsync(v, "1.000", "2026-05-11T12:00:00Z"); // Monday: a new week
        await SaleAsync(v, "1.000", "2026-07-01T12:00:00Z"); // July; June stays empty
        await SaleAsync(v, "1.000", "2026-05-05T12:00:00Z"); // before `from` of the queries below, same week and month as the bucket start
        var weeks = await OkAsync($"{Summary}?from=2026-05-06&to=2026-05-18&granularity=week", "SalesSummaryReport");
        Assert.Equal(["2026-05-04", "2026-05-11"], weeks.GetProperty("buckets").EnumerateArray().Select(b => b.GetProperty("bucketStart").GetString()));
        Assert.Equal("1", Bucket(weeks, "2026-05-04").GetProperty("completedCount").ToString());
        Assert.Equal("1", Bucket(weeks, "2026-05-11").GetProperty("completedCount").ToString());

        var months = await OkAsync($"{Summary}?from=2026-05-01&to=2026-07-15&granularity=month", "SalesSummaryReport");
        Assert.Equal(["2026-05-01", "2026-06-01", "2026-07-01"], months.GetProperty("buckets").EnumerateArray().Select(b => b.GetProperty("bucketStart").GetString()));
        Assert.Equal("0", Bucket(months, "2026-06-01").GetProperty("completedCount").ToString());
        Assert.Equal("0.00", Bucket(months, "2026-06-01").GetProperty("completedTotal").GetString());
        Assert.Equal("3", Bucket(months, "2026-05-01").GetProperty("completedCount").ToString());
        // from=05-06: the first month bucket starts earlier (05-01) but the 05-05 sale is outside the range and not counted
        var late = await OkAsync($"{Summary}?from=2026-05-06&to=2026-07-15&granularity=month", "SalesSummaryReport");
        Assert.Equal("2026-05-01", late.GetProperty("buckets")[0].GetProperty("bucketStart").GetString());
        Assert.Equal("2", Bucket(late, "2026-05-01").GetProperty("completedCount").ToString());
        Assert.Equal("1", Bucket(months, "2026-07-01").GetProperty("completedCount").ToString());
    }

    [Fact]
    public async Task A_later_price_change_does_not_change_revenue_and_half_cents_round_away_from_zero()
    {
        var v = await VariantAsync("12.33", fractional: true);
        await SaleAsync(v, "1.500", "2026-01-10T12:00:00Z"); // 18.495 -> 18.50
        await PriceAsync(v, "99.99");
        var w = await VariantAsync("5.00", fractional: true);
        await SaleAsync(w, "0.001", "2026-01-10T13:00:00Z"); // 0.005
        await SaleAsync(w, "0.333", "2026-01-10T14:00:00Z"); // 1.665

        var top = await OkAsync($"{Top}?from=2026-01-10&to=2026-01-11&sort=-revenue", "TopVariantsReport");
        var items = top.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(v, items[0].GetProperty("variantId").GetInt32());
        Assert.Equal(("18.50", "1.500"), (items[0].GetProperty("revenue").GetString(), items[0].GetProperty("quantity").GetString()));
        Assert.Equal(("1.67", "0.334", 2), (items[1].GetProperty("revenue").GetString(), items[1].GetProperty("quantity").GetString(), items[1].GetProperty("saleCount").GetInt32())); // 1.670 exactly

        // the day total is rounded once: 18.495 + 0.005 + 1.665 = 20.165 -> 20.17 (per-sale rounding would give 18.50 + 0.01 + 1.67 = 20.18)
        var day = await OkAsync($"{Summary}?from=2026-01-10&to=2026-01-11", "SalesSummaryReport");
        Assert.Equal("20.17", day.GetProperty("totals").GetProperty("completedTotal").GetString());
        Assert.Equal("20.17", day.GetProperty("buckets")[0].GetProperty("completedTotal").GetString());

        // the group row rounds the same sum
        var groups = await OkAsync($"{ByGroup}?from=2026-01-10&to=2026-01-11&dimension=category", "SalesByGroupReport");
        Assert.Equal(["18.50", "1.67"], groups.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("revenue").GetString()));
    }

    [Fact]
    public async Task Todays_bucket_equals_the_dashboard_total()
    {
        var v = await VariantAsync("7.77", fractional: true);
        await SaleAsync(v, "0.333", null);
        await SaleAsync(v, "2.000", null);
        for (var attempt = 0; attempt < 2; attempt++) // retry once if store midnight passes between the two reads
        {
            var dash = JsonDocument.Parse((await GetAs(AuthRoles.Manager, "/api/v1/dashboard/summary")).Body).RootElement;
            var today = dash.GetProperty("storeDate").GetString()!;
            var tomorrow = DateOnly.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var report = await OkAsync($"{Summary}?from={today}&to={tomorrow}", "SalesSummaryReport");
            var dash2 = JsonDocument.Parse((await GetAs(AuthRoles.Manager, "/api/v1/dashboard/summary")).Body).RootElement;
            if (dash2.GetProperty("storeDate").GetString() != today) continue;
            Assert.Equal(dash.GetProperty("todaySalesTotal").GetString(), report.GetProperty("buckets")[0].GetProperty("completedTotal").GetString());
            Assert.Equal(dash.GetProperty("todaySalesCount").GetInt32(), report.GetProperty("buckets")[0].GetProperty("completedCount").GetInt32());
            return;
        }
    }

    // ---- R2 / R3 -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Top_variants_sort_limit_filters_and_inactive_variants()
    {
        var a = await VariantAsync("10.00");
        var b = await VariantAsync("100.00");
        var c = await VariantAsync("1.00");
        await SaleAsync(a, "5.000", "2026-08-10T12:00:00Z");
        await SaleAsync(b, "1.000", "2026-08-10T12:00:00Z");
        await SaleAsync(c, "9.000", "2026-08-11T12:00:00Z");
        await Sql($"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {c}"); // inactive variants stay in history
        const string range = "from=2026-08-10&to=2026-08-12";

        var byQty = await OkAsync($"{Top}?{range}", "TopVariantsReport");
        Assert.Equal("-quantity", byQty.GetProperty("sort").GetString());
        var rows = byQty.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([c, a, b], rows.Select(r => r.GetProperty("variantId").GetInt32()));
        Assert.False(rows[0].GetProperty("isActive").GetBoolean());
        Assert.Equal("9.000", rows[0].GetProperty("quantity").GetString());
        Assert.Equal(c, rows[0].GetProperty("variantId").GetInt32());

        var byRev = await OkAsync($"{Top}?{range}&sort=-revenue", "TopVariantsReport");
        Assert.Equal([b, a, c], byRev.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("variantId").GetInt32()));

        var limited = await OkAsync($"{Top}?{range}&limit=1", "TopVariantsReport");
        Assert.Equal(1, limited.GetProperty("items").GetArrayLength());
        Assert.Equal(3, (await OkAsync($"{Top}?{range}&limit=100", "TopVariantsReport")).GetProperty("items").GetArrayLength());

        var category = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT f.CategoryId FROM ProductVariants v JOIN ProductFamilies f ON f.Id = v.ProductFamilyId WHERE v.VariantId = {a}");
        var inCategory = await OkAsync($"{Top}?{range}&categoryId={category}", "TopVariantsReport");
        Assert.Equal([a], inCategory.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("variantId").GetInt32())); // every test variant has its own category

        var brand = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"INSERT INTO Brands (Name) OUTPUT INSERTED.Id VALUES (N'Marka {Guid.NewGuid():N}')");
        await Sql($"UPDATE ProductFamilies SET BrandId = {brand} WHERE Id = (SELECT ProductFamilyId FROM ProductVariants WHERE VariantId = {b})");
        var inBrand = await OkAsync($"{Top}?{range}&brandId={brand}", "TopVariantsReport");
        Assert.Equal([b], inBrand.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("variantId").GetInt32()));
        Assert.Equal(0, (await OkAsync($"{Top}?{range}&brandId={brand}&categoryId={category}", "TopVariantsReport")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task By_group_has_the_null_brand_as_its_own_row_and_cancelled_sales_never_count()
    {
        var withBrand = await VariantAsync("10.00");
        var noBrand = await VariantAsync("4.00");
        var cancelledOnly = await VariantAsync("1000.00");
        var brandName = "Marka " + Guid.NewGuid().ToString("N");
        var brand = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"INSERT INTO Brands (Name) OUTPUT INSERTED.Id VALUES (N'{brandName}')");
        await Sql($"UPDATE ProductFamilies SET BrandId = {brand} WHERE Id = (SELECT ProductFamilyId FROM ProductVariants WHERE VariantId = {withBrand})");
        await SaleAsync(withBrand, "2.000", "2026-09-10T12:00:00Z");
        await SaleAsync(noBrand, "3.000", "2026-09-10T12:00:00Z");
        await CancelAsync(await SaleAsync(cancelledOnly, "1.000", "2026-09-10T12:00:00Z"));
        const string range = "from=2026-09-10&to=2026-09-11";

        var brands = await OkAsync($"{ByGroup}?{range}&dimension=brand", "SalesByGroupReport");
        var items = brands.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(("20.00", brand, brandName, 1, 1), (items[0].GetProperty("revenue").GetString(), items[0].GetProperty("id").GetInt32(), items[0].GetProperty("name").GetString(),
            items[0].GetProperty("saleCount").GetInt32(), items[0].GetProperty("lineCount").GetInt32()));
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("id").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("name").ValueKind);
        Assert.Equal("12.00", items[1].GetProperty("revenue").GetString());

        var categories = await OkAsync($"{ByGroup}?{range}&dimension=category", "SalesByGroupReport");
        Assert.Equal(["20.00", "12.00"], categories.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("revenue").GetString())); // the 1000.00 cancelled sale is absent
        Assert.All(categories.GetProperty("items").EnumerateArray(), i => Assert.Equal(JsonValueKind.Number, i.GetProperty("id").ValueKind));
    }

    // ---- R4 shelf cover ----------------------------------------------------------------------------------------------------------

    private const string Cover = "/api/v1/reports/shelf-cover";

    private async Task<DateOnly> TodayAsync() =>
        DateOnly.ParseExact(JsonDocument.Parse((await GetAs(AuthRoles.Manager, "/api/v1/dashboard/summary")).Body).RootElement.GetProperty("storeDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private Task<int> CategoryOf(int variantId) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT f.CategoryId FROM ProductVariants v JOIN ProductFamilies f ON f.Id = v.ProductFamilyId WHERE v.VariantId = {variantId}");

    /// <summary>Variants of ONE category (so the category filter isolates them), each with shelf stock and price 1.00.</summary>
    private async Task<(int[] Ids, int Category)> CoverVariantsAsync(int count, params string[] shelf)
    {
        var ids = await fx.NewVariantsAsync(count);
        for (var i = 0; i < count; i++)
        {
            await StockAsync(ids[i], shelf[i]);
            await PriceAsync(ids[i], "1.00");
        }

        return (ids, await CategoryOf(ids[0]));
    }

    private static List<JsonElement> Items(JsonElement page) => page.GetProperty("items").EnumerateArray().ToList();

    private static int[] Order(JsonElement page) => Items(page).Select(i => i.GetProperty("variantId").GetInt32()).ToArray();

    [Fact]
    public async Task Shelf_cover_authorization_and_validation()
    {
        const string ok = "?from=2026-01-01&to=2026-01-02";
        Assert.Equal("401 UNAUTHENTICATED", (await Reply.SendAsync(fx.Anonymous(), Request(HttpMethod.Get, Cover + ok), Ct)).Summary);
        foreach (var role in new[] { AuthRoles.Warehouse, AuthRoles.Shelf, AuthRoles.Sales })
        {
            Assert.Equal("403 FORBIDDEN", (await GetAs(role, Cover + ok)).Summary);
            Assert.Equal("403 FORBIDDEN", (await GetAs(role, Cover + "?from=bad")).Summary);
        }

        foreach (var role in new[] { AuthRoles.Manager, AuthRoles.Purchasing })
        {
            Assert.Equal("200", (await GetAs(role, Cover + ok)).Summary);
        }

        foreach (var query in new[] { "", "?from=2026-01-01", "?from=2026-01-02&to=2026-01-02", "?from=2026-01-01&to=2027-01-03", ok + "&page=0", ok + "&pageSize=101", ok + "&pageSize=0",
                     ok + "&sort=cover", ok + "&sort=DaysOfCover", ok + "&categoryId=0", ok + "&page=1&page=2" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await GetAs(AuthRoles.Manager, Cover + query)).Summary);
        }
    }

    [Fact]
    public async Task Shelf_cover_math_null_cover_cutoff_at_today_cancelled_and_sorting()
    {
        var (v, category) = await CoverVariantsAsync(3, "15.000", "20.000", "5.000");
        var (a, b, c) = (v[0], v[1], v[2]);
        await SaleAsync(a, "5.000", null);                                  // on hand 10, sold 5
        for (var i = 0; i < 3; i++) await SaleAsync(b, "1.000", null);      // on hand 17, sold 3 in 3 sales
        await CancelAsync(await SaleAsync(c, "2.000", null));               // cancelled: never counted, stock restored to 5
        await Sql($"UPDATE ProductVariants SET ShelfMinimum = 4 WHERE VariantId = {c}");
        var today = await TodayAsync();
        var q = $"{Cover}?from={Iso(today.AddDays(-4))}&to={Iso(today.AddDays(6))}&categoryId={category}"; // 10 days, 5 elapsed (today inclusive)

        var page = await OkAsync(q, "ShelfCoverPage");
        Assert.Equal(("5", 3), (page.GetProperty("elapsedDays").ToString(), page.GetProperty("totalCount").GetInt32()));
        var rows = Items(page);
        Assert.Equal([a, b, c], Order(page)); // most urgent first, null cover last
        Assert.Equal(("10.000", "5.000", "1.000", 10.0, JsonValueKind.Null), (rows[0].GetProperty("shelfOnHand").GetString(), rows[0].GetProperty("soldQuantity").GetString(),
            rows[0].GetProperty("averagePerDay").GetString(), rows[0].GetProperty("daysOfCover").GetDouble(), rows[0].GetProperty("shelfMinimum").ValueKind));
        Assert.Equal(("17.000", "3.000", "0.600", 28.3), (rows[1].GetProperty("shelfOnHand").GetString(), rows[1].GetProperty("soldQuantity").GetString(),
            rows[1].GetProperty("averagePerDay").GetString(), rows[1].GetProperty("daysOfCover").GetDouble())); // 17 x 5 / 3 = 28.333
        Assert.Equal(("5.000", "0.000", "0.000", JsonValueKind.Null, "4.000"), (rows[2].GetProperty("shelfOnHand").GetString(), rows[2].GetProperty("soldQuantity").GetString(),
            rows[2].GetProperty("averagePerDay").GetString(), rows[2].GetProperty("daysOfCover").ValueKind, rows[2].GetProperty("shelfMinimum").GetString()));

        Assert.Equal([b, a, c], Order(await OkAsync(q + "&sort=-daysOfCover", "ShelfCoverPage")));   // null still last
        Assert.Equal([c, b, a], Order(await OkAsync(q + "&sort=soldQuantity", "ShelfCoverPage")));
        Assert.Equal([a, b, c], Order(await OkAsync(q + "&sort=-soldQuantity", "ShelfCoverPage")));
        Assert.Equal([a, b, c], Order(await OkAsync(q + "&sort=sku", "ShelfCoverPage")));
        Assert.Equal([c, b, a], Order(await OkAsync(q + "&sort=-sku", "ShelfCoverPage")));

        // a range wholly in the future: nothing elapsed, no average and no cover (stock itself is still shown)
        var future = await OkAsync($"{Cover}?from={Iso(today.AddDays(1))}&to={Iso(today.AddDays(3))}&categoryId={category}", "ShelfCoverPage");
        Assert.Equal("0", future.GetProperty("elapsedDays").ToString());
        Assert.All(Items(future), i =>
        {
            Assert.Equal(JsonValueKind.Null, i.GetProperty("averagePerDay").ValueKind);
            Assert.Equal(JsonValueKind.Null, i.GetProperty("daysOfCover").ValueKind);
            Assert.Equal("0.000", i.GetProperty("soldQuantity").GetString());
        });
    }

    [Fact]
    public async Task Shelf_cover_over_a_fully_elapsed_past_range_and_inactive_variants_are_excluded()
    {
        var (v, category) = await CoverVariantsAsync(2, "10.000", "10.000");
        await SaleAsync(v[0], "3.000", "2026-02-10T12:00:00Z");
        var page = await OkAsync($"{Cover}?from=2026-02-01&to=2026-02-11&categoryId={category}", "ShelfCoverPage"); // 10 days, all elapsed
        Assert.Equal("10", page.GetProperty("elapsedDays").ToString());
        var first = Items(page)[0];
        Assert.Equal((v[0], "7.000", "3.000", "0.300", 23.3), (first.GetProperty("variantId").GetInt32(), first.GetProperty("shelfOnHand").GetString(), first.GetProperty("soldQuantity").GetString(),
            first.GetProperty("averagePerDay").GetString(), first.GetProperty("daysOfCover").GetDouble())); // 7 x 10 / 3 = 23.33

        await Sql($"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v[0]}");
        var after = await OkAsync($"{Cover}?from=2026-02-01&to=2026-02-11&categoryId={category}", "ShelfCoverPage");
        Assert.Equal([v[1]], Order(after));
        Assert.Equal(1, after.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Shelf_cover_paging_is_stable_with_ties_and_an_unknown_category_is_an_empty_page()
    {
        var (v, category) = await CoverVariantsAsync(5, "9.000", "9.000", "9.000", "9.000", "9.000");
        await SaleAsync(v[4], "1.000", "2026-03-15T12:00:00Z"); // one seller; four tied at 0 sold
        var q = $"{Cover}?from=2026-03-01&to=2026-03-31&categoryId={category}&sort=soldQuantity&pageSize=2";

        var p1 = await OkAsync(q + "&page=1", "ShelfCoverPage");
        var p2 = await OkAsync(q + "&page=2", "ShelfCoverPage");
        var p3 = await OkAsync(q + "&page=3", "ShelfCoverPage");
        var p4 = await OkAsync(q + "&page=4", "ShelfCoverPage");
        Assert.Equal([v[0], v[1], v[2], v[3], v[4]], Order(p1).Concat(Order(p2)).Concat(Order(p3))); // ties by variantId, the seller last, no duplicates
        Assert.Single(Order(p3));
        Assert.Empty(Order(p4));
        Assert.All(new[] { p1, p2, p3, p4 }, p => Assert.Equal(5, p.GetProperty("totalCount").GetInt32()));
        Assert.Equal((4, 2), (p4.GetProperty("page").GetInt32(), p4.GetProperty("pageSize").GetInt32()));

        var none = await OkAsync($"{Cover}?from=2026-03-01&to=2026-03-31&categoryId=2147483000", "ShelfCoverPage");
        Assert.Equal((0, 0), (none.GetProperty("totalCount").GetInt32(), none.GetProperty("items").GetArrayLength()));
    }

    // ---- read-only and concurrency -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reports_write_nothing()
    {
        var v = await VariantAsync("10.00");
        await SaleAsync(v, "1.000", "2026-10-10T12:00:00Z");
        async Task<long[]> Counts() => [.. await Task.WhenAll(new[] { "Sales", "SaleLines", "StockMovements", "StockBalances", "IdempotencyRecords", "AuditEvents", "ReplenishmentRequests", "ProcurementRequests" }
            .Select(t => StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT COUNT_BIG(*) FROM {t}")))];
        var before = await Counts();
        foreach (var path in new[] { $"{Summary}?from=2026-10-01&to=2026-11-01", $"{Top}?from=2026-10-01&to=2026-11-01", $"{ByGroup}?from=2026-10-01&to=2026-11-01&dimension=brand", $"{Cover}?from=2026-10-01&to=2026-11-01" })
        {
            Assert.Equal("200", (await GetAs(AuthRoles.Manager, path)).Summary);
        }

        Assert.Equal(before, await Counts());
    }

    [Fact]
    public async Task A_report_during_10_parallel_sales_neither_blocks_nor_deadlocks()
    {
        var variants = new List<int>();
        for (var i = 0; i < 10; i++) variants.Add(await VariantAsync("3.00", shelf: "50.000"));

        var sales = variants.Select(v => Reply.SendAsync(fx.Manager(),
            Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = v, quantity = "1.000" } } }, key: NewKey()), Ct)).ToList();
        var reports = Enumerable.Range(0, 6).Select(async i =>
        {
            await Task.Delay(i * 20, Ct);
            var path = (i % 3) switch { 0 => $"{Summary}?from=2026-01-01&to=2026-12-31", 1 => $"{Top}?from=2026-01-01&to=2026-12-31&limit=100", _ => $"{ByGroup}?from=2026-01-01&to=2026-12-31&dimension=brand" };
            return await GetAs(AuthRoles.Manager, path);
        }).ToList();

        await Task.WhenAll(sales.Concat(reports));
        Assert.All(sales, s => Assert.Equal("201", s.Result.Summary));
        Assert.All(reports, r => Assert.Equal("200", r.Result.Summary));
        Assert.All(reports, r => Assert.True(r.Result.Elapsed < TimeSpan.FromSeconds(10), "report took " + r.Result.Elapsed));
    }

    // ---- listSales filters -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("from=2026-1-1")]
    [InlineData("to=20260101")]
    [InlineData("from=2026-01-01T00:00:00Z")]
    [InlineData("from=2026-01-05&to=2026-01-05")]
    [InlineData("from=2026-01-05&to=2026-01-04")]
    [InlineData("from=2026-01-05&from=2026-01-06")]
    public async Task List_sales_rejects_bad_date_filters(string query) =>
        Assert.Equal("400 VALIDATION_FAILED", (await GetAs(AuthRoles.Shelf, "/api/v1/sales?" + query)).Summary);

    [Fact]
    public async Task List_sales_accepts_a_single_bound_and_applies_it_with_the_status_filter()
    {
        var v = await VariantAsync("10.00");
        await SaleAsync(v, "1.000", "2026-02-10T12:00:00Z");
        var cancelled = await SaleAsync(v, "1.000", "2026-02-20T12:00:00Z");
        await CancelAsync(cancelled);
        var all = JsonDocument.Parse((await GetAs(AuthRoles.Shelf, "/api/v1/sales?from=2026-02-01&to=2026-03-01")).Body).RootElement;
        Assert.Equal(2, all.GetProperty("totalCount").GetInt32());
        var fromOnly = JsonDocument.Parse((await GetAs(AuthRoles.Shelf, "/api/v1/sales?from=2026-02-15&to=2026-03-01&status=CANCELLED")).Body).RootElement;
        Assert.Equal([cancelled], fromOnly.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("saleId").GetInt64()));
        var toOnly = JsonDocument.Parse((await GetAs(AuthRoles.Shelf, "/api/v1/sales?to=2026-02-11&pageSize=100")).Body).RootElement;
        Assert.All(toOnly.GetProperty("items").EnumerateArray(), i => Assert.True(DateTimeOffset.Parse(i.GetProperty("createdAt").GetString()!, CultureInfo.InvariantCulture) < DateTimeOffset.Parse("2026-02-10T21:00:00Z", CultureInfo.InvariantCulture)));
    }
}
