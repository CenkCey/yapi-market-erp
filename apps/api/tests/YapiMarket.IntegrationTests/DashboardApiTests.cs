using System.Globalization;
using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-050 S5b (contract 0.5.17): <c>GET /dashboard/summary</c>. Counts are asserted as deltas against a baseline, so seeded data cannot disturb them.</summary>
[Trait("Category", "LocalDb")]
public class DashboardApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Summary = "/api/v1/dashboard/summary";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewKey() => "dash-" + Guid.NewGuid();

    private static string StoreDate() => DateTime.UtcNow.AddHours(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Sql(decimal? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "NULL";

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private async Task<Dash> ReadAsync()
    {
        var reply = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, Summary));
        Assert.Equal("200", reply.Summary);
        var errors = await SchemaCheck.ValidateAsync("DashboardSummary", reply.Body);
        Assert.True(errors.Count == 0, string.Join("; ", errors));
        var j = JsonDocument.Parse(reply.Body).RootElement;
        int I(string n) => j.GetProperty(n).GetInt32();
        return new Dash(I("criticalShelfSkus"), I("criticalWarehouseSkus"), I("openReplenishmentRequests"), I("pendingProcurementRequests"), I("openPurchaseOrders"),
            I("expectedReceipts"), I("todaySalesCount"), decimal.Parse(j.GetProperty("todaySalesTotal").GetString()!, CultureInfo.InvariantCulture), j.GetProperty("storeDate").GetString()!);
    }

    private const string Balances = "/api/v1/stock/balances";

    /// <summary>ADR-051: the <c>belowMinimum</c> list (contract-checked) as variant id -> item.</summary>
    private async Task<(int TotalCount, Dictionary<int, JsonElement> Items)> BelowAsync(string kind)
    {
        var reply = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{Balances}?belowMinimum={kind}&pageSize=100"));
        Assert.Equal("200", reply.Summary);
        var errors = await SchemaCheck.ValidateAsync("StockBalancePage", reply.Body);
        Assert.True(errors.Count == 0, string.Join("; ", errors));
        var j = JsonDocument.Parse(reply.Body).RootElement.Clone();
        return (j.GetProperty("totalCount").GetInt32(), j.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("variantId").GetInt32()));
    }

    private sealed record Dash(int Shelf, int Warehouse, int Replenishment, int Pending, int Orders, int Expected, int SalesCount, decimal SalesTotal, string StoreDate);

    private async Task StockAsync(int variantId, string shelf, string warehouse)
    {
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(fx.Manager(), lines.ToArray());
        var posted = await fx.Manager().SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
    }

    private Task PolicyAsync(int variantId, decimal? shelfMinimum, decimal? shelfQuantity, decimal? warehouseMinimum, decimal? target) =>
        StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = {Sql(shelfMinimum)}, ShelfRequestQuantity = {Sql(shelfQuantity)}, WarehouseMinimum = {Sql(warehouseMinimum)}, TargetStock = {Sql(target)} WHERE VariantId = {variantId}");

    private static HttpRequestMessage SaleOf(int variantId, string quantity) =>
        Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId, quantity } } }, key: NewKey());

    [Fact]
    public async Task Anonymous_gets_401_a_roleless_user_gets_403_and_every_role_reads()
    {
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, Summary))).Summary);
        var roleless = await fx.SignInMobileAsync(await fx.CreateUserAsync([]));
        var client = ApiFixture.NewClient(fx.Factory, handleCookies: false);
        client.DefaultRequestHeaders.Authorization = new("Bearer", roleless.AccessToken);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Request(HttpMethod.Get, Summary))).Summary);
        foreach (var role in AuthRoles.All)
        {
            Assert.Equal("200", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, Summary))).Summary);
        }
    }

    [Fact]
    public async Task Critical_counts_follow_the_stock_policy_and_ignore_inactive_and_unset_minimums()
    {
        var before = StoreDate();
        var b = await ReadAsync();
        Assert.Contains(b.StoreDate, new[] { before, StoreDate() }); // either side of a store-midnight crossing

        var v = await fx.NewVariantsAsync(8);
        await StockAsync(v[0], "3.000", "20.000"); await PolicyAsync(v[0], 5m, 10m, null, null);   // shelf 3 <= 5: critical
        await StockAsync(v[1], "5.000", "20.000"); await PolicyAsync(v[1], 5m, 10m, null, null);   // shelf 5 <= 5: critical (boundary)
        await StockAsync(v[2], "6.000", "20.000"); await PolicyAsync(v[2], 5m, 10m, null, null);   // 6 > 5: no
        await StockAsync(v[3], "0.000", "10.000"); await PolicyAsync(v[3], null, null, 10m, 30m);  // warehouse 10 <= 10: critical (boundary)
        await StockAsync(v[4], "0.000", "11.000"); await PolicyAsync(v[4], null, null, 10m, 30m);  // 11 > 10: no
        await StockAsync(v[5], "1.000", "1.000"); await PolicyAsync(v[5], 5m, 10m, 10m, 30m);      // critical in both, but inactive: no
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v[5]}");
        await PolicyAsync(v[6], null, null, null, null);                                            // no minimum set: never critical, even at 0
        await PolicyAsync(v[7], 5m, 10m, null, null);                                               // minimum set, no balance row: reads as 0, critical

        var a = await ReadAsync();
        Assert.Equal((b.Shelf + 3, b.Warehouse + 1), (a.Shelf, a.Warehouse));

        // ADR-051: the filter is the same set as the counts (parity) and applies the same boundaries
        var shelf = await BelowAsync("shelf");
        var warehouse = await BelowAsync("warehouse");
        Assert.Equal((a.Shelf, a.Warehouse), (shelf.TotalCount, warehouse.TotalCount));
        Assert.Equal(new[] { v[0], v[1], v[7] }.Order(), shelf.Items.Keys.Intersect(v).Order()); // equal to the minimum and "no balance row" count, 6 > 5 / null minimum / inactive do not
        Assert.Equal(new[] { v[3] }, warehouse.Items.Keys.Intersect(v).ToArray());               // 10 <= 10 counts; 11 > 10, inactive and null minimum do not
        var row = shelf.Items[v[0]];
        Assert.Equal(("5.000", "3.000"), (row.GetProperty("shelfMinimum").GetString(), row.GetProperty("stock").GetProperty("shelf").GetProperty("onHand").GetString()));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("warehouseMinimum").ValueKind);
        var wrow = warehouse.Items[v[3]];
        Assert.Equal(("10.000", "10.000"), (wrow.GetProperty("warehouseMinimum").GetString(), wrow.GetProperty("warehouseProjected").GetString()));

        // AND with isActive=false: the filter implies active variants, so nothing is left even though v[5] is critical and inactive
        var inactive = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{Balances}?belowMinimum=shelf&isActive=false"));
        Assert.Equal(0, JsonDocument.Parse(inactive.Body).RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal((b.Replenishment, b.Pending, b.Orders, b.Expected, b.SalesCount, b.SalesTotal), (a.Replenishment, a.Pending, a.Orders, a.Expected, a.SalesCount, a.SalesTotal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Shelf")]
    [InlineData("SHELF")]
    [InlineData("both")]
    [InlineData("1")]
    public async Task A_bad_belowMinimum_value_is_400_validation_failed(string value) =>
        Assert.Equal("400 VALIDATION_FAILED", (await Send(fx.Manager(), Request(HttpMethod.Get, $"{Balances}?belowMinimum={value}"))).Summary);

    [Fact]
    public async Task Counts_follow_the_replenishment_procurement_order_shipment_and_sales_flow()
    {
        var b = await ReadAsync();
        var variant = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(variant, "6.000", "10.000");
        await PolicyAsync(variant, 5m, 10m, 10m, 30m);
        var price = await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT SalesPrice FROM ProductVariants WHERE VariantId = {variant}");
        var supplier = await NewSupplierAsync();
        await MapAsync(variant, supplier);

        // a sale of 1: shelf 5 <= 5, a replenishment request (10) is created, projected warehouse 10 - 10 = 0 <= 10, a procurement request (30) is created
        Assert.Equal("201", (await Send(fx.Manager(), SaleOf(variant, "1.000"))).Summary);
        var s = await ReadAsync();
        Assert.Equal((b.Shelf + 1, b.Warehouse + 1, b.Replenishment + 1, b.Pending + 1, b.Orders, b.Expected), (s.Shelf, s.Warehouse, s.Replenishment, s.Pending, s.Orders, s.Expected));
        Assert.Contains(variant, (await BelowAsync("warehouse")).Items.Keys);
        Assert.Equal("0.000", (await BelowAsync("warehouse")).Items[variant].GetProperty("warehouseProjected").GetString());
        Assert.Equal((b.SalesCount + 1, b.SalesTotal + price), (s.SalesCount, s.SalesTotal));

        // approve: pending -1, an open order +1, incoming 30 lifts the projected stock above the minimum (the warehouse is no longer critical)
        var requestId = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ProcurementRequestId FROM ProcurementRequests WHERE VariantId = {variant} AND Status = 'PENDING_APPROVAL'");
        var purchasing = fx.ClientWithBearer(AuthRoles.Purchasing);
        var requestEtag = (await Send(purchasing, Request(HttpMethod.Get, $"/api/v1/procurement-requests/{requestId}"))).ETag!;
        var approved = await Send(purchasing, Request(HttpMethod.Post, "/api/v1/purchase-orders",
            new { supplierId = supplier, lines = new[] { new { procurementRequestId = requestId, quantity = "30.000", version = requestEtag } } }, key: NewKey()));
        Assert.Equal("201", approved.Summary);
        var orderId = JsonDocument.Parse(approved.Body).RootElement.GetProperty("purchaseOrderId").GetInt64();
        var p = await ReadAsync();
        Assert.Equal((b.Shelf + 1, b.Warehouse, b.Pending, b.Orders + 1, b.Expected), (p.Shelf, p.Warehouse, p.Pending, p.Orders, p.Expected));
        var lifted = await BelowAsync("warehouse"); // incoming 30 lifts projected to 30 > 10: out of the list, exactly as out of the count
        Assert.DoesNotContain(variant, lifted.Items.Keys);
        Assert.Equal(p.Warehouse, lifted.TotalCount);
        Assert.Contains(variant, (await BelowAsync("shelf")).Items.Keys);

        // in transit: an expected receipt
        var transit = await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/purchase-orders/{orderId}/shipment", new { shipmentStatus = "IN_TRANSIT" }, ifMatch: approved.ETag));
        Assert.Equal("200", transit.Summary);
        var t = await ReadAsync();
        Assert.Equal((b.Orders + 1, b.Expected + 1), (t.Orders, t.Expected));

        // back to awaiting shipment: still an open order, no longer an expected receipt
        var awaiting = await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/purchase-orders/{orderId}/shipment", new { shipmentStatus = "AWAITING_SHIPMENT" }, ifMatch: transit.ETag));
        Assert.Equal("200", awaiting.Summary);
        var w = await ReadAsync();
        Assert.Equal((b.Orders + 1, b.Expected), (w.Orders, w.Expected));
        transit = await Send(purchasing, Request(HttpMethod.Put, $"/api/v1/purchase-orders/{orderId}/shipment", new { shipmentStatus = "IN_TRANSIT" }, ifMatch: awaiting.ETag));

        // closing the order removes it from both counts
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"/api/v1/purchase-orders/{orderId}/close", new { reason = "Test" }, ifMatch: transit.ETag, key: NewKey()))).Summary);
        var c = await ReadAsync();
        Assert.Equal((b.Orders, b.Expected), (c.Orders, c.Expected));

        // a cancelled sale no longer counts
        var saleId = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, "SELECT MAX(SaleId) FROM Sales");
        var saleEtag = (await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/sales/{saleId}"))).ETag!;
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"/api/v1/sales/{saleId}/cancel", new { reason = "Test" }, ifMatch: saleEtag, key: NewKey()))).Summary);
        var d = await ReadAsync();
        Assert.Equal((b.SalesCount, b.SalesTotal), (d.SalesCount, d.SalesTotal));
    }

    [Fact]
    public async Task A_sale_of_an_earlier_store_day_is_not_todays()
    {
        var b = await ReadAsync();
        var variant = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(variant, "9.000", "0.000");
        Assert.Equal("201", (await Send(fx.Manager(), SaleOf(variant, "1.000"))).Summary);
        Assert.Equal(b.SalesCount + 1, (await ReadAsync()).SalesCount);

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, "UPDATE Sales SET CreatedAt = DATEADD(day, -2, CreatedAt) WHERE SaleId = (SELECT MAX(SaleId) FROM Sales)");

        Assert.Equal(b.SalesCount, (await ReadAsync()).SalesCount);
    }

    [Fact]
    public async Task Sales_total_is_the_sum_of_3_decimal_quantity_times_price_rounded_once_to_2_decimals_away_from_zero()
    {
        var variant = (await fx.NewVariantsAsync(1, true))[0];
        await StockAsync(variant, "9.000", "0.000");
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET SalesPrice = 5.00 WHERE VariantId = {variant}");
        // 0.001 x 5.00 = 0.005 and 0.333 x 5.00 = 1.665: half cents; the day total is rounded once, not per line
        Assert.Equal("201", (await Send(fx.Manager(), SaleOf(variant, "0.001"))).Summary);
        Assert.Equal("201", (await Send(fx.Manager(), SaleOf(variant, "0.333"))).Summary);

        var day = YapiMarket.Application.Stock.StoreDay.Of(DateTimeOffset.UtcNow);
        var expected = await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString,
            "SELECT CAST(ROUND(COALESCE(SUM(l.Quantity * l.UnitPrice), 0), 2) AS decimal(18, 2)) FROM Sales s JOIN SaleLines l ON l.SaleId = s.SaleId " +
            $"WHERE s.Status = 'COMPLETED' AND s.CreatedAt >= '{day.StartUtc:yyyy-MM-ddTHH:mm:ss}+00:00' AND s.CreatedAt < '{day.EndUtc:yyyy-MM-ddTHH:mm:ss}+00:00'");
        var a = await ReadAsync();
        if (a.StoreDate == day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) // skip only if store midnight passed mid-test
        {
            Assert.Equal(expected, a.SalesTotal);
        }
    }

    [Fact]
    public async Task Warehouse_critical_count_subtracts_reserved_and_committed_stock()
    {
        var b = await ReadAsync();
        var variant = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(variant, "6.000", "25.000");
        await PolicyAsync(variant, 5m, 10m, 10m, 30m);
        // a sale of 1 takes the shelf to 5: a replenishment request of 10 is committed from the warehouse: projected 25 - 10 = 15 > 10
        Assert.Equal("201", (await Send(fx.Manager(), SaleOf(variant, "1.000"))).Summary);
        Assert.Equal(b.Warehouse, (await ReadAsync()).Warehouse);

        // reserved 6 more: projected 25 - 6 - 10 = 9 <= 10
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET Reserved = 6 WHERE VariantId = {variant} AND LocationId = 2");
        Assert.Equal(b.Warehouse + 1, (await ReadAsync()).Warehouse);
    }

    private async Task<int> NewSupplierAsync()
    {
        var created = await Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/suppliers",
            new { code = "D-" + Guid.NewGuid().ToString("N")[..12], name = "Tedarikci", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null }));
        Assert.Equal("201", created.Summary);
        return JsonDocument.Parse(created.Body).RootElement.GetProperty("supplierId").GetInt32();
    }

    private async Task MapAsync(int variantId, int supplierId)
    {
        var list = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{variantId}/suppliers"));
        var put = await Send(fx.Manager(), Request(HttpMethod.Put, $"/api/v1/variants/{variantId}/suppliers",
            new { suppliers = new[] { new { supplierId, isDefault = false } } }, ifMatch: list.ETag));
        Assert.Equal("200", put.Summary);
    }
}
