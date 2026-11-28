using System.Globalization;
using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-051 (contract 0.5.18): <c>urgent</c> and <c>recentMovements</c> of <c>GET /dashboard/summary</c>. One seeded scenario per kind (built once per class database, tests
/// only look rows up by kind and target id, so other rows cannot disturb them); the cap test cancels its extra counts again.
/// </summary>
[Trait("Category", "LocalDb")]
public class DashboardUrgentApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Summary = "/api/v1/dashboard/summary";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] KindsInPriority =
    [
        "REPLENISHMENT_DISCREPANCY", "RECEIPT_OVERDUE", "STOCK_COUNT_APPROVAL", "REPLENISHMENT_TO_RECEIVE", "REPLENISHMENT_TO_PREPARE", "PROCUREMENT_APPROVAL", "RECEIPT_EXPECTED",
    ];

    // Hand-written permission matrix (ADR-051): kind -> roles that may see it. Deliberately not derived from RolePermissionMap.
    private static readonly Dictionary<string, string[]> Matrix = new()
    {
        ["REPLENISHMENT_DISCREPANCY"] = [AuthRoles.Manager],
        ["RECEIPT_OVERDUE"] = [AuthRoles.Manager, AuthRoles.Warehouse],
        ["STOCK_COUNT_APPROVAL"] = [AuthRoles.Manager],
        ["REPLENISHMENT_TO_RECEIVE"] = [AuthRoles.Manager, AuthRoles.Shelf],
        ["REPLENISHMENT_TO_PREPARE"] = [AuthRoles.Manager, AuthRoles.Warehouse],
        ["PROCUREMENT_APPROVAL"] = [AuthRoles.Manager, AuthRoles.Purchasing],
        ["RECEIPT_EXPECTED"] = [AuthRoles.Manager, AuthRoles.Warehouse],
    };

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "urgent-" + Guid.NewGuid();

    private sealed record Row(string Kind, long TargetId, int? VariantId, string? Sku, string? Label, DateTimeOffset Since);

    private sealed record Board(Row[] Items, int TotalCount, long[] MovementIds);

    private async Task<Board> BoardAsync(HttpClient client)
    {
        var reply = await Send(client, Request(HttpMethod.Get, Summary));
        Assert.Equal("200", reply.Summary);
        var errors = await SchemaCheck.ValidateAsync("DashboardSummary", reply.Body);
        Assert.True(errors.Count == 0, string.Join("; ", errors));
        var j = JsonDocument.Parse(reply.Body).RootElement;
        var urgent = j.GetProperty("urgent");
        var items = urgent.GetProperty("items").EnumerateArray().Select(i => new Row(
            i.GetProperty("kind").GetString()!, i.GetProperty("targetId").GetInt64(),
            i.GetProperty("variantId").ValueKind == JsonValueKind.Null ? null : i.GetProperty("variantId").GetInt32(),
            i.GetProperty("sku").GetString(), i.GetProperty("label").GetString(), i.GetProperty("since").GetDateTimeOffset())).ToArray();
        return new Board(items, urgent.GetProperty("totalCount").GetInt32(), j.GetProperty("recentMovements").EnumerateArray().Select(m => m.GetProperty("movementId").GetInt64()).ToArray());
    }

    private static string Sql(decimal? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "NULL";

    private async Task StockAsync(int variantId, string shelf, string warehouse)
    {
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(fx.Manager(), lines.ToArray());
        Assert.Equal(HttpStatusCode.OK, (await fx.Manager().SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()), Ct)).StatusCode);
    }

    private Task PolicyAsync(int variantId, decimal? shelfMinimum, decimal? shelfQuantity, decimal? warehouseMinimum, decimal? target) =>
        StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = {Sql(shelfMinimum)}, ShelfRequestQuantity = {Sql(shelfQuantity)}, WarehouseMinimum = {Sql(warehouseMinimum)}, TargetStock = {Sql(target)} WHERE VariantId = {variantId}");

    private async Task SellAsync(int variantId, string quantity) =>
        Assert.Equal("201", (await Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId, quantity } } }, key: NewKey()))).Summary);

    private static long IdOf(Reply reply, string member) => JsonDocument.Parse(reply.Body).RootElement.GetProperty(member).GetInt64();

    /// <summary>Shelf 10, warehouse 30, shelf minimum 3, request quantity 20; a sale of 7 creates a CREATED request of 20. Returns (variant, request id).</summary>
    private async Task<(int Variant, long RequestId)> NewRequestAsync()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(v, "10.000", "30.000");
        await PolicyAsync(v, 3m, 20m, null, null);
        await SellAsync(v, "7.000");
        return (v, await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT ReplenishmentRequestId FROM ReplenishmentRequests WHERE VariantId = {v} AND IsOpen = 1"));
    }

    private async Task<long> ShipAsync(long requestId)
    {
        var shelf = fx.ClientWithBearer(AuthRoles.Shelf);
        var warehouse = fx.ClientWithBearer(AuthRoles.Warehouse);
        var prepared = await Send(warehouse, Request(HttpMethod.Post, $"/api/v1/replenishment-requests/{requestId}/prepare", ifMatch: (await Send(shelf, Request(HttpMethod.Get, $"/api/v1/replenishment-requests/{requestId}"))).ETag, key: NewKey()));
        Assert.Equal("200", prepared.Summary);
        var shipped = await Send(warehouse, Request(HttpMethod.Post, $"/api/v1/replenishment-requests/{requestId}/shipments", new { quantity = "20.000" }, ifMatch: prepared.ETag, key: NewKey()));
        Assert.Equal("201", shipped.Summary);
        return JsonDocument.Parse(shipped.Body).RootElement.GetProperty("shipments").EnumerateArray().Last().GetProperty("shipmentId").GetInt64();
    }

    /// <summary>Shelf 6 / min 5, warehouse 10 / min 10, target 30; a sale of 1 creates a pending procurement request. Returns (variant, request id).</summary>
    private async Task<(int Variant, long RequestId)> NewProcurementAsync()
    {
        var p = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(p, "6.000", "10.000");
        await PolicyAsync(p, 5m, 10m, 10m, 30m);
        await SellAsync(p, "1.000");
        return (p, await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ProcurementRequestId FROM ProcurementRequests WHERE VariantId = {p} AND Status = 'PENDING_APPROVAL'"));
    }

    private async Task<long> OrderAsync(string? expectedDeliveryDate, bool inTransit)
    {
        var manager = fx.Manager();
        var (v, requestId) = await NewProcurementAsync();
        var supplier = await Send(manager, Request(HttpMethod.Post, "/api/v1/suppliers",
            new { code = "U-" + Guid.NewGuid().ToString("N")[..12], name = "Tedarikci", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null }));
        Assert.Equal("201", supplier.Summary);
        var supplierId = JsonDocument.Parse(supplier.Body).RootElement.GetProperty("supplierId").GetInt32();
        var list = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v}/suppliers"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v}/suppliers", new { suppliers = new[] { new { supplierId, isDefault = false } } }, ifMatch: list.ETag))).Summary);
        var requestEtag = (await Send(manager, Request(HttpMethod.Get, $"/api/v1/procurement-requests/{requestId}"))).ETag!;
        var created = await Send(manager, Request(HttpMethod.Post, "/api/v1/purchase-orders",
            new { supplierId, lines = new[] { new { procurementRequestId = requestId, quantity = "30.000", version = requestEtag } } }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        var orderId = IdOf(created, "purchaseOrderId");
        if (inTransit)
        {
            Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/purchase-orders/{orderId}/shipment", new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate }, ifMatch: created.ETag))).Summary);
        }

        return orderId;
    }

    private async Task<(long Id, string ETag)> NewCountAsync(HttpClient client)
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        var created = await Send(client, Request(HttpMethod.Post, "/api/v1/stock-counts",
            new { lines = new[] { new { variantId = v, location = "SHELF_AREA", countedQuantity = "3.000", reason = "COUNT" } } }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        return (IdOf(created, "stockCountId"), created.ETag!);
    }

    private Task<HttpClient> OtherManagerAsync() => OtherUserAsync(AuthRoles.Manager);

    private async Task<HttpClient> OtherUserAsync(string role)
    {
        var session = await fx.SignInMobileAsync(await fx.CreateUserAsync([role]));
        return AuthHttp.BearerClient(fx.Factory, session.AccessToken);
    }

    private sealed record Seeds(long Discrepancy, long Overdue, long Count, long ToReceive, long ToPrepare, long Procurement, long Expected, long AwaitingOverdue);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ApiFixture, Seeds> SeedsByFixture = new(); // per database: a recreated fixture seeds again

    private async Task<Seeds> SeedAsync()
    {
        await Gate.WaitAsync(Ct);
        try
        {
            if (SeedsByFixture.TryGetValue(fx, out var cached)) return cached;
            var today = DateTime.UtcNow.AddHours(3).Date;
            var shelf = fx.ClientWithBearer(AuthRoles.Shelf);

            var d = await NewRequestAsync();
            var discrepancy = await ShipAsync(d.RequestId);
            var dEtag = (await Send(shelf, Request(HttpMethod.Get, $"/api/v1/replenishment-shipments/{discrepancy}"))).ETag;
            Assert.Equal("200", (await Send(shelf, Request(HttpMethod.Post, $"/api/v1/replenishment-shipments/{discrepancy}/receive", new { receivedQuantity = "12.000" }, ifMatch: dEtag, key: NewKey()))).Summary);

            var r = await NewRequestAsync();
            var toReceive = await ShipAsync(r.RequestId);
            var toPrepare = (await NewRequestAsync()).RequestId;

            var overdue = await OrderAsync(today.AddDays(-3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), inTransit: true);
            var awaitingOverdue = await OrderAsync(null, inTransit: false);
            await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE PurchaseOrders SET ExpectedDeliveryDate = '{today.AddDays(-5):yyyy-MM-dd}' WHERE PurchaseOrderId = {awaitingOverdue}");
            var expected = await OrderAsync(null, inTransit: true);

            var count = (await NewCountAsync(shelf)).Id;

            var procurement = (await NewProcurementAsync()).RequestId;

            var seeds = new Seeds(discrepancy, overdue, count, toReceive, toPrepare, procurement, expected, awaitingOverdue);
            SeedsByFixture.Add(fx, seeds);
            return seeds;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static Row Find(Board b, string kind, long id) => b.Items.SingleOrDefault(i => i.Kind == kind && i.TargetId == id)!;

    [Fact]
    public async Task Manager_sees_every_kind_with_its_row_data_and_orders_split_overdue_from_expected()
    {
        var s = await SeedAsync();
        var board = await BoardAsync(fx.Manager());

        foreach (var (kind, id) in new[]
        {
            ("REPLENISHMENT_DISCREPANCY", s.Discrepancy), ("RECEIPT_OVERDUE", s.Overdue), ("RECEIPT_OVERDUE", s.AwaitingOverdue), ("STOCK_COUNT_APPROVAL", s.Count),
            ("REPLENISHMENT_TO_RECEIVE", s.ToReceive), ("REPLENISHMENT_TO_PREPARE", s.ToPrepare), ("PROCUREMENT_APPROVAL", s.Procurement), ("RECEIPT_EXPECTED", s.Expected),
        })
        {
            Assert.NotNull(Find(board, kind, id));
        }

        // an overdue in-transit order is never also "expected"; an order without a date and in transit is expected, not overdue
        Assert.DoesNotContain(board.Items, i => i.Kind == "RECEIPT_EXPECTED" && (i.TargetId == s.Overdue || i.TargetId == s.AwaitingOverdue));
        Assert.DoesNotContain(board.Items, i => i.Kind == "RECEIPT_OVERDUE" && i.TargetId == s.Expected);

        // variant rows carry sku and label; order and count rows do not
        var prepare = Find(board, "REPLENISHMENT_TO_PREPARE", s.ToPrepare);
        Assert.True(prepare.VariantId is > 0 && !string.IsNullOrEmpty(prepare.Sku) && !string.IsNullOrEmpty(prepare.Label));
        Assert.All(new[] { Find(board, "RECEIPT_OVERDUE", s.Overdue), Find(board, "STOCK_COUNT_APPROVAL", s.Count) }, r => Assert.Null(r.VariantId ?? (object?)r.Sku ?? r.Label));
        Assert.True(board.TotalCount >= board.Items.Length);
    }

    [Fact]
    public async Task Rows_are_ranked_by_kind_then_oldest_since_then_target_id()
    {
        await SeedAsync();
        var items = (await BoardAsync(fx.Manager())).Items;

        var keys = items.Select(i => (Array.IndexOf(KindsInPriority, i.Kind), i.Since, i.TargetId)).ToArray();
        Assert.All(keys, k => Assert.True(k.Item1 >= 0));
        Assert.Equal(keys.OrderBy(k => k.Item1).ThenBy(k => k.Since).ThenBy(k => k.TargetId).ToArray(), keys);
        Assert.True(items.Select(i => i.Kind).Distinct().Count() >= 6);
    }

    [Theory]
    [InlineData(AuthRoles.Manager)]
    [InlineData(AuthRoles.Purchasing)]
    [InlineData(AuthRoles.Shelf)]
    [InlineData(AuthRoles.Warehouse)]
    [InlineData(AuthRoles.Sales)]
    public async Task Each_role_sees_exactly_the_kinds_its_permission_allows_and_totalCount_follows(string role)
    {
        var s = await SeedAsync();
        var board = await BoardAsync(fx.ClientWithBearer(role));

        var expectedKinds = Matrix.Where(m => m.Value.Contains(role)).Select(m => m.Key).Order().ToArray();
        Assert.Equal(expectedKinds, board.Items.Select(i => i.Kind).Distinct().Order().ToArray());
        Assert.Equal(board.Items.Length, board.TotalCount); // fresh database: fewer than 20 rows in total
        if (role == AuthRoles.Sales)
        {
            Assert.Empty(board.Items);
            Assert.Equal(0, board.TotalCount);
        }

        // the permission filter drops rows of the other kinds from totalCount too: the Manager's total is at least this role's
        Assert.True((await BoardAsync(fx.Manager())).TotalCount >= board.TotalCount);
        Assert.NotNull(s);
    }

    [Fact]
    public async Task Four_eyes_a_stock_count_is_hidden_from_its_creator_and_visible_to_another_approver()
    {
        var manager = fx.Manager();
        var own = await NewCountAsync(manager);
        var other = await OtherManagerAsync();

        var mine = await BoardAsync(manager);
        var theirs = await BoardAsync(other);

        Assert.DoesNotContain(mine.Items, i => i.Kind == "STOCK_COUNT_APPROVAL" && i.TargetId == own.Id);
        Assert.Contains(theirs.Items, i => i.Kind == "STOCK_COUNT_APPROVAL" && i.TargetId == own.Id);
        Assert.Equal(1, theirs.TotalCount - mine.TotalCount); // only that one count differs between the two managers

        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, $"/api/v1/stock-counts/{own.Id}/cancel", ifMatch: own.ETag))).Summary);
        Assert.DoesNotContain((await BoardAsync(other)).Items, i => i.Kind == "STOCK_COUNT_APPROVAL" && i.TargetId == own.Id); // closed counts leave the list
    }

    [Fact]
    public async Task The_list_is_capped_at_20_rows_while_totalCount_counts_everything()
    {
        await SeedAsync();
        var other = await OtherManagerAsync();
        var before = await BoardAsync(other);
        var made = new List<(long Id, string ETag)>();
        for (var i = 0; i < 21; i++) made.Add(await NewCountAsync(fx.Manager()));

        var board = await BoardAsync(other);
        Assert.Equal(20, board.Items.Length);
        Assert.Equal(before.TotalCount + 21, board.TotalCount);
        // higher-priority kinds still come first, so the cut falls on the lowest kinds
        Assert.Equal(board.Items.Select(i => Array.IndexOf(KindsInPriority, i.Kind)).Order().ToArray(), board.Items.Select(i => Array.IndexOf(KindsInPriority, i.Kind)).ToArray());

        foreach (var c in made) Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"/api/v1/stock-counts/{c.Id}/cancel", ifMatch: c.ETag))).Summary);
        Assert.Equal(before.TotalCount, (await BoardAsync(other)).TotalCount);
    }

    [Fact]
    public async Task Overdue_boundary_the_expected_day_itself_is_expected_the_day_before_is_overdue_also_when_partially_received()
    {
        var today = DateTime.UtcNow.AddHours(3).Date;
        string D(int days) => today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var onDay = await OrderAsync(D(0), inTransit: true);
        var dayBefore = await OrderAsync(D(-1), inTransit: true);
        var partial = await OrderAsync(D(-1), inTransit: true);

        var order = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/purchase-orders/{partial}"));
        var lineId = JsonDocument.Parse(order.Body).RootElement.GetProperty("lines")[0].GetProperty("lineId").GetInt64();
        var received = await Send(fx.ClientWithBearer(AuthRoles.Warehouse), Request(HttpMethod.Post, $"/api/v1/purchase-orders/{partial}/receipts",
            new { lines = new[] { new { lineId, acceptedQuantity = "10.000", rejectedQuantity = "0.000" } } }, ifMatch: order.ETag, key: NewKey()));
        Assert.Equal("201", received.Summary);
        Assert.Equal("PARTIALLY_RECEIVED", await StockDbChecks.ScalarAsync<string>(fx.Db.ConnectionString, $"SELECT Status FROM PurchaseOrders WHERE PurchaseOrderId = {partial}"));

        var board = await BoardAsync(fx.Manager());
        Assert.NotNull(Find(board, "RECEIPT_EXPECTED", onDay));
        Assert.Null(Find(board, "RECEIPT_OVERDUE", onDay));
        Assert.NotNull(Find(board, "RECEIPT_OVERDUE", dayBefore));
        Assert.Null(Find(board, "RECEIPT_EXPECTED", dayBefore));
        Assert.NotNull(Find(board, "RECEIPT_OVERDUE", partial)); // PARTIALLY_RECEIVED is still an open order
        Assert.Null(Find(board, "RECEIPT_EXPECTED", partial));
    }

    [Fact]
    public async Task Equal_since_is_ordered_by_target_id()
    {
        var shelf = fx.ClientWithBearer(AuthRoles.Shelf);
        var a = await NewCountAsync(shelf);
        var b = await NewCountAsync(shelf);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockCounts SET CreatedAt = '2020-01-01T00:00:00+00:00' WHERE StockCountId IN ({a.Id}, {b.Id})");

        var items = (await BoardAsync(fx.Manager())).Items.Where(i => i.Kind == "STOCK_COUNT_APPROVAL").ToList();
        var ia = items.FindIndex(i => i.TargetId == a.Id);
        var ib = items.FindIndex(i => i.TargetId == b.Id);
        Assert.True(ia >= 0 && ib == ia + 1 && a.Id < b.Id && items[ia].Since == items[ib].Since);

        foreach (var c in new[] { a, b }) // the SQL update changed the row version: read a fresh ETag
        {
            var fresh = (await Send(shelf, Request(HttpMethod.Get, $"/api/v1/stock-counts/{c.Id}"))).ETag;
            Assert.Equal("200", (await Send(shelf, Request(HttpMethod.Post, $"/api/v1/stock-counts/{c.Id}/cancel", ifMatch: fresh))).Summary);
        }
    }

    [Fact]
    public async Task Recent_movements_are_the_10_newest_in_descending_order()
    {
        await SeedAsync();
        var board = await BoardAsync(fx.ClientWithBearer(AuthRoles.Sales)); // every role with Stock.Read gets them

        Assert.Equal(10, board.MovementIds.Length);
        Assert.Equal(board.MovementIds.OrderByDescending(x => x).ToArray(), board.MovementIds);
        var list = await Send(fx.Manager(), Request(HttpMethod.Get, "/api/v1/stock/movements?pageSize=10"));
        Assert.Equal(board.MovementIds, JsonDocument.Parse(list.Body).RootElement.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("movementId").GetInt64()).ToArray());
    }
}
