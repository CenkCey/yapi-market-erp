using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-048 D10 (counts): real HTTP requests against the real pipeline, handlers, EfTransactionRunner, ledger and LocalDB (RCSI). Own throwaway database.</summary>
[Trait("Category", "LocalDb")]
public class StockCountsLocalDbTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Counts = "/api/v1/stock-counts";
    private const string Sales = "/api/v1/sales";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "count-" + Guid.NewGuid();

    private static (int Variant, string Location, string Counted, string Reason) L(int v, string loc, string counted, string reason = "COUNT") => (v, loc, counted, reason);

    private static object Body(params (int Variant, string Location, string Counted, string Reason)[] lines) =>
        new { lines = lines.Select(l => new { variantId = l.Variant, location = l.Location, countedQuantity = l.Counted, reason = l.Reason }).ToArray() };

    private static HttpRequestMessage Create(object body, string? key = null) => Request(HttpMethod.Post, Counts, body, key: key ?? NewKey());

    private static HttpRequestMessage Decide(string action, long id, string ifMatch, string? key = null) =>
        Request(HttpMethod.Post, $"{Counts}/{id}/{action}", ifMatch: ifMatch, key: action == "approve" ? key ?? NewKey() : null);

    private static long CountId(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.GetProperty("stockCountId").GetInt64();

    private static string Status(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.GetProperty("status").GetString()!;

    /// <summary>A second Manager (a different user) for the four-eyes cases.</summary>
    private async Task<HttpClient> OtherManagerAsync()
    {
        var session = await fx.SignInMobileAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        return AuthHttp.BearerClient(fx.Factory, session.AccessToken);
    }

    private async Task StockAsync(int variantId, string shelf, string warehouse = "0.000")
    {
        var manager = fx.Manager();
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(manager, lines.ToArray());
        var posted = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
    }

    private Task<decimal> OnHandAsync(int variantId, int locationId) =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {variantId} AND LocationId = {locationId}");

    private Task<int> AdjustmentsAsync(int variantId) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockMovements WHERE MovementType = 'ADJUSTMENT' AND VariantId = {variantId}");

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

    // ---------- create ----------

    [Fact]
    public async Task Create_records_the_system_quantity_moves_no_stock_and_replay_returns_the_same_bytes_Location_and_ETag()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000", "7.000");
        var key = NewKey();
        var body = Body(L(v[0], "SHELF_AREA", "3.000", "DAMAGE"), L(v[0], "WAREHOUSE", "9.000"));

        var first = await Send(manager, Create(body, key));

        Assert.Equal("201", first.Summary);
        Assert.Equal($"{Counts}/{CountId(first)}", first.Location);
        Assert.NotNull(first.ETag);
        var doc = JsonDocument.Parse(first.Body).RootElement;
        Assert.Equal("SUBMITTED", doc.GetProperty("status").GetString());
        Assert.Equal(["5.000", "7.000"], doc.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("systemQuantity").GetString()));
        Assert.Equal(5m, await OnHandAsync(v[0], 1));
        Assert.Equal(7m, await OnHandAsync(v[0], 2)); // a count moves nothing

        var replay = await Send(manager, Create(Body(L(v[0], "WAREHOUSE", "9.000"), L(v[0], "SHELF_AREA", "3.000", "DAMAGE")), key));
        Assert.Equal("201", replay.Summary);
        Assert.Equal(first.Body, replay.Body);
        Assert.Equal(first.ETag, replay.ETag);
        Assert.Equal(first.Location, replay.Location);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockCountLines WHERE VariantId = {v[0]} AND LocationId = 1"));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(manager, Create(Body(L(v[0], "SHELF_AREA", "4.000")), key))).Summary);

        var get = await Send(manager, Request(HttpMethod.Get, $"{Counts}/{CountId(first)}"));
        Assert.Equal(first.Body, get.Body);
        Assert.Equal(first.ETag, get.ETag);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Create_same_key_in_parallel_makes_exactly_one_count()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var key = NewKey();
        var body = Body(L(v[0], "SHELF_AREA", "4.000"));

        var replies = await RunTogether(Enumerable.Range(0, 6).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), Create(body, key)))));

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "201", "503 SERVICE_BUSY" }));
        Assert.Contains(replies, r => r.Summary == "201");
        Assert.Single(replies.Where(r => r.Summary == "201").Select(r => CountId(r)).Distinct());
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockCountLines WHERE VariantId = {v[0]}"));
    }

    [Fact]
    public async Task Create_a_second_open_line_for_the_same_variant_and_location_is_count_pending_until_the_first_is_closed()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000", "5.000");
        var first = await Send(manager, Create(Body(L(v[0], "SHELF_AREA", "4.000"))));
        Assert.Equal("201", first.Summary);

        var pending = await Send(manager, Create(Body(L(v[0], "WAREHOUSE", "1.000"), L(v[0], "SHELF_AREA", "3.000"))));
        var otherLocation = await Send(manager, Create(Body(L(v[0], "WAREHOUSE", "4.000"))));
        Assert.Equal("409 COUNT_PENDING", pending.Summary);
        Assert.Equal("201", otherLocation.Summary);
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockCountLines WHERE VariantId = {v[0]}")); // nothing written by the refusal

        Assert.Equal("200", (await Send(manager, Decide("cancel", CountId(first), first.ETag!))).Summary);
        Assert.Equal("201", (await Send(manager, Create(Body(L(v[0], "SHELF_AREA", "3.000"))))).Summary); // freed
    }

    [Fact]
    public async Task Create_parallel_counts_of_the_same_line_let_exactly_one_win()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");

        var replies = await RunTogether(Enumerable.Range(0, 6).Select(_ => (Func<Task<Reply>>)(() => Send(fx.Manager(), Create(Body(L(v[0], "SHELF_AREA", "4.000")))))));

        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.All(replies.Where(r => r.Summary != "201"), r => Assert.Equal("409 COUNT_PENDING", r.Summary));
    }

    [Fact]
    public async Task Create_business_conflicts_write_nothing_and_an_inactive_variant_can_be_counted()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var frac = await fx.NewVariantsAsync(1, fractional: true);
        await StockAsync(v[0], "5.000");
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v[1]}");

        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(manager, Create(Body(L(frac[0], "SHELF_AREA", "1.500"), L(v[0], "SHELF_AREA", "1.500"))))).Summary);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockCountLines WHERE VariantId IN ({v[0]}, {frac[0]})"));
        Assert.Equal("201", (await Send(manager, Create(Body(L(frac[0], "SHELF_AREA", "1.500"))))).Summary);
        Assert.Equal("201", (await Send(manager, Create(Body(L(v[1], "WAREHOUSE", "0.000"))))).Summary);
    }

    [Fact]
    public async Task Shelf_role_counting_the_warehouse_gets_403_and_nothing_is_written_and_each_role_counts_its_own_location()
    {
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "5.000", "5.000");
        var shelf = fx.ClientWithBearer(AuthRoles.Shelf);
        var warehouse = fx.ClientWithBearer(AuthRoles.Warehouse);

        Assert.Equal("403 FORBIDDEN", (await Send(shelf, Create(Body(L(v[0], "WAREHOUSE", "4.000"))))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(shelf, Create(Body(L(v[0], "SHELF_AREA", "4.000"), L(v[0], "WAREHOUSE", "4.000"))))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(warehouse, Create(Body(L(v[0], "SHELF_AREA", "4.000"))))).Summary);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockCountLines WHERE VariantId = {v[0]}"));
        Assert.Equal("201", (await Send(shelf, Create(Body(L(v[0], "SHELF_AREA", "4.000"))))).Summary);
        Assert.Equal("201", (await Send(warehouse, Create(Body(L(v[0], "WAREHOUSE", "4.000"))))).Summary);
    }

    // ---------- approve ----------

    [Fact]
    public async Task Approve_posts_only_the_difference_zero_difference_posts_nothing_and_replay_returns_the_stored_response()
    {
        var counter = fx.ClientWithBearer(AuthRoles.Manager);
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(3);
        await StockAsync(v[0], "5.000", "7.000");
        await StockAsync(v[1], "4.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000", "DAMAGE"), L(v[0], "WAREHOUSE", "9.000"), L(v[1], "SHELF_AREA", "4.000"))));
        Assert.Equal("201", created.Summary);
        var key = NewKey();

        var approved = await Send(approver, Decide("approve", CountId(created), created.ETag!, key));

        Assert.Equal("200", approved.Summary);
        Assert.Equal("APPROVED", Status(approved));
        Assert.NotEqual(created.ETag, approved.ETag);
        Assert.Equal(3m, await OnHandAsync(v[0], 1));
        Assert.Equal(9m, await OnHandAsync(v[0], 2));
        Assert.Equal(4m, await OnHandAsync(v[1], 1));
        Assert.Equal(2, await AdjustmentsAsync(v[0]));
        Assert.Equal(0, await AdjustmentsAsync(v[1])); // zero difference posts nothing
        var rows = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            $"SELECT COUNT(*) FROM StockMovements WHERE MovementType = 'ADJUSTMENT' AND ReferenceType = 'STOCK_COUNT' AND ReferenceId = {CountId(created)} AND ReferenceLineId IS NOT NULL");
        Assert.Equal(2, rows);

        var replay = await Send(approver, Decide("approve", CountId(created), created.ETag!, key));
        Assert.Equal("200", replay.Summary);
        Assert.Equal(approved.Body, replay.Body);
        Assert.Equal(approved.ETag, replay.ETag);
        Assert.Equal(2, await AdjustmentsAsync(v[0]));
        var next = await Send(approver, Decide("approve", CountId(created), created.ETag!)); // another key, old ETag
        Assert.Equal("409 STALE_VERSION", next.Summary);
        var current = await Send(approver, Decide("approve", CountId(created), approved.ETag!));
        Assert.Equal("409 INVALID_STATE_TRANSITION", current.Summary);
        Assert.Equal(2, await AdjustmentsAsync(v[0]));

        // The line is free again.
        Assert.Equal("201", (await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))))).Summary);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Approve_all_zero_differences_posts_nothing_but_approves()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "5.000"))));

        var approved = await Send(approver, Decide("approve", CountId(created), created.ETag!));

        Assert.Equal("200", approved.Summary);
        Assert.Equal("APPROVED", Status(approved));
        Assert.Equal(0, await AdjustmentsAsync(v[0]));
        Assert.Equal(5m, await OnHandAsync(v[0], 1));
    }

    [Fact]
    public async Task A_sale_between_count_and_approve_is_not_overwritten_the_difference_is_applied_to_the_current_stock()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "10.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "8.000", "LOSS")))); // system 10, counted 8: difference -2
        var sale = await Send(fx.Manager(), Request(HttpMethod.Post, Sales, new { lines = new[] { new { variantId = v[0], quantity = "3.000" } } }, key: NewKey()));
        Assert.Equal("201", sale.Summary);
        Assert.Equal(7m, await OnHandAsync(v[0], 1));

        var approved = await Send(approver, Decide("approve", CountId(created), created.ETag!));

        Assert.Equal("200", approved.Summary);
        Assert.Equal(5m, await OnHandAsync(v[0], 1)); // 7 - 2, not the counted 8
        Assert.Equal("10.000", JsonDocument.Parse(approved.Body).RootElement.GetProperty("lines")[0].GetProperty("systemQuantity").GetString());
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task A_shortage_that_would_make_available_negative_fails_as_a_whole_409_INSUFFICIENT_STOCK_and_nothing_is_posted()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "5.000");
        await StockAsync(v[1], "0.000", "10.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "4.000"), L(v[1], "WAREHOUSE", "4.000")))); // surplus-free: -1 shelf, -6 warehouse
        Assert.Equal("201", created.Summary);
        // An active reservation of 8 on the warehouse leaves only 2 available: a shortage of 6 cannot be posted.
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET Reserved = 8 WHERE VariantId = {v[1]} AND LocationId = 2");

        var refused = await Send(approver, Decide("approve", CountId(created), created.ETag!));

        Assert.Equal("409 INSUFFICIENT_STOCK", refused.Summary);
        Assert.Equal(5m, await OnHandAsync(v[0], 1)); // the first line is rolled back with the second
        Assert.Equal(10m, await OnHandAsync(v[1], 2));
        Assert.Equal(0, await AdjustmentsAsync(v[0]) + await AdjustmentsAsync(v[1]));
        var current = await Send(approver, Request(HttpMethod.Get, $"{Counts}/{CountId(created)}"));
        Assert.Equal("SUBMITTED", Status(current));
        Assert.Equal(created.ETag, current.ETag);
    }

    [Fact]
    public async Task Approve_by_the_counter_is_403_FOUR_EYES_REQUIRED_also_for_a_Manager_and_changes_nothing()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(manager, Create(Body(L(v[0], "SHELF_AREA", "4.000"))));

        Assert.Equal("403 FOUR_EYES_REQUIRED", (await Send(manager, Decide("approve", CountId(created), created.ETag!))).Summary);
        Assert.Equal("403 FOUR_EYES_REQUIRED", (await Send(manager, Decide("reject", CountId(created), created.ETag!))).Summary);
        Assert.Equal(5m, await OnHandAsync(v[0], 1));
        Assert.Equal("SUBMITTED", Status(await Send(manager, Request(HttpMethod.Get, $"{Counts}/{CountId(created)}"))));
    }

    [Fact]
    public async Task Approve_in_parallel_with_the_same_ETag_posts_exactly_once()
    {
        var counter = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var approver = await OtherManagerAsync();

        var replies = await RunTogether(Enumerable.Range(0, 6).Select(_ => (Func<Task<Reply>>)(() => Send(approver, Decide("approve", CountId(created), created.ETag!)))));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.All(replies.Where(r => r.Summary != "200"), r => Assert.Contains(r.Summary, new[] { "409 STALE_VERSION", "503 SERVICE_BUSY" }));
        Assert.Equal(1, await AdjustmentsAsync(v[0]));
        Assert.Equal(3m, await OnHandAsync(v[0], 1));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Approve_with_the_same_key_in_parallel_posts_once_and_everyone_gets_the_same_answer()
    {
        var counter = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var approver = await OtherManagerAsync();
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 6).Select(_ => (Func<Task<Reply>>)(() => Send(approver, Decide("approve", CountId(created), created.ETag!, key)))));

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "200", "409 STALE_VERSION", "503 SERVICE_BUSY" }));
        Assert.Contains(replies, r => r.Summary == "200");
        Assert.Equal(1, await AdjustmentsAsync(v[0]));
    }

    [Fact]
    public async Task Concurrent_counts_and_sales_in_opposite_basket_orders_do_not_deadlock()
    {
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "50.000", "50.000");
        await StockAsync(v[1], "50.000", "50.000");
        var calls = new List<Func<Task<Reply>>>();
        for (var i = 0; i < 4; i++)
        {
            calls.Add(() => Send(fx.Manager(), Request(HttpMethod.Post, Sales, new { lines = new[] { new { variantId = v[0], quantity = "1.000" }, new { variantId = v[1], quantity = "1.000" } } }, key: NewKey())));
            calls.Add(() => Send(fx.Manager(), Request(HttpMethod.Post, Sales, new { lines = new[] { new { variantId = v[1], quantity = "1.000" }, new { variantId = v[0], quantity = "1.000" } } }, key: NewKey())));
        }

        calls.Add(() => Send(fx.Manager(), Create(Body(L(v[1], "WAREHOUSE", "40.000"), L(v[0], "SHELF_AREA", "40.000")))));
        calls.Add(() => Send(fx.Manager(), Create(Body(L(v[0], "WAREHOUSE", "40.000"), L(v[1], "SHELF_AREA", "40.000")))));

        var replies = await RunTogether(calls);

        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "201", "503 SERVICE_BUSY" }));
        Assert.DoesNotContain(replies, r => r.Summary.StartsWith("500"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task A_surplus_that_would_overflow_the_balance_is_400_not_500_and_nothing_is_posted()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "999999999.000")))); // surplus about 1e9
        Assert.Equal("201", created.Summary);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 999999999999999.000 WHERE VariantId = {v[0]} AND LocationId = 1");

        var refused = await Send(approver, Decide("approve", CountId(created), created.ETag!));

        Assert.Equal("400 VALIDATION_FAILED", refused.Summary);
        Assert.True(JsonDocument.Parse(refused.Body).RootElement.GetProperty("errors").TryGetProperty("stockCountId", out _));
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 5.000 WHERE VariantId = {v[0]} AND LocationId = 1"); // restore: the tampered balance would break the shared ledger reconciliation
        Assert.Equal(0, await AdjustmentsAsync(v[0]));
        Assert.Equal("SUBMITTED", Status(await Send(approver, Request(HttpMethod.Get, $"{Counts}/{CountId(created)}"))));
    }

    // ---------- unit change while a count is open (review B1) ----------

    [Fact]
    public async Task A_unit_change_is_409_IN_USE_while_the_variant_is_on_an_open_count_and_allowed_once_it_is_closed()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var path = $"/api/v1/variants/{v[0]}";
        var unit = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT UnitId FROM ProductVariants WHERE VariantId = {v[0]}");
        var other = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT TOP 1 Id FROM Units WHERE Id <> {unit} ORDER BY Id");
        var get = await Send(manager, Request(HttpMethod.Get, path));
        var sku = JsonDocument.Parse(get.Body).RootElement.GetProperty("sku").GetString();
        var price = JsonDocument.Parse(get.Body).RootElement.GetProperty("salesPrice").GetString();
        var count = await Send(manager, Create(Body(L(v[0], "WAREHOUSE", "0.000")))); // no movements: only the open count can block
        Assert.Equal("201", count.Summary);

        var blocked = await Send(manager, Request(HttpMethod.Put, path, new { sku, unitId = other, salesPrice = price }, ifMatch: get.ETag));
        Assert.Equal("409 IN_USE", blocked.Summary);
        Assert.Equal(unit, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT UnitId FROM ProductVariants WHERE VariantId = {v[0]}"));

        Assert.Equal("200", (await Send(manager, Decide("cancel", CountId(count), count.ETag!))).Summary);
        var allowed = await Send(manager, Request(HttpMethod.Put, path, new { sku, unitId = other, salesPrice = price }, ifMatch: get.ETag));
        Assert.Equal("200", allowed.Summary);
    }

    [Fact]
    public async Task A_shortage_that_lands_available_exactly_at_zero_is_posted()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "0.000", "10.000");
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET Reserved = 6 WHERE VariantId = {v[0]} AND LocationId = 2");
        var created = await Send(counter, Create(Body(L(v[0], "WAREHOUSE", "6.000")))); // difference -4: OnHand 6, Reserved 6, Available 0

        var approved = await Send(approver, Decide("approve", CountId(created), created.ETag!));

        Assert.Equal("200", approved.Summary);
        Assert.Equal(6m, await OnHandAsync(v[0], 2));
        Assert.Equal(1, await AdjustmentsAsync(v[0]));
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET Reserved = 0 WHERE VariantId = {v[0]} AND LocationId = 2");
    }

    [Fact]
    public async Task Approve_in_parallel_with_sales_of_the_same_variant_does_not_deadlock_and_the_stock_adds_up()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "10.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "6.000")))); // difference -4
        var calls = new List<Func<Task<Reply>>> { () => Send(approver, Decide("approve", CountId(created), created.ETag!)) };
        for (var i = 0; i < 5; i++)
        {
            calls.Add(() => Send(fx.Manager(), Request(HttpMethod.Post, Sales, new { lines = new[] { new { variantId = v[0], quantity = "1.000" } } }, key: NewKey())));
        }

        var replies = await RunTogether(calls);

        Assert.DoesNotContain(replies, r => r.Summary.StartsWith("5") && r.Summary != "503 SERVICE_BUSY");
        Assert.All(replies, r => Assert.Contains(r.Summary, new[] { "200", "201", "503 SERVICE_BUSY" }));
        var approved = replies[0].Summary == "200";
        var sold = replies.Skip(1).Count(r => r.Summary == "201");
        Assert.Equal(10m - sold - (approved ? 4m : 0m), await OnHandAsync(v[0], 1)); // 5 sales + 4 adjustment fit in 10
        Assert.Equal(approved ? 1 : 0, await AdjustmentsAsync(v[0]));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Approve_and_cancel_racing_a_unit_change_never_leave_a_fractional_adjustment_on_an_integral_unit()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "5.000");
        var unit = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT UnitId FROM ProductVariants WHERE VariantId = {v[0]}");
        var other = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT TOP 1 Id FROM Units WHERE Id <> {unit} ORDER BY AllowsFractionalQuantity DESC, Id");
        string[] puts(Reply get) => [JsonDocument.Parse(get.Body).RootElement.GetProperty("sku").GetString()!, JsonDocument.Parse(get.Body).RootElement.GetProperty("salesPrice").GetString()!];

        // approve vs unit change (the variant has an open count: the change is refused whichever runs first)
        var count = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v[0]}"));
        var (sku, price) = (puts(get)[0], puts(get)[1]);
        var first = await RunTogether(
        [
            () => Send(approver, Decide("approve", CountId(count), count.ETag!)),
            () => Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v[0]}", new { sku, unitId = other, salesPrice = price }, ifMatch: get.ETag)),
        ]);
        Assert.Equal("200", first[0].Summary);
        Assert.Equal("409 IN_USE", first[1].Summary);
        Assert.Equal(unit, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT UnitId FROM ProductVariants WHERE VariantId = {v[0]}"));

        // cancel vs unit change on a variant without movements: either order is legal, never a 5xx or a stuck open line
        var get2 = await Send(manager, Request(HttpMethod.Get, $"/api/v1/variants/{v[1]}"));
        var (sku2, price2) = (puts(get2)[0], puts(get2)[1]);
        var count2 = await Send(counter, Create(Body(L(v[1], "WAREHOUSE", "0.000"))));
        var second = await RunTogether(
        [
            () => Send(counter, Decide("cancel", CountId(count2), count2.ETag!)),
            () => Send(manager, Request(HttpMethod.Put, $"/api/v1/variants/{v[1]}", new { sku = sku2, unitId = other, salesPrice = price2 }, ifMatch: get2.ETag)),
        ]);
        Assert.Equal("200", second[0].Summary);
        Assert.Contains(second[1].Summary, new[] { "200", "409 IN_USE" });
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockCountLines WHERE VariantId = {v[1]} AND IsOpen = 1"));

        // whatever happened, no ADJUSTMENT is fractional on an integral unit
        var bad = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            $"SELECT COUNT(*) FROM StockMovements m JOIN ProductVariants p ON p.VariantId = m.VariantId JOIN Units u ON u.Id = p.UnitId WHERE m.MovementType = 'ADJUSTMENT' AND u.AllowsFractionalQuantity = 0 AND m.Quantity <> FLOOR(m.Quantity) AND m.VariantId IN ({v[0]}, {v[1]})");
        Assert.Equal(0, bad);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("cancel")]
    public async Task Reject_and_cancel_need_the_antiforgery_token_on_the_cookie_channel(string action)
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        var noXsrf = await Send(web.Client, Decide(action, 1, "\"x\""));
        var anonymous = await Send(fx.Anonymous(), Decide(action, 1, "\"x\""));

        Assert.Equal("403 CSRF_TOKEN_INVALID", noXsrf.Summary);
        Assert.Equal("401 UNAUTHENTICATED", anonymous.Summary);
    }

    // ---------- reject and cancel ----------

    [Fact]
    public async Task Reject_by_someone_else_frees_the_lines_posts_nothing_and_a_stale_or_repeated_decision_is_409()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));

        var stale = await Send(approver, Decide("reject", CountId(created), "\"AAAAAAAAB9E=\""));
        var rejected = await Send(approver, Decide("reject", CountId(created), created.ETag!));
        var again = await Send(approver, Decide("reject", CountId(created), created.ETag!));
        var currentAgain = await Send(approver, Decide("reject", CountId(created), rejected.ETag!));
        var approve = await Send(approver, Decide("approve", CountId(created), rejected.ETag!));

        Assert.Equal("409 STALE_VERSION", stale.Summary);
        Assert.Equal("200", rejected.Summary);
        Assert.Equal("REJECTED", Status(rejected));
        Assert.Equal("409 STALE_VERSION", again.Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", currentAgain.Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", approve.Summary);
        Assert.Equal(0, await AdjustmentsAsync(v[0]));
        Assert.Equal(5m, await OnHandAsync(v[0], 1));
        Assert.Equal("201", (await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))))).Summary);
    }

    [Fact]
    public async Task Cancel_is_for_the_counter_only_needs_a_fresh_ETag_and_428_without_if_match()
    {
        var counter = fx.Manager();
        var other = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var id = CountId(created);

        Assert.Equal("403 FORBIDDEN", (await Send(other, Decide("cancel", id, created.ETag!))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(counter, Request(HttpMethod.Post, $"{Counts}/{id}/cancel"))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(counter, Decide("cancel", id, "\"AAAAAAAAB9E=\""))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(counter, Decide("cancel", id + 100000, created.ETag!))).Summary);
        var cancelled = await Send(counter, Decide("cancel", id, created.ETag!));
        Assert.Equal("200", cancelled.Summary);
        Assert.Equal("CANCELLED", Status(cancelled));
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(counter, Decide("cancel", id, cancelled.ETag!))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(other, Decide("approve", id, cancelled.ETag!))).Summary);
        Assert.Equal(0, await AdjustmentsAsync(v[0]));
    }

    [Fact]
    public async Task Approve_without_if_match_is_428_and_unknown_is_404_and_roles_without_approval_are_403()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var id = CountId(created);

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(approver, Request(HttpMethod.Post, $"{Counts}/{id}/approve", key: NewKey()))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(approver, Decide("approve", id + 100000, created.ETag!))).Summary);
        Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(AuthRoles.Shelf), Decide("approve", id, created.ETag!))).Summary);
        Assert.Equal(5m, await OnHandAsync(v[0], 1));
    }

    // ---------- reads ----------

    [Fact]
    public async Task Every_role_reads_and_the_list_filters_by_status()
    {
        var counter = fx.Manager();
        var approver = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "5.000");
        await StockAsync(v[1], "5.000");
        var a = await Send(counter, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var b = await Send(counter, Create(Body(L(v[1], "SHELF_AREA", "3.000"))));
        Assert.Equal("200", (await Send(approver, Decide("reject", CountId(a), a.ETag!))).Summary);

        foreach (var role in new[] { AuthRoles.Manager, AuthRoles.Purchasing, AuthRoles.Warehouse, AuthRoles.Shelf, AuthRoles.Sales })
        {
            var client = fx.ClientWithBearer(role);
            Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, Counts))).Summary);
            Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, $"{Counts}/{CountId(b)}"))).Summary);
        }

        var rejected = JsonDocument.Parse((await Send(counter, Request(HttpMethod.Get, $"{Counts}?status=REJECTED&pageSize=100"))).Body).RootElement;
        var submitted = JsonDocument.Parse((await Send(counter, Request(HttpMethod.Get, $"{Counts}?status=SUBMITTED&sort=stockCountId&pageSize=100"))).Body).RootElement;
        Assert.Contains(CountId(a), rejected.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("stockCountId").GetInt64()));
        Assert.All(rejected.GetProperty("items").EnumerateArray(), i => Assert.Equal("REJECTED", i.GetProperty("status").GetString()));
        Assert.Contains(CountId(b), submitted.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("stockCountId").GetInt64()));
        Assert.Equal("404 NOT_FOUND", (await Send(counter, Request(HttpMethod.Get, $"{Counts}/{CountId(a) + 100000}"))).Summary);
    }

    [Fact]
    public async Task List_createdBy_me_returns_only_own_counts_ANDs_with_status_and_totalCount_follows()
    {
        var mine = await OtherManagerAsync();
        var other = await OtherManagerAsync();
        var v = await fx.NewVariantsAsync(3);
        foreach (var variant in v) await StockAsync(variant, "5.000");
        var a = await Send(mine, Create(Body(L(v[0], "SHELF_AREA", "3.000"))));
        var b = await Send(mine, Create(Body(L(v[1], "SHELF_AREA", "3.000"))));
        var c = await Send(other, Create(Body(L(v[2], "SHELF_AREA", "3.000"))));
        Assert.Equal("200", (await Send(other, Decide("reject", CountId(a), a.ETag!))).Summary);

        var all = JsonDocument.Parse((await Send(mine, Request(HttpMethod.Get, $"{Counts}?createdBy=me&pageSize=100"))).Body).RootElement;
        var open = JsonDocument.Parse((await Send(mine, Request(HttpMethod.Get, $"{Counts}?createdBy=me&status=SUBMITTED"))).Body).RootElement;
        var theirs = JsonDocument.Parse((await Send(other, Request(HttpMethod.Get, $"{Counts}?createdBy=me"))).Body).RootElement;

        Assert.Equal([CountId(a), CountId(b)], all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("stockCountId").GetInt64()).Order());
        Assert.Equal(2, all.GetProperty("totalCount").GetInt32());
        Assert.Equal([CountId(b)], open.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("stockCountId").GetInt64()));
        Assert.Equal(1, open.GetProperty("totalCount").GetInt32());
        Assert.Equal([CountId(c)], theirs.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("stockCountId").GetInt64()));
    }
}
