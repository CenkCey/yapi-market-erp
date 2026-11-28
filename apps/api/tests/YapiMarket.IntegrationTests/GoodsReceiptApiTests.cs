using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-050 slice S4 (ERP-008, contract 0.5.15): <c>POST /purchase-orders/{id}/receipts</c> (goods receipt) as real HTTP requests against the real pipeline, handlers, ledger,
/// evaluator, EfTransactionRunner and LocalDB (RCSI), including the parallel, idempotency, lock-order and rollback scenarios. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class GoodsReceiptApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Orders = "/api/v1/purchase-orders";
    private const string Requests = "/api/v1/procurement-requests";
    private const string Sales = "/api/v1/sales";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "gr-" + Guid.NewGuid();

    private HttpClient Purchasing() => fx.ClientWithBearer(AuthRoles.Purchasing);

    private HttpClient Warehouse() => fx.ClientWithBearer(AuthRoles.Warehouse);

    private static JsonElement Json(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.Clone();

    private static string Sql(decimal? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "NULL";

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

    // ---------- fixtures ----------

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

    private Task<int> CountAsync(string table, string where) => StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM {table} WHERE {where}");

    private Task<decimal> WarehouseOnHandAsync(int variantId) =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {variantId} AND LocationId = 2");

    private Task<int> ReceiptMovementsAsync(params int[] variantIds) =>
        CountAsync("StockMovements", $"MovementType = 'PURCHASE_RECEIPT' AND VariantId IN ({StockScenario.InList(variantIds)})");

    private Task<int> ReceiptsAsync(long orderId) => CountAsync("GoodsReceipts", $"PurchaseOrderId = {orderId}");

    private static HttpRequestMessage Basket(params (int Variant, string Qty)[] lines) =>
        Request(HttpMethod.Post, Sales, new { lines = lines.Select(l => new { variantId = l.Variant, quantity = l.Qty }).ToArray() }, key: NewKey());

    private Task<Reply> GetOrderAsync(long id) => Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}/{id}"));

    private static async Task AssertMatchesContractAsync(string schema, Reply reply)
    {
        var errors = await SchemaCheck.ValidateAsync(schema, reply.Body);
        Assert.True(errors.Count == 0, schema + ": " + string.Join("; ", errors));
    }

    private async Task AssertIntegrityAsync()
    {
        await using (var db = fx.Db.CreateContext())
        {
            Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(db));
            Assert.Empty(await StockIntegrityChecks.FindPurchaseReceivedMismatchesAsync(db)); // Received = sum accepted = sum PURCHASE_RECEIPT movements
            Assert.Empty(await StockIntegrityChecks.FindClosedOrdersWithOpenQuantityAsync(db));
            Assert.Empty(await StockIntegrityChecks.FindOrphanPurchaseReceiptsAsync(db));
        }

        Assert.Equal(0, await CountAsync("PurchaseOrderLines", "ReceivedQuantity + ClosedQuantity > OrderedQuantity"));
        Assert.Equal(0, await CountAsync("PurchaseOrders o", "o.Status = 'COMPLETED' AND EXISTS (SELECT 1 FROM PurchaseOrderLines l WHERE l.PurchaseOrderId = o.PurchaseOrderId AND l.OrderedQuantity > l.ReceivedQuantity)"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    private async Task<int> NewSupplierAsync()
    {
        var created = await Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/suppliers",
            new { code = "G-" + Guid.NewGuid().ToString("N")[..12], name = "Tedarikci", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null }));
        Assert.Equal("201", created.Summary);
        return Json(created).GetProperty("supplierId").GetInt32();
    }

    private async Task MapAsync(int variantId, int supplierId)
    {
        var list = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{variantId}/suppliers"));
        var put = await Send(fx.Manager(), Request(HttpMethod.Put, $"/api/v1/variants/{variantId}/suppliers",
            new { suppliers = new[] { new { supplierId, isDefault = false } } }, ifMatch: list.ETag));
        Assert.Equal("200", put.Summary);
    }

    private sealed record Pending(int Variant, long Id, string ETag, int Supplier);

    /// <summary>A PENDING_APPROVAL request of 30 (F05) for a new variant with warehouse stock 10, and a supplier mapped to it.</summary>
    private async Task<Pending> ReadyAsync(int? supplier = null, bool fractional = false)
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, "6.000", "10.000");
        await PolicyAsync(v, 5m, 10m, 10m, 30m);
        Assert.Equal("201", (await Send(fx.Manager(), Basket((v, "1.000")))).Summary);
        var id = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ProcurementRequestId FROM ProcurementRequests WHERE VariantId = {v} AND Status = 'PENDING_APPROVAL' ORDER BY ProcurementRequestId DESC");
        var s = supplier ?? await NewSupplierAsync();
        await MapAsync(v, s);
        return new Pending(v, id, (await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}/{id}"))).ETag!, s);
    }

    /// <summary>The order (SUBMITTED) of 30 per request, its ETag and the line id of each variant.</summary>
    private sealed record Order(long Id, string ETag, Dictionary<int, long> LineOf, Pending[] Variants)
    {
        public long Line(int index = 0) => LineOf[Variants[index].Variant];

        public int Variant(int index = 0) => Variants[index].Variant;
    }

    private async Task<Order> OrderAsync(int variants = 1, bool fractional = false)
    {
        var first = await ReadyAsync(fractional: fractional);
        var all = new List<Pending> { first };
        for (var i = 1; i < variants; i++) all.Add(await ReadyAsync(first.Supplier, fractional));
        var created = await Send(Purchasing(), Request(HttpMethod.Post, Orders,
            new { supplierId = first.Supplier, lines = all.Select(p => new { procurementRequestId = p.Id, quantity = "30.000", version = p.ETag }).ToArray() }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        var json = Json(created);
        var lineOf = json.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("variantId").GetInt32(), l => l.GetProperty("lineId").GetInt64());
        return new Order(json.GetProperty("purchaseOrderId").GetInt64(), created.ETag!, lineOf, all.ToArray());
    }

    private static object L(long lineId, string accepted, string rejected = "0.000", string? reason = null) =>
        reason is null ? new { lineId, acceptedQuantity = accepted, rejectedQuantity = rejected } : new { lineId, acceptedQuantity = accepted, rejectedQuantity = rejected, rejectReason = reason };

    private static HttpRequestMessage Receipt(long orderId, string? ifMatch, string? key, string? note, params object[] lines) =>
        Request(HttpMethod.Post, $"{Orders}/{orderId}/receipts", note is null ? new { lines } : new { note, lines }, ifMatch: ifMatch, key: key);

    private static HttpRequestMessage Receipt(Order order, string? ifMatch, params object[] lines) => Receipt(order.Id, ifMatch, NewKey(), null, lines);

    private static HttpRequestMessage Raw(long orderId, string json, string? ifMatch, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Orders}/{orderId}/receipts") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (key is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return request;
    }

    private static HttpRequestMessage CloseOrder(long id, string ifMatch) =>
        Request(HttpMethod.Post, $"{Orders}/{id}/close", new { reason = "Supplier cannot deliver" }, ifMatch: ifMatch, key: NewKey());

    private static JsonElement LineOf(JsonElement order, long lineId) => order.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("lineId").GetInt64() == lineId);

    // ---------- happy paths ----------

    [Fact]
    public async Task A_full_receipt_moves_the_goods_into_the_warehouse_once_completes_the_order_and_writes_one_PURCHASE_RECEIPT_movement()
    {
        var o = await OrderAsync();
        var before = await WarehouseOnHandAsync(o.Variant());

        var reply = await Send(Warehouse(), Receipt(o.Id, o.ETag, NewKey(), "Delivery note 4711", L(o.Line(), "30.000")));

        Assert.Equal("201", reply.Summary);
        Assert.Null(reply.Location);
        var json = Json(reply);
        Assert.Equal(("COMPLETED", reply.ETag), (json.GetProperty("status").GetString(), json.GetProperty("etag").GetString()));
        Assert.NotEqual(o.ETag, reply.ETag);
        var line = LineOf(json, o.Line());
        Assert.Equal(("30.000", "0.000", "0.000"), (line.GetProperty("receivedQuantity").GetString(), line.GetProperty("openQuantity").GetString(), line.GetProperty("closedQuantity").GetString()));
        Assert.Equal(JsonValueKind.String, json.GetProperty("closedAt").ValueKind);
        Assert.Equal(JsonValueKind.Object, json.GetProperty("closedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("closeReason").ValueKind);
        await AssertMatchesContractAsync("PurchaseOrder", reply);

        Assert.Equal(before + 30m, await WarehouseOnHandAsync(o.Variant()));
        Assert.Equal(1, await ReceiptMovementsAsync(o.Variant()));
        Assert.Equal(1, await CountAsync("StockMovements m JOIN GoodsReceiptLines rl ON rl.GoodsReceiptLineId = m.ReferenceLineId AND rl.GoodsReceiptId = m.ReferenceId",
            $"m.MovementType = 'PURCHASE_RECEIPT' AND m.ReferenceType = 'GOODS_RECEIPT' AND m.VariantId = {o.Variant()} AND m.Quantity = 30 AND rl.PurchaseOrderLineId = {o.Line()}"));
        Assert.Equal(1, await CountAsync("GoodsReceipts", $"PurchaseOrderId = {o.Id} AND Note = N'Delivery note 4711'"));
        Assert.Equal(reply.Body, (await GetOrderAsync(o.Id)).Body); // GET sees the same order and ETag
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_receipt_neither_needs_nor_changes_the_shipment_status_and_date()
    {
        var o = await OrderAsync();
        var untouched = await Send(Warehouse(), Receipt(o.Id, o.ETag, NewKey(), null, L(o.Line(), "10.000"))); // no shipment edit needed (D5)
        Assert.Equal("201", untouched.Summary);
        Assert.Equal("AWAITING_SHIPMENT", Json(untouched).GetProperty("shipmentStatus").GetString());

        var ship = await Send(Purchasing(), Request(HttpMethod.Put, $"{Orders}/{o.Id}/shipment", new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = "2026-12-01" }, ifMatch: untouched.ETag));
        Assert.Equal("200", ship.Summary);
        var received = await Send(Warehouse(), Receipt(o.Id, ship.ETag, NewKey(), null, L(o.Line(), "5.000")));

        Assert.Equal("201", received.Summary);
        var json = Json(received);
        Assert.Equal(("PARTIALLY_RECEIVED", "IN_TRANSIT", "2026-12-01"), (json.GetProperty("status").GetString(), json.GetProperty("shipmentStatus").GetString(), json.GetProperty("expectedDeliveryDate").GetString()));
    }

    [Fact]
    public async Task A_partial_receipt_with_a_rejection_keeps_the_rejected_quantity_open_and_a_later_receipt_can_take_it()
    {
        var o = await OrderAsync(2);
        var (a, b) = (o.Variant(0), o.Variant(1));
        var (before, beforeB) = (await WarehouseOnHandAsync(a), await WarehouseOnHandAsync(b));

        // line A: 8 accepted, 2 rejected; line B: only rejected goods (no movement for B)
        var first = await Send(Warehouse(), Receipt(o.Id, o.ETag, NewKey(), null, L(o.Line(0), "8.000", "2.000", "  Damaged packaging "), L(o.Line(1), "0.000", "5.000", "Wrong item")));

        Assert.Equal("201", first.Summary);
        var json = Json(first);
        Assert.Equal("PARTIALLY_RECEIVED", json.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("closedAt").ValueKind);
        Assert.Equal(("8.000", "22.000"), (LineOf(json, o.Line(0)).GetProperty("receivedQuantity").GetString(), LineOf(json, o.Line(0)).GetProperty("openQuantity").GetString()));
        Assert.Equal(("0.000", "30.000"), (LineOf(json, o.Line(1)).GetProperty("receivedQuantity").GetString(), LineOf(json, o.Line(1)).GetProperty("openQuantity").GetString()));
        Assert.Equal((before + 8m, beforeB), (await WarehouseOnHandAsync(a), await WarehouseOnHandAsync(b)));
        Assert.Equal((1, 0), (await ReceiptMovementsAsync(a), await ReceiptMovementsAsync(b)));
        Assert.Equal(1, await CountAsync("GoodsReceiptLines", $"PurchaseOrderLineId = {o.Line(0)} AND RejectedQuantity = 2 AND RejectReason = N'Damaged packaging'"));
        Assert.Equal(1, await CountAsync("GoodsReceiptLines", $"PurchaseOrderLineId = {o.Line(1)} AND AcceptedQuantity = 0 AND RejectedQuantity = 5"));
        await AssertMatchesContractAsync("PurchaseOrder", first);
        await AssertIntegrityAsync();

        // the rejected quantity is still expected: 22 and 30 may still be received (D3), 23 may not
        Assert.Equal("409 QUANTITY_EXCEEDS_ORDERED", (await Send(Warehouse(), Receipt(o, first.ETag, L(o.Line(0), "23.000")))).Summary);
        var second = await Send(Warehouse(), Receipt(o, first.ETag, L(o.Line(0), "22.000"), L(o.Line(1), "30.000")));
        Assert.Equal("201", second.Summary);
        Assert.Equal("COMPLETED", Json(second).GetProperty("status").GetString());
        Assert.Equal((before + 30m, beforeB + 30m), (await WarehouseOnHandAsync(a), await WarehouseOnHandAsync(b)));
        Assert.Equal(2, await ReceiptsAsync(o.Id));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_receipt_that_only_rejects_goods_changes_the_ETag_but_not_the_status_and_posts_nothing()
    {
        var o = await OrderAsync();
        var before = await WarehouseOnHandAsync(o.Variant());

        var reply = await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "0.000", "30.000", "All damaged")));

        Assert.Equal("201", reply.Summary);
        Assert.Equal("SUBMITTED", Json(reply).GetProperty("status").GetString());
        Assert.NotEqual(o.ETag, reply.ETag);
        Assert.Equal("30.000", LineOf(Json(reply), o.Line()).GetProperty("openQuantity").GetString());
        Assert.Equal(before, await WarehouseOnHandAsync(o.Variant()));
        Assert.Equal(0, await ReceiptMovementsAsync(o.Variant()));
        Assert.Equal(1, await ReceiptsAsync(o.Id));
        // nothing was received, so a later close is still a cancellation
        var closed = await Send(fx.Manager(), CloseOrder(o.Id, reply.ETag!));
        Assert.Equal("CANCELLED", Json(closed).GetProperty("status").GetString());
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_partly_received_order_is_closed_short_and_a_closed_or_completed_order_takes_no_receipt()
    {
        var o = await OrderAsync();
        var received = await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "10.000")));
        var closed = await Send(fx.Manager(), CloseOrder(o.Id, received.ETag!));
        Assert.Equal("CLOSED_SHORT", Json(closed).GetProperty("status").GetString());
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Receipt(o, closed.ETag, L(o.Line(), "1.000")))).Summary);

        var done = await OrderAsync();
        var full = await Send(Warehouse(), Receipt(done, done.ETag, L(done.Line(), "30.000")));
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Warehouse(), Receipt(done, full.ETag, L(done.Line(), "1.000")))).Summary);
        Assert.Equal(1, await ReceiptsAsync(o.Id));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_fractional_unit_takes_fractions_and_an_inactive_variant_can_still_be_received()
    {
        var o = await OrderAsync(fractional: true);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {o.Variant()}");

        var reply = await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "12.500", "0.250", "Torn")));

        Assert.Equal("201", reply.Summary);
        Assert.Equal("17.500", LineOf(Json(reply), o.Line()).GetProperty("openQuantity").GetString());
        await AssertIntegrityAsync();
    }

    // ---------- idempotency and parallel scenarios ----------

    [Fact]
    public async Task The_same_key_replays_the_stored_201_even_after_a_newer_receipt_and_another_body_is_409()
    {
        var o = await OrderAsync();
        var key = NewKey();
        var first = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(), "10.000")));

        var replay = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(), "10.000")));
        var next = await Send(Warehouse(), Receipt(o, first.ETag, L(o.Line(), "5.000")));
        var late = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(), "10.000"))); // the old ETag is not current any more
        var other = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(), "11.000")));
        var otherNote = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, "x", L(o.Line(), "10.000")));

        Assert.Equal(("201", first.Body, first.ETag), (replay.Summary, replay.Body, replay.ETag));
        Assert.Equal("201", next.Summary);
        Assert.Equal((first.Body, first.ETag), (late.Body, late.ETag));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", other.Summary);
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", otherNote.Summary);
        Assert.Equal(2, await ReceiptsAsync(o.Id));
        Assert.Equal(2, await ReceiptMovementsAsync(o.Variant()));
        Assert.Equal("15.000", LineOf(Json(await GetOrderAsync(o.Id)), o.Line()).GetProperty("receivedQuantity").GetString());
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task The_line_order_of_a_replayed_request_does_not_matter()
    {
        var o = await OrderAsync(2);
        var key = NewKey();
        var first = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(0), "3.000"), L(o.Line(1), "4.000")));
        var replay = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(1), "4.000"), L(o.Line(0), "3.000")));

        Assert.Equal(("201", first.Body), (replay.Summary, replay.Body));
        Assert.Equal(1, await ReceiptsAsync(o.Id));
    }

    [Fact]
    public async Task Ten_parallel_receipts_with_one_key_book_exactly_one_delivery()
    {
        var o = await OrderAsync();
        var key = NewKey();
        var before = await WarehouseOnHandAsync(o.Variant());

        var replies = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(), "10.000"))))));

        Assert.All(replies, r => Assert.True(r.Summary is "201" or "503 SERVICE_BUSY", r.Summary));
        Assert.Single(replies.Where(r => r.Summary == "201").Select(r => r.Body).Distinct());
        Assert.Equal(1, await ReceiptsAsync(o.Id));
        Assert.Equal(1, await ReceiptMovementsAsync(o.Variant()));
        Assert.Equal(before + 10m, await WarehouseOnHandAsync(o.Variant()));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Ten_parallel_receipts_with_ten_keys_and_one_ETag_book_one_delivery_and_nine_stale_conflicts()
    {
        var o = await OrderAsync();
        var before = await WarehouseOnHandAsync(o.Variant());

        var replies = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "10.000"))))));

        Assert.Single(replies, r => r.Summary == "201");
        Assert.Equal(9, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        Assert.Equal(1, await ReceiptsAsync(o.Id));
        Assert.Equal(before + 10m, await WarehouseOnHandAsync(o.Variant()));
        await AssertIntegrityAsync();
    }

    // Deliberately sequential: every receipt needs the order's current ETag (If-Match is required) and each success changes it, so parallel callers can only share ONE ETag and all
    // but one die with STALE_VERSION before the quantity check is reached (see the ten-ETag test above). A parallel variant would test the ETag, not the sum; the sum rule is
    // tested here by chaining the fresh ETag, and the row lock by the ten-key and receipt-vs-close tests.
    [Fact]
    public async Task Receipts_that_each_fit_but_together_exceed_the_order_cannot_over_receive_in_a_chain()
    {
        var o = await OrderAsync();
        var etag = o.ETag;
        var booked = 0;
        for (var i = 0; i < 5; i++) // 5 x 10 against 30: three are booked, then the quantity is gone
        {
            var reply = await Send(Warehouse(), Receipt(o, etag, L(o.Line(), "10.000")));
            if (reply.Summary == "201")
            {
                booked++;
                etag = reply.ETag!;
            }
            else
            {
                Assert.Equal("409 INVALID_STATE_TRANSITION", reply.Summary); // COMPLETED after the third
            }
        }

        Assert.Equal(3, booked);
        Assert.Equal(30m, await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT ReceivedQuantity FROM PurchaseOrderLines WHERE PurchaseOrderLineId = {o.Line()}"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_receipt_and_a_close_with_the_same_ETag_succeed_exactly_once_in_both_orders()
    {
        for (var round = 0; round < 3; round++)
        {
            var o = await OrderAsync();
            var calls = round % 2 == 0
                ? new List<Func<Task<Reply>>> { () => Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "10.000"))), () => Send(fx.Manager(), CloseOrder(o.Id, o.ETag)) }
                : new List<Func<Task<Reply>>> { () => Send(fx.Manager(), CloseOrder(o.Id, o.ETag)), () => Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "10.000"))) };

            var replies = await RunTogether(calls);

            Assert.Single(replies, r => r.Summary is "201" or "200");
            Assert.Single(replies, r => r.Summary == "409 STALE_VERSION");
            var status = Json(await GetOrderAsync(o.Id)).GetProperty("status").GetString();
            Assert.Contains(status, new[] { "CANCELLED", "PARTIALLY_RECEIVED" });
            Assert.Equal(status == "PARTIALLY_RECEIVED" ? 1 : 0, await ReceiptsAsync(o.Id));
            await AssertIntegrityAsync();
        }
    }

    [Fact]
    public async Task Receipts_and_baskets_in_opposite_variant_order_do_not_deadlock()
    {
        var o = await OrderAsync(2);
        var (a, b) = (o.Variant(0), o.Variant(1));
        var calls = new List<Func<Task<Reply>>> { () => Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(0), "10.000"), L(o.Line(1), "10.000"))) };
        for (var i = 0; i < 4; i++)
        {
            calls.Add(() => Send(fx.Manager(), Basket((b, "1.000"), (a, "1.000"))));
            calls.Add(() => Send(fx.Manager(), Basket((a, "1.000"), (b, "1.000"))));
        }

        var replies = await RunTogether(calls);

        Assert.Equal("201", replies[0].Summary);
        Assert.All(replies.Skip(1), r => Assert.True(r.Summary is "201" or "409 INSUFFICIENT_STOCK", r.Summary));
        await AssertIntegrityAsync();
    }


    // ---------- validation and error matrix ----------

    [Theory]
    [InlineData("{}", "lines")]
    [InlineData("{\"lines\":[]}", "lines")]
    [InlineData("{\"lines\":{}}", "lines")]
    [InlineData("{\"extra\":1,\"lines\":[@OK@]}", "extra")]
    [InlineData("{\"note\":\"  \",\"lines\":[@OK@]}", "note")]
    [InlineData("{\"note\":7,\"lines\":[@OK@]}", "note")]
    [InlineData("{\"lines\":[null]}", "lines[0]")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"0.000\",\"foo\":1}]}", "lines[0].foo")]
    [InlineData("{\"lines\":[{\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].lineId")]
    [InlineData("{\"lines\":[{\"lineId\":0,\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].lineId")]
    [InlineData("{\"lines\":[{\"lineId\":\"1\",\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].lineId")]
    [InlineData("{\"lines\":[@OK@,@OK@]}", "lines[1].lineId")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"rejectedQuantity\":\"0.000\"}]}", "lines[0].acceptedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":1,\"rejectedQuantity\":\"0.000\"}]}", "lines[0].acceptedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1.0\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].acceptedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"-1.000\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].acceptedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1000000000.000\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].acceptedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1.000\"}]}", "lines[0].rejectedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"0.000\",\"rejectedQuantity\":\"0.000\"}]}", "lines[0].acceptedQuantity")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"1.000\"}]}", "lines[0].rejectReason")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"1.000\",\"rejectReason\":\"   \"}]}", "lines[0].rejectReason")]
    [InlineData("{\"lines\":[{\"lineId\":@ID@,\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"0.000\",\"rejectReason\":\"why\"}]}", "lines[0].rejectReason")]
    public async Task The_body_is_validated_with_the_contract_error_keys_and_nothing_is_written(string template, string errorKey)
    {
        var o = await OrderAsync();
        var ok = $"{{\"lineId\":{o.Line()},\"acceptedQuantity\":\"1.000\",\"rejectedQuantity\":\"0.000\"}}";
        var body = template.Replace("@OK@", ok).Replace("@ID@", o.Line().ToString(CultureInfo.InvariantCulture));

        var reply = await Send(Warehouse(), Raw(o.Id, body, o.ETag, NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.True(Json(reply).GetProperty("errors").TryGetProperty(errorKey, out _), reply.Body);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
        Assert.Equal(o.ETag, (await GetOrderAsync(o.Id)).ETag);
    }

    [Fact]
    public async Task Too_long_notes_and_reasons_and_more_than_100_lines_are_400()
    {
        var o = await OrderAsync();

        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Receipt(o.Id, o.ETag, NewKey(), new string('n', 501), L(o.Line(), "1.000")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "1.000", "1.000", new string('r', 501))))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Receipt(o, o.ETag, Enumerable.Range(1, 101).Select(i => L(i, "1.000")).ToArray()))).Summary);
        Assert.Equal("201", (await Send(Warehouse(), Receipt(o.Id, o.ETag, NewKey(), new string('n', 500), L(o.Line(), "1.000", "1.000", new string('r', 500))))).Summary);
    }

    [Fact]
    public async Task Missing_or_malformed_headers_and_a_non_json_body_are_400_428_and_415_and_unknown_orders_404()
    {
        var o = await OrderAsync();

        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Receipt(o.Id, o.ETag, null, null, L(o.Line(), "1.000")))).Summary); // no key
        Assert.Contains("Idempotency-Key", (await Send(Warehouse(), Receipt(o.Id, o.ETag, "has space", null, L(o.Line(), "1.000")))).Body);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Receipt(o.Id, "nope", NewKey(), null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(Warehouse(), Receipt(o.Id, null, NewKey(), null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(Warehouse(), Receipt(999999999, o.ETag, NewKey(), null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(Warehouse(), Receipt(999999999, null, NewKey(), null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Receipt(0, o.ETag, NewKey(), null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Raw(o.Id, "[", o.ETag, NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Warehouse(), Raw(o.Id, "{\"lines\":[],\"lines\":[]}", o.ETag, NewKey()))).Summary);
        var text = Request(HttpMethod.Post, $"{Orders}/{o.Id}/receipts", ifMatch: o.ETag, key: NewKey());
        text.Content = new StringContent("x", Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(Warehouse(), text)).Summary);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
    }

    [Fact]
    public async Task Conflicts_write_nothing_and_a_line_of_another_order_is_400_after_the_state_checks()
    {
        var o = await OrderAsync();
        var other = await OrderAsync();
        var before = await WarehouseOnHandAsync(o.Variant());
        var key = NewKey();

        Assert.Equal("409 STALE_VERSION", (await Send(Warehouse(), Receipt(o, other.ETag, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("409 QUANTITY_EXCEEDS_ORDERED", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "31.000")))).Summary);
        Assert.Equal("409 QUANTITY_EXCEEDS_ORDERED", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "20.000", "11.000", "x")))).Summary);
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "1.500")))).Summary);
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "1.000", "0.500", "x")))).Summary);
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "99.500")))).Summary); // fraction beats exceeds (first failing check)
        var foreign = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(other.Line(), "1.000")));
        Assert.Equal("400 VALIDATION_FAILED", foreign.Summary);
        Assert.True(Json(foreign).GetProperty("errors").TryGetProperty("lines[0].lineId", out _), foreign.Body);
        Assert.Equal("409 STALE_VERSION", (await Send(Warehouse(), Receipt(o, other.ETag, L(other.Line(), "1.000")))).Summary); // stale beats the unknown line

        Assert.Equal(0, await ReceiptsAsync(o.Id));
        Assert.Equal(before, await WarehouseOnHandAsync(o.Variant()));
        Assert.Equal(0, await ReceiptMovementsAsync(o.Variant()));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(o.ETag, (await GetOrderAsync(o.Id)).ETag);
        await AssertIntegrityAsync();
    }

    // ---------- authorization ----------

    [Theory]
    [InlineData("Purchasing")]
    [InlineData("Shelf")]
    [InlineData("Sales")]
    public async Task Only_Manager_and_Warehouse_may_confirm_a_goods_receipt(string role)
    {
        var o = await OrderAsync();

        Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), Receipt(o, o.ETag, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Receipt(o, o.ETag, L(o.Line(), "1.000")))).Summary);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
        Assert.Equal("200", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, $"{Orders}/{o.Id}"))).Summary); // every role reads
    }

    [Fact]
    public async Task The_Manager_confirms_too_and_the_cookie_channel_needs_the_xsrf_header()
    {
        var o = await OrderAsync(2);
        var warehouse = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Warehouse]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(warehouse.Client, Receipt(o, o.ETag, L(o.Line(0), "1.000")))).Summary);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
        var request = Receipt(o, o.ETag, L(o.Line(0), "1.000"));
        request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", warehouse.Xsrf);
        var viaCookie = await Send(warehouse.Client, request);
        Assert.Equal("201", viaCookie.Summary);
        Assert.Equal("201", (await Send(fx.Manager(), Receipt(o, viaCookie.ETag, L(o.Line(1), "1.000")))).Summary);
    }

    [Fact]
    public async Task Permission_and_csrf_checks_come_before_404_400_and_428()
    {
        var o = await OrderAsync();
        var purchasing = Purchasing();

        // 403 FORBIDDEN beats an unknown order, a missing key and ETag, and an unreadable body
        Assert.Equal("403 FORBIDDEN", (await Send(purchasing, Receipt(999999999, null, null, null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(purchasing, Raw(999999999, "[", null))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(purchasing, Raw(o.Id, "{}", o.ETag, NewKey()))).Summary);
        var text = Request(HttpMethod.Post, $"{Orders}/{o.Id}/receipts", ifMatch: o.ETag, key: NewKey());
        text.Content = new StringContent("x", Encoding.UTF8, "text/plain");
        Assert.Equal("403 FORBIDDEN", (await Send(purchasing, text)).Summary);

        // the CSRF check (cookie channel) beats an unknown order too; with the token the order is 404
        var warehouse = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Warehouse]));
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(warehouse.Client, Receipt(999999999, o.ETag, NewKey(), null, L(o.Line(), "1.000")))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(warehouse.Client, Raw(o.Id, "[", null))).Summary);
        var unknown = Receipt(999999999, o.ETag, NewKey(), null, L(o.Line(), "1.000"));
        unknown.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", warehouse.Xsrf);
        Assert.Equal("404 NOT_FOUND", (await Send(warehouse.Client, unknown)).Summary);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
    }

    // ---------- Incoming, projected stock and the warehouse rule ----------

    private async Task<JsonElement> NeedAsync(Pending p) => Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}/{p.Id}"))).GetProperty("need");

    [Fact]
    public async Task A_receipt_lowers_incoming_by_the_accepted_quantity_only_raises_on_hand_by_the_same_and_leaves_the_projected_stock_unchanged()
    {
        var o = await OrderAsync();
        var before = await NeedAsync(o.Variants[0]);

        await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "10.000", "5.000", "torn")));
        var after = await NeedAsync(o.Variants[0]);

        string Get(JsonElement n, string key) => n.GetProperty(key).GetString()!;
        Assert.Equal(decimal.Parse(Get(before, "incoming"), CultureInfo.InvariantCulture) - 10m, decimal.Parse(Get(after, "incoming"), CultureInfo.InvariantCulture)); // the rejected 5 are still incoming
        Assert.Equal(decimal.Parse(Get(before, "onHand"), CultureInfo.InvariantCulture) + 10m, decimal.Parse(Get(after, "onHand"), CultureInfo.InvariantCulture));
        Assert.Equal(Get(before, "projected"), Get(after, "projected"));
        Assert.Equal((Get(before, "reserved"), Get(before, "committed")), (Get(after, "reserved"), Get(after, "committed")));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task The_GOODS_RECEIPT_trigger_creates_a_procurement_request_when_the_warehouse_is_still_at_or_below_its_minimum_and_stays_quiet_otherwise()
    {
        // creates: minimum 20 / target 50 are set by SQL (no evaluator run), so only the receipt can notice; 15 on hand after the receipt is at or below 20
        var o = await OrderAsync();
        await PolicyAsync(o.Variant(), 5m, 10m, 20m, 50m);
        var projected = decimal.Parse((await NeedAsync(o.Variants[0])).GetProperty("projected").GetString()!, CultureInfo.InvariantCulture);
        Assert.Equal(0, await CountAsync("ProcurementRequests", $"VariantId = {o.Variant()} AND Status = 'PENDING_APPROVAL'"));

        Assert.Equal("201", (await Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "5.000")))).Summary);

        var receiptId = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT MAX(GoodsReceiptId) FROM GoodsReceipts WHERE PurchaseOrderId = {o.Id}");
        var pendingId = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT ProcurementRequestId FROM ProcurementRequests WHERE VariantId = {o.Variant()} AND Status = 'PENDING_APPROVAL'");
        var request = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}/{pendingId}")));
        Assert.Equal(("GOODS_RECEIPT", receiptId), (request.GetProperty("triggerType").GetString(), request.GetProperty("triggerReferenceId").GetInt64()));
        Assert.Equal((50m - projected).ToString("F3", CultureInfo.InvariantCulture), request.GetProperty("quantity").GetString());
        await AssertIntegrityAsync();

        // stays quiet: the receipt lifts on hand above the minimum and the projected stock is above it too
        var quiet = await OrderAsync();
        await PolicyAsync(quiet.Variant(), 5m, 10m, 20m, 50m);
        Assert.Equal("201", (await Send(Warehouse(), Receipt(quiet, quiet.ETag, L(quiet.Line(), "30.000")))).Summary);
        Assert.Equal(0, await CountAsync("ProcurementRequests", $"VariantId = {quiet.Variant()} AND Status = 'PENDING_APPROVAL'"));
        await AssertIntegrityAsync();
    }

    // ---------- locks ----------

    [Fact]
    public async Task A_receipt_answers_404_and_428_without_waiting_and_waits_for_the_order_row_and_the_gates()
    {
        var o = await OrderAsync();
        await using (await HeldLock.PurchaseOrderRowAsync(fx, o.Id, Ct))
        {
            var missing = await Send(Warehouse(), Receipt(o.Id, null, NewKey(), null, L(o.Line(), "1.000")));
            var unknown = await Send(Warehouse(), Receipt(999999999, null, NewKey(), null, L(o.Line(), "1.000")));
            Assert.Equal(("428 PRECONDITION_REQUIRED", "404 NOT_FOUND"), (missing.Summary, unknown.Summary));
            Assert.True(missing.Elapsed < TimeSpan.FromSeconds(2) && unknown.Elapsed < TimeSpan.FromSeconds(2), $"waited {missing.Elapsed} / {unknown.Elapsed}");
        }

        Task<Reply> pending;
        await using (await HeldLock.WarehouseBalanceAsync(fx, o.Variant(), Ct))
        {
            pending = Send(Warehouse(), Receipt(o, o.ETag, L(o.Line(), "1.000")));
            await Task.Delay(700, Ct);
            Assert.False(pending.IsCompleted, "the receipt must queue behind W(v) (rule G)");
        }

        var done = await pending;
        Assert.Equal("201", done.Summary);

        Task<Reply> second;
        await using (await HeldLock.VariantRowAsync(fx, o.Variant(), Ct))
        {
            second = Send(Warehouse(), Receipt(o, done.ETag, L(o.Line(), "1.000")));
            await Task.Delay(700, Ct);
            Assert.False(second.IsCompleted, "the receipt must queue behind V(v)");
        }

        Assert.Equal("201", (await second).Summary);
    }

    // ---------- faults ----------

    private sealed class PurchaseOrderResponseFails(IStoredResponseFactory inner) : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => inner.ForPostedOpeningBalance(document);

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => inner.ForSale(sale, statusCode);

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => inner.ForStockCount(count, statusCode);

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => inner.ForReplenishment(request, statusCode);

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => inner.ForReplenishmentShipment(shipment, statusCode);

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) =>
            throw new InvalidOperationException("injected failure in IStoredResponseFactory.ForPurchaseOrder"); // after the ledger post and every other write
    }

    private sealed class EvaluatorRecordsThenFails(IStockThresholdEvaluator inner, List<ThresholdTrigger> seen) : IStockThresholdEvaluator
    {
        public async Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            seen.Add(trigger);
            await inner.EvaluateAsync(variantIds, trigger, cancellationToken);
            throw new InvalidOperationException("injected failure after IStockThresholdEvaluator.EvaluateAsync");
        }
    }

    [Fact]
    public async Task A_fault_after_the_ledger_post_and_the_order_update_rolls_the_whole_receipt_back()
    {
        var o = await OrderAsync();
        var key = NewKey();
        var before = await WarehouseOnHandAsync(o.Variant());
        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddSingleton<IStoredResponseFactory>(sp => new PurchaseOrderResponseFails(sp.GetRequiredService<StoredResponseFactory>())),
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Warehouse));

        var reply = await Send(broken, Receipt(o.Id, o.ETag, key, null, L(o.Line(), "10.000")));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.DoesNotContain("injected", reply.Body);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
        Assert.Equal(0, await CountAsync("GoodsReceiptLines", $"PurchaseOrderLineId = {o.Line()}"));
        Assert.Equal(0, await ReceiptMovementsAsync(o.Variant()));
        Assert.Equal(before, await WarehouseOnHandAsync(o.Variant()));
        Assert.Equal(0, await CountAsync("PurchaseOrderLines", $"PurchaseOrderLineId = {o.Line()} AND ReceivedQuantity <> 0"));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(o.ETag, (await GetOrderAsync(o.Id)).ETag);
        await AssertIntegrityAsync();

        var retry = await Send(Warehouse(), Receipt(o.Id, o.ETag, key, null, L(o.Line(), "10.000"))); // the same key and ETag on a healthy host: nothing stayed behind
        Assert.Equal("201", retry.Summary);
        Assert.Equal(before + 10m, await WarehouseOnHandAsync(o.Variant()));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task The_evaluator_runs_with_trigger_GOODS_RECEIPT_inside_the_transaction_and_a_fault_after_it_rolls_everything_back()
    {
        var o = await OrderAsync();
        var key = NewKey();
        var before = await WarehouseOnHandAsync(o.Variant());
        var requestsBefore = await CountAsync("ProcurementRequests", $"VariantId = {o.Variant()}");
        var seen = new List<ThresholdTrigger>();
        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddScoped<IStockThresholdEvaluator>(sp => new EvaluatorRecordsThenFails(ActivatorUtilities.CreateInstance<StockThresholdEvaluator>(sp), seen)),
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Warehouse));

        var reply = await Send(broken, Receipt(o.Id, o.ETag, key, null, L(o.Line(), "30.000")));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        var trigger = Assert.Single(seen);
        Assert.Equal(ReplenishmentTriggerType.GoodsReceipt, trigger.Type);
        Assert.Equal(0, await ReceiptsAsync(o.Id));
        Assert.Equal(before, await WarehouseOnHandAsync(o.Variant()));
        Assert.Equal(1, await CountAsync("PurchaseOrders", $"PurchaseOrderId = {o.Id} AND Status = 'SUBMITTED' AND ClosedAt IS NULL"));
        Assert.Equal(requestsBefore, await CountAsync("ProcurementRequests", $"VariantId = {o.Variant()}"));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        await AssertIntegrityAsync();
    }
}
