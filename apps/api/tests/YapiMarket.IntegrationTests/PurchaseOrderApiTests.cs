using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-050 slice S3 (ERP-008, contract 0.5.14): approve = create a purchase order from pending procurement requests, list, get and close, as real HTTP requests against the
/// real pipeline, handlers, evaluator, EfTransactionRunner and LocalDB (RCSI), including the parallel and idempotency scenarios. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class PurchaseOrderApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Orders = "/api/v1/purchase-orders";
    private const string Requests = "/api/v1/procurement-requests";
    private const string Sales = "/api/v1/sales";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "po-" + Guid.NewGuid();

    private HttpClient Purchasing() => fx.ClientWithBearer(AuthRoles.Purchasing);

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

    private Task<long> ProcurementIdAsync(int variantId, string where = "Status = 'PENDING_APPROVAL'") =>
        StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ProcurementRequestId FROM ProcurementRequests WHERE VariantId = {variantId} AND {where} ORDER BY ProcurementRequestId DESC");

    private static HttpRequestMessage Basket(params (int Variant, string Qty)[] lines) =>
        Request(HttpMethod.Post, Sales, new { lines = lines.Select(l => new { variantId = l.Variant, quantity = l.Qty }).ToArray() }, key: NewKey());

    private async Task SellAsync(int variantId, string quantity) => Assert.Equal("201", (await Send(fx.Manager(), Basket((variantId, quantity)))).Summary);

    private Task<Reply> GetRequestAsync(long id) => Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}/{id}"));

    private Task<Reply> GetOrderAsync(long id, HttpClient? client = null) => Send(client ?? Purchasing(), Request(HttpMethod.Get, $"{Orders}/{id}"));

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
            Assert.Empty(await StockIntegrityChecks.FindPurchaseReceivedMismatchesAsync(db));
            Assert.Empty(await StockIntegrityChecks.FindClosedOrdersWithOpenQuantityAsync(db));
            Assert.Empty(await StockIntegrityChecks.FindOrphanPurchaseReceiptsAsync(db));
        }

        // one line per converted request, 0 <= received + closed <= ordered, at most one pending request per variant
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            "SELECT COUNT(*) FROM PurchaseOrderLines WHERE ReceivedQuantity + ClosedQuantity > OrderedQuantity OR OrderedQuantity <= 0"));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            "SELECT COUNT(*) FROM PurchaseOrderLines l JOIN ProcurementRequests r ON r.ProcurementRequestId = l.ProcurementRequestId WHERE r.Status <> 'CONVERTED_TO_PO'"));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            "SELECT COUNT(*) FROM ProcurementRequests r WHERE r.Status = 'CONVERTED_TO_PO' AND NOT EXISTS (SELECT 1 FROM PurchaseOrderLines l WHERE l.ProcurementRequestId = r.ProcurementRequestId)"));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            "SELECT COUNT(*) FROM (SELECT VariantId FROM ProcurementRequests WHERE Status = 'PENDING_APPROVAL' GROUP BY VariantId HAVING COUNT(*) > 1) d"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    private async Task<int> NewSupplierAsync()
    {
        var created = await Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/suppliers",
            new { code = "P-" + Guid.NewGuid().ToString("N")[..12], name = "Tedarikci", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null }));
        Assert.Equal("201", created.Summary);
        return Json(created).GetProperty("supplierId").GetInt32();
    }

    private async Task MapAsync(int variantId, params int[] supplierIds)
    {
        var list = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{variantId}/suppliers"));
        var put = await Send(fx.Manager(), Request(HttpMethod.Put, $"/api/v1/variants/{variantId}/suppliers",
            new { suppliers = supplierIds.Select(id => new { supplierId = id, isDefault = false }).ToArray() }, ifMatch: list.ETag));
        Assert.Equal("200", put.Summary);
    }

    /// <summary>A PENDING_APPROVAL request (F05: shelf 6, shelf min 5, warehouse 10, min 10, target 30, then a sale of 1: quantity 30) and a supplier mapped to its variant.</summary>
    private async Task<Pending> ReadyAsync(int? supplier = null, bool fractional = false)
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, "6.000", "10.000");
        await PolicyAsync(v, 5m, 10m, 10m, 30m);
        await SellAsync(v, "1.000");
        var id = await ProcurementIdAsync(v);
        var s = supplier ?? await NewSupplierAsync();
        await MapAsync(v, s);
        return new Pending(v, id, (await GetRequestAsync(id)).ETag!, s);
    }

    private sealed record Pending(int Variant, long Id, string ETag, int Supplier);

    private static HttpRequestMessage Approve(int supplier, string? key, params (long Id, string Qty, string Version)[] lines) =>
        Request(HttpMethod.Post, Orders,
            new { supplierId = supplier, lines = lines.Select(l => new { procurementRequestId = l.Id, quantity = l.Qty, version = l.Version }).ToArray() }, key: key);

    private static HttpRequestMessage Approve(Pending p, string? key = null, string quantity = "30.000") => Approve(p.Supplier, key ?? NewKey(), (p.Id, quantity, p.ETag));

    private static HttpRequestMessage CloseOrder(long id, string? ifMatch, string? key = null, string reason = "Supplier cannot deliver") =>
        Request(HttpMethod.Post, $"{Orders}/{id}/close", new { reason }, ifMatch: ifMatch, key: key ?? NewKey());

    private async Task<(long OrderId, string ETag, Pending P)> OrderAsync()
    {
        var p = await ReadyAsync();
        var created = await Send(Purchasing(), Approve(p));
        Assert.Equal("201", created.Summary);
        return (Json(created).GetProperty("purchaseOrderId").GetInt64(), created.ETag!, p);
    }

    private static HttpRequestMessage Raw(string json, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Orders) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (key is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return request;
    }

    // ---------- approve: the happy path ----------

    [Fact]
    public async Task Approve_creates_the_order_converts_the_request_lifts_the_projected_stock_and_moves_no_stock()
    {
        var p = await ReadyAsync();
        var onHand = await StockScenario.OnHandSumAsync(fx, [p.Variant]);
        var movements = await StockScenario.MovementCountAsync(fx, [p.Variant]);

        var created = await Send(Purchasing(), Approve(p));

        Assert.Equal("201", created.Summary);
        var json = Json(created);
        var id = json.GetProperty("purchaseOrderId").GetInt64();
        Assert.Equal($"{Orders}/{id}", created.Location);
        Assert.Equal(created.ETag, json.GetProperty("etag").GetString());
        Assert.Equal(("SUBMITTED", p.Supplier), (json.GetProperty("status").GetString(), json.GetProperty("supplier").GetProperty("supplierId").GetInt32()));
        var line = Assert.Single(json.GetProperty("lines").EnumerateArray());
        Assert.Equal((p.Variant, p.Id, "30.000", "0.000", "0.000", "30.000"), (line.GetProperty("variantId").GetInt32(), line.GetProperty("procurementRequestId").GetInt64(),
            line.GetProperty("orderedQuantity").GetString(), line.GetProperty("receivedQuantity").GetString(), line.GetProperty("closedQuantity").GetString(), line.GetProperty("openQuantity").GetString()));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("closedAt").ValueKind);
        await AssertMatchesContractAsync("PurchaseOrder", created);

        // the request is converted, carries the supplier and has a CONVERTED_TO_PO event with the order id; its need now sees the incoming quantity
        var request = Json(await GetRequestAsync(p.Id));
        Assert.Equal(("CONVERTED_TO_PO", p.Supplier), (request.GetProperty("status").GetString(), request.GetProperty("supplier").GetProperty("supplierId").GetInt32()));
        Assert.Equal(JsonValueKind.String, request.GetProperty("convertedAt").ValueKind);
        var last = request.GetProperty("events").EnumerateArray().Last();
        Assert.Equal(("CONVERTED_TO_PO", id, "30.000"), (last.GetProperty("type").GetString(), last.GetProperty("purchaseOrderId").GetInt64(), last.GetProperty("newQuantity").GetString()));
        var need = request.GetProperty("need");
        Assert.Equal(("30.000", "30.000"), (need.GetProperty("incoming").GetString(), need.GetProperty("projected").GetString()));
        await AssertMatchesContractAsync("ProcurementRequest", await GetRequestAsync(p.Id));

        // GET returns the same order and ETag; a later sale does not create a second request (incoming covers the need)
        var got = await GetOrderAsync(id);
        Assert.Equal((created.ETag, created.Body), (got.ETag, got.Body));
        Assert.Equal(onHand, await StockScenario.OnHandSumAsync(fx, [p.Variant])); // approving moved no stock
        Assert.Equal(movements, await StockScenario.MovementCountAsync(fx, [p.Variant]));
        await SellAsync(p.Variant, "1.000");
        Assert.Equal(0, await CountAsync("ProcurementRequests", $"VariantId = {p.Variant} AND Status = 'PENDING_APPROVAL'"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task The_approver_may_change_the_quantity_and_one_order_may_hold_several_variants()
    {
        var a = await ReadyAsync();
        var b = await ReadyAsync(a.Supplier);
        await MapAsync(a.Variant, a.Supplier);

        var created = await Send(fx.Manager(), Approve(a.Supplier, NewKey(), (b.Id, "12.000", b.ETag), (a.Id, "7.000", a.ETag)));

        Assert.Equal("201", created.Summary);
        var lines = Json(created).GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(lines.Select(l => l.GetProperty("lineId").GetInt64()).Order(), lines.Select(l => l.GetProperty("lineId").GetInt64()));
        Assert.Equal(("7.000", "12.000"), (lines.Single(l => l.GetProperty("variantId").GetInt32() == a.Variant).GetProperty("orderedQuantity").GetString(),
            lines.Single(l => l.GetProperty("variantId").GetInt32() == b.Variant).GetProperty("orderedQuantity").GetString()));
        Assert.Equal(2, await CountAsync("ProcurementRequests", $"ProcurementRequestId IN ({a.Id}, {b.Id}) AND Status = 'CONVERTED_TO_PO'"));
        await AssertIntegrityAsync();
    }

    // ---------- idempotency and concurrency ----------

    [Fact]
    public async Task The_same_key_and_request_replays_the_stored_201_in_any_line_order_and_another_body_is_409()
    {
        var a = await ReadyAsync();
        var b = await ReadyAsync(a.Supplier);
        var key = NewKey();
        var first = await Send(Purchasing(), Approve(a.Supplier, key, (a.Id, "30.000", a.ETag), (b.Id, "30.000", b.ETag)));
        Assert.Equal("201", first.Summary);

        var replay = await Send(Purchasing(), Approve(a.Supplier, key, (b.Id, "30.000", b.ETag), (a.Id, "30.000", a.ETag)));
        var other = await Send(Purchasing(), Approve(a.Supplier, key, (a.Id, "29.000", a.ETag), (b.Id, "30.000", b.ETag)));

        Assert.Equal((first.Body, first.ETag, first.Location, "201"), (replay.Body, replay.ETag, replay.Location, replay.Summary));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", other.Summary);
        Assert.Equal(1, await CountAsync("PurchaseOrders", $"SupplierId = {a.Supplier}"));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Ten_parallel_approvals_with_one_key_make_exactly_one_order()
    {
        var p = await ReadyAsync();
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(Purchasing(), Approve(p, key)))));

        Assert.All(replies, r => Assert.True(r.Summary is "201" or "503 SERVICE_BUSY", r.Summary));
        Assert.Contains(replies, r => r.Summary == "201");
        Assert.Single(replies.Where(r => r.Summary == "201").Select(r => r.Body).Distinct());
        Assert.Equal(1, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Ten_parallel_approvals_with_ten_keys_and_one_version_make_one_order_and_nine_stale_conflicts()
    {
        var p = await ReadyAsync();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(Purchasing(), Approve(p)))));

        Assert.Single(replies, r => r.Summary == "201");
        Assert.Equal(9, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        Assert.Equal(1, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
        Assert.Equal(1, await CountAsync("PurchaseOrderLines", $"ProcurementRequestId = {p.Id}"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task An_approval_and_an_edit_or_a_reject_with_the_same_version_succeed_exactly_once()
    {
        var edit = await ReadyAsync();
        var reject = await ReadyAsync();

        var editReplies = await RunTogether(
        [
            () => Send(Purchasing(), Approve(edit)),
            () => Send(fx.Manager(), Request(HttpMethod.Put, $"{Requests}/{edit.Id}/quantity", new { quantity = "44.000" }, ifMatch: edit.ETag)),
        ]);
        var rejectReplies = await RunTogether(
        [
            () => Send(Purchasing(), Approve(reject)),
            () => Send(fx.Manager(), Request(HttpMethod.Post, $"{Requests}/{reject.Id}/reject", new { reason = "no" }, ifMatch: reject.ETag)),
        ]);

        foreach (var replies in new[] { editReplies, rejectReplies })
        {
            Assert.Equal(1, replies.Count(r => r.Summary is "201" or "200"));
            Assert.Equal(1, replies.Count(r => r.Summary is "409 STALE_VERSION" or "409 INVALID_STATE_TRANSITION"));
        }

        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task An_approval_waits_for_the_WAREHOUSE_gate_and_the_variant_lock_of_its_variants()
    {
        var p = await ReadyAsync();
        Task<Reply> pending;
        await using (await HeldLock.WarehouseBalanceAsync(fx, p.Variant, Ct))
        {
            pending = Send(Purchasing(), Approve(p));
            await Task.Delay(700, Ct);
            Assert.False(pending.IsCompleted, "the approval must queue behind W(v) (rule G)");
        }

        Assert.Equal("201", (await pending).Summary);

        var q = await ReadyAsync();
        Task<Reply> second;
        await using (await HeldLock.VariantRowAsync(fx, q.Variant, Ct))
        {
            second = Send(Purchasing(), Approve(q));
            await Task.Delay(700, Ct);
            Assert.False(second.IsCompleted, "the approval must queue behind V(v)");
        }

        Assert.Equal("201", (await second).Summary);
    }

    [Fact]
    public async Task Approvals_and_baskets_in_opposite_variant_order_do_not_deadlock()
    {
        var a = await ReadyAsync();
        var b = await ReadyAsync(a.Supplier);
        var calls = new List<Func<Task<Reply>>> { () => Send(Purchasing(), Approve(a.Supplier, NewKey(), (a.Id, "30.000", a.ETag), (b.Id, "30.000", b.ETag))) };
        for (var i = 0; i < 4; i++)
        {
            calls.Add(() => Send(fx.Manager(), Basket((b.Variant, "1.000"), (a.Variant, "1.000"))));
            calls.Add(() => Send(fx.Manager(), Basket((a.Variant, "1.000"), (b.Variant, "1.000"))));
        }

        var replies = await RunTogether(calls);

        Assert.Equal("201", replies[0].Summary);
        Assert.All(replies.Skip(1), r => Assert.True(r.Summary is "201" or "409 INSUFFICIENT_STOCK", r.Summary));
        await AssertIntegrityAsync();
    }

    // ---------- approve: validation and conflicts ----------

    [Fact]
    public async Task Missing_or_malformed_headers_and_a_non_json_body_are_400_and_415()
    {
        var p = await ReadyAsync();

        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Approve(p.Supplier, null, (p.Id, "30.000", p.ETag)))).Summary);
        Assert.Contains("Idempotency-Key", (await Send(Purchasing(), Approve(p.Supplier, "has space", (p.Id, "30.000", p.ETag)))).Body);
        var text = Request(HttpMethod.Post, Orders, key: NewKey());
        text.Content = new StringContent("supplierId=1", Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(Purchasing(), text)).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Raw("[", NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Raw("{\"supplierId\":1,\"supplierId\":2,\"lines\":[]}", NewKey()))).Summary);
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
    }

    [Theory]
    [InlineData("{}", "supplierId")]
    [InlineData("{\"supplierId\":0,\"lines\":[@LINE@]}", "supplierId")]
    [InlineData("{\"supplierId\":\"7\",\"lines\":[@LINE@]}", "supplierId")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[]}", "lines")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":{}}", "lines")]
    [InlineData("{\"supplierId\":@SUP@,\"extra\":1,\"lines\":[@LINE@]}", "extra")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":@ID@,\"quantity\":\"1.000\",\"version\":@VER@,\"foo\":1}]}", "lines[0].foo")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":0,\"quantity\":\"1.000\",\"version\":@VER@}]}", "lines[0].procurementRequestId")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":\"1\",\"quantity\":\"1.000\",\"version\":@VER@}]}", "lines[0].procurementRequestId")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":999999999,\"quantity\":\"1.000\",\"version\":@VER@}]}", "lines[0].procurementRequestId")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":@ID@,\"quantity\":1,\"version\":@VER@}]}", "lines[0].quantity")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":@ID@,\"quantity\":\"0.000\",\"version\":@VER@}]}", "lines[0].quantity")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":@ID@,\"quantity\":\"1.0\",\"version\":@VER@}]}", "lines[0].quantity")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":@ID@,\"quantity\":\"1.000\"}]}", "lines[0].version")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[{\"procurementRequestId\":@ID@,\"quantity\":\"1.000\",\"version\":\"nope\"}]}", "lines[0].version")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[@LINE@,@LINE@]}", "lines[1].procurementRequestId")]
    [InlineData("{\"supplierId\":@SUP@,\"lines\":[null]}", "lines[0]")]
    public async Task The_body_is_validated_with_the_contract_error_keys_and_nothing_is_written(string template, string errorKey)
    {
        var p = await ReadyAsync();
        var line = $"{{\"procurementRequestId\":{p.Id},\"quantity\":\"1.000\",\"version\":{JsonSerializer.Serialize(p.ETag)}}}";
        var body = template.Replace("@LINE@", line).Replace("@SUP@", p.Supplier.ToString(CultureInfo.InvariantCulture))
            .Replace("@VER@", JsonSerializer.Serialize(p.ETag)).Replace("@ID@", p.Id.ToString(CultureInfo.InvariantCulture));

        var reply = await Send(Purchasing(), Raw(body, NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.True(Json(reply).GetProperty("errors").TryGetProperty(errorKey, out _), reply.Body);
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
        Assert.Equal(1, await CountAsync("ProcurementRequests", $"ProcurementRequestId = {p.Id} AND Status = 'PENDING_APPROVAL'"));
    }

    [Fact]
    public async Task Two_lines_of_one_variant_and_more_than_100_lines_are_400()
    {
        var p = await ReadyAsync();
        var rejected = await Send(Purchasing(), Request(HttpMethod.Post, $"{Requests}/{p.Id}/reject", new { reason = "no" }, ifMatch: p.ETag));
        Assert.Equal("200", rejected.Summary);
        await SellAsync(p.Variant, "1.000"); // the next stock event creates a second request of the same variant
        var next = await ProcurementIdAsync(p.Variant);
        var nextTag = (await GetRequestAsync(next)).ETag!;

        var same = await Send(Purchasing(), Approve(p.Supplier, NewKey(), (p.Id, "1.000", rejected.ETag!), (next, "1.000", nextTag)));
        var many = await Send(Purchasing(), Approve(p.Supplier, NewKey(), Enumerable.Range(1, 101).Select(i => ((long)i, "1.000", p.ETag)).ToArray()));

        Assert.Equal("400 VALIDATION_FAILED", same.Summary);
        Assert.True(Json(same).GetProperty("errors").TryGetProperty("lines[1].procurementRequestId", out _), same.Body);
        Assert.Equal("400 VALIDATION_FAILED", many.Summary);
        Assert.True(Json(many).GetProperty("errors").TryGetProperty("lines", out _));
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
    }

    [Fact]
    public async Task Conflicts_stale_state_fraction_supplier_unmapped_and_inactive_write_nothing()
    {
        var p = await ReadyAsync();

        // STALE_VERSION: the version the approver saw is not current
        var edited = await Send(Purchasing(), Request(HttpMethod.Put, $"{Requests}/{p.Id}/quantity", new { quantity = "31.000" }, ifMatch: p.ETag));
        Assert.Equal("409 STALE_VERSION", (await Send(Purchasing(), Approve(p))).Summary);

        // FRACTION_NOT_ALLOWED: the unit of this variant is integral
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Purchasing(), Approve(p.Supplier, NewKey(), (p.Id, "1.500", edited.ETag!)))).Summary);

        // SUPPLIER_NOT_MAPPED: an unmapped supplier and an unknown id
        var other = await NewSupplierAsync();
        Assert.Equal("409 SUPPLIER_NOT_MAPPED", (await Send(Purchasing(), Approve(other, NewKey(), (p.Id, "30.000", edited.ETag!)))).Summary);
        Assert.Equal("409 SUPPLIER_NOT_MAPPED", (await Send(Purchasing(), Approve(999999, NewKey(), (p.Id, "30.000", edited.ETag!)))).Summary);

        // SUPPLIER_INACTIVE: mapped but deactivated
        var got = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/suppliers/{p.Supplier}"));
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"/api/v1/suppliers/{p.Supplier}/deactivate", null, ifMatch: got.ETag))).Summary);
        Assert.Equal("409 SUPPLIER_INACTIVE", (await Send(Purchasing(), Approve(p.Supplier, NewKey(), (p.Id, "30.000", edited.ETag!)))).Summary);

        // INVALID_STATE_TRANSITION: a rejected request with its current version
        var rejected = await Send(Purchasing(), Request(HttpMethod.Post, $"{Requests}/{p.Id}/reject", new { reason = "no" }, ifMatch: edited.ETag));
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Purchasing(), Approve(p.Supplier, NewKey(), (p.Id, "30.000", rejected.ETag!)))).Summary);

        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId IN ({p.Supplier}, {other})"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task One_failing_line_rolls_the_whole_approval_back()
    {
        var good = await ReadyAsync();
        var bad = await ReadyAsync(good.Supplier);
        var unmapped = await NewSupplierAsync();
        await MapAsync(bad.Variant, unmapped); // the supplier of the order is no longer mapped to the second variant

        var reply = await Send(Purchasing(), Approve(good.Supplier, NewKey(), (good.Id, "30.000", good.ETag), (bad.Id, "30.000", bad.ETag)));

        Assert.Equal("409 SUPPLIER_NOT_MAPPED", reply.Summary);
        Assert.Equal(2, await CountAsync("ProcurementRequests", $"ProcurementRequestId IN ({good.Id}, {bad.Id}) AND Status = 'PENDING_APPROVAL'"));
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {good.Supplier}"));
        Assert.Equal(0, await CountAsync("ProcurementEvents", $"ProcurementRequestId IN ({good.Id}, {bad.Id}) AND EventType = 'CONVERTED_TO_PO'"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task The_mapping_is_rechecked_under_the_variant_lock_so_a_removed_mapping_cannot_be_ordered()
    {
        var p = await ReadyAsync();
        var supplierChosen = await Send(Purchasing(), Request(HttpMethod.Put, $"{Requests}/{p.Id}/supplier", new { supplierId = p.Supplier }, ifMatch: p.ETag));
        Assert.Equal("200", supplierChosen.Summary);
        var replacement = await NewSupplierAsync();
        await MapAsync(p.Variant, replacement); // replaces the list: the chosen supplier is not mapped any more

        var reply = await Send(Purchasing(), Approve(p.Supplier, NewKey(), (p.Id, "30.000", supplierChosen.ETag!)));

        Assert.Equal("409 SUPPLIER_NOT_MAPPED", reply.Summary);
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
    }

    // ---------- close ----------

    [Fact]
    public async Task Close_cancels_an_order_nothing_was_received_on_releases_the_incoming_and_asks_the_evaluator_again()
    {
        var (orderId, etag, p) = await OrderAsync();

        var closed = await Send(fx.Manager(), CloseOrder(orderId, etag, reason: "  Supplier cannot deliver  "));

        Assert.Equal("200", closed.Summary);
        var json = Json(closed);
        Assert.Equal(("CANCELLED", "Supplier cannot deliver"), (json.GetProperty("status").GetString(), json.GetProperty("closeReason").GetString()));
        Assert.NotEqual(etag, closed.ETag);
        Assert.Equal(closed.ETag, json.GetProperty("etag").GetString());
        var line = Assert.Single(json.GetProperty("lines").EnumerateArray());
        Assert.Equal(("30.000", "0.000"), (line.GetProperty("closedQuantity").GetString(), line.GetProperty("openQuantity").GetString()));
        Assert.Equal(JsonValueKind.String, json.GetProperty("closedAt").ValueKind);
        Assert.Equal(JsonValueKind.Object, json.GetProperty("closedBy").ValueKind);
        await AssertMatchesContractAsync("PurchaseOrder", closed);

        // the open quantity is no longer incoming: the warehouse rule created a new request triggered by the order
        var again = await ProcurementIdAsync(p.Variant);
        var next = Json(await GetRequestAsync(again));
        Assert.NotEqual(p.Id, again);
        Assert.Equal(("PO_CLOSE", orderId, "0.000"), (next.GetProperty("triggerType").GetString(), next.GetProperty("triggerReferenceId").GetInt64(), next.GetProperty("need").GetProperty("incoming").GetString()));
        Assert.Equal(closed.Body, (await GetOrderAsync(orderId)).Body);
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Close_replays_with_the_same_key_and_a_second_close_is_stale_or_an_invalid_state()
    {
        var (orderId, etag, _) = await OrderAsync();
        var key = NewKey();
        var first = await Send(fx.Manager(), CloseOrder(orderId, etag, key));

        var replay = await Send(fx.Manager(), CloseOrder(orderId, etag, key)); // the old ETag still replays
        var otherReason = await Send(fx.Manager(), CloseOrder(orderId, etag, key, "another reason"));
        var staleSecond = await Send(fx.Manager(), CloseOrder(orderId, etag));
        var finalSecond = await Send(fx.Manager(), CloseOrder(orderId, first.ETag));

        Assert.Equal((first.Body, first.ETag, "200"), (replay.Body, replay.ETag, replay.Summary));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", otherReason.Summary);
        Assert.Equal("409 STALE_VERSION", staleSecond.Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", finalSecond.Summary);
        Assert.Equal(1, await CountAsync("PurchaseOrders", $"PurchaseOrderId = {orderId} AND Status = 'CANCELLED'"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Close_error_matrix_404_428_400_415_and_the_reason_rules()
    {
        var (orderId, etag, _) = await OrderAsync();

        Assert.Equal("404 NOT_FOUND", (await Send(fx.Manager(), CloseOrder(999999999, etag))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(fx.Manager(), CloseOrder(999999999, null))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(fx.Manager(), CloseOrder(orderId, null))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(fx.Manager(), CloseOrder(orderId, etag, reason: "   "))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(fx.Manager(), CloseOrder(orderId, etag, reason: new string('x', 501)))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Orders}/{orderId}/close", new { reason = "x" }, ifMatch: etag))).Summary); // no key
        Assert.Equal("400 VALIDATION_FAILED", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Orders}/{orderId}/close", new { reason = "x", extra = 1 }, ifMatch: etag, key: NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(fx.Manager(), Request(HttpMethod.Post, $"{Orders}/0/close", new { reason = "x" }, ifMatch: etag, key: NewKey()))).Summary);
        var text = Request(HttpMethod.Post, $"{Orders}/{orderId}/close", ifMatch: etag, key: NewKey());
        text.Content = new StringContent("x", Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(fx.Manager(), text)).Summary);
        Assert.Equal(etag, (await GetOrderAsync(orderId)).ETag); // nothing changed
    }

    [Fact]
    public async Task Close_answers_404_and_428_without_waiting_and_waits_for_the_order_row_and_the_gates()
    {
        var (orderId, etag, p) = await OrderAsync();
        await using (await HeldLock.PurchaseOrderRowAsync(fx, orderId, Ct))
        {
            var missing = await Send(fx.Manager(), CloseOrder(orderId, null));
            var unknown = await Send(fx.Manager(), CloseOrder(999999999, null));
            Assert.Equal("428 PRECONDITION_REQUIRED", missing.Summary);
            Assert.Equal("404 NOT_FOUND", unknown.Summary);
            Assert.True(missing.Elapsed < TimeSpan.FromSeconds(2) && unknown.Elapsed < TimeSpan.FromSeconds(2), $"waited {missing.Elapsed} / {unknown.Elapsed}");
        }

        Task<Reply> pending;
        await using (await HeldLock.WarehouseBalanceAsync(fx, p.Variant, Ct))
        {
            pending = Send(fx.Manager(), CloseOrder(orderId, etag));
            await Task.Delay(700, Ct);
            Assert.False(pending.IsCompleted, "the close must queue behind W(v) (rule G)");
        }

        Assert.Equal("200", (await pending).Summary);
    }

    [Fact]
    public async Task Parallel_closes_with_one_version_succeed_once_and_with_one_key_replay()
    {
        var (a, etagA, _) = await OrderAsync();
        var (b, etagB, _) = await OrderAsync();
        var key = NewKey();

        var distinct = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), CloseOrder(a, etagA)))));
        var same = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), CloseOrder(b, etagB, key)))));

        Assert.Single(distinct, r => r.Summary == "200");
        Assert.Equal(9, distinct.Count(r => r.Summary == "409 STALE_VERSION"));
        Assert.All(same, r => Assert.True(r.Summary is "200" or "503 SERVICE_BUSY", r.Summary));
        Assert.Single(same.Where(r => r.Summary == "200").Select(r => r.Body).Distinct());
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_close_and_baskets_on_the_same_variant_do_not_deadlock()
    {
        var (orderId, etag, p) = await OrderAsync();
        var calls = new List<Func<Task<Reply>>> { () => Send(fx.Manager(), CloseOrder(orderId, etag)) };
        for (var i = 0; i < 4; i++) calls.Add(() => Send(fx.Manager(), Basket((p.Variant, "1.000"))));

        var replies = await RunTogether(calls);

        Assert.Equal("200", replies[0].Summary);
        Assert.All(replies.Skip(1), r => Assert.True(r.Summary is "201" or "409 INSUFFICIENT_STOCK", r.Summary));
        await AssertIntegrityAsync();
    }

    // ---------- list and get ----------

    [Fact]
    public async Task List_filters_by_repeatable_status_and_supplier_sorts_pages_and_rejects_bad_parameters()
    {
        var (first, firstTag, p1) = await OrderAsync();
        var (second, _, p2) = await OrderAsync();
        Assert.Equal("200", (await Send(fx.Manager(), CloseOrder(first, firstTag))).Summary);

        var all = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?supplierId={p1.Supplier}")));
        var submitted = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?status=SUBMITTED&supplierId={p2.Supplier}")));
        var either = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?status=SUBMITTED&status=CANCELLED&sort=-purchaseOrderId&pageSize=100")));
        var paged = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?pageSize=1&page=2&sort=-purchaseOrderId")));

        Assert.Equal([first], all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("purchaseOrderId").GetInt64()));
        Assert.Equal([second], submitted.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("purchaseOrderId").GetInt64()));
        var ids = either.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("purchaseOrderId").GetInt64()).ToList();
        Assert.Equal(ids.OrderDescending(), ids); // newest first on a page of 100: both orders of this test are the newest, whatever ran before in the shared database
        Assert.Contains(first, ids);
        Assert.Contains(second, ids);
        Assert.Equal(1, paged.GetProperty("items").GetArrayLength());
        Assert.Equal(1, Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?supplierId={p2.Supplier}"))).GetProperty("items")[0].GetProperty("lineCount").GetInt32());
        await AssertMatchesContractAsync("PurchaseOrderPage", await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?supplierId={p1.Supplier}")));

        foreach (var query in new[] { "status=nope", "status=", "sort=bogus", "page=0", "pageSize=101", "supplierId=0", "supplierId=abc" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?{query}"))).Summary);
        }

        var item = all.GetProperty("items")[0];
        Assert.Equal(("CANCELLED", JsonValueKind.String), (item.GetProperty("status").GetString(), item.GetProperty("closedAt").ValueKind));
        Assert.Equal((await GetOrderAsync(first)).ETag, item.GetProperty("etag").GetString()); // the list ETag is the one close needs
    }

    [Fact]
    public async Task Get_returns_404_for_an_unknown_id_400_for_a_malformed_one_and_the_procurement_list_carries_the_etag()
    {
        var p = await ReadyAsync();

        Assert.Equal("404 NOT_FOUND", (await GetOrderAsync(999999999)).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}/abc"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}/0"))).Summary);

        var list = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?variantId={p.Variant}")));
        Assert.Equal(p.ETag, list.GetProperty("items")[0].GetProperty("etag").GetString());
        await AssertMatchesContractAsync("ProcurementRequestPage", await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?variantId={p.Variant}")));
    }

    // ---------- shipment (S5a, contract 0.5.16) ----------

    private static HttpRequestMessage Ship(long id, string? ifMatch, object body) => Request(HttpMethod.Put, $"{Orders}/{id}/shipment", body, ifMatch: ifMatch);

    private static string Day(int offset) => DateTime.UtcNow.AddHours(3).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Shipment_edit_sets_status_and_date_changes_the_etag_moves_no_stock_and_shows_in_get_and_list()
    {
        var (orderId, etag, p) = await OrderAsync();
        var created = Json(await GetOrderAsync(orderId));
        Assert.Equal(("AWAITING_SHIPMENT", JsonValueKind.Null), (created.GetProperty("shipmentStatus").GetString(), created.GetProperty("expectedDeliveryDate").ValueKind));
        var movements = await StockScenario.MovementCountAsync(fx, [p.Variant]);
        var date = Day(10);

        var set = await Send(Purchasing(), Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = date }));

        Assert.Equal("200", set.Summary);
        Assert.NotEqual(etag, set.ETag);
        var json = Json(set);
        Assert.Equal(("IN_TRANSIT", date, "SUBMITTED", set.ETag), (json.GetProperty("shipmentStatus").GetString(), json.GetProperty("expectedDeliveryDate").GetString(),
            json.GetProperty("status").GetString(), json.GetProperty("etag").GetString()));
        await AssertMatchesContractAsync("PurchaseOrder", set);
        var got = await GetOrderAsync(orderId);
        Assert.Equal((set.Body, set.ETag), (got.Body, got.ETag));
        var listed = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?supplierId={p.Supplier}"))).GetProperty("items")[0];
        Assert.Equal(("IN_TRANSIT", date, set.ETag), (listed.GetProperty("shipmentStatus").GetString(), listed.GetProperty("expectedDeliveryDate").GetString(), listed.GetProperty("etag").GetString()));
        await AssertMatchesContractAsync("PurchaseOrderPage", await Send(Purchasing(), Request(HttpMethod.Get, $"{Orders}?supplierId={p.Supplier}")));
        Assert.Equal(movements, await StockScenario.MovementCountAsync(fx, [p.Variant])); // no stock effect

        // a repeat with the identical values still changes the ETag; a missing date clears it; the old ETag is stale
        var again = await Send(Purchasing(), Ship(orderId, set.ETag, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = date }));
        Assert.Equal("200", again.Summary);
        Assert.NotEqual(set.ETag, again.ETag);
        var cleared = await Send(Purchasing(), Ship(orderId, again.ETag, new { shipmentStatus = "AWAITING_SHIPMENT" }));
        Assert.Equal(("200", "AWAITING_SHIPMENT", JsonValueKind.Null), (cleared.Summary, Json(cleared).GetProperty("shipmentStatus").GetString(), Json(cleared).GetProperty("expectedDeliveryDate").ValueKind));
        Assert.Equal("409 STALE_VERSION", (await Send(Purchasing(), Ship(orderId, set.ETag, new { shipmentStatus = "IN_TRANSIT" }))).Summary);
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Shipment_edit_is_allowed_on_a_partially_received_order_and_null_or_missing_date_clears_it()
    {
        var (orderId, _, _) = await OrderAsync();
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE PurchaseOrders SET Status = 'PARTIALLY_RECEIVED' WHERE PurchaseOrderId = {orderId}");
        var etag = (await GetOrderAsync(orderId)).ETag;
        var date = Day(5);

        var set = await Send(Purchasing(), Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = date }));
        Assert.Equal("200", set.Summary);
        Assert.Equal(("PARTIALLY_RECEIVED", "IN_TRANSIT", date), (Json(set).GetProperty("status").GetString(), Json(set).GetProperty("shipmentStatus").GetString(), Json(set).GetProperty("expectedDeliveryDate").GetString()));

        var nulled = await Send(Purchasing(), Ship(orderId, set.ETag, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = (string?)null }));
        Assert.Equal(("200", "IN_TRANSIT", JsonValueKind.Null), (nulled.Summary, Json(nulled).GetProperty("shipmentStatus").GetString(), Json(nulled).GetProperty("expectedDeliveryDate").ValueKind));

        var again = await Send(Purchasing(), Ship(orderId, nulled.ETag, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = date }));
        var missing = await Send(Purchasing(), Ship(orderId, again.ETag, new { shipmentStatus = "IN_TRANSIT" }));
        Assert.Equal(("200", JsonValueKind.Null), (missing.Summary, Json(missing).GetProperty("expectedDeliveryDate").ValueKind));
    }

    [Fact]
    public async Task Shipment_edit_error_matrix_and_final_orders()
    {
        var (orderId, etag, _) = await OrderAsync();
        var ok = new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = Day(1) };

        Assert.Equal("404 NOT_FOUND", (await Send(Purchasing(), Ship(999999999, etag, ok))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(Purchasing(), Ship(999999999, null, ok))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(Purchasing(), Ship(orderId, null, ok))).Summary);
        foreach (var bad in new object[]
        {
            new { expectedDeliveryDate = Day(1) }, new { shipmentStatus = "DELIVERED" }, new { shipmentStatus = "in_transit" }, new { shipmentStatus = 5 },
            new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = "2026-13-40" }, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = Day(400) },
            new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = Day(-400) }, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = 20261201 },
            new { shipmentStatus = "IN_TRANSIT", extra = 1 },
        })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Ship(orderId, etag, bad))).Summary);
        }

        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Ship(0, etag, ok))).Summary);
        var text = Ship(orderId, etag, ok);
        text.Content = new StringContent("x", Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(Purchasing(), text)).Summary);
        Assert.Equal(etag, (await GetOrderAsync(orderId)).ETag); // nothing changed

        var closed = await Send(fx.Manager(), CloseOrder(orderId, etag));
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Purchasing(), Ship(orderId, closed.ETag, ok))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(Purchasing(), Ship(orderId, etag, ok))).Summary); // stale wins over the final state
        Assert.Equal("AWAITING_SHIPMENT", Json(await GetOrderAsync(orderId)).GetProperty("shipmentStatus").GetString());
    }

    [Fact]
    public async Task Parallel_shipment_edits_with_one_version_succeed_once()
    {
        var (orderId, etag, _) = await OrderAsync();

        var replies = await RunTogether(Enumerable.Range(0, 8).Select(i => (Func<Task<Reply>>)(() =>
            Send(Purchasing(), Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT", expectedDeliveryDate = Day(i + 1) })))));

        Assert.Single(replies, r => r.Summary == "200");
        Assert.All(replies.Where(r => r.Summary != "200"), r => Assert.True(r.Summary is "409 STALE_VERSION" or "503 SERVICE_BUSY", r.Summary));
        var final = Json(await GetOrderAsync(orderId));
        Assert.Equal(Json(replies.Single(r => r.Summary == "200")).GetProperty("expectedDeliveryDate").GetString(), final.GetProperty("expectedDeliveryDate").GetString());
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Shipment_edit_answers_428_without_waiting_for_the_order_row()
    {
        var (orderId, etag, _) = await OrderAsync();
        var body = new { shipmentStatus = "IN_TRANSIT" };
        await using (await HeldLock.PurchaseOrderRowAsync(fx, orderId, Ct))
        {
            var missing = await Send(Purchasing(), Ship(orderId, null, body));
            Assert.Equal("428 PRECONDITION_REQUIRED", missing.Summary);
            Assert.True(missing.Elapsed < TimeSpan.FromSeconds(2), $"waited {missing.Elapsed}");
        }
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Shelf")]
    public async Task Shipment_edit_is_forbidden_for_Sales_Warehouse_and_Shelf(string role)
    {
        var (orderId, etag, _) = await OrderAsync();

        Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT" }))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT" }))).Summary);
        Assert.Equal(etag, (await GetOrderAsync(orderId)).ETag);
    }

    [Fact]
    public async Task Shipment_edit_is_allowed_for_Manager_and_needs_the_xsrf_header_on_the_cookie_channel()
    {
        var (orderId, etag, _) = await OrderAsync();
        var manager = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(manager.Client, Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT" }))).Summary);
        var request = Ship(orderId, etag, new { shipmentStatus = "IN_TRANSIT" });
        request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", manager.Xsrf);
        Assert.Equal("200", (await Send(manager.Client, request)).Summary);
        Assert.Equal("200", (await Send(fx.Manager(), Ship(orderId, (await GetOrderAsync(orderId)).ETag, new { shipmentStatus = "AWAITING_SHIPMENT" }))).Summary);
    }

    // ---------- authorization ----------

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Shelf")]
    public async Task Every_role_reads_but_Sales_Warehouse_and_Shelf_can_neither_approve_nor_close(string role)
    {
        var (orderId, etag, _) = await OrderAsync();
        var p = await ReadyAsync();
        var client = fx.ClientWithBearer(role);

        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, Orders))).Summary);
        Assert.Equal("200", (await GetOrderAsync(orderId, client)).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Approve(p))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, CloseOrder(orderId, etag))).Summary);
        Assert.Equal(1, await CountAsync("ProcurementRequests", $"ProcurementRequestId = {p.Id} AND Status = 'PENDING_APPROVAL'"));
    }

    [Fact]
    public async Task Purchasing_approves_but_only_the_Manager_closes_and_anonymous_callers_get_401()
    {
        var (orderId, etag, _) = await OrderAsync();
        var p = await ReadyAsync();

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Approve(p))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, Orders))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(Purchasing(), CloseOrder(orderId, etag))).Summary);
        Assert.Equal("201", (await Send(fx.Manager(), Approve(p))).Summary);
        Assert.Equal("200", (await Send(fx.Manager(), CloseOrder(orderId, etag))).Summary);
    }

    [Fact]
    public async Task The_two_writes_on_the_cookie_channel_need_the_xsrf_header()
    {
        var (orderId, etag, _) = await OrderAsync();
        var p = await ReadyAsync();
        var purchasing = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Purchasing]));
        var manager = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(purchasing.Client, Approve(p))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(manager.Client, CloseOrder(orderId, etag))).Summary);
        Assert.Equal(1, await CountAsync("ProcurementRequests", $"ProcurementRequestId = {p.Id} AND Status = 'PENDING_APPROVAL'"));

        var approve = Approve(p);
        approve.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", purchasing.Xsrf);
        Assert.Equal("201", (await Send(purchasing.Client, approve)).Summary);
        var close = CloseOrder(orderId, etag);
        close.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", manager.Xsrf);
        Assert.Equal("200", (await Send(manager.Client, close)).Summary);
    }

    // ---------- ADR-019, check order, fault injection ----------

    [Fact]
    public async Task An_inactive_variant_takes_no_new_order_line_and_the_open_request_stays_for_review()
    {
        var a = await ReadyAsync();
        var b = await ReadyAsync(a.Supplier);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId IN ({a.Variant}, {b.Variant})");

        var reply = await Send(Purchasing(), Approve(a.Supplier, NewKey(), (b.Id, "30.000", b.ETag), (a.Id, "30.000", a.ETag)));

        Assert.Equal("409 VARIANT_INACTIVE", reply.Summary);
        Assert.Contains($"Variant {Math.Min(a.Variant, b.Variant)} ", Json(reply).GetProperty("detail").GetString());
        Assert.Equal(2, await CountAsync("ProcurementRequests", $"ProcurementRequestId IN ({a.Id}, {b.Id}) AND Status = 'PENDING_APPROVAL'"));
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {a.Supplier}"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Supplier_not_mapped_on_a_later_line_beats_supplier_inactive_on_an_earlier_one()
    {
        var a = await ReadyAsync();
        var b = await ReadyAsync(); // another supplier is mapped to b: the order's supplier is not mapped there
        var got = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/suppliers/{a.Supplier}"));
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"/api/v1/suppliers/{a.Supplier}/deactivate", null, ifMatch: got.ETag))).Summary);

        var reply = await Send(Purchasing(), Approve(a.Supplier, NewKey(), (a.Id, "30.000", a.ETag), (b.Id, "30.000", b.ETag)));

        Assert.Equal("409 SUPPLIER_NOT_MAPPED", reply.Summary);
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {a.Supplier}"));
    }

    private sealed class PurchaseOrderResponseFails(IStoredResponseFactory inner) : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => inner.ForPostedOpeningBalance(document);

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => inner.ForSale(sale, statusCode);

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => inner.ForStockCount(count, statusCode);

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => inner.ForReplenishment(request, statusCode);

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => inner.ForReplenishmentShipment(shipment, statusCode);

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) =>
            throw new InvalidOperationException("injected failure in IStoredResponseFactory.ForPurchaseOrder"); // after every write of the transaction
    }

    private sealed class EvaluatorFailsAfterRun(IStockThresholdEvaluator inner) : IStockThresholdEvaluator
    {
        public async Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            await inner.EvaluateAsync(variantIds, trigger, cancellationToken); // the new procurement request is written, then the failure
            throw new InvalidOperationException("injected failure after IStockThresholdEvaluator.EvaluateAsync");
        }
    }

    [Fact]
    public async Task A_fault_after_the_order_and_the_conversions_were_written_rolls_the_whole_approval_back()
    {
        var p = await ReadyAsync();
        var key = NewKey();
        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddSingleton<IStoredResponseFactory>(sp => new PurchaseOrderResponseFails(sp.GetRequiredService<StoredResponseFactory>())),
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Purchasing));

        var reply = await Send(broken, Approve(p, key));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.DoesNotContain("injected", reply.Body);
        Assert.Equal(0, await CountAsync("PurchaseOrders", $"SupplierId = {p.Supplier}"));
        Assert.Equal(0, await CountAsync("PurchaseOrderLines", $"ProcurementRequestId = {p.Id}"));
        Assert.Equal(1, await CountAsync("ProcurementRequests", $"ProcurementRequestId = {p.Id} AND Status = 'PENDING_APPROVAL'"));
        Assert.Equal(0, await CountAsync("ProcurementEvents", $"ProcurementRequestId = {p.Id} AND EventType = 'CONVERTED_TO_PO'"));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        await AssertIntegrityAsync();

        var retry = await Send(Purchasing(), Approve(p, key)); // the same key on a healthy host works: nothing stayed behind
        Assert.Equal("201", retry.Summary);
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_fault_after_the_close_saved_and_the_evaluator_ran_rolls_the_close_and_the_new_request_back()
    {
        var (orderId, etag, p) = await OrderAsync();
        var key = NewKey();
        var requestsBefore = await CountAsync("ProcurementRequests", $"VariantId = {p.Variant}");
        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddScoped<IStockThresholdEvaluator>(sp => new EvaluatorFailsAfterRun(ActivatorUtilities.CreateInstance<StockThresholdEvaluator>(sp))),
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Manager));

        var reply = await Send(broken, CloseOrder(orderId, etag, key));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.Equal(1, await CountAsync("PurchaseOrders", $"PurchaseOrderId = {orderId} AND Status = 'SUBMITTED' AND ClosedAt IS NULL"));
        Assert.Equal(0, await CountAsync("PurchaseOrderLines", $"PurchaseOrderId = {orderId} AND ClosedQuantity <> 0"));
        Assert.Equal(requestsBefore, await CountAsync("ProcurementRequests", $"VariantId = {p.Variant}"));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(etag, (await GetOrderAsync(orderId)).ETag);
        await AssertIntegrityAsync();

        Assert.Equal("200", (await Send(fx.Manager(), CloseOrder(orderId, etag, key))).Summary); // retry with the same key and ETag
        await AssertIntegrityAsync();
    }
}
