using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-049 amendment 2 (ERP-007 slice S2): prepare, hold and ship through the real pipeline, handlers, EfTransactionRunner, ledger and LocalDB (RCSI), including the
/// parallel, idempotency and fault scenarios of the ADR. After every scenario the reserved-sum invariant (sum of open request.Reserved = WAREHOUSE.Reserved) and the
/// movement reconciliation hold. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class ReplenishmentFulfilApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Requests = "/api/v1/replenishment-requests";
    private const string Counts = "/api/v1/stock-counts";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "fulfil-" + Guid.NewGuid();

    private HttpClient Warehouse() => fx.ClientWithBearer(AuthRoles.Warehouse);

    private HttpClient Shelf() => fx.ClientWithBearer(AuthRoles.Shelf);

    private static JsonElement Json(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.Clone();

    private static async Task<Reply[]> RunTogether(IEnumerable<Func<Task<Reply>>> calls)
    {
        using var gate = new ManualResetEventSlim(false);
        var tasks = calls.Select(call => Task.Run(() =>
        {
            gate.Wait(Ct);
            return call();
        }, Ct)).ToArray();
        gate.Set();
        return await Task.WhenAll(tasks);
    }

    // ---------- requests ----------

    private static HttpRequestMessage Prepare(long id, string? ifMatch, string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{id}/prepare", ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage Hold(long id, string? ifMatch, string reason = "Warehouse recount", string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{id}/hold", new { reason }, ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage Ship(long id, string? ifMatch, string quantity, string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{id}/shipments", new { quantity }, ifMatch: ifMatch, key: key ?? NewKey());

    private async Task<Reply> GetAsync(long id) => await Send(Shelf(), Request(HttpMethod.Get, $"{Requests}/{id}"));

    private static string StatusOf(Reply reply) => Json(reply).GetProperty("status").GetString()!;

    private static string Text(Reply reply, string member) => Json(reply).GetProperty(member).GetString()!;

    private static string[] EventTypes(Reply reply) => Json(reply).GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()!).ToArray();

    // ---------- fixtures ----------

    private async Task StockAsync(int variantId, string shelf, string warehouse)
    {
        var manager = fx.Manager();
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(manager, lines.ToArray());
        var posted = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
    }

    private Task PolicyAsync(int variantId, decimal? minimum, decimal? quantity) =>
        StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = {Sql(minimum)}, ShelfRequestQuantity = {Sql(quantity)} WHERE VariantId = {variantId}");

    private static string Sql(decimal? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "NULL";

    /// <summary>shelf 10, warehouse as given, minimum 3, request quantity 20; one sale of 7 makes a CREATED request of 20. Returns (variant, request id, ETag).</summary>
    private async Task<(int Variant, long Id, string ETag)> OpenAsync(string warehouse = "30.000", bool fractional = false)
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, "10.000", warehouse);
        await PolicyAsync(v, 3m, 20m);
        var sale = await Send(fx.Manager(), SaleOf(v, "7.000"));
        Assert.Equal("201", sale.Summary);
        var id = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT ReplenishmentRequestId FROM ReplenishmentRequests WHERE VariantId = {v} AND IsOpen = 1");
        return (v, id, (await GetAsync(id)).ETag!);
    }

    private static HttpRequestMessage SaleOf(int variantId, string quantity) =>
        Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId, quantity } } }, key: NewKey());

    /// <summary>A request that is already PREPARING with everything reserved (warehouse 30, quantity 20).</summary>
    private async Task<(int Variant, long Id, string ETag)> PreparedAsync(string warehouse = "30.000")
    {
        var r = await OpenAsync(warehouse);
        var prepared = await Send(Warehouse(), Prepare(r.Id, r.ETag));
        Assert.Equal("200", prepared.Summary);
        return (r.Variant, r.Id, prepared.ETag!);
    }

    private Task<decimal> BalanceAsync(int variantId, int locationId, string column = "OnHand") =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT {column} FROM StockBalances WHERE VariantId = {variantId} AND LocationId = {locationId}");

    private Task<int> CountAsync(string table, string where) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM {table} WHERE {where}");

    private Task<int> ShipmentsAsync(long requestId) => CountAsync("ReplenishmentShipments", $"ReplenishmentRequestId = {requestId}");

    private Task<int> DispatchesAsync(int variantId) => CountAsync("StockMovements", $"VariantId = {variantId} AND MovementType = 'TRANSFER_DISPATCH'");

    private Task<int> EventCountAsync(long requestId) => CountAsync("ReplenishmentEvents", $"ReplenishmentRequestId = {requestId}");

    private async Task AssertSumsAsync()
    {
        await using (var db = fx.Db.CreateContext())
        {
            Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(db)); // sum of open request.Reserved = WAREHOUSE.Reserved
        }

        Assert.Equal(0, await CountAsync("StockBalances", "Reserved < 0 OR Reserved > OnHand"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    private static async Task AssertMatchesContractAsync(string schema, Reply reply)
    {
        var errors = await SchemaCheck.ValidateAsync(schema, reply.Body);
        Assert.True(errors.Count == 0, schema + ": " + string.Join("; ", errors));
    }

    // ---------- prepare: min(remaining, available), the reserved sum ----------

    [Fact]
    public async Task Prepare_reserves_the_minimum_of_remaining_and_available_and_the_reserved_sum_holds()
    {
        var full = await OpenAsync("30.000");
        var small = await OpenAsync("8.000");
        Assert.Equal("20.000", Json(await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{small.Variant}"))).GetProperty("stock").GetProperty("committed").GetString()); // CREATED: all committed

        var a = await Send(Warehouse(), Prepare(full.Id, full.ETag));
        var b = await Send(Warehouse(), Prepare(small.Id, small.ETag));

        Assert.Equal("200", a.Summary);
        Assert.Equal(("PREPARING", "20.000", "0.000", "20.000"), (StatusOf(a), Text(a, "reserved"), Text(a, "shipped"), Text(a, "remaining")));
        Assert.Equal(("PREPARING", "8.000", "20.000"), (StatusOf(b), Text(b, "reserved"), Text(b, "remaining"))); // remaining = quantity - shipped
        Assert.Equal(["CREATED", "PREPARATION_STARTED"], EventTypes(a));
        Assert.NotEqual(JsonValueKind.Null, Json(a).GetProperty("preparedBy").ValueKind);
        Assert.NotEqual(full.ETag, a.ETag);
        Assert.Equal((30m, 20m), (await BalanceAsync(full.Variant, 2), await BalanceAsync(full.Variant, 2, "Reserved"))); // OnHand untouched, Reserved up
        Assert.Equal((8m, 8m), (await BalanceAsync(small.Variant, 2), await BalanceAsync(small.Variant, 2, "Reserved")));
        Assert.Equal("0.000", Json(await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{full.Variant}"))).GetProperty("stock").GetProperty("committed").GetString());
        Assert.Equal("12.000", Json(await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{small.Variant}"))).GetProperty("stock").GetProperty("committed").GetString());
        await AssertMatchesContractAsync("ReplenishmentRequest", a);
        await AssertMatchesContractAsync("ReplenishmentRequest", await GetAsync(small.Id));

        // everything reserved: a no-op with the same ETag and no event; nothing available for the rest: 409 and nothing written
        var again = await Send(Warehouse(), Prepare(full.Id, a.ETag));
        Assert.Equal(("200", a.ETag, a.Body), (again.Summary, again.ETag, again.Body));
        Assert.Equal(2, await EventCountAsync(full.Id));
        var none = await Send(Warehouse(), Prepare(small.Id, b.ETag));
        Assert.Equal("409 INSUFFICIENT_STOCK", none.Summary);
        Assert.Equal(b.Body, (await GetAsync(small.Id)).Body);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Zero_available_puts_a_CREATED_request_on_hold_then_a_count_adds_stock_and_prepare_tops_up()
    {
        var r = await OpenAsync("0.000");

        var held = await Send(Warehouse(), Prepare(r.Id, r.ETag));

        Assert.Equal("200", held.Summary);
        Assert.Equal(("ON_HOLD", "0.000"), (StatusOf(held), Text(held, "reserved")));
        Assert.Equal(["CREATED", "PREPARATION_STARTED", "PUT_ON_HOLD"], EventTypes(held));
        Assert.False(string.IsNullOrWhiteSpace(Json(held).GetProperty("events")[2].GetProperty("reason").GetString()));
        Assert.Equal("409 INSUFFICIENT_STOCK", (await Send(Warehouse(), Prepare(r.Id, held.ETag))).Summary); // still nothing there

        // the warehouse counts 6 (system quantity 0) and a manager approves
        var created = await Send(Warehouse(), Request(HttpMethod.Post, Counts,
            new { lines = new[] { new { variantId = r.Variant, location = "WAREHOUSE", countedQuantity = "6.000", reason = "COUNT" } } }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        var countId = Json(created).GetProperty("stockCountId").GetInt64();
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Counts}/{countId}/approve", ifMatch: created.ETag, key: NewKey()))).Summary);
        Assert.Equal(6m, await BalanceAsync(r.Variant, 2));

        var topped = await Send(Warehouse(), Prepare(r.Id, held.ETag));

        Assert.Equal("200", topped.Summary);
        Assert.Equal(("PREPARING", "6.000", "20.000"), (StatusOf(topped), Text(topped, "reserved"), Text(topped, "remaining")));
        var change = Json(topped).GetProperty("events").EnumerateArray().Last();
        Assert.Equal(("RESERVATION_CHANGED", "0.000", "6.000"), (change.GetProperty("type").GetString(), change.GetProperty("oldQuantity").GetString(), change.GetProperty("newQuantity").GetString()));
        Assert.Equal(6m, await BalanceAsync(r.Variant, 2, "Reserved"));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Hold_releases_the_reservation_and_blocks_ship_edit_and_cancel_until_the_warehouse_prepares_again()
    {
        var r = await PreparedAsync();
        Assert.Equal(20m, await BalanceAsync(r.Variant, 2, "Reserved"));

        var held = await Send(Warehouse(), Hold(r.Id, r.ETag, "  Warehouse recount  "));

        Assert.Equal("200", held.Summary);
        Assert.Equal(("ON_HOLD", "0.000"), (StatusOf(held), Text(held, "reserved")));
        var events = Json(held).GetProperty("events").EnumerateArray().TakeLast(2).ToArray();
        Assert.Equal(("RESERVATION_CHANGED", "20.000", "0.000"), (events[0].GetProperty("type").GetString(), events[0].GetProperty("oldQuantity").GetString(), events[0].GetProperty("newQuantity").GetString()));
        Assert.Equal(("PUT_ON_HOLD", "Warehouse recount"), (events[1].GetProperty("type").GetString(), events[1].GetProperty("reason").GetString()));
        Assert.Equal((30m, 0m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved")));
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Hold(r.Id, held.ETag))).Summary); // already on hold
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Ship(r.Id, held.ETag, "1.000"))).Summary); // nothing reserved
        Assert.Equal("409 REQUEST_LOCKED", (await Send(Shelf(), Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = "5.000" }, ifMatch: held.ETag))).Summary);
        Assert.Equal("409 REQUEST_LOCKED", (await Send(Shelf(), Request(HttpMethod.Post, $"{Requests}/{r.Id}/cancel", new { reason = "x" }, ifMatch: held.ETag))).Summary);

        var again = await Send(Warehouse(), Prepare(r.Id, held.ETag));
        Assert.Equal(("200", "PREPARING", "20.000"), (again.Summary, StatusOf(again), Text(again, "reserved")));
        await AssertMatchesContractAsync("ReplenishmentRequest", held);
        await AssertSumsAsync();
    }

    // ---------- ship ----------

    [Fact]
    public async Task A_partial_then_the_full_ship_ends_SHIPPED_and_the_projected_stock_is_unchanged()
    {
        var r = await PreparedAsync();
        var projected = await StockScenario.OnHandSumAsync(fx, [r.Variant]);

        var first = await Send(Warehouse(), Ship(r.Id, r.ETag, "5.000"));

        Assert.Equal("201", first.Summary);
        Assert.Equal(("PARTIALLY_SHIPPED", "15.000", "5.000", "15.000"), (StatusOf(first), Text(first, "reserved"), Text(first, "shipped"), Text(first, "remaining")));
        var shipment = Assert.Single(Json(first).GetProperty("shipments").EnumerateArray());
        Assert.Equal(("5.000", "IN_TRANSIT"), (shipment.GetProperty("quantity").GetString(), shipment.GetProperty("status").GetString()));
        var last = Json(first).GetProperty("events").EnumerateArray().Last();
        Assert.Equal(("SHIPPED", "5.000", shipment.GetProperty("shipmentId").GetInt64()), (last.GetProperty("type").GetString(), last.GetProperty("newQuantity").GetString(), last.GetProperty("shipmentId").GetInt64()));
        Assert.Equal((25m, 15m, 5m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"), await BalanceAsync(r.Variant, 3)));
        Assert.Equal(projected, await StockScenario.OnHandSumAsync(fx, [r.Variant])); // nothing counted twice

        var movement = Json(await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/stock/movements?variantId={r.Variant}&movementType=TRANSFER_DISPATCH"))).GetProperty("items").EnumerateArray().Single();
        Assert.Equal(("WAREHOUSE", "TRANSIT", "5.000", "REPLENISHMENT_SHIPMENT", shipment.GetProperty("shipmentId").GetInt64()),
            (movement.GetProperty("from").GetString(), movement.GetProperty("to").GetString(), movement.GetProperty("quantity").GetString(),
                movement.GetProperty("reference").GetProperty("type").GetString(), movement.GetProperty("reference").GetProperty("id").GetInt64()));
        Assert.Equal(JsonValueKind.Null, movement.GetProperty("reference").GetProperty("lineId").ValueKind);

        var second = await Send(Warehouse(), Ship(r.Id, first.ETag, "15.000"));

        Assert.Equal("201", second.Summary);
        Assert.Equal(("SHIPPED", "0.000", "20.000", "0.000"), (StatusOf(second), Text(second, "reserved"), Text(second, "shipped"), Text(second, "remaining")));
        Assert.Equal(2, Json(second).GetProperty("shipments").GetArrayLength());
        Assert.Equal((10m, 0m, 20m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"), await BalanceAsync(r.Variant, 3)));
        Assert.Equal(projected, await StockScenario.OnHandSumAsync(fx, [r.Variant]));
        Assert.Equal(2, await DispatchesAsync(r.Variant));
        await AssertMatchesContractAsync("ReplenishmentRequest", second);

        // SHIPPED stays open: nothing more to prepare, ship or hold, and no second request appears even when the shelf falls below the minimum again
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Prepare(r.Id, second.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Ship(r.Id, second.ETag, "1.000"))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Hold(r.Id, second.ETag))).Summary);
        Assert.Equal("201", (await Send(fx.Manager(), SaleOf(r.Variant, "1.000"))).Summary);
        Assert.Equal(1, await CountAsync("ReplenishmentRequests", $"VariantId = {r.Variant}"));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Shipping_above_the_reserved_quantity_or_with_a_bad_quantity_changes_nothing()
    {
        var r = await OpenAsync("8.000"); // reserve 8 of 20
        var prepared = await Send(Warehouse(), Prepare(r.Id, r.ETag));
        var snapshot = (await GetAsync(r.Id)).Body;
        var movements = await StockScenario.MovementCountAsync(fx, [r.Variant]);

        Assert.Equal("409 QUANTITY_EXCEEDS_RESERVED", (await Send(Warehouse(), Ship(r.Id, prepared.ETag, "9.000"))).Summary);
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Warehouse(), Ship(r.Id, prepared.ETag, "1.500"))).Summary); // integral unit
        foreach (var bad in new[] { "0.000", "-1.000", "1000000000.000", "1", "abc" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Ship(r.Id, prepared.ETag, bad))).Summary);
        }

        Assert.Equal(snapshot, (await GetAsync(r.Id)).Body);
        Assert.Equal((8m, 8m, 0m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"), await BalanceAsync(r.Variant, 3)));
        Assert.Equal(movements, await StockScenario.MovementCountAsync(fx, [r.Variant]));
        Assert.Equal(0, await ShipmentsAsync(r.Id));

        Assert.Equal("201", (await Send(Warehouse(), Ship(r.Id, prepared.ETag, "8.000"))).Summary); // exactly the reservation is fine
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_fractional_ship_is_allowed_on_a_fractional_unit()
    {
        var r = await OpenAsync("30.000", fractional: true);
        var prepared = await Send(Warehouse(), Prepare(r.Id, r.ETag));

        var shipped = await Send(Warehouse(), Ship(r.Id, prepared.ETag, "2.500"));

        Assert.Equal(("201", "17.500"), (shipped.Summary, Text(shipped, "reserved")));
        await AssertSumsAsync();
    }

    // ---------- idempotency and ETag races ----------

    [Fact]
    public async Task Ten_parallel_ships_with_one_key_make_one_shipment_one_movement_and_nine_replays()
    {
        var r = await PreparedAsync();
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(_ => () => Send(Warehouse(), Ship(r.Id, r.ETag, "5.000", key))));

        Assert.All(replies, x => Assert.Equal("201", x.Summary));
        Assert.Single(replies.Select(x => x.Body).Distinct());
        Assert.Single(replies.Select(x => x.ETag).Distinct());
        Assert.Equal(1, await ShipmentsAsync(r.Id));
        Assert.Equal(1, await DispatchesAsync(r.Variant));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal((25m, 15m, 5m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"), await BalanceAsync(r.Variant, 3)));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Two_ships_with_two_keys_and_one_ETag_give_one_201_and_one_409_STALE_VERSION()
    {
        var r = await PreparedAsync();

        var replies = await RunTogether([() => Send(Warehouse(), Ship(r.Id, r.ETag, "5.000")), () => Send(Warehouse(), Ship(r.Id, r.ETag, "5.000"))]);

        Assert.Equal(["201", "409 STALE_VERSION"], replies.Select(x => x.Summary).Order(StringComparer.Ordinal));
        Assert.Equal(1, await ShipmentsAsync(r.Id));
        Assert.Equal(1, await DispatchesAsync(r.Variant));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_key_is_replayed_for_the_same_request_and_reused_409_for_another_quantity()
    {
        var r = await PreparedAsync();
        var key = NewKey();
        var first = await Send(Warehouse(), Ship(r.Id, r.ETag, "5.000", key));
        Assert.Equal("201", first.Summary);

        var replay = await Send(Warehouse(), Ship(r.Id, r.ETag, "5.000", key)); // even with the old ETag: replay comes before STALE_VERSION
        Assert.Equal(("201", first.Body, first.ETag), (replay.Summary, replay.Body, replay.ETag));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(Warehouse(), Ship(r.Id, first.ETag, "6.000", key))).Summary);
        Assert.Equal(1, await ShipmentsAsync(r.Id));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Two_prepares_with_one_ETag_reserve_once()
    {
        var r = await OpenAsync("30.000");

        var replies = await RunTogether([() => Send(Warehouse(), Prepare(r.Id, r.ETag)), () => Send(Warehouse(), Prepare(r.Id, r.ETag))]);

        Assert.Equal(["200", "409 STALE_VERSION"], replies.Select(x => x.Summary).Order(StringComparer.Ordinal));
        Assert.Equal(20m, await BalanceAsync(r.Variant, 2, "Reserved"));
        await AssertSumsAsync();
    }

    // ---------- races with other stock movers ----------

    [Fact]
    public async Task A_warehouse_count_racing_prepare_never_breaks_the_reserved_sum()
    {
        var r = await OpenAsync("10.000");
        var created = await Send(Warehouse(), Request(HttpMethod.Post, Counts,
            new { lines = new[] { new { variantId = r.Variant, location = "WAREHOUSE", countedQuantity = "4.000", reason = "LOSS" } } }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        var countId = Json(created).GetProperty("stockCountId").GetInt64();

        var replies = await RunTogether([
            () => Send(fx.Manager(), Request(HttpMethod.Post, $"{Counts}/{countId}/approve", ifMatch: created.ETag, key: NewKey())),
            () => Send(Warehouse(), Prepare(r.Id, r.ETag)),
        ]);

        // Either the count wins (warehouse 4, then the prepare reserves 4) or the prepare wins (reserve 10, then the shortage of 6 hits reserved stock: 409).
        Assert.Equal("200", replies[1].Summary);
        var outcome = (replies[0].Summary, await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"));
        Assert.True(outcome is ("200", 4m, 4m) or ("409 INSUFFICIENT_STOCK", 10m, 10m), outcome.ToString());
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Sales_prepares_ships_and_holds_in_parallel_do_not_deadlock_and_keep_every_invariant()
    {
        var rs = new List<(int Variant, long Id, string ETag)>();
        for (var i = 0; i < 3; i++) rs.Add(await PreparedAsync());
        var (a, b, c) = (rs[0], rs[1], rs[2]);
        var calls = new List<Func<Task<Reply>>>
        {
            () => Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = a.Variant, quantity = "1.000" }, new { variantId = b.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = b.Variant, quantity = "1.000" }, new { variantId = a.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = b.Variant, quantity = "1.000" }, new { variantId = c.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = c.Variant, quantity = "1.000" }, new { variantId = a.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(Warehouse(), Ship(a.Id, a.ETag, "5.000")),
            () => Send(Warehouse(), Prepare(a.Id, a.ETag)),
            () => Send(Warehouse(), Ship(b.Id, b.ETag, "20.000")),
            () => Send(Warehouse(), Hold(c.Id, c.ETag)),
            () => Send(Warehouse(), Prepare(c.Id, c.ETag)),
        };

        var replies = await RunTogether(calls);

        Assert.All(replies, x => Assert.Contains(x.Summary, new[] { "200", "201", "409 STALE_VERSION" }));
        Assert.All(replies.Take(4), x => Assert.Equal("201", x.Summary));
        Assert.True(replies.Max(x => x.Elapsed) < TimeSpan.FromSeconds(20));
        await AssertSumsAsync();
    }

    // ---------- fault after the ledger post ----------

    [Fact]
    public async Task A_failure_after_the_real_ledger_dispatch_is_500_and_leaves_nothing_behind()
    {
        var r = await PreparedAsync();
        var key = NewKey();
        var posts = new List<LedgerPostResult>();
        var snapshot = (await GetAsync(r.Id)).Body;
        var events = await EventCountAsync(r.Id);

        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                s.AddScoped<IStockLedger>(sp => new RecordingLedger(new StockLedger(sp.GetRequiredService<YapiMarketDbContext>()), posts));
                s.AddScoped<IIdempotencyStore>(sp => new CompleteFails(new IdempotencyStore(sp.GetRequiredService<YapiMarketDbContext>())));
            },
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Warehouse));

        var reply = await Send(broken, Ship(r.Id, r.ETag, "5.000", key));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.IsType<LedgerPostResult.Posted>(Assert.Single(posts)); // the ledger really wrote before the failure
        Assert.Equal(snapshot, (await GetAsync(r.Id)).Body);
        Assert.Equal((30m, 20m, 0m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"), await BalanceAsync(r.Variant, 3)));
        Assert.Equal((0, 0, events, 0), (await ShipmentsAsync(r.Id), await DispatchesAsync(r.Variant), await EventCountAsync(r.Id), await StockScenario.IdempotencyCountAsync(fx, key)));
        await AssertSumsAsync();

        var retry = await Send(Warehouse(), Ship(r.Id, r.ETag, "5.000", key)); // same key, same ETag, healthy host
        Assert.Equal("201", retry.Summary);
        Assert.Equal((1, 1), (await ShipmentsAsync(r.Id), await DispatchesAsync(r.Variant)));
        await AssertSumsAsync();
    }

    [Theory]
    [InlineData("prepare")]
    [InlineData("hold")]
    public async Task A_failure_after_the_real_reserve_or_release_is_500_and_leaves_nothing_behind(string operation)
    {
        var prepare = operation == "prepare";
        var r = prepare ? await OpenAsync() : await PreparedAsync();
        var key = NewKey();
        var calls = new List<string>();
        var snapshot = (await GetAsync(r.Id)).Body;
        var events = await EventCountAsync(r.Id);
        var reserved = await BalanceAsync(r.Variant, 2, "Reserved");

        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                s.AddScoped<IStockLedger>(sp => new RecordingLedger(new StockLedger(sp.GetRequiredService<YapiMarketDbContext>()), [], calls));
                s.AddScoped<IIdempotencyStore>(sp => new CompleteFails(new IdempotencyStore(sp.GetRequiredService<YapiMarketDbContext>())));
            },
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Warehouse));
        HttpRequestMessage Build() => prepare ? Prepare(r.Id, r.ETag, key) : Hold(r.Id, r.ETag, key: key);

        var reply = await Send(broken, Build());

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.Equal([prepare ? "reserve:True" : "release:True"], calls); // the ledger really wrote before the failure
        Assert.Equal(snapshot, (await GetAsync(r.Id)).Body);
        Assert.Equal(reserved, await BalanceAsync(r.Variant, 2, "Reserved"));
        Assert.Equal((events, 0), (await EventCountAsync(r.Id), await StockScenario.IdempotencyCountAsync(fx, key)));
        await AssertSumsAsync();

        var retry = await Send(Warehouse(), Build()); // same key, same ETag, healthy host
        Assert.Equal("200", retry.Summary);
        Assert.Equal(prepare ? 20m : 0m, await BalanceAsync(r.Variant, 2, "Reserved"));
        await AssertSumsAsync();
    }

    private sealed class RecordingLedger(IStockLedger inner, List<LedgerPostResult> results, List<string>? calls = null) : IStockLedger
    {
        public async Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            var result = await inner.PostAsync(movements, cancellationToken);
            lock (results) results.Add(result);
            return result;
        }

        public async Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default)
        {
            var ok = await inner.ReserveAsync(variantId, quantity, cancellationToken);
            if (calls is not null) lock (calls) calls.Add("reserve:" + ok);
            return ok;
        }

        public async Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default)
        {
            var ok = await inner.ReleaseAsync(variantId, quantity, cancellationToken);
            if (calls is not null) lock (calls) calls.Add("release:" + ok);
            return ok;
        }
    }

    private sealed class CompleteFails(IIdempotencyStore inner) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default) =>
            inner.BeginAsync(scope, requestHash, cancellationToken);

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected failure in IIdempotencyStore.CompleteAsync");
    }

    [Fact]
    public async Task Hold_and_ship_replay_the_stored_response_and_unknown_ids_are_404()
    {
        var r = await PreparedAsync();
        var shipKey = NewKey();
        var shipped = await Send(Warehouse(), Ship(r.Id, r.ETag, "3.000", shipKey));
        var holdKey = NewKey();
        var held = await Send(Warehouse(), Hold(r.Id, shipped.ETag, "recount", holdKey));
        Assert.Equal(("201", "200"), (shipped.Summary, held.Summary));

        var shipReplay = await Send(Warehouse(), Ship(r.Id, r.ETag, "3.000", shipKey));
        var holdReplay = await Send(Warehouse(), Hold(r.Id, shipped.ETag, "recount", holdKey));

        Assert.Equal((shipped.Summary, shipped.Body, shipped.ETag), (shipReplay.Summary, shipReplay.Body, shipReplay.ETag));
        Assert.Equal((held.Summary, held.Body, held.ETag), (holdReplay.Summary, holdReplay.Body, holdReplay.ETag));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(Warehouse(), Hold(r.Id, shipped.ETag, "another reason", holdKey))).Summary);
        Assert.Equal((1, 1), (await ShipmentsAsync(r.Id), await DispatchesAsync(r.Variant)));
        Assert.Equal(held.ETag, (await GetAsync(r.Id)).ETag);

        foreach (var request in new[] { Hold(999999, r.ETag), Hold(999999, null), Ship(999999, r.ETag, "1.000"), Ship(999999, null, "1.000") })
        {
            Assert.Equal("404 NOT_FOUND", (await Send(Warehouse(), request)).Summary);
        }

        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_409_answer_is_a_problem_document_that_matches_the_contract_schema()
    {
        var r = await OpenAsync("8.000");
        var prepared = await Send(Warehouse(), Prepare(r.Id, r.ETag));

        var over = await Send(Warehouse(), Ship(r.Id, prepared.ETag, "9.000"));
        var stale = await Send(Warehouse(), Ship(r.Id, r.ETag, "1.000"));

        Assert.Equal(("409 QUANTITY_EXCEEDS_RESERVED", "409 STALE_VERSION"), (over.Summary, stale.Summary));
        Assert.StartsWith("application/problem+json", over.ContentType);
        await AssertMatchesContractAsync("ProblemDetails", over);
        await AssertMatchesContractAsync("ProblemDetails", stale);
        Assert.Equal(409, Json(over).GetProperty("status").GetInt32());
    }

    [Theory]
    [InlineData("25.000", true)] // the shortage of 5 fits into the 10 that are free, in either order
    [InlineData("12.000", false)] // the shortage of 18 would take reserved stock: INSUFFICIENT_STOCK, in either order
    public async Task A_warehouse_count_racing_a_ship_keeps_the_reservation_intact(string counted, bool approvalFits)
    {
        var r = await PreparedAsync(); // warehouse 30, reserved 20, free 10
        var created = await Send(Warehouse(), Request(HttpMethod.Post, Counts,
            new { lines = new[] { new { variantId = r.Variant, location = "WAREHOUSE", countedQuantity = counted, reason = "LOSS" } } }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        var countId = Json(created).GetProperty("stockCountId").GetInt64();

        var replies = await RunTogether([
            () => Send(fx.Manager(), Request(HttpMethod.Post, $"{Counts}/{countId}/approve", ifMatch: created.ETag, key: NewKey())),
            () => Send(Warehouse(), Ship(r.Id, r.ETag, "5.000")),
        ]);

        Assert.Equal("201", replies[1].Summary); // a shipment only uses the reservation, so the count can never stop it
        Assert.Equal(approvalFits ? "200" : "409 INSUFFICIENT_STOCK", replies[0].Summary);
        Assert.Equal(approvalFits ? (20m, 15m, 5m) : (25m, 15m, 5m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved"), await BalanceAsync(r.Variant, 3)));
        await AssertSumsAsync();
    }

    // ---------- pipeline: roles, CSRF, 428, 400, 415, 404 ----------

    [Theory]
    [InlineData(AuthRoles.Shelf)]
    [InlineData(AuthRoles.Sales)]
    [InlineData(AuthRoles.Purchasing)]
    public async Task Shelf_sales_and_purchasing_may_not_prepare_hold_or_ship(string role)
    {
        var r = await PreparedAsync();
        var client = fx.ClientWithBearer(role);

        Assert.Equal("403 FORBIDDEN", (await Send(client, Prepare(r.Id, r.ETag))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Hold(r.Id, r.ETag))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Ship(r.Id, r.ETag, "1.000"))).Summary);

        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Prepare(r.Id, r.ETag))).Summary);
    }

    [Fact]
    public async Task A_manager_may_prepare_hold_and_ship_too_and_Replenishment_Edit_stays_with_shelf_and_manager()
    {
        var r = await OpenAsync();
        var prepared = await Send(fx.Manager(), Prepare(r.Id, r.ETag));
        Assert.Equal("200", prepared.Summary);
        var shipped = await Send(fx.Manager(), Ship(r.Id, prepared.ETag, "2.000"));
        Assert.Equal("201", shipped.Summary);
        Assert.Equal("200", (await Send(fx.Manager(), Hold(r.Id, shipped.ETag))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(Warehouse(), Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = "5.000" }, ifMatch: r.ETag))).Summary);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task The_cookie_channel_needs_the_antiforgery_token_and_bearer_is_exempt()
    {
        var r = await OpenAsync();
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Warehouse]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Prepare(r.Id, r.ETag))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Hold(r.Id, r.ETag))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Ship(r.Id, r.ETag, "1.000"))).Summary);
        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag);

        var withToken = Prepare(r.Id, r.ETag);
        withToken.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", web.Xsrf);
        Assert.Equal("200", (await Send(web.Client, withToken)).Summary);
    }

    [Fact]
    public async Task Missing_If_Match_is_428_after_404_and_header_path_and_body_errors_are_400_or_415()
    {
        var r = await OpenAsync();
        var w = Warehouse();

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(w, Prepare(r.Id, null))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(w, Hold(r.Id, null))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(w, Ship(r.Id, null, "1.000"))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(w, Prepare(999999, null))).Summary); // 404 before 428
        Assert.Equal("404 NOT_FOUND", (await Send(w, Prepare(999999, r.ETag))).Summary);

        Assert.Equal("400 VALIDATION_FAILED", (await Send(w, Request(HttpMethod.Post, $"{Requests}/{r.Id}/prepare", ifMatch: r.ETag))).Summary); // no Idempotency-Key
        Assert.Equal("400 VALIDATION_FAILED", (await Send(w, Request(HttpMethod.Post, $"{Requests}/abc/prepare", ifMatch: r.ETag, key: NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(w, Prepare(r.Id, "not-an-etag"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(w, Hold(r.Id, r.ETag, "   "))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(w, Hold(r.Id, r.ETag, new string('x', 501)))).Summary);
        var unknown = Request(HttpMethod.Post, $"{Requests}/{r.Id}/shipments", new { quantity = "1.000", extra = 1 }, ifMatch: r.ETag, key: NewKey());
        Assert.Equal("400 VALIDATION_FAILED", (await Send(w, unknown)).Summary);

        var text = Request(HttpMethod.Post, $"{Requests}/{r.Id}/shipments", ifMatch: r.ETag, key: NewKey());
        text.Content = new StringContent("{\"quantity\":\"1.000\"}", Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(w, text)).Summary);
        var holdText = Request(HttpMethod.Post, $"{Requests}/{r.Id}/hold", ifMatch: r.ETag, key: NewKey());
        holdText.Content = new StringContent("{\"reason\":\"x\"}", Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(w, holdText)).Summary);

        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag); // nothing changed
        Assert.Equal("200", (await Send(w, Prepare(r.Id, r.ETag))).Summary); // prepare ignores any body and content type
    }

    // ---------- reads: D9 review flag, committed, schema ----------

    [Fact]
    public async Task The_review_flag_is_derived_on_read_only_for_CREATED_requests()
    {
        var r = await OpenAsync(); // shelf 3, minimum 3: not above
        Assert.False(Json(await GetAsync(r.Id)).GetProperty("mayNoLongerBeNeeded").GetBoolean());

        await PolicyAsync(r.Variant, 2m, 20m); // shelf 3 > minimum 2: stock recovered
        var recovered = await GetAsync(r.Id);
        Assert.True(Json(recovered).GetProperty("mayNoLongerBeNeeded").GetBoolean());
        Assert.Equal(r.ETag, recovered.ETag); // derived, nothing stored

        await PolicyAsync(r.Variant, 3m, 20m);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {r.Variant}");
        Assert.True(Json(await GetAsync(r.Id)).GetProperty("mayNoLongerBeNeeded").GetBoolean()); // inactive variant

        await PolicyAsync(r.Variant, null, null);
        Assert.True(Json(await GetAsync(r.Id)).GetProperty("mayNoLongerBeNeeded").GetBoolean()); // still inactive

        var prepared = await Send(Warehouse(), Prepare(r.Id, r.ETag)); // an inactive variant may be prepared (O5), and the flag is only for CREATED
        Assert.Equal("200", prepared.Summary);
        Assert.False(Json(prepared).GetProperty("mayNoLongerBeNeeded").GetBoolean());
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Committed_is_derived_per_variant_in_the_balance_list_and_is_not_part_of_the_total()
    {
        var r = await OpenAsync("5.000");
        await Send(Warehouse(), Prepare(r.Id, r.ETag)); // reserves 5, 15 left committed

        var page = await Send(fx.Manager(), Request(HttpMethod.Get, "/api/v1/stock/balances?pageSize=100&sort=-variantId"));
        var item = Json(page).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("variantId").GetInt32() == r.Variant);

        Assert.Equal(("15.000", "8.000"), (item.GetProperty("stock").GetProperty("committed").GetString(), item.GetProperty("stock").GetProperty("total").GetString())); // shelf 3 + warehouse 5
        await AssertMatchesContractAsync("StockBalancePage", page);
        var detail = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{r.Variant}"));
        await AssertMatchesContractAsync("ProductVariantDetail", detail);
    }
}
