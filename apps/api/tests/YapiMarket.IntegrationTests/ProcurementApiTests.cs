using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-050 slice S2 (ERP-008, contract 0.5.13): real HTTP requests against the real pipeline, handlers, the two-rule evaluator, EfTransactionRunner, ledger and LocalDB (RCSI),
/// including the parallel scenarios. Procurement requests are created ONLY by the warehouse rule inside the transaction of the change that causes them. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class ProcurementApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Requests = "/api/v1/procurement-requests";
    private const string ShelfRequests = "/api/v1/replenishment-requests";
    private const string Sales = "/api/v1/sales";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "proc-" + Guid.NewGuid();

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

    /// <summary>Stock through a real opening balance (the ledger stays reconcilable). The opening itself is evaluated, so set the policy AFTER it unless the test wants that evaluation.</summary>
    private async Task StockAsync(int variantId, string shelf, string warehouse = "0.000")
    {
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(fx.Manager(), lines.ToArray());
        var posted = await fx.Manager().SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
    }

    /// <summary>Sets the stock policy with raw SQL (no evaluation), so tests control exactly which event triggers.</summary>
    private Task PolicyAsync(int variantId, decimal? shelfMinimum = null, decimal? shelfQuantity = null, decimal? warehouseMinimum = null, decimal? target = null) =>
        StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = {Sql(shelfMinimum)}, ShelfRequestQuantity = {Sql(shelfQuantity)}, WarehouseMinimum = {Sql(warehouseMinimum)}, TargetStock = {Sql(target)} WHERE VariantId = {variantId}");

    private Task<int> ScalarCountAsync(string table, string where) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM {table} WHERE {where}");

    private Task<int> PendingAsync(int variantId) => ScalarCountAsync("ProcurementRequests", $"VariantId = {variantId} AND Status = 'PENDING_APPROVAL'");

    private Task<int> ProcurementCountAsync(int variantId) => ScalarCountAsync("ProcurementRequests", $"VariantId = {variantId}");

    private Task<int> OpenShelfCountAsync(int variantId) => ScalarCountAsync("ReplenishmentRequests", $"VariantId = {variantId} AND IsOpen = 1");

    private Task<long> ProcurementIdAsync(int variantId, string where = "Status = 'PENDING_APPROVAL'") =>
        StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ProcurementRequestId FROM ProcurementRequests WHERE VariantId = {variantId} AND {where} ORDER BY ProcurementRequestId DESC");

    private Task<long> ShelfRequestIdAsync(int variantId) =>
        StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT TOP 1 ReplenishmentRequestId FROM ReplenishmentRequests WHERE VariantId = {variantId} AND IsOpen = 1 ORDER BY ReplenishmentRequestId DESC");

    private static HttpRequestMessage CreateSale(int variantId, string quantity, string? key = null) =>
        Request(HttpMethod.Post, Sales, new { lines = new[] { new { variantId, quantity } } }, key: key ?? NewKey());

    private static HttpRequestMessage CreateSale(params (int Variant, string Qty)[] lines) =>
        Request(HttpMethod.Post, Sales, new { lines = lines.Select(l => new { variantId = l.Variant, quantity = l.Qty }).ToArray() }, key: NewKey());

    private async Task<long> SellAsync(int variantId, string quantity)
    {
        var reply = await Send(fx.Manager(), CreateSale(variantId, quantity));
        Assert.Equal("201", reply.Summary);
        return Json(reply).GetProperty("saleId").GetInt64();
    }

    private Task<Reply> GetAsync(long id) => Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}/{id}"));

    private static HttpRequestMessage EditQuantity(long id, string? ifMatch, string quantity) =>
        Request(HttpMethod.Put, $"{Requests}/{id}/quantity", new { quantity }, ifMatch: ifMatch);

    private static HttpRequestMessage ChooseSupplier(long id, string? ifMatch, int? supplierId) =>
        Request(HttpMethod.Put, $"{Requests}/{id}/supplier", new { supplierId }, ifMatch: ifMatch);

    private static HttpRequestMessage Reject(long id, string? ifMatch, string reason = "Ordered by phone") =>
        Request(HttpMethod.Post, $"{Requests}/{id}/reject", new { reason }, ifMatch: ifMatch);

    private static async Task AssertMatchesContractAsync(string schema, Reply reply)
    {
        var errors = await SchemaCheck.ValidateAsync(schema, reply.Body);
        Assert.True(errors.Count == 0, schema + ": " + string.Join("; ", errors));
    }

    /// <summary>The invariants that must hold after every scenario: the ledger reconciles, reservations add up, Incoming and receipts are consistent (empty tables in S2).</summary>
    private async Task AssertIntegrityAsync()
    {
        await using (var db = fx.Db.CreateContext())
        {
            Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(db));
            Assert.Empty(await StockIntegrityChecks.FindPurchaseReceivedMismatchesAsync(db));
            Assert.Empty(await StockIntegrityChecks.FindClosedOrdersWithOpenQuantityAsync(db));
        }

        Assert.Equal(0, await ScalarCountAsync("ProcurementRequests", "Quantity <= 0"));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            "SELECT COUNT(*) FROM (SELECT VariantId FROM ProcurementRequests WHERE Status = 'PENDING_APPROVAL' GROUP BY VariantId HAVING COUNT(*) > 1) d"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    /// <summary>F05: shelf 6, shelf minimum 5, shelf request 10; warehouse 10, minimum 10, target 30. One sale of 1 makes both rules fire.</summary>
    private async Task<int> F05VariantAsync(bool fractional = false, decimal target = 30m)
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, "6.000", "10.000");
        await PolicyAsync(v, 5m, 10m, 10m, target);
        return v;
    }

    /// <summary>A PENDING_APPROVAL request for a fresh variant made by a real sale (F05 numbers). Returns (variant, procurement id, ETag).</summary>
    private async Task<(int Variant, long Id, string ETag)> PendingRequestAsync(bool fractional = false)
    {
        var v = await F05VariantAsync(fractional);
        await SellAsync(v, "1.000");
        var id = await ProcurementIdAsync(v);
        return (v, id, (await GetAsync(id)).ETag!);
    }

    private async Task<int> NewSupplierAsync()
    {
        var created = await Send(fx.Manager(), Request(HttpMethod.Post, "/api/v1/suppliers",
            new { code = "T-" + Guid.NewGuid().ToString("N")[..12], name = "Tedarikci", contactName = (string?)null, phone = (string?)null, email = (string?)null, address = (string?)null }));
        Assert.Equal("201", created.Summary);
        return Json(created).GetProperty("supplierId").GetInt32();
    }

    private async Task MapAsync(int variantId, params (int Id, bool IsDefault)[] items)
    {
        var list = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{variantId}/suppliers"));
        var put = await Send(fx.Manager(), Request(HttpMethod.Put, $"/api/v1/variants/{variantId}/suppliers",
            new { suppliers = items.Select(i => new { supplierId = i.Id, isDefault = i.IsDefault }).ToArray() }, ifMatch: list.ETag));
        Assert.Equal("200", put.Summary);
    }

    private async Task DeactivateSupplierAsync(int supplierId)
    {
        var got = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/suppliers/{supplierId}"));
        Assert.Equal("200", (await Send(fx.Manager(), Request(HttpMethod.Post, $"/api/v1/suppliers/{supplierId}/deactivate", null, ifMatch: got.ETag))).Summary);
    }

    // ---------- the warehouse rule: when a request is created ----------

    [Fact]
    public async Task F05_a_sale_creates_the_shelf_request_and_one_procurement_request_of_30_and_a_shelf_edit_to_4_moves_the_suggestion_to_24()
    {
        var v = await F05VariantAsync();

        var saleId = await SellAsync(v, "1.000"); // shelf 5 <= 5 and warehouse 10 <= 10

        Assert.Equal(1, await OpenShelfCountAsync(v));
        Assert.Equal(1, await PendingAsync(v));
        var id = await ProcurementIdAsync(v);
        var first = await GetAsync(id);
        var json = Json(first);
        Assert.Equal(("PENDING_APPROVAL", "30.000", "30.000", "SALE", saleId), (json.GetProperty("status").GetString(), json.GetProperty("quantity").GetString(),
            json.GetProperty("suggestedQuantity").GetString(), json.GetProperty("triggerType").GetString(), json.GetProperty("triggerReferenceId").GetInt64()));
        Assert.Equal(("0.000", "10.000"), (json.GetProperty("projectedAtTrigger").GetString(), json.GetProperty("minimumAtTrigger").GetString()));
        var need = json.GetProperty("need");
        Assert.Equal(("10.000", "0.000", "10.000", "0.000", "0.000", "10.000", "30.000"),
            (need.GetProperty("onHand").GetString(), need.GetProperty("reserved").GetString(), need.GetProperty("committed").GetString(), need.GetProperty("incoming").GetString(),
                need.GetProperty("projected").GetString(), need.GetProperty("warehouseMinimum").GetString(), need.GetProperty("targetStock").GetString()));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("supplier").ValueKind);
        var created = Assert.Single(json.GetProperty("events").EnumerateArray());
        Assert.Equal(("CREATED", JsonValueKind.Null, "30.000"), (created.GetProperty("type").GetString(), created.GetProperty("actor").ValueKind, created.GetProperty("newQuantity").GetString()));

        // the shelf staff lowers the shelf request from 10 to 4: the commitment shrinks, the stored quantity stays 30, only the derived suggestion moves
        var shelf = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{ShelfRequests}/{await ShelfRequestIdAsync(v)}"));
        var edited = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Put, $"{ShelfRequests}/{await ShelfRequestIdAsync(v)}/quantity", new { quantity = "4.000" }, ifMatch: shelf.ETag));
        Assert.Equal("200", edited.Summary);

        var after = await GetAsync(id);
        var next = Json(after);
        Assert.Equal(("30.000", "24.000", "4.000", "6.000"), (next.GetProperty("quantity").GetString(), next.GetProperty("suggestedQuantity").GetString(),
            next.GetProperty("need").GetProperty("committed").GetString(), next.GetProperty("need").GetProperty("projected").GetString()));
        Assert.Equal(first.ETag, after.ETag); // derived values never change the version
        Assert.Equal(1, await PendingAsync(v)); // still one request, no second one from the edit
        Assert.Single(next.GetProperty("events").EnumerateArray());
        await AssertMatchesContractAsync("ProcurementRequest", first);
        await AssertIntegrityAsync();
    }

    [Theory]
    [InlineData("10.000", 1)] // exactly the minimum creates
    [InlineData("9.999", 1)]
    [InlineData("10.001", 0)] // minimum + 0.001 does not
    public async Task The_boundary_is_inclusive_minimum_plus_one_thousandth_does_not_create(string warehouse, int expected)
    {
        var v = (await fx.NewVariantsAsync(1, fractional: true))[0];
        await StockAsync(v, "5.000", warehouse);
        await PolicyAsync(v, warehouseMinimum: 10m, target: 30m);

        await SellAsync(v, "1.000"); // any stock event of the variant evaluates the warehouse rule

        Assert.Equal(expected, await PendingAsync(v));
        await AssertIntegrityAsync();
    }

    [Theory]
    [InlineData("complete policy, active", 10, 30, true, 1)] // control: this one creates
    [InlineData("target - projected = 0", 10, 10, true, 0)]
    [InlineData("target below projected", 10, 5, true, 0)]
    [InlineData("no warehouse minimum", null, 30, true, 0)]
    [InlineData("no target stock", 10, null, true, 0)]
    [InlineData("inactive variant", 10, 30, false, 0)]
    public async Task No_request_without_a_complete_policy_an_active_variant_and_a_need_above_zero(string name, int? minimum, int? target, bool active, int expected)
    {
        Assert.NotEmpty(name);
        var v = (await fx.NewVariantsAsync(1))[0];
        await PolicyAsync(v, warehouseMinimum: minimum, target: target);
        if (!active) await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v}");

        await StockAsync(v, "0.000", "10.000"); // the opening of an (even inactive) variant is evaluated

        Assert.Equal(expected, await PendingAsync(v));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_second_event_does_not_create_a_second_request_and_a_policy_save_and_activation_evaluate_the_warehouse_too()
    {
        var v = await F05VariantAsync();
        await SellAsync(v, "1.000");
        await SellAsync(v, "1.000");
        Assert.Equal(1, await PendingAsync(v));
        Assert.Equal(1, await ScalarCountAsync("ProcurementEvents", $"ProcurementRequestId = {await ProcurementIdAsync(v)}"));

        // a variant whose policy is saved through the endpoint gets its request from the POLICY_CHANGE evaluation
        var other = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(other, "0.000", "10.000");
        var current = await Send(fx.Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{other}"));
        var saved = await Send(fx.Manager(), Request(HttpMethod.Put, $"/api/v1/variants/{other}/stock-policy",
            new { shelfMinimum = (string?)null, shelfRequestQuantity = (string?)null, warehouseMinimum = "10.000", targetStock = "30.000" }, ifMatch: current.ETag));
        Assert.Equal("200", saved.Summary);

        var created = Json(await GetAsync(await ProcurementIdAsync(other)));
        Assert.Equal(("POLICY_CHANGE", JsonValueKind.Null, "20.000"), (created.GetProperty("triggerType").GetString(), created.GetProperty("triggerReferenceId").ValueKind, created.GetProperty("quantity").GetString()));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_projected_stock_below_zero_is_shown_signed_and_adds_to_the_need()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(v, "6.000", "5.000");
        await PolicyAsync(v, 5m, 12m, 10m, 30m); // shelf request of 12 against 5 in the warehouse: projected -7

        await SellAsync(v, "1.000");

        var json = Json(await GetAsync(await ProcurementIdAsync(v)));
        Assert.Equal(("37.000", "-7.000", "-7.000"), (json.GetProperty("quantity").GetString(), json.GetProperty("projectedAtTrigger").GetString(), json.GetProperty("need").GetProperty("projected").GetString()));
        await AssertMatchesContractAsync("ProcurementRequest", await GetAsync(await ProcurementIdAsync(v)));
    }

    [Fact]
    public async Task The_active_default_supplier_is_preselected_and_an_inactive_one_is_not()
    {
        var supplier = await NewSupplierAsync();
        var gone = await NewSupplierAsync();
        var withDefault = (await fx.NewVariantsAsync(1))[0];
        var withInactive = (await fx.NewVariantsAsync(1))[0];
        await MapAsync(withDefault, (supplier, true));
        await MapAsync(withInactive, (gone, true));
        await DeactivateSupplierAsync(gone);
        foreach (var v in new[] { withDefault, withInactive })
        {
            await PolicyAsync(v, warehouseMinimum: 10m, target: 30m);
            await StockAsync(v, "0.000", "10.000");
        }

        var chosen = Json(await GetAsync(await ProcurementIdAsync(withDefault)));
        var none = Json(await GetAsync(await ProcurementIdAsync(withInactive)));

        Assert.Equal(supplier, chosen.GetProperty("supplier").GetProperty("supplierId").GetInt32());
        Assert.Equal(JsonValueKind.Null, none.GetProperty("supplier").ValueKind);
        Assert.Single(chosen.GetProperty("events").EnumerateArray()); // the preselection is not an event
    }

    [Fact]
    public async Task A_real_shelf_quantity_edit_runs_the_warehouse_rule_and_an_unchanged_one_does_not()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(v, "6.000", "20.000");
        await PolicyAsync(v, 5m, 5m, 10m, 30m);
        await SellAsync(v, "1.000"); // shelf request of 5: projected 15 > 10, no procurement request yet
        Assert.Equal(0, await PendingAsync(v));
        var shelfId = await ShelfRequestIdAsync(v);
        var shelf = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{ShelfRequests}/{shelfId}"));

        var same = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Put, $"{ShelfRequests}/{shelfId}/quantity", new { quantity = "5.000" }, ifMatch: shelf.ETag));
        Assert.Equal("200", same.Summary);
        Assert.Equal(0, await PendingAsync(v));

        var edit = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Put, $"{ShelfRequests}/{shelfId}/quantity", new { quantity = "15.000" }, ifMatch: same.ETag));
        Assert.Equal("200", edit.Summary); // commitment 15: projected 5 <= 10

        var json = Json(await GetAsync(await ProcurementIdAsync(v)));
        Assert.Equal(("REPLENISHMENT_EDIT", shelfId, "25.000"), (json.GetProperty("triggerType").GetString(), json.GetProperty("triggerReferenceId").GetInt64(), json.GetProperty("quantity").GetString()));
        Assert.Equal("200", (await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{ShelfRequests}/{shelfId}"))).Summary);
        await AssertIntegrityAsync();
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Ten_parallel_sales_create_exactly_one_shelf_request_and_one_procurement_request()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await StockAsync(v, "10.000", "10.000");
        await PolicyAsync(v, 9m, 5m, 10m, 30m);

        var replies = await RunTogether(Enumerable.Range(0, 10).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), CreateSale(v, "1.000")))));

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "201", "503 SERVICE_BUSY" }));
        Assert.Contains(replies, r => r.Summary == "201");
        Assert.Equal((1, 1), (await OpenShelfCountAsync(v), await PendingAsync(v)));
        Assert.Equal(1, await ProcurementCountAsync(v));
        Assert.Equal(1, await ScalarCountAsync("ProcurementEvents", $"ProcurementRequestId = {await ProcurementIdAsync(v)}"));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Opposite_basket_orders_do_not_deadlock_and_make_one_procurement_request_per_variant()
    {
        var v = await fx.NewVariantsAsync(2);
        foreach (var id in v)
        {
            await StockAsync(id, "40.000", "10.000");
            await PolicyAsync(id, 100m, 10m, 10m, 30m); // both rules fire on the first sale
        }

        var calls = Enumerable.Range(0, 8).SelectMany(_ => new[]
        {
            (Func<Task<Reply>>)(() => Send(fx.Manager(), CreateSale((v[0], "1.000"), (v[1], "1.000")))),
            () => Send(fx.Manager(), CreateSale((v[1], "1.000"), (v[0], "1.000"))),
        });
        var replies = await RunTogether(calls);

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "201", "503 SERVICE_BUSY" }));
        Assert.Contains(replies, r => r.Summary == "201");
        foreach (var id in v)
        {
            Assert.Equal(1, await PendingAsync(id));
            Assert.Equal(1, await OpenShelfCountAsync(id));
        }

        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Sales_edits_of_the_shelf_request_and_procurement_edits_run_in_parallel_without_deadlock()
    {
        var r = await PendingRequestAsync();
        var shelfId = await ShelfRequestIdAsync(r.Variant);
        var shelf = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{ShelfRequests}/{shelfId}"));

        var replies = await RunTogether(
        [
            () => Send(fx.Manager(), CreateSale(r.Variant, "1.000")),
            () => Send(fx.Manager(), CreateSale(r.Variant, "1.000")),
            () => Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Put, $"{ShelfRequests}/{shelfId}/quantity", new { quantity = "3.000" }, ifMatch: shelf.ETag)),
            () => Send(Purchasing(), EditQuantity(r.Id, r.ETag, "31.000")),
        ]);

        Assert.All(replies, x => Assert.Contains(x.Summary, new[] { "200", "201", "503 SERVICE_BUSY" }));
        Assert.Equal(1, await PendingAsync(r.Variant));
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task An_edit_and_a_reject_with_the_same_ETag_succeed_exactly_once()
    {
        var r = await PendingRequestAsync();

        var replies = await RunTogether(
        [
            () => Send(Purchasing(), EditQuantity(r.Id, r.ETag, "50.000")),
            () => Send(fx.Manager(), Reject(r.Id, r.ETag)),
        ]);

        Assert.Single(replies, x => x.Summary == "200");
        Assert.Single(replies, x => x.Summary == "409 STALE_VERSION");
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Ten_parallel_edits_with_one_ETag_succeed_exactly_once()
    {
        var r = await PendingRequestAsync();

        var replies = await RunTogether(Enumerable.Range(1, 10).Select(i => (Func<Task<Reply>>)(() => Send(Purchasing(), EditQuantity(r.Id, r.ETag, $"{40 + i}.000")))));

        Assert.Single(replies, x => x.Summary == "200");
        Assert.Equal(9, replies.Count(x => x.Summary == "409 STALE_VERSION"));
        Assert.Equal(2, Json(await GetAsync(r.Id)).GetProperty("events").GetArrayLength()); // CREATED + one QUANTITY_CHANGED
    }

    [Fact]
    public async Task A_procurement_edit_waits_for_the_WAREHOUSE_gate_of_the_variant()
    {
        var r = await PendingRequestAsync();
        Task<Reply> pending;
        await using (await HeldLock.WarehouseBalanceAsync(fx, r.Variant, Ct))
        {
            pending = Send(Purchasing(), EditQuantity(r.Id, r.ETag, "31.000"));
            await Task.Delay(700, Ct);
            Assert.False(pending.IsCompleted, "the edit must queue behind W(v) (rule G)");
        }

        Assert.Equal("200", (await pending).Summary);
    }

    [Fact]
    public async Task Missing_If_Match_answers_404_and_428_without_waiting_for_any_lock()
    {
        var r = await PendingRequestAsync();
        await using var gate = await HeldLock.WarehouseBalanceAsync(fx, r.Variant, Ct);

        var missing = await Send(Purchasing(), EditQuantity(r.Id, null, "5.000"));
        var unknown = await Send(Purchasing(), Reject(999999999, null));

        Assert.Equal("428 PRECONDITION_REQUIRED", missing.Summary);
        Assert.Equal("404 NOT_FOUND", unknown.Summary);
        Assert.True(missing.Elapsed < TimeSpan.FromSeconds(2), $"428 waited {missing.Elapsed}");
        Assert.True(unknown.Elapsed < TimeSpan.FromSeconds(2), $"404 waited {unknown.Elapsed}");
    }

    // ---------- failure after the ledger wrote ----------

    [Fact]
    public async Task A_fault_in_the_warehouse_rule_after_the_ledger_and_the_shelf_request_rolls_the_whole_sale_back()
    {
        var v = await F05VariantAsync();
        var key = NewKey();
        var movementsBefore = await StockScenario.MovementCountAsync(fx, [v]);
        var salesBefore = await ScalarCountAsync("Sales", "1 = 1");
        var shelfBefore = (await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {v} AND LocationId = 1"));

        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddScoped<IProcurementEvaluatorStore>(sp => new FailsOnAdd(new ProcurementEvaluatorStore(sp.GetRequiredService<YapiMarketDbContext>()))),
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Manager));

        var reply = await Send(broken, CreateSale(v, "1.000", key));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.DoesNotContain("injected", reply.Body);
        Assert.Equal(movementsBefore, await StockScenario.MovementCountAsync(fx, [v])); // the SALE movement the real ledger wrote is gone
        Assert.Equal(shelfBefore, await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {v} AND LocationId = 1"));
        Assert.Equal((salesBefore, 0, 0), (await ScalarCountAsync("Sales", "1 = 1"), await ProcurementCountAsync(v), await ScalarCountAsync("ReplenishmentRequests", $"VariantId = {v}")));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        await AssertIntegrityAsync();

        // the same key on a healthy host works: nothing stayed behind
        var retry = await Send(fx.Manager(), CreateSale(v, "1.000", key));
        Assert.Equal("201", retry.Summary);
        Assert.Equal((1, 1), (await OpenShelfCountAsync(v), await PendingAsync(v)));
        await AssertIntegrityAsync();
    }

    private sealed class FailsOnAdd(IProcurementEvaluatorStore inner) : IProcurementEvaluatorStore
    {
        public Task<IReadOnlyList<ProcurementFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default) =>
            inner.LockAndReadAsync(ascendingVariantIds, cancellationToken);

        public Task AddAsync(IReadOnlyList<NewProcurementRequest> requests, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected failure in IProcurementEvaluatorStore.AddAsync");
    }

    [Fact]
    public async Task A_second_pending_request_for_a_variant_is_a_defect_that_rolls_the_transaction_back()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        await using var db = fx.Db.CreateContext();
        var runner = new EfTransactionRunner(db);
        var store = new ProcurementEvaluatorStore(db);
        NewProcurementRequest New() => new(v, YapiMarket.Domain.Stock.Quantity.From(5m), null, YapiMarket.Domain.Stock.ReplenishmentTriggerType.Sale, null, 0m, YapiMarket.Domain.Stock.Quantity.From(3m), DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<ReplenishmentDefectException>(() => runner.ExecuteAsync(async token =>
        {
            await store.AddAsync([New()], token);
            await store.AddAsync([New()], token); // violates UX_ProcurementRequests_Pending_Variant
            return TransactionOutcome<int>.CommitWith(1);
        }, Ct));

        Assert.Equal(0, await ProcurementCountAsync(v)); // the first insert was rolled back with the rest
    }

    // ---------- reads ----------

    [Fact]
    public async Task List_filters_by_repeatable_status_and_variant_sorts_pages_and_rejects_bad_parameters()
    {
        var a = await PendingRequestAsync();
        var b = await PendingRequestAsync();
        Assert.Equal("200", (await Send(Purchasing(), Reject(b.Id, b.ETag))).Summary);

        var all = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?variantId={a.Variant}")));
        Assert.Equal(1, all.GetProperty("totalCount").GetInt32());
        var item = all.GetProperty("items")[0];
        Assert.Equal((a.Id, "PENDING_APPROVAL", "30.000", "30.000"), (item.GetProperty("procurementRequestId").GetInt64(), item.GetProperty("status").GetString(), item.GetProperty("quantity").GetString(), item.GetProperty("suggestedQuantity").GetString()));

        var rejected = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?status=REJECTED&variantId={b.Variant}")));
        Assert.Equal(b.Id, rejected.GetProperty("items")[0].GetProperty("procurementRequestId").GetInt64());
        var either = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?status=REJECTED&status=PENDING_APPROVAL&sort=procurementRequestId&pageSize=1")));
        Assert.Equal(1, either.GetProperty("items").GetArrayLength());
        Assert.True(either.GetProperty("totalCount").GetInt32() >= 2);
        var pendingOnly = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?status=PENDING_APPROVAL&sort=-procurementRequestId&pageSize=100")));
        var ids = pendingOnly.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("procurementRequestId").GetInt64()).ToList();
        Assert.Equal(ids.OrderByDescending(x => x), ids);
        Assert.DoesNotContain(b.Id, ids);
        Assert.Empty(Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?page=9999&variantId={a.Variant}"))).GetProperty("items").EnumerateArray());

        foreach (var bad in new[] { "status=NOPE", "status=", "status=pending_approval", "sort=quantity", "page=0", "pageSize=101", "variantId=abc", "variantId=0" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?{bad}"))).Summary);
        }

        await AssertMatchesContractAsync("ProcurementRequestPage", await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?variantId={a.Variant}")));
    }

    [Fact]
    public async Task Get_returns_404_for_an_unknown_id_400_for_a_malformed_one_and_every_response_matches_the_contract()
    {
        var r = await PendingRequestAsync();
        var supplier = await NewSupplierAsync();
        await MapAsync(r.Variant, (supplier, false));
        var chosen = await Send(Purchasing(), ChooseSupplier(r.Id, r.ETag, supplier));
        var edited = await Send(Purchasing(), EditQuantity(r.Id, chosen.ETag, "31.000"));
        var rejected = await Send(Purchasing(), Reject(r.Id, edited.ETag));

        Assert.Equal("404 NOT_FOUND", (await GetAsync(999999999)).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await GetAsync(0)).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}/abc"))).Summary);
        foreach (var reply in new[] { chosen, edited, rejected, await GetAsync(r.Id) })
        {
            Assert.Equal("200", reply.Summary);
            await AssertMatchesContractAsync("ProcurementRequest", reply);
        }

        var final = Json(rejected);
        Assert.Equal(("REJECTED", "31.000", "Ordered by phone"), (final.GetProperty("status").GetString(), final.GetProperty("quantity").GetString(), final.GetProperty("rejectReason").GetString()));
        Assert.Equal(["CREATED", "SUPPLIER_CHANGED", "QUANTITY_CHANGED", "REJECTED"], final.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(supplier, final.GetProperty("events")[1].GetProperty("newSupplier").GetProperty("supplierId").GetInt32());
        Assert.Equal(JsonValueKind.Null, final.GetProperty("events")[1].GetProperty("oldSupplier").ValueKind);
    }

    // ---------- change the quantity ----------

    [Fact]
    public async Task Change_quantity_writes_one_event_and_the_same_quantity_is_a_no_op()
    {
        var r = await PendingRequestAsync();

        var changed = await Send(Purchasing(), EditQuantity(r.Id, r.ETag, "27.500"));
        // an integral unit: the fraction is refused, see the error matrix; use a fractional variant for fractions
        Assert.Equal("409 FRACTION_NOT_ALLOWED", changed.Summary);

        var ok = await Send(Purchasing(), EditQuantity(r.Id, r.ETag, "27.000"));
        Assert.Equal("200", ok.Summary);
        Assert.NotEqual(r.ETag, ok.ETag);
        var json = Json(ok);
        Assert.Equal(("27.000", "30.000"), (json.GetProperty("quantity").GetString(), json.GetProperty("suggestedQuantity").GetString())); // the suggestion does not follow the human value
        var events = json.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal(("QUANTITY_CHANGED", "30.000", "27.000"), (events[1].GetProperty("type").GetString(), events[1].GetProperty("oldQuantity").GetString(), events[1].GetProperty("newQuantity").GetString()));
        Assert.NotEqual(JsonValueKind.Null, events[1].GetProperty("actor").ValueKind);

        var same = await Send(Purchasing(), EditQuantity(r.Id, ok.ETag, "27.000"));
        Assert.Equal("200", same.Summary);
        Assert.Equal(ok.ETag, same.ETag);
        Assert.Equal(2, Json(same).GetProperty("events").GetArrayLength());
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task A_fraction_is_allowed_on_a_fractional_unit()
    {
        var r = await PendingRequestAsync(fractional: true);

        var ok = await Send(Purchasing(), EditQuantity(r.Id, r.ETag, "27.500"));

        Assert.Equal("200", ok.Summary);
        Assert.Equal("27.500", Json(ok).GetProperty("quantity").GetString());
    }

    [Fact]
    public async Task Change_quantity_error_matrix_404_428_400_409_415()
    {
        var r = await PendingRequestAsync();
        var purchasing = Purchasing();
        var stale = EntityTagText(9);

        Assert.Equal("404 NOT_FOUND", (await Send(purchasing, EditQuantity(999999999, r.ETag, "5.000"))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(purchasing, EditQuantity(r.Id, null, "5.000"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, EditQuantity(0, r.ETag, "5.000"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, EditQuantity(r.Id, "W/\"x\"", "5.000"))).Summary);
        foreach (var bad in new[] { "5", "0.000", "-1.000", "1000000000.000", "5.0000", " 5.000", "abc", "" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, EditQuantity(r.Id, stale, bad))).Summary); // 400 wins over the stale ETag
        }

        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = "5.000", extra = 1 }, ifMatch: r.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = 5 }, ifMatch: r.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(purchasing, Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { }, ifMatch: r.ETag))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(purchasing, EditQuantity(r.Id, stale, "5.000"))).Summary);

        var noJson = Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", ifMatch: r.ETag);
        noJson.Content = new StringContent("{\"quantity\":\"5.000\"}", System.Text.Encoding.UTF8, "text/plain");
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(purchasing, noJson)).Summary);

        Assert.Equal("30.000", Json(await GetAsync(r.Id)).GetProperty("quantity").GetString()); // nothing changed
        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag);
    }

    private static string EntityTagText(byte b) => EntityTag.FromRowVersion([b]).ToHeaderValue();

    // ---------- choose the supplier ----------

    [Fact]
    public async Task Choose_supplier_maps_the_conflicts_and_writes_one_event_per_real_change()
    {
        var r = await PendingRequestAsync();
        var a = await NewSupplierAsync();
        var b = await NewSupplierAsync();
        var unmapped = await NewSupplierAsync();
        var inactive = await NewSupplierAsync();
        await MapAsync(r.Variant, (a, true), (b, false), (inactive, false));
        await DeactivateSupplierAsync(inactive);

        Assert.Equal("409 SUPPLIER_NOT_MAPPED", (await Send(Purchasing(), ChooseSupplier(r.Id, r.ETag, unmapped))).Summary);
        Assert.Equal("409 SUPPLIER_NOT_MAPPED", (await Send(Purchasing(), ChooseSupplier(r.Id, r.ETag, 2000000000))).Summary);
        Assert.Equal("409 SUPPLIER_INACTIVE", (await Send(Purchasing(), ChooseSupplier(r.Id, r.ETag, inactive))).Summary);
        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag); // refused: nothing was written

        var first = await Send(Purchasing(), ChooseSupplier(r.Id, r.ETag, b));
        Assert.Equal("200", first.Summary);
        Assert.Equal(b, Json(first).GetProperty("supplier").GetProperty("supplierId").GetInt32());
        var same = await Send(Purchasing(), ChooseSupplier(r.Id, first.ETag, b));
        Assert.Equal(first.ETag, same.ETag); // no-op

        var cleared = await Send(Purchasing(), ChooseSupplier(r.Id, same.ETag, null));
        Assert.Equal("200", cleared.Summary);
        Assert.Equal(JsonValueKind.Null, Json(cleared).GetProperty("supplier").ValueKind);
        var events = Json(cleared).GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(["CREATED", "SUPPLIER_CHANGED", "SUPPLIER_CHANGED"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(b, events[2].GetProperty("oldSupplier").GetProperty("supplierId").GetInt32());
        Assert.Equal(JsonValueKind.Null, events[2].GetProperty("newSupplier").ValueKind);
        await AssertIntegrityAsync();
    }

    [Fact]
    public async Task Choose_supplier_body_is_strict_and_the_member_is_required()
    {
        var r = await PendingRequestAsync();

        foreach (var body in new object[] { new { }, new { supplierId = 0 }, new { supplierId = -3 }, new { supplierId = 1.5 }, new { supplierId = "7" }, new { supplierId = 5, extra = 1 } })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Request(HttpMethod.Put, $"{Requests}/{r.Id}/supplier", body, ifMatch: r.ETag))).Summary);
        }

        Assert.Equal("404 NOT_FOUND", (await Send(Purchasing(), ChooseSupplier(999999999, r.ETag, null))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(Purchasing(), ChooseSupplier(r.Id, null, null))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(Purchasing(), ChooseSupplier(r.Id, EntityTagText(9), null))).Summary);
    }

    // ---------- reject ----------

    [Fact]
    public async Task Reject_needs_a_reason_a_second_reject_is_409_and_the_next_stock_event_creates_a_new_request()
    {
        var r = await PendingRequestAsync();

        foreach (var bad in new[] { "", "   ", new string('x', 501) })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Purchasing(), Reject(r.Id, r.ETag, bad))).Summary);
        }

        var rejected = await Send(Purchasing(), Reject(r.Id, r.ETag, "  Not needed  "));
        Assert.Equal("200", rejected.Summary);
        var json = Json(rejected);
        Assert.Equal(("REJECTED", "Not needed"), (json.GetProperty("status").GetString(), json.GetProperty("rejectReason").GetString()));
        Assert.NotEqual(JsonValueKind.Null, json.GetProperty("rejectedBy").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, json.GetProperty("rejectedAt").ValueKind);
        Assert.Equal("Not needed", json.GetProperty("events").EnumerateArray().Last().GetProperty("reason").GetString());

        Assert.Equal("409 STALE_VERSION", (await Send(Purchasing(), Reject(r.Id, r.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Purchasing(), Reject(r.Id, rejected.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Purchasing(), EditQuantity(r.Id, rejected.ETag, "5.000"))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Purchasing(), ChooseSupplier(r.Id, rejected.ETag, null))).Summary);

        // P4: no new request until the next stock event; then a fresh one exists next to the rejected one
        Assert.Equal(0, await PendingAsync(r.Variant));
        await SellAsync(r.Variant, "1.000");
        Assert.Equal((1, 2), (await PendingAsync(r.Variant), await ProcurementCountAsync(r.Variant)));
        await AssertIntegrityAsync();
    }

    // ---------- authorization ----------

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Shelf")]
    public async Task Every_role_reads_but_Sales_Warehouse_and_Shelf_cannot_write(string role)
    {
        var r = await PendingRequestAsync();
        var client = fx.ClientWithBearer(role);

        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, Requests))).Summary);
        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, $"{Requests}/{r.Id}"))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, EditQuantity(r.Id, r.ETag, "5.000"))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, ChooseSupplier(r.Id, r.ETag, null))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Reject(r.Id, r.ETag))).Summary);
        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Shelf")]
    public async Task A_forbidden_role_gets_403_before_404_on_an_unknown_request_id(string role)
    {
        var client = fx.ClientWithBearer(role);
        const long unknown = 2_000_000_000_000;

        Assert.Equal("403 FORBIDDEN", (await Send(client, EditQuantity(unknown, "\"x\"", "5.000"))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, ChooseSupplier(unknown, "\"x\"", null))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(client, Reject(unknown, "\"x\""))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(fx.ClientWithBearer(AuthRoles.Purchasing), EditQuantity(unknown, "\"x\"", "5.000"))).Summary); // an allowed role does reach the 404
    }

    [Fact]
    public async Task Manager_and_Purchasing_write_and_unauthenticated_callers_get_401()
    {
        var r = await PendingRequestAsync();

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), EditQuantity(r.Id, r.ETag, "5.000"))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, Requests))).Summary);
        var byManager = await Send(fx.Manager(), EditQuantity(r.Id, r.ETag, "21.000"));
        Assert.Equal("200", byManager.Summary);
        Assert.Equal("200", (await Send(Purchasing(), EditQuantity(r.Id, byManager.ETag, "22.000"))).Summary);
    }

    [Fact]
    public async Task The_three_writes_on_the_cookie_channel_need_the_xsrf_header_and_403_comes_before_everything_else()
    {
        var r = await PendingRequestAsync();
        var supplier = await NewSupplierAsync();
        await MapAsync(r.Variant, (supplier, false));
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Purchasing]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, EditQuantity(r.Id, r.ETag, "9.000"))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, ChooseSupplier(r.Id, r.ETag, supplier))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(web.Client, Reject(r.Id, r.ETag))).Summary);
        Assert.Equal(r.ETag, (await GetAsync(r.Id)).ETag); // nothing changed

        var edited = await Send(web.Client, Request(HttpMethod.Put, $"{Requests}/{r.Id}/quantity", new { quantity = "9.000" }, ifMatch: r.ETag, xsrf: web.Xsrf));
        Assert.Equal("200", edited.Summary);
        var chosen = await Send(web.Client, Request(HttpMethod.Put, $"{Requests}/{r.Id}/supplier", new { supplierId = supplier }, ifMatch: edited.ETag, xsrf: web.Xsrf));
        Assert.Equal("200", chosen.Summary);
        Assert.Equal("200", (await Send(web.Client, Request(HttpMethod.Post, $"{Requests}/{r.Id}/reject", new { reason = "x" }, ifMatch: chosen.ETag, xsrf: web.Xsrf))).Summary);
    }

    [Fact]
    public async Task A_procurement_request_never_changes_the_stock_balances()
    {
        var r = await PendingRequestAsync();
        var before = await StockScenario.OnHandSumAsync(fx, [r.Variant]);
        var movements = await StockScenario.MovementCountAsync(fx, [r.Variant]);
        var reserved = await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT COALESCE(SUM(Reserved), 0) FROM StockBalances WHERE VariantId = {r.Variant}");

        var edited = await Send(Purchasing(), EditQuantity(r.Id, r.ETag, "40.000"));
        Assert.Equal("200", (await Send(Purchasing(), Reject(r.Id, edited.ETag))).Summary);

        Assert.Equal(before, await StockScenario.OnHandSumAsync(fx, [r.Variant]));
        Assert.Equal(movements, await StockScenario.MovementCountAsync(fx, [r.Variant]));
        Assert.Equal(reserved, await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT COALESCE(SUM(Reserved), 0) FROM StockBalances WHERE VariantId = {r.Variant}"));
        await AssertIntegrityAsync();
    }


    // ---------- Incoming: one SQL definition for the evaluator and the GET ----------

    /// <summary>Slice S3 creates orders; here one open line is inserted with raw SQL (ordered, nothing received) so the evaluator and the GET are proven to read the same Incoming.</summary>
    private async Task OpenOrderLineAsync(int variantId, decimal ordered)
    {
        var supplier = await NewSupplierAsync();
        var user = (await fx.SharedMobileAsync(AuthRoles.Manager)).User.Id;
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $@"
            DECLARE @now datetimeoffset = CAST(SYSUTCDATETIME() AS datetimeoffset), @po bigint, @req bigint;
            INSERT INTO ProcurementRequests (VariantId, Status, Quantity, SupplierId, TriggerType, ProjectedAtTrigger, MinimumAtTrigger, CreatedAt, ConvertedAt, ConvertedByUserId)
                VALUES ({variantId}, 'CONVERTED_TO_PO', {ordered.ToString(CultureInfo.InvariantCulture)}, {supplier}, 'SALE', 10, 10, @now, @now, '{user}');
            SET @req = SCOPE_IDENTITY();
            INSERT INTO PurchaseOrders (SupplierId, Status, CreatedAt, CreatedByUserId) VALUES ({supplier}, 'SUBMITTED', @now, '{user}');
            SET @po = SCOPE_IDENTITY();
            INSERT INTO PurchaseOrderLines (PurchaseOrderId, VariantId, ProcurementRequestId, OrderedQuantity, ReceivedQuantity, ClosedQuantity)
                VALUES (@po, {variantId}, @req, {ordered.ToString(CultureInfo.InvariantCulture)}, 0, 0);");
    }

    [Fact]
    public async Task Incoming_orders_reduce_the_requested_quantity_and_can_remove_the_need_entirely()
    {
        var partly = (await fx.NewVariantsAsync(1))[0];
        var covered = (await fx.NewVariantsAsync(1))[0];
        foreach (var v in new[] { partly, covered }) await PolicyAsync(v, warehouseMinimum: 10m, target: 30m);
        await OpenOrderLineAsync(partly, 8m); // projected 10 + 8 = 18: order 12
        await OpenOrderLineAsync(covered, 20m); // projected 10 + 20 = 30: nothing to order

        await StockAsync(partly, "0.000", "10.000"); // the openings are evaluated
        await StockAsync(covered, "0.000", "10.000");

        var json = Json(await GetAsync(await ProcurementIdAsync(partly)));
        Assert.Equal(("12.000", "8.000", "18.000", "12.000"), (json.GetProperty("quantity").GetString(), json.GetProperty("need").GetProperty("incoming").GetString(),
            json.GetProperty("need").GetProperty("projected").GetString(), json.GetProperty("suggestedQuantity").GetString()));
        Assert.Equal(0, await PendingAsync(covered));

        // the same Incoming is read on a list page
        var list = Json(await Send(Purchasing(), Request(HttpMethod.Get, $"{Requests}?variantId={partly}")));
        Assert.Equal("12.000", list.GetProperty("items")[0].GetProperty("suggestedQuantity").GetString());
        await using var db = fx.Db.CreateContext();
        var row = await db.Database.SqlQueryRaw<WarehouseNeedRow>(ProcurementNeedSql.WarehouseNeed).Where(n => n.VariantId == covered).SingleAsync(Ct);
        Assert.Equal((10m, 20m), (row.OnHand, row.Incoming));
    }
}
