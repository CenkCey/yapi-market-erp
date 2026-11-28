using System.Globalization;
using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-049 amendment 1 (ERP-007 slice S1): real HTTP requests against the real pipeline, handlers, evaluator, EfTransactionRunner, ledger and LocalDB (RCSI), including
/// the parallel scenarios. Requests are created ONLY by the evaluator inside the transaction of the change that causes them. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class ReplenishmentApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Requests = "/api/v1/replenishment-requests";
    private const string Sales = "/api/v1/sales";
    private const string Counts = "/api/v1/stock-counts";
    private const string Variants = "/api/v1/variants";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "repl-" + Guid.NewGuid();

    private HttpClient Shelf() => fx.ClientWithBearer(AuthRoles.Shelf);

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

    private static string Sql(decimal? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "NULL";

    // ---------- fixtures ----------

    /// <summary>Stock through a real opening balance (the ledger stays reconcilable). Do this BEFORE the policy is set: the opening itself is evaluated.</summary>
    private async Task<long> StockAsync(int variantId, string shelf, string warehouse = "0.000")
    {
        var manager = fx.Manager();
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(manager, lines.ToArray());
        var posted = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        return draft.Id;
    }

    /// <summary>Sets the stock policy with raw SQL (no evaluation), so tests control exactly which event triggers.</summary>
    private Task PolicyAsync(int variantId, decimal? minimum, decimal? quantity) =>
        StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = {Sql(minimum)}, ShelfRequestQuantity = {Sql(quantity)} WHERE VariantId = {variantId}");

    private Task<int> CountAsync(int variantId, string where = "1 = 1") =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM ReplenishmentRequests WHERE VariantId = {variantId} AND {where}");

    private Task<int> OpenCountAsync(int variantId) => CountAsync(variantId, "IsOpen = 1");

    private Task<long> RequestIdAsync(int variantId, string where = "IsOpen = 1") =>
        StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ReplenishmentRequestId FROM ReplenishmentRequests WHERE VariantId = {variantId} AND {where} ORDER BY ReplenishmentRequestId DESC");

    private Task<decimal> OnHandAsync(int variantId, int locationId) =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {variantId} AND LocationId = {locationId}");


    private static HttpRequestMessage CreateSale(int variantId, string quantity, string? key = null) =>
        Request(HttpMethod.Post, Sales, new { lines = new[] { new { variantId, quantity } } }, key: key ?? NewKey());

    private static HttpRequestMessage CreateSale(params (int Variant, string Qty)[] lines) =>
        Request(HttpMethod.Post, Sales, new { lines = lines.Select(l => new { variantId = l.Variant, quantity = l.Qty }).ToArray() }, key: NewKey());

    private async Task<long> SellAsync(int variantId, string quantity)
    {
        var reply = await Send(fx.Manager(), CreateSale(variantId, quantity));
        Assert.Equal("201", reply.Summary);
        return JsonDocument.Parse(reply.Body).RootElement.GetProperty("saleId").GetInt64();
    }

    private static JsonElement Json(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.Clone();

    private async Task<Reply> GetAsync(long id) => await Send(Shelf(), Request(HttpMethod.Get, $"{Requests}/{id}"));

    private static HttpRequestMessage Edit(long id, string? ifMatch, string quantity) =>
        Request(HttpMethod.Put, $"{Requests}/{id}/quantity", new { quantity }, ifMatch: ifMatch);

    private static HttpRequestMessage CancelRequest(long id, string? ifMatch, string reason = "Not needed") =>
        Request(HttpMethod.Post, $"{Requests}/{id}/cancel", new { reason }, ifMatch: ifMatch);

    /// <summary>shelf 10, minimum 3, request quantity 20: a sale of 7 reaches the minimum exactly.</summary>
    private async Task<int> ReadyVariantAsync(bool fractional = false, string shelf = "10.000", decimal minimum = 3m, decimal quantity = 20m)
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, shelf);
        await PolicyAsync(v, minimum, quantity);
        return v;
    }

    /// <summary>A CREATED request for a fresh variant, made by a real sale. Returns (variant, request id, ETag).</summary>
    private async Task<(int Variant, long Id, string ETag)> OpenRequestAsync(bool fractional = false)
    {
        var v = await ReadyVariantAsync(fractional);
        await SellAsync(v, "7.000");
        var id = await RequestIdAsync(v);
        return (v, id, (await GetAsync(id)).ETag!);
    }

    // ---------- evaluator: when a request is created ----------

    [Fact]
    public async Task A_sale_that_reaches_the_minimum_creates_one_request_and_nothing_makes_a_second()
    {
        var v = await ReadyVariantAsync();

        Assert.Equal(0, await CountAsync(v));
        var saleId = await SellAsync(v, "6.000"); // shelf 4 > 3
        Assert.Equal(0, await CountAsync(v));

        var key = NewKey();
        var created = await Send(fx.Manager(), CreateSale(v, "1.000", key)); // shelf 3 <= 3: the boundary creates
        Assert.Equal("201", created.Summary);
        Assert.Equal(1, await OpenCountAsync(v));

        var id = await RequestIdAsync(v);
        var detail = Json(await GetAsync(id));
        Assert.Equal("CREATED", detail.GetProperty("status").GetString());
        Assert.Equal("20.000", detail.GetProperty("quantity").GetString());
        Assert.Equal("20.000", detail.GetProperty("initialQuantity").GetString());
        Assert.Equal("3.000", detail.GetProperty("shelfQuantityAtTrigger").GetString());
        Assert.Equal("3.000", detail.GetProperty("shelfMinimumAtTrigger").GetString());
        Assert.Equal("SALE", detail.GetProperty("triggerType").GetString());
        Assert.Equal(JsonDocument.Parse(created.Body).RootElement.GetProperty("saleId").GetInt64(), detail.GetProperty("triggerReferenceId").GetInt64());
        Assert.Equal(v, detail.GetProperty("variantId").GetInt32());
        var events = detail.GetProperty("events").EnumerateArray().ToArray();
        var first = Assert.Single(events);
        Assert.Equal("CREATED", first.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("actor").ValueKind); // the system
        Assert.Equal("20.000", first.GetProperty("newQuantity").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("oldQuantity").ValueKind);
        _ = saleId;

        // Another sale below the minimum, and a replay of the creating sale: still one request.
        Assert.Equal("201", (await Send(fx.Manager(), CreateSale(v, "1.000"))).Summary);
        Assert.Equal("201", (await Send(fx.Manager(), CreateSale(v, "1.000", key))).Summary); // replay, nothing executed
        Assert.Equal(1, await CountAsync(v));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM ReplenishmentEvents WHERE ReplenishmentRequestId = {id}"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task The_boundary_is_inclusive_minimum_plus_one_thousandth_does_not_create()
    {
        var v = await ReadyVariantAsync(fractional: true, shelf: "5.000");

        Assert.Equal("201", (await Send(fx.Manager(), CreateSale(v, "1.999"))).Summary); // shelf 3.001 = min + 0.001
        Assert.Equal(0, await CountAsync(v));
        Assert.Equal("201", (await Send(fx.Manager(), CreateSale(v, "0.001"))).Summary); // shelf 3.000 = min
        Assert.Equal(1, await OpenCountAsync(v));
    }

    [Fact]
    public async Task In_transit_stock_counts_with_the_shelf_stock()
    {
        var v = await ReadyVariantAsync(shelf: "10.000");
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 10 WHERE VariantId = {v} AND LocationId = 3");

        await SellAsync(v, "8.000"); // shelf 2 + in transit 10 = 12 > 3
        Assert.Equal(0, await CountAsync(v));
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 1 WHERE VariantId = {v} AND LocationId = 3");
        await SellAsync(v, "1.000"); // shelf 1 + in transit 1 = 2 <= 3
        Assert.Equal(1, await OpenCountAsync(v));
        Assert.Equal("2.000", Json(await GetAsync(await RequestIdAsync(v))).GetProperty("shelfQuantityAtTrigger").GetString());
        // Raw balance edits have no movements: undo, or the shared DB fails every later global reconciliation.
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 0 WHERE VariantId = {v} AND LocationId = 3");
    }

    [Fact]
    public async Task No_request_without_a_complete_policy_or_for_an_inactive_variant()
    {
        var onlyMinimum = await ReadyVariantAsync();
        await PolicyAsync(onlyMinimum, 3m, null);
        var onlyQuantity = await ReadyVariantAsync();
        await PolicyAsync(onlyQuantity, null, 20m);
        var noPolicy = await ReadyVariantAsync();
        await PolicyAsync(noPolicy, null, null);
        foreach (var v in new[] { onlyMinimum, onlyQuantity, noPolicy }) await SellAsync(v, "9.000"); // shelf 1, at or below every minimum
        Assert.Equal(0, await CountAsync(onlyMinimum));
        Assert.Equal(0, await CountAsync(onlyQuantity));
        Assert.Equal(0, await CountAsync(noPolicy));

        // Inactive: the policy is complete and the reversal brings the shelf to 2 <= 3, but the variant is inactive.
        var inactive = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(inactive, "10.000");
        var small = await SellAsync(inactive, "1.000");
        await SellAsync(inactive, "8.000");
        await PolicyAsync(inactive, 3m, 20m);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {inactive}");
        var sale = await Send(fx.Manager(), Request(HttpMethod.Get, $"{Sales}/{small}"));
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Sales}/{small}/cancel", new { reason = "x" }, ifMatch: sale.ETag, key: NewKey()))).Summary);

        Assert.Equal(0, await CountAsync(inactive)); // the reversal of a sale of an inactive variant is evaluated and creates nothing
    }

    [Fact]
    public async Task A_failed_sale_rolls_everything_back_and_creates_no_request()
    {
        var ok = await ReadyVariantAsync(shelf: "5.000", minimum: 4m);
        var poor = await ReadyVariantAsync(shelf: "1.000", minimum: 4m);

        // ok would reach its minimum, but the second line fails with INSUFFICIENT_STOCK: nothing is written.
        Assert.Equal("409 INSUFFICIENT_STOCK", (await Send(fx.Manager(), CreateSale((ok, "2.000"), (poor, "2.000")))).Summary);

        Assert.Equal(0, await CountAsync(ok));
        Assert.Equal(5m, await OnHandAsync(ok, 1));
    }

    [Fact]
    public async Task Cancelling_the_sale_re_evaluates_and_a_cancelled_request_is_recreated_by_the_next_event_only()
    {
        var v = await ReadyVariantAsync(minimum: 5m);
        var smallSale = await SellAsync(v, "1.000"); // shelf 9
        await SellAsync(v, "8.000"); // shelf 1 <= 5: SALE creates
        var first = await RequestIdAsync(v);
        var etag = (await GetAsync(first)).ETag!;

        var cancelled = await Send(Shelf(), CancelRequest(first, etag, "  Supplier delivery arrived  "));
        Assert.Equal("200", cancelled.Summary);
        Assert.Equal(0, await OpenCountAsync(v)); // cancelling does not re-evaluate (Q2)
        var detail = Json(cancelled);
        Assert.Equal("CANCELLED", detail.GetProperty("status").GetString());
        Assert.Equal("Supplier delivery arrived", detail.GetProperty("cancelReason").GetString());
        Assert.Equal(JsonValueKind.Object, detail.GetProperty("cancelledBy").ValueKind);
        Assert.Equal(["CREATED", "CANCELLED"], detail.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));

        // Cancelling the small sale puts 1 back: shelf 2 <= 5 -> a NEW request with the SALE_CANCEL trigger.
        var sale = await Send(fx.Manager(), Request(HttpMethod.Get, $"{Sales}/{smallSale}"));
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Sales}/{smallSale}/cancel", new { reason = "mistake" }, ifMatch: sale.ETag, key: NewKey()))).Summary);
        var second = await RequestIdAsync(v);
        Assert.NotEqual(first, second);
        var created = Json(await GetAsync(second));
        Assert.Equal("SALE_CANCEL", created.GetProperty("triggerType").GetString());
        Assert.Equal(smallSale, created.GetProperty("triggerReferenceId").GetInt64());
        Assert.Equal(2, await CountAsync(v));
        Assert.Equal(1, await OpenCountAsync(v));
    }

    [Fact]
    public async Task Policy_save_and_activation_evaluate_the_variant()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(v, "2.000"); // shelf 2, no policy yet: nothing
        Assert.Equal(0, await CountAsync(v));
        var manager = fx.Manager();

        var read = await Send(manager, Request(HttpMethod.Get, $"{Variants}/{v}"));
        var saved = await Send(manager, Request(HttpMethod.Put, $"{Variants}/{v}/stock-policy",
            new { shelfMinimum = "3.000", shelfRequestQuantity = "10.000", warehouseMinimum = (string?)null, targetStock = (string?)null }, ifMatch: read.ETag));
        Assert.Equal("200", saved.Summary);
        Assert.Equal(1, await OpenCountAsync(v));
        var policy = Json(await GetAsync(await RequestIdAsync(v)));
        Assert.Equal("POLICY_CHANGE", policy.GetProperty("triggerType").GetString());
        Assert.Equal(JsonValueKind.Null, policy.GetProperty("triggerReferenceId").ValueKind);

        // Activation: close the request, deactivate through SQL (no evaluation), then activate through the API.
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ReplenishmentRequests SET Status = 'COMPLETED', IsOpen = 0, ShippedQuantity = Quantity WHERE VariantId = {v}; UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v}");
        read = await Send(manager, Request(HttpMethod.Get, $"{Variants}/{v}"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, $"{Variants}/{v}/activate", ifMatch: read.ETag))).Summary);
        Assert.Equal(1, await OpenCountAsync(v));
        Assert.Equal("VARIANT_ACTIVATION", Json(await GetAsync(await RequestIdAsync(v))).GetProperty("triggerType").GetString());

        // Saving the policy again while a request is open creates nothing more.
        read = await Send(manager, Request(HttpMethod.Get, $"{Variants}/{v}"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Put, $"{Variants}/{v}/stock-policy",
            new { shelfMinimum = "3.000", shelfRequestQuantity = "12.000", warehouseMinimum = (string?)null, targetStock = (string?)null }, ifMatch: read.ETag))).Summary);
        Assert.Equal(2, await CountAsync(v));
    }

    [Fact]
    public async Task An_opening_balance_and_an_approved_count_trigger_with_their_document_id()
    {
        var o = (await fx.NewVariantsAsync(1))[0];
        await PolicyAsync(o, 3m, 10m);
        var opening = await StockAsync(o, "2.000"); // shelf 2 <= 3
        var fromOpening = Json(await GetAsync(await RequestIdAsync(o)));
        Assert.Equal("OPENING", fromOpening.GetProperty("triggerType").GetString());
        Assert.Equal(opening, fromOpening.GetProperty("triggerReferenceId").GetInt64());

        var c = await ReadyVariantAsync(shelf: "10.000", minimum: 5m, quantity: 8m);
        var count = await Send(Shelf(), Request(HttpMethod.Post, Counts,
            new { lines = new[] { new { variantId = c, location = "SHELF_AREA", countedQuantity = "4.000", reason = "COUNT" } } }, key: NewKey()));
        Assert.Equal("201", count.Summary);
        Assert.Equal(0, await CountAsync(c)); // a count moves nothing until it is approved
        var countId = Json(count).GetProperty("stockCountId").GetInt64();
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Counts}/{countId}/approve", ifMatch: count.ETag, key: NewKey()))).Summary);

        var fromCount = Json(await GetAsync(await RequestIdAsync(c)));
        Assert.Equal("COUNT_APPROVAL", fromCount.GetProperty("triggerType").GetString());
        Assert.Equal(countId, fromCount.GetProperty("triggerReferenceId").GetInt64());
        Assert.Equal("4.000", fromCount.GetProperty("shelfQuantityAtTrigger").GetString());
    }

    [Fact]
    public async Task An_opening_balance_of_1000_lines_creates_1000_requests_in_one_transaction()
    {
        await using var db = fx.Db.CreateContext();
        var ids = await StockTestData.AddVariantsAsync(db, 1000, ct: Ct);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = 5, ShelfRequestQuantity = 10 WHERE VariantId IN ({StockScenario.InList(ids)})");
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, ids.Select(id => Line(id, "SHELF_AREA", "1.000")).ToArray());

        var posted = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));

        Assert.Equal("200", posted.Summary);
        Assert.Equal(1000, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            $"SELECT COUNT(DISTINCT VariantId) FROM ReplenishmentRequests WHERE IsOpen = 1 AND VariantId IN ({StockScenario.InList(ids)})"));
        Assert.Equal(1000, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            $"SELECT COUNT(*) FROM ReplenishmentEvents e JOIN ReplenishmentRequests r ON r.ReplenishmentRequestId = e.ReplenishmentRequestId WHERE r.VariantId IN ({StockScenario.InList(ids)})"));
    }

    // ---------- reads ----------

    [Fact]
    public async Task List_filters_by_repeatable_status_and_variant_sorts_and_rejects_bad_parameters()
    {
        var a = await OpenRequestAsync();
        var b = await OpenRequestAsync();
        Assert.Equal("200", (await Send(Shelf(), CancelRequest(b.Id, b.ETag))).Summary);
        var client = Shelf();

        var created = Json(await Send(client, Request(HttpMethod.Get, $"{Requests}?status=CREATED&variantId={a.Variant}")));
        Assert.Equal([a.Id], created.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("replenishmentRequestId").GetInt64()));
        var both = Json(await Send(client, Request(HttpMethod.Get, $"{Requests}?status=CREATED&status=CANCELLED&sort=-replenishmentRequestId")));
        var ids = both.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("replenishmentRequestId").GetInt64()).ToArray();
        Assert.Contains(a.Id, ids);
        Assert.Contains(b.Id, ids);
        Assert.Equal(ids.OrderDescending(), ids); // newest first: the shared DB holds more rows than one page
        Assert.Equal(1, Json(await Send(client, Request(HttpMethod.Get, $"{Requests}?status=CANCELLED&variantId={b.Variant}"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, Json(await Send(client, Request(HttpMethod.Get, $"{Requests}?status=SHIPPED&variantId={a.Variant}"))).GetProperty("totalCount").GetInt32());

        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Get, $"{Requests}?status=created"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Get, $"{Requests}?status="))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Get, $"{Requests}?variantId=0"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Get, $"{Requests}?sort=quantity"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Get, $"{Requests}/abc"))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(client, Request(HttpMethod.Get, $"{Requests}/999999999"))).Summary);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Purchasing")]
    public async Task Every_role_reads_but_only_Manager_and_Shelf_write(string role)
    {
        var r = await OpenRequestAsync();
        var client = fx.ClientWithBearer(role);

        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, Requests))).Summary);
        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, $"{Requests}/{r.Id}"))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Edit(r.Id, r.ETag, "5.000"))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, CancelRequest(r.Id, r.ETag))).Summary);
        Assert.Equal("20.000", Json(await GetAsync(r.Id)).GetProperty("quantity").GetString());
    }

    [Fact]
    public async Task Both_Manager_and_Shelf_can_edit_and_unauthenticated_callers_get_401()
    {
        var r = await OpenRequestAsync();

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Edit(r.Id, r.ETag, "5.000"))).Summary);
        var byManager = await Send(fx.Manager(), Edit(r.Id, r.ETag, "21.000"));
        Assert.Equal("200", byManager.Summary);
        Assert.Equal("200", (await Send(Shelf(), Edit(r.Id, byManager.ETag, "22.000"))).Summary);
    }

    // ---------- edit ----------

    [Fact]
    public async Task Edit_changes_the_quantity_writes_one_event_and_the_same_quantity_is_a_no_op()
    {
        var r = await OpenRequestAsync();
        var stockBefore = await StockScenario.OnHandSumAsync(fx, [r.Variant]);

        var changed = await Send(Shelf(), Edit(r.Id, r.ETag, "35.000"));

        Assert.Equal("200", changed.Summary);
        Assert.NotEqual(r.ETag, changed.ETag);
        var body = Json(changed);
        Assert.Equal("35.000", body.GetProperty("quantity").GetString());
        Assert.Equal("20.000", body.GetProperty("initialQuantity").GetString());
        var change = body.GetProperty("events").EnumerateArray().Last();
        Assert.Equal("QUANTITY_CHANGED", change.GetProperty("type").GetString());
        Assert.Equal("20.000", change.GetProperty("oldQuantity").GetString());
        Assert.Equal("35.000", change.GetProperty("newQuantity").GetString());
        Assert.Equal(JsonValueKind.Object, change.GetProperty("actor").ValueKind);
        Assert.Equal(changed.Body, (await GetAsync(r.Id)).Body);

        var same = await Send(Shelf(), Edit(r.Id, changed.ETag, "35.000"));
        Assert.Equal("200", same.Summary);
        Assert.Equal(changed.ETag, same.ETag); // unchanged: same ETag, no event
        Assert.Equal(changed.Body, same.Body);
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM ReplenishmentEvents WHERE ReplenishmentRequestId = {r.Id}"));
        Assert.Equal(stockBefore, await StockScenario.OnHandSumAsync(fx, [r.Variant])); // a request moves no stock
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockBalances WHERE VariantId = {r.Variant} AND Reserved <> 0"));
    }

    [Fact]
    public async Task Edit_error_matrix_404_428_400_409_415()
    {
        var r = await OpenRequestAsync();
        var client = Shelf();

        Assert.Equal("404 NOT_FOUND", (await Send(client, Edit(999999999, r.ETag, "5.000"))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(client, Edit(r.Id, null, "5.000"))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(client, Edit(999999999, null, "5.000"))).Summary); // 404 before 428
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Edit(r.Id, "W/\"x\"", "5.000"))).Summary);
        foreach (var bad in new[] { "0.000", "-1.000", "5", "abc", "1000000000.000", "" })
        {
            var reply = await Send(client, Edit(r.Id, r.ETag, bad));
            Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
            Assert.Contains("quantity", Json(reply).GetProperty("errors").EnumerateObject().Select(p => p.Name));
        }

        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = "5.000", extra = 1 }, ifMatch: r.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { }, ifMatch: r.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Put, $"{Requests}/abc/quantity", new { quantity = "5.000" }, ifMatch: r.ETag))).Summary);
        var wrongType = Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", ifMatch: r.ETag);
        wrongType.Content = new StringContent("quantity=5.000", System.Text.Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(client, wrongType)).Summary);

        var stale = await Send(client, Edit(r.Id, r.ETag, "30.000"));
        Assert.Equal("200", stale.Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(client, Edit(r.Id, r.ETag, "31.000"))).Summary); // old ETag
        Assert.Equal("30.000", Json(await GetAsync(r.Id)).GetProperty("quantity").GetString());
    }

    [Fact]
    public async Task Edit_with_a_fraction_on_an_integral_unit_is_409_and_allowed_on_a_fractional_unit()
    {
        var integral = await OpenRequestAsync();
        var fractional = await OpenRequestAsync(fractional: true);

        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Shelf(), Edit(integral.Id, integral.ETag, "2.500"))).Summary);
        Assert.Equal("200", (await Send(Shelf(), Edit(fractional.Id, fractional.ETag, "2.500"))).Summary);
        Assert.Equal("20.000", Json(await GetAsync(integral.Id)).GetProperty("quantity").GetString());
    }

    [Fact]
    public async Task A_request_past_CREATED_is_locked_and_a_closed_one_is_an_invalid_transition()
    {
        var r = await OpenRequestAsync();
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ReplenishmentRequests SET Status = 'PREPARING', PreparedAt = CAST(SYSUTCDATETIME() AS datetimeoffset), PreparedByUserId = (SELECT TOP 1 Id FROM Users) WHERE ReplenishmentRequestId = {r.Id}");
        var preparing = await GetAsync(r.Id);

        Assert.Equal("409 REQUEST_LOCKED", (await Send(Shelf(), Edit(r.Id, preparing.ETag, "5.000"))).Summary);
        Assert.Equal("409 REQUEST_LOCKED", (await Send(Shelf(), CancelRequest(r.Id, preparing.ETag))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(Shelf(), CancelRequest(r.Id, r.ETag))).Summary); // stale is checked before the state

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ReplenishmentRequests SET Status = 'COMPLETED', IsOpen = 0, ShippedQuantity = Quantity WHERE ReplenishmentRequestId = {r.Id}");
        var completed = await GetAsync(r.Id);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Shelf(), Edit(r.Id, completed.ETag, "5.000"))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Shelf(), CancelRequest(r.Id, completed.ETag))).Summary);
        Assert.Equal("20.000", Json(await GetAsync(r.Id)).GetProperty("quantity").GetString());
    }

    // ---------- cancel ----------

    [Fact]
    public async Task Cancel_needs_a_reason_and_a_second_cancel_is_409()
    {
        var r = await OpenRequestAsync();
        var client = Shelf();

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(client, CancelRequest(r.Id, null))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(client, CancelRequest(999999999, r.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, CancelRequest(r.Id, r.ETag, "   "))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, CancelRequest(r.Id, r.ETag, new string('x', 501)))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(client, Request(HttpMethod.Post, $"{Requests}/{r.Id}/cancel", new { reason = "x", other = 1 }, ifMatch: r.ETag))).Summary);
        Assert.Equal(1, await OpenCountAsync(r.Variant));

        var done = await Send(client, CancelRequest(r.Id, r.ETag, new string('x', 500)));
        Assert.Equal("200", done.Summary);
        Assert.Equal(0, await OpenCountAsync(r.Variant));
        Assert.Equal("409 STALE_VERSION", (await Send(client, CancelRequest(r.Id, r.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(client, CancelRequest(r.Id, done.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(client, Edit(r.Id, done.ETag, "5.000"))).Summary);
    }

    // ---------- locking and parallel scenarios ----------

    [Fact]
    public async Task Missing_If_Match_answers_404_and_428_without_waiting_for_any_lock()
    {
        var r = await OpenRequestAsync();
        await using var gate = await HeldLock.WarehouseBalanceAsync(fx, r.Variant, Ct);
        await using var row = await HeldLock.ReplenishmentRowAsync(fx, r.Id, Ct);

        var missing = await Send(Shelf(), Edit(r.Id, null, "5.000"));
        var unknown = await Send(Shelf(), CancelRequest(999999999, null));

        Assert.Equal("428 PRECONDITION_REQUIRED", missing.Summary);
        Assert.Equal("404 NOT_FOUND", unknown.Summary);
        Assert.True(missing.Elapsed < TimeSpan.FromSeconds(2), $"428 waited {missing.Elapsed}");
        Assert.True(unknown.Elapsed < TimeSpan.FromSeconds(2), $"404 waited {unknown.Elapsed}");
    }

    [Fact]
    public async Task Edit_and_cancel_wait_for_the_WAREHOUSE_gate_of_the_variant()
    {
        var r = await OpenRequestAsync();
        Task<Reply> pending;
        await using (await HeldLock.WarehouseBalanceAsync(fx, r.Variant, Ct))
        {
            pending = Send(Shelf(), Edit(r.Id, r.ETag, "9.000"));
            await Task.Delay(700, Ct);
            Assert.False(pending.IsCompleted, "the edit must queue behind W(v) (rule G)");
        }

        Assert.Equal("200", (await pending).Summary);
    }

    [Fact]
    public async Task Ten_parallel_sales_create_exactly_one_request()
    {
        var v = await ReadyVariantAsync(shelf: "10.000", minimum: 5m);

        var replies = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), CreateSale(v, "1.000")))));

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "201", "503 SERVICE_BUSY" }));
        Assert.Equal(1, await CountAsync(v));
        Assert.Equal(1, await OpenCountAsync(v));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            $"SELECT COUNT(*) FROM ReplenishmentEvents e JOIN ReplenishmentRequests r ON r.ReplenishmentRequestId = e.ReplenishmentRequestId WHERE r.VariantId = {v}"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Opposite_basket_orders_do_not_deadlock_and_make_one_request_per_variant()
    {
        var v = await fx.NewVariantsAsync(2);
        foreach (var id in v)
        {
            await StockAsync(id, "40.000");
            await PolicyAsync(id, 100m, 10m); // already below the minimum: the first sale creates
        }

        var calls = Enumerable.Range(0, 8).SelectMany(_ => new[]
        {
            (Func<Task<Reply>>)(() => Send(fx.Manager(), CreateSale((v[0], "1.000"), (v[1], "1.000")))),
            () => Send(fx.Manager(), CreateSale((v[1], "1.000"), (v[0], "1.000"))),
        });
        var replies = await RunTogether(calls);

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "201", "503 SERVICE_BUSY" }));
        Assert.Contains(replies, r => r.Summary == "201");
        foreach (var id in v) Assert.Equal(1, await CountAsync(id));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Sales_and_an_edit_of_the_open_request_run_in_parallel_without_deadlock()
    {
        var r = await OpenRequestAsync();

        var calls = new List<Func<Task<Reply>>> { () => Send(Shelf(), Edit(r.Id, r.ETag, "44.000")) };
        calls.AddRange(Enumerable.Range(0, 3).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), CreateSale(r.Variant, "1.000")))));
        var replies = await RunTogether(calls);

        Assert.Equal("200", replies[0].Summary);
        Assert.All(replies.Skip(1), x => Assert.Equal("201", x.Summary));
        Assert.Equal("44.000", Json(await GetAsync(r.Id)).GetProperty("quantity").GetString());
        Assert.Equal(1, await CountAsync(r.Variant));
    }

    [Fact]
    public async Task A_policy_save_and_a_sale_run_in_parallel_and_leave_at_most_one_open_request()
    {
        var v = await ReadyVariantAsync(shelf: "10.000", minimum: 100m); // not yet a policy that triggers: set it below
        await PolicyAsync(v, null, null);
        var read = await Send(fx.Manager(), Request(HttpMethod.Get, $"{Variants}/{v}"));

        var replies = await RunTogether(
        [
            () => Send(fx.Manager(), Request(HttpMethod.Put, $"{Variants}/{v}/stock-policy",
                new { shelfMinimum = "100.000", shelfRequestQuantity = "10.000", warehouseMinimum = (string?)null, targetStock = (string?)null }, ifMatch: read.ETag)),
            () => Send(fx.Manager(), CreateSale(v, "1.000")),
            () => Send(fx.Manager(), CreateSale(v, "1.000")),
        ]);

        Assert.Equal("200", replies[0].Summary);
        Assert.Equal("201", replies[1].Summary);
        Assert.Equal("201", replies[2].Summary);
        Assert.Equal(1, await CountAsync(v)); // the shelf is below 100 whichever happens first, and only one is made
        Assert.Equal(1, await OpenCountAsync(v));
    }

    [Fact]
    public async Task Deactivating_the_variant_and_cancelling_its_sale_run_in_parallel_without_deadlock()
    {
        var v = await ReadyVariantAsync(shelf: "10.000", minimum: 100m);
        await PolicyAsync(v, null, null);
        var saleId = await SellAsync(v, "1.000");
        await PolicyAsync(v, 100m, 10m);
        var sale = await Send(fx.Manager(), Request(HttpMethod.Get, $"{Sales}/{saleId}"));
        var read = await Send(fx.Manager(), Request(HttpMethod.Get, $"{Variants}/{v}"));

        var replies = await RunTogether(
        [
            () => Send(fx.Manager(), Request(HttpMethod.Post, $"{Sales}/{saleId}/cancel", new { reason = "race" }, ifMatch: sale.ETag, key: NewKey())),
            () => Send(fx.Manager(), Request(HttpMethod.Post, $"{Variants}/{v}/deactivate", ifMatch: read.ETag)),
        ]);

        Assert.All(replies, r => Assert.Equal("200", r.Summary));
        // Either the evaluation saw the variant ACTIVE (one request) or INACTIVE (none); never a second one, never a request for a state it did not see.
        var open = await OpenCountAsync(v);
        Assert.InRange(open, 0, 1);
        Assert.Equal(open, await CountAsync(v));
    }

    [Fact]
    public async Task An_edit_and_a_cancel_with_the_same_ETag_succeed_exactly_once()
    {
        var r = await OpenRequestAsync();

        var replies = await RunTogether(
        [
            () => Send(Shelf(), Edit(r.Id, r.ETag, "50.000")),
            () => Send(fx.Manager(), CancelRequest(r.Id, r.ETag)),
        ]);

        Assert.Single(replies, x => x.Summary == "200");
        Assert.Single(replies, x => x.Summary == "409 STALE_VERSION");
    }

    // ---------- review items before S2 ----------

    [Fact]
    public async Task Edit_quantity_bounds_are_400_even_when_the_request_is_locked_stale_or_closed()
    {
        var r = await OpenRequestAsync();
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Shelf(), Edit(r.Id, "\"stale\"", "0.000"))).Summary); // would be 409 STALE_VERSION
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ReplenishmentRequests SET Status = 'PREPARING', PreparedAt = CAST(SYSUTCDATETIME() AS datetimeoffset), PreparedByUserId = (SELECT TOP 1 Id FROM Users) WHERE ReplenishmentRequestId = {r.Id}");
        var preparing = await GetAsync(r.Id);

        foreach (var bad in new[] { "0.000", "-1.000", "1000000000.000" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Shelf(), Edit(r.Id, preparing.ETag, bad))).Summary); // would be 409 REQUEST_LOCKED
        }

        Assert.Equal("409 REQUEST_LOCKED", (await Send(Shelf(), Edit(r.Id, preparing.ETag, "5.000"))).Summary);
    }

    [Fact]
    public async Task An_open_replenishment_request_blocks_a_unit_change_of_the_variant()
    {
        var v = (await fx.NewVariantsAsync(1))[0]; // no movements, no draft, no count: nothing else blocks
        await using var db = fx.Db.CreateContext();
        var catalog = new YapiMarket.Infrastructure.Catalog.EfCatalogWriteStore(db);
        Assert.Null(await catalog.UnitChangeBlockerAsync(v, Ct));

        var request = YapiMarket.Domain.Stock.ReplenishmentRequest.Create(
            v, YapiMarket.Domain.Stock.Quantity.From(5m), YapiMarket.Domain.Stock.ReplenishmentTriggerType.Sale, null,
            YapiMarket.Domain.Stock.Quantity.Zero, YapiMarket.Domain.Stock.Quantity.From(3m), DateTimeOffset.UtcNow);
        await new YapiMarket.Infrastructure.Stock.EfTransactionRunner(db).ExecuteAsync(async token =>
        {
            await new YapiMarket.Infrastructure.Stock.ReplenishmentEvaluatorStore(db).AddAsync([request], token);
            return YapiMarket.Application.Stock.TransactionOutcome<int>.CommitWith(1);
        }, Ct);
        Assert.Contains("open replenishment request", await catalog.UnitChangeBlockerAsync(v, Ct));

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ReplenishmentRequests SET Status = 'COMPLETED', IsOpen = 0, ShippedQuantity = Quantity WHERE VariantId = {v}");
        Assert.Null(await catalog.UnitChangeBlockerAsync(v, Ct)); // a closed request does not block

        // An IN_TRANSIT shipment blocks on its own (the request is closed); once received it stops blocking.
        var requestId = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT ReplenishmentRequestId FROM ReplenishmentRequests WHERE VariantId = {v}");
        db.ReplenishmentShipments.Add(new YapiMarket.Infrastructure.Stock.ReplenishmentShipment
        {
            ReplenishmentRequestId = requestId, VariantId = v, Quantity = YapiMarket.Domain.Stock.Quantity.From(5m), ShippedAt = DateTimeOffset.UtcNow, ShippedByUserId = (await fx.CreateUserAsync([AuthRoles.Warehouse])).Id,
        });
        await db.SaveChangesAsync(Ct);
        Assert.Contains("in-transit replenishment shipment", await catalog.UnitChangeBlockerAsync(v, Ct));

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ReplenishmentShipments SET Status = 'RECEIVED', ReceivedQuantity = Quantity, DiscrepancyQuantity = 0, ReceivedAt = SYSUTCDATETIME(), ReceivedByUserId = ShippedByUserId WHERE VariantId = {v}");
        Assert.Null(await catalog.UnitChangeBlockerAsync(v, Ct));
    }

    [Fact]
    public async Task The_two_writes_on_the_cookie_channel_need_the_xsrf_header_and_403_comes_before_everything_else()
    {
        var r = await OpenRequestAsync();
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Edit(r.Id, r.ETag, "9.000"))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, CancelRequest(r.Id, r.ETag))).Summary);
        Assert.Equal("20.000", Json(await GetAsync(r.Id)).GetProperty("quantity").GetString()); // nothing changed

        var edit = Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = "9.000" }, ifMatch: r.ETag, xsrf: web.Xsrf);
        var edited = await Send(web.Client, edit);
        Assert.Equal("200", edited.Summary);
        Assert.Equal("200", (await Send(web.Client, Request(HttpMethod.Post, $"{Requests}/{r.Id}/cancel", new { reason = "x" }, ifMatch: edited.ETag, xsrf: web.Xsrf))).Summary);
    }

    [Fact]
    public async Task Response_bodies_of_the_four_operations_match_the_OpenAPI_schemas()
    {
        var doc = JsonDocument.Parse(await ApiFixture.NewClient(fx.DevFactory).GetStringAsync("/openapi/v1.json", Ct)).RootElement.Clone();
        var r = await OpenRequestAsync();
        var other = await OpenRequestAsync();

        var list = await Send(Shelf(), Request(HttpMethod.Get, $"{Requests}?variantId={r.Variant}"));
        var get = await GetAsync(r.Id);
        var edit = await Send(Shelf(), Edit(r.Id, r.ETag, "21.000"));
        var cancel = await Send(Shelf(), CancelRequest(other.Id, other.ETag));

        foreach (var (reply, path, method) in new[]
        {
            (list, "/api/v1/replenishment-requests", "get"),
            (get, "/api/v1/replenishment-requests/{replenishmentRequestId}", "get"),
            (edit, "/api/v1/replenishment-requests/{replenishmentRequestId}/quantity", "put"),
            (cancel, "/api/v1/replenishment-requests/{replenishmentRequestId}/cancel", "post"),
        })
        {
            Assert.Equal("200", reply.Summary);
            var schema = doc.GetProperty("paths").GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema");
            var errors = new List<string>();
            SchemaCheck(doc, schema, Json(reply), method + " " + path, errors);
            Assert.Empty(errors);
        }
    }

    /// <summary>Minimal JSON-schema check (required, unknown properties, type, enum, oneOf/$ref, items); enough to catch drift between the DTOs and the published contract.</summary>
    private static void SchemaCheck(JsonElement doc, JsonElement schema, JsonElement value, string at, List<string> errors)
    {
        while (schema.TryGetProperty("$ref", out var reference))
        {
            schema = reference.GetString()!.TrimStart('#', '/').Split('/').Aggregate(doc, (n, p) => n.GetProperty(p));
        }

        if (schema.TryGetProperty("oneOf", out var options))
        {
            var attempts = options.EnumerateArray().Select(o => { var e = new List<string>(); SchemaCheck(doc, o, value, at, e); return e; }).ToList();
            if (attempts.All(e => e.Count > 0)) errors.Add($"{at}: matches no oneOf branch ({attempts[0].FirstOrDefault()})");
            return;
        }

        if (schema.TryGetProperty("enum", out var values) && !values.EnumerateArray().Any(x => x.GetRawText() == value.GetRawText())) errors.Add($"{at}: {value} not in enum");
        var types = schema.TryGetProperty("type", out var t) ? (t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.GetString()!) : [t.GetString()!]).ToArray() : [];
        var actual = value.ValueKind switch
        {
            JsonValueKind.Null => "null", JsonValueKind.String => "string", JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Array => "array", JsonValueKind.Object => "object", _ => value.TryGetInt64(out _) ? "integer" : "number",
        };
        if (types.Length > 0 && !types.Contains(actual) && !(actual == "integer" && types.Contains("number"))) errors.Add($"{at}: is {actual}, schema says {string.Join("|", types)}");

        if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props))
        {
            var names = value.EnumerateObject().Select(p => p.Name).ToHashSet();
            if (schema.TryGetProperty("required", out var required)) errors.AddRange(required.EnumerateArray().Select(x => x.GetString()!).Where(n => !names.Contains(n)).Select(n => $"{at}: missing '{n}'"));
            foreach (var p in value.EnumerateObject())
            {
                if (props.TryGetProperty(p.Name, out var child)) SchemaCheck(doc, child, p.Value, $"{at}.{p.Name}", errors);
                else errors.Add($"{at}: property '{p.Name}' is not in the schema");
            }
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var i = 0;
            foreach (var element in value.EnumerateArray()) SchemaCheck(doc, items, element, $"{at}[{i++}]", errors);
        }
    }

    // ---------- defect: the one-open-request index is never swallowed ----------

    [Fact]
    public async Task A_second_open_request_for_a_variant_is_a_defect_that_rolls_the_transaction_back()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await using var db = fx.Db.CreateContext();
        var runner = new YapiMarket.Infrastructure.Stock.EfTransactionRunner(db);
        var store = new YapiMarket.Infrastructure.Stock.ReplenishmentEvaluatorStore(db);
        YapiMarket.Domain.Stock.ReplenishmentRequest New() => YapiMarket.Domain.Stock.ReplenishmentRequest.Create(
            v, YapiMarket.Domain.Stock.Quantity.From(5m), YapiMarket.Domain.Stock.ReplenishmentTriggerType.Sale, null,
            YapiMarket.Domain.Stock.Quantity.Zero, YapiMarket.Domain.Stock.Quantity.From(3m), DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<YapiMarket.Application.Stock.ReplenishmentDefectException>(() => runner.ExecuteAsync(async token =>
        {
            await store.AddAsync([New()], token);
            await store.AddAsync([New()], token); // violates UX_ReplenishmentRequests_Open_Variant
            return YapiMarket.Application.Stock.TransactionOutcome<int>.CommitWith(1);
        }, Ct));

        Assert.Equal(0, await CountAsync(v)); // the first insert was rolled back with the rest
    }
}
