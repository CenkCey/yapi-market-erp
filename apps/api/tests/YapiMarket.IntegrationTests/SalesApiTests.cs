using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-048 D10 (sales): real parallel HTTP requests against the real pipeline, SaleHandlers, EfTransactionRunner, ledger and LocalDB (RCSI). Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class SalesApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Sales = "/api/v1/sales";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "sale-" + Guid.NewGuid();

    private static object Body(params (int Variant, string Qty)[] lines) => new { lines = lines.Select(l => new { variantId = l.Variant, quantity = l.Qty }).ToArray() };

    private static HttpRequestMessage Create(object body, string? key = null) => Request(HttpMethod.Post, Sales, body, key: key ?? NewKey());

    private static HttpRequestMessage CancelRequest(long id, string ifMatch, string? key = null, string reason = "Customer changed mind") =>
        Request(HttpMethod.Post, $"{Sales}/{id}/cancel", new { reason }, ifMatch: ifMatch, key: key ?? NewKey());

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

    /// <summary>Puts stock on the shelf and in the warehouse through a real opening balance (the ledger stays reconcilable).</summary>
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

    private Task<decimal> ShelfAsync(int variantId) =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {variantId} AND LocationId = 1");

    private Task<int> SaleMovementsAsync(string type, IEnumerable<int> variantIds) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockMovements WHERE MovementType = '{type}' AND VariantId IN ({StockScenario.InList(variantIds)})");

    private static long SaleId(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.GetProperty("saleId").GetInt64();

    // ---------- create: happy path, price copy, replay ----------

    [Fact]
    public async Task Create_reduces_the_shelf_only_copies_the_price_and_replay_returns_the_same_bytes_Location_and_ETag()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2); // prices 10.00 and 11.00
        await StockAsync(v[0], "5.000", "7.000");
        await StockAsync(v[1], "3.000");
        var key = NewKey();
        var body = Body((v[0], "2.000"), (v[1], "1.000"));

        var first = await Send(manager, Create(body, key));

        Assert.Equal("201", first.Summary);
        Assert.Equal($"{Sales}/{SaleId(first)}", first.Location);
        Assert.NotNull(first.ETag);
        var doc = JsonDocument.Parse(first.Body).RootElement;
        Assert.Equal("COMPLETED", doc.GetProperty("status").GetString());
        Assert.Equal(["10.00", "11.00"], doc.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("unitPrice").GetString()));
        Assert.Equal(3m, await ShelfAsync(v[0]));
        Assert.Equal(7m, await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM StockBalances WHERE VariantId = {v[0]} AND LocationId = 2"));

        // A later price change does not touch the stored copy.
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET SalesPrice = 99.00 WHERE VariantId = {v[0]}");
        var get = await Send(manager, Request(HttpMethod.Get, $"{Sales}/{SaleId(first)}"));
        Assert.Equal(first.Body, get.Body);
        Assert.Equal(first.ETag, get.ETag);

        // Retry with the same key and the same lines in another order: the stored response, Location and ETag included, no second sale.
        var replay = await Send(manager, Create(Body((v[1], "1.000"), (v[0], "2.000")), key));
        Assert.Equal("201", replay.Summary);
        Assert.Equal(first.Body, replay.Body);
        Assert.Equal(first.ETag, replay.ETag);
        Assert.Equal(first.Location, replay.Location);
        Assert.Equal(3m, await ShelfAsync(v[0]));
        Assert.Equal(2, await SaleMovementsAsync("SALE", v));

        // Same key, other body: 409.
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(manager, Create(Body((v[0], "1.000")), key))).Summary);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Create_business_conflicts_write_nothing()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(3);
        var frac = await fx.NewVariantsAsync(1, fractional: true);
        await StockAsync(v[0], "5.000");
        await StockAsync(v[1], "5.000");
        await StockAsync(frac[0], "5.000");
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v[1]}");

        Assert.Equal("409 INSUFFICIENT_STOCK", (await Send(manager, Create(Body((v[0], "6.000"))))).Summary);
        Assert.Equal("409 INSUFFICIENT_STOCK", (await Send(manager, Create(Body((v[2], "1.000"))))).Summary); // never stocked
        Assert.Equal("409 VARIANT_INACTIVE", (await Send(manager, Create(Body((v[0], "1.000"), (v[1], "1.000"))))).Summary);
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(manager, Create(Body((v[0], "1.500"))))).Summary);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Get, Sales))).Summary);
        Assert.Equal(5m, await ShelfAsync(v[0]));
        Assert.Equal(0, await SaleMovementsAsync("SALE", v));
        Assert.Equal("201", (await Send(manager, Create(Body((frac[0], "1.500"))))).Summary);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Warehouse_stock_alone_does_not_cover_a_sale()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "0.000", "50.000");

        Assert.Equal("409 INSUFFICIENT_STOCK", (await Send(fx.Manager(), Create(Body((v[0], "1.000"))))).Summary);
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Ten_parallel_sales_of_the_last_unit_give_exactly_one_201_and_nine_409()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "1.000");
        var manager = fx.Manager();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(_ => () => Send(manager, Create(Body((v[0], "1.000"))))));

        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.Equal(9, replies.Count(r => r.Summary == "409 INSUFFICIENT_STOCK"));
        Assert.Equal(0m, await ShelfAsync(v[0]));
        Assert.Equal(1, await SaleMovementsAsync("SALE", v));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Ten_parallel_sales_with_the_same_key_create_one_sale_and_answer_with_identical_bytes()
    {
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "20.000");
        await StockAsync(v[1], "20.000");
        var manager = fx.Manager();
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(_ =>
            () => Send(manager, Create(Body((v[0], "2.000"), (v[1], "3.000")), key))));

        Assert.All(replies, r => Assert.Equal("201", r.Summary));
        Assert.Single(replies.Select(r => r.Body).Distinct(StringComparer.Ordinal));
        Assert.Single(replies.Select(r => r.ETag).Distinct());
        Assert.Single(replies.Select(r => r.Location).Distinct());
        Assert.Equal(18m, await ShelfAsync(v[0]));
        Assert.Equal(17m, await ShelfAsync(v[1]));
        Assert.Equal(2, await SaleMovementsAsync("SALE", v));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Baskets_in_opposite_order_do_not_deadlock()
    {
        var v = await fx.NewVariantsAsync(3);
        foreach (var id in v) await StockAsync(id, "100.000");
        var manager = fx.Manager();

        var calls = Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(i => () => Send(manager,
            Create(i % 2 == 0 ? Body((v[0], "1.000"), (v[1], "1.000"), (v[2], "1.000")) : Body((v[2], "1.000"), (v[1], "1.000"), (v[0], "1.000")))));
        var replies = await RunTogether(calls);

        Assert.All(replies, r => Assert.Equal("201", r.Summary));
        Assert.All(v, id => Assert.Equal(90m, ShelfAsync(id).GetAwaiter().GetResult()));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- cancel ----------

    [Fact]
    public async Task Cancel_restores_the_shelf_replays_and_a_double_cancel_posts_once()
    {
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "5.000");
        await StockAsync(v[1], "5.000");
        var manager = fx.Manager();
        var created = await Send(manager, Create(Body((v[0], "2.000"), (v[1], "2.000"))));
        var id = SaleId(created);
        var key = NewKey();

        var cancelled = await Send(manager, CancelRequest(id, created.ETag!, key));

        Assert.Equal("200", cancelled.Summary);
        var doc = JsonDocument.Parse(cancelled.Body).RootElement;
        Assert.Equal("CANCELLED", doc.GetProperty("status").GetString());
        Assert.Equal("Customer changed mind", doc.GetProperty("cancelReason").GetString());
        Assert.NotEqual(created.ETag, cancelled.ETag);
        Assert.Equal(5m, await ShelfAsync(v[0]));
        Assert.Equal(5m, await ShelfAsync(v[1]));
        Assert.Equal(2, await SaleMovementsAsync("SALE_REVERSAL", v));

        // Same key replays the stored response even with the outdated If-Match.
        var replay = await Send(manager, CancelRequest(id, created.ETag!, key));
        Assert.Equal("200", replay.Summary);
        Assert.Equal(cancelled.Body, replay.Body);
        Assert.Equal(cancelled.ETag, replay.ETag);
        // New key: STALE_VERSION with the old tag, INVALID_STATE_TRANSITION with the current one.
        Assert.Equal("409 STALE_VERSION", (await Send(manager, CancelRequest(id, created.ETag!))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(manager, CancelRequest(id, cancelled.ETag!))).Summary);
        Assert.Equal(2, await SaleMovementsAsync("SALE_REVERSAL", v));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Ten_parallel_cancels_with_different_keys_and_the_same_etag_post_the_reversal_once()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "4.000");
        var manager = fx.Manager();
        var created = await Send(manager, Create(Body((v[0], "3.000"))));

        var replies = await RunTogether(Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(_ =>
            () => Send(manager, CancelRequest(SaleId(created), created.ETag!))));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(9, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        Assert.Equal(4m, await ShelfAsync(v[0]));
        Assert.Equal(1, await SaleMovementsAsync("SALE_REVERSAL", v));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Cancel_is_allowed_after_the_variant_was_deactivated_and_a_sale_made_in_between_is_kept()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var manager = fx.Manager();
        var first = await Send(manager, Create(Body((v[0], "2.000"))));
        var second = await Send(manager, Create(Body((v[0], "1.000"))));
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE ProductVariants SET IsActive = 0 WHERE VariantId = {v[0]}");

        Assert.Equal("409 VARIANT_INACTIVE", (await Send(manager, Create(Body((v[0], "1.000"))))).Summary);
        var cancelled = await Send(manager, CancelRequest(SaleId(first), first.ETag!));

        Assert.Equal("200", cancelled.Summary);
        Assert.False(JsonDocument.Parse(cancelled.Body).RootElement.GetProperty("lines")[0].GetProperty("isActive").GetBoolean());
        Assert.Equal(4m, await ShelfAsync(v[0]));
        Assert.Equal("COMPLETED", JsonDocument.Parse((await Send(manager, Request(HttpMethod.Get, $"{Sales}/{SaleId(second)}"))).Body).RootElement.GetProperty("status").GetString());
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Cancel_error_order_400_404_428_and_a_blank_reason()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "2.000");
        var created = await Send(manager, Create(Body((v[0], "1.000"))));

        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, CancelRequest(SaleId(created), created.ETag!, reason: "   "))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, $"{Sales}/abc/cancel", new { reason = "x" }, ifMatch: created.ETag, key: NewKey()))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, CancelRequest(987654321, created.ETag!))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Post, $"{Sales}/{SaleId(created)}/cancel", new { reason = "x" }, key: NewKey()))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Get, $"{Sales}/987654321"))).Summary);
        Assert.Equal(1m, await ShelfAsync(v[0]));
    }

    [Fact]
    public async Task Create_input_errors_are_400_with_the_contract_keys()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);

        var bad = await Send(manager, Create(Body((v[0], "0.000"), (v[0], "1.000"), (99999999, "1.000"))));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        var errors = JsonDocument.Parse(bad.Body).RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["lines[0].quantity", "lines[1].variantId", "lines[2].variantId"], errors);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, Sales, Body((v[0], "1.000"))))).Summary); // no Idempotency-Key
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Create(new { lines = Array.Empty<object>() }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Create(new { lines = new[] { new { variantId = v[0], quantity = "1.000", price = "1.00" } } }))).Summary);
    }

    [Fact]
    public async Task A_short_second_line_fails_the_whole_basket_and_the_first_line_stock_is_untouched()
    {
        var v = await fx.NewVariantsAsync(2);
        await StockAsync(v[0], "5.000");
        await StockAsync(v[1], "1.000");
        var manager = fx.Manager();

        var reply = await Send(manager, Create(Body((v[0], "2.000"), (v[1], "2.000"))));

        Assert.Equal("409 INSUFFICIENT_STOCK", reply.Summary);
        Assert.Contains($"variant {v[1]}", JsonDocument.Parse(reply.Body).RootElement.GetProperty("detail").GetString());
        Assert.Equal(5m, await ShelfAsync(v[0]));
        Assert.Equal(1m, await ShelfAsync(v[1]));
        Assert.Equal(0, await SaleMovementsAsync("SALE", v));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM SaleLines WHERE VariantId IN ({StockScenario.InList(v)})"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task More_than_100_lines_is_400_on_the_lines_key()
    {
        var v = await fx.NewVariantsAsync(1);
        var lines = Enumerable.Range(0, 101).Select(_ => (v[0], "1.000")).ToArray();

        var reply = await Send(fx.Manager(), Create(Body(lines)));

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.True(JsonDocument.Parse(reply.Body).RootElement.GetProperty("errors").TryGetProperty("lines", out _));
    }

    [Fact]
    public async Task Cancel_requires_the_idempotency_key_json_content_type_csrf_and_authentication()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var created = await Send(fx.Manager(), Create(Body((v[0], "1.000"))));
        var id = SaleId(created);
        var path = $"{Sales}/{id}/cancel";
        var manager = fx.Manager();

        var noKey = await Send(manager, Request(HttpMethod.Post, path, new { reason = "x" }, ifMatch: created.ETag));
        var plain = Request(HttpMethod.Post, path, ifMatch: created.ETag, key: NewKey());
        plain.Content = new StringContent("{\"reason\":\"x\"}", System.Text.Encoding.UTF8, "text/plain");
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        var noXsrf = await Send(web.Client, CancelRequest(id, created.ETag!));
        var anonymous = await Send(fx.Anonymous(), CancelRequest(id, created.ETag!));

        Assert.Equal("400 VALIDATION_FAILED", noKey.Summary);
        Assert.True(JsonDocument.Parse(noKey.Body).RootElement.GetProperty("errors").TryGetProperty("Idempotency-Key", out _));
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, plain)).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", noXsrf.Summary);
        Assert.Equal("401 UNAUTHENTICATED", anonymous.Summary);
        Assert.Equal(4m, await ShelfAsync(v[0]));
        Assert.Equal("COMPLETED", JsonDocument.Parse((await Send(manager, Request(HttpMethod.Get, $"{Sales}/{id}"))).Body).RootElement.GetProperty("status").GetString());
    }

    // ---------- roles ----------

    [Theory]
    [InlineData(AuthRoles.Manager, true, true)]
    [InlineData(AuthRoles.Sales, true, false)]
    [InlineData(AuthRoles.Shelf, false, false)]
    [InlineData(AuthRoles.Warehouse, false, false)]
    [InlineData(AuthRoles.Purchasing, false, false)]
    public async Task Role_matrix_create_needs_Sales_Create_cancel_needs_Sales_Cancel_and_every_role_reads(string role, bool canCreate, bool canCancel)
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "10.000");
        var manager = fx.Manager();
        var seeded = await Send(manager, Create(Body((v[0], "1.000"))));
        var client = fx.ClientWithBearer(role);

        var create = await Send(client, Create(Body((v[0], "1.000"))));
        var cancel = await Send(client, CancelRequest(SaleId(seeded), seeded.ETag!));

        Assert.Equal(canCreate ? "201" : "403 FORBIDDEN", create.Summary);
        Assert.Equal(canCancel ? "200" : "403 FORBIDDEN", cancel.Summary);
        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, Sales))).Summary);
        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, $"{Sales}/{SaleId(seeded)}"))).Summary);
        Assert.Equal(canCreate ? (canCancel ? 9m : 8m) : 9m, await ShelfAsync(v[0]));
    }

    [Fact]
    public async Task Cookie_channel_needs_the_antiforgery_token_and_anonymous_is_401()
    {
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "3.000");
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Sales]));

        var noXsrf = await Send(web.Client, Create(Body((v[0], "1.000"))));
        var withXsrf = await Send(web.Client, Request(HttpMethod.Post, Sales, Body((v[0], "1.000")), key: NewKey(), xsrf: web.Xsrf));
        var anonymous = await Send(fx.Anonymous(), Create(Body((v[0], "1.000"))));

        Assert.Equal("403 CSRF_TOKEN_INVALID", noXsrf.Summary);
        Assert.Equal("201", withXsrf.Summary);
        Assert.Equal("401 UNAUTHENTICATED", anonymous.Summary);
    }

    [Fact]
    public async Task List_pages_filters_by_status_and_rejects_unknown_values()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        await StockAsync(v[0], "5.000");
        var a = await Send(manager, Create(Body((v[0], "1.000"))));
        await Send(manager, Create(Body((v[0], "1.000"))));
        Assert.Equal("200", (await Send(manager, CancelRequest(SaleId(a), a.ETag!))).Summary);

        var cancelled = JsonDocument.Parse((await Send(manager, Request(HttpMethod.Get, $"{Sales}?status=CANCELLED&pageSize=100"))).Body).RootElement;
        var all = JsonDocument.Parse((await Send(manager, Request(HttpMethod.Get, $"{Sales}?sort=saleId&pageSize=100"))).Body).RootElement;

        Assert.Contains(SaleId(a), cancelled.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("saleId").GetInt64()));
        Assert.All(cancelled.GetProperty("items").EnumerateArray(), i => Assert.Equal("CANCELLED", i.GetProperty("status").GetString()));
        Assert.True(all.GetProperty("totalCount").GetInt32() >= 2);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, $"{Sales}?status=completed"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, $"{Sales}?sort=price"))).Summary);
    }
}
