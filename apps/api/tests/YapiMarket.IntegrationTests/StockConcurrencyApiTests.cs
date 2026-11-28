using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// S3-D (c)-(g), (j), (k): real parallel HTTP requests against the real pipeline, handlers, EfTransactionRunner, ledger and LocalDB
/// (RCSI). After every scenario the stock is reconciled and every variant still has its three balance rows. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockConcurrencyApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    /// <summary>Starts every call on the thread pool at (about) the same time and waits for all of them.</summary>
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

    private static string NewKey() => "cc-" + Guid.NewGuid();

    // ---------- (c) ten parallel same-key posts ----------

    [Fact]
    public async Task Ten_parallel_posts_with_the_same_key_write_one_movement_set_and_answer_with_identical_bytes()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(3);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE"), Line(v[0], "SHELF_AREA", "3.000"), Line(v[1]), Line(v[2], "WAREHOUSE", "7.000"));
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(_ =>
            () => Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key))));

        Assert.All(replies, r => Assert.Equal("200", r.Summary)); // the first executes, the nine others wait for it and replay
        Assert.Single(replies.Select(r => r.Body).Distinct(StringComparer.Ordinal));
        Assert.Single(replies.Select(r => r.ETag).Distinct());
        Assert.Single(replies.Select(r => r.ContentType).Distinct());
        Assert.NotEqual(draft.ETag, replies[0].ETag);
        Assert.Equal(4, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(20m, await StockScenario.OnHandSumAsync(fx, v));
        var get = await Send(manager, Request(HttpMethod.Get, Path(draft.Id)));
        Assert.Equal(replies[0].Body, get.Body);
        Assert.Equal(replies[0].ETag, get.ETag);

        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (d) the same key on another document ----------

    [Fact]
    public async Task The_same_key_posted_concurrently_for_two_documents_has_one_winner_and_one_IDEMPOTENCY_KEY_REUSED()
    {
        var manager = fx.Manager();
        for (var round = 0; round < 4; round++)
        {
            var v = await fx.NewVariantsAsync(2);
            var a = await fx.CreateDraftAsync(manager, Line(v[0]));
            var b = await fx.CreateDraftAsync(manager, Line(v[1]));
            var key = NewKey();

            var replies = await RunTogether(
            [
                () => Send(manager, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key)),
                () => Send(manager, Request(HttpMethod.Post, Path(b.Id, "post"), ifMatch: b.ETag, key: key)),
            ]);

            Assert.Equal(["200", "409 IDEMPOTENCY_KEY_REUSED"], replies.Select(r => r.Summary).Order(StringComparer.Ordinal));
            var statuses = new[] { await StockScenario.StatusAsync(manager, a.Id), await StockScenario.StatusAsync(manager, b.Id) };
            Assert.Equal(["DRAFT", "POSTED"], statuses.Order(StringComparer.Ordinal));
            Assert.Equal(1, await StockScenario.MovementCountAsync(fx, v));
            Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        }

        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (e) overlapping drafts ----------

    [Fact]
    public async Task Concurrent_posts_of_overlapping_drafts_give_one_200_and_one_OPENING_BALANCE_EXISTS_never_500()
    {
        var manager = fx.Manager();
        for (var round = 0; round < 4; round++)
        {
            var v = await fx.NewVariantsAsync(3); // v[0] is shared
            var a = await fx.CreateDraftAsync(manager, Line(v[0]), Line(v[1]));
            var b = await fx.CreateDraftAsync(manager, Line(v[0]), Line(v[2]));

            var replies = await RunTogether(
            [
                () => Send(manager, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: NewKey())),
                () => Send(manager, Request(HttpMethod.Post, Path(b.Id, "post"), ifMatch: b.ETag, key: NewKey())),
            ]);

            Assert.Equal(["200", "409 OPENING_BALANCE_EXISTS"], replies.Select(r => r.Summary).Order(StringComparer.Ordinal));
            var loser = replies.Single(r => r.Code is not null);
            Assert.Contains($"Variant {v[0]}", JsonDocument.Parse(loser.Body).RootElement.GetProperty("detail").GetString());
            Assert.Equal(2, await StockScenario.MovementCountAsync(fx, v)); // the winner's two lines only
            Assert.Equal(1, await StockScenario.MovementCountAsync(fx, [v[0]]));
            var statuses = new[] { await StockScenario.StatusAsync(manager, a.Id), await StockScenario.StatusAsync(manager, b.Id) };
            Assert.Equal(["DRAFT", "POSTED"], statuses.Order(StringComparer.Ordinal));
        }

        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (f) reverse-order multi-variant documents ----------

    [Fact]
    public async Task Multi_variant_documents_in_opposite_orders_posted_in_parallel_succeed_with_zero_deadlock_retries()
    {
        var manager = fx.Manager();
        var counter = new RunnerCounter(); // EF retries deadlock victims, so "all 200" alone proves nothing: count executions per request
        await using var counted = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddScoped<ITransactionRunner>(sp => new CountingRunner(new EfTransactionRunner(sp.GetRequiredService<YapiMarketDbContext>()), counter)),
        };
        var poster = AuthHttp.BearerClient(counted, fx.Token(AuthRoles.Manager));
        for (var round = 0; round < 3; round++)
        {
            var v = await fx.NewVariantsAsync(10);
            var g1 = v[..4];
            var g2 = v[4..8];
            var drafts = new[]
            {
                await fx.CreateDraftAsync(manager, g1.Select(id => Line(id, "WAREHOUSE")).ToArray()),                       // ascending
                await fx.CreateDraftAsync(manager, g1.Reverse().Select(id => Line(id, "SHELF_AREA")).ToArray()),             // descending
                await fx.CreateDraftAsync(manager, g2.Reverse().Select(id => Line(id, "WAREHOUSE")).ToArray()),
                await fx.CreateDraftAsync(manager, g2.Select(id => Line(id, "SHELF_AREA")).ToArray()),
                await fx.CreateDraftAsync(manager, Line(v[8], "WAREHOUSE"), Line(v[9], "SHELF_AREA")),                         // crossed pair
                await fx.CreateDraftAsync(manager, Line(v[9], "WAREHOUSE"), Line(v[8], "SHELF_AREA")),
            };

            var replies = await RunTogether(drafts.Select<StockHttp.Draft, Func<Task<Reply>>>(d =>
                () => Send(poster, Request(HttpMethod.Post, Path(d.Id, "post"), ifMatch: d.ETag, key: NewKey()))));

            Assert.All(replies, r => Assert.Equal("200", r.Summary));
            Assert.Equal(4 + 4 + 4 + 4 + 2 + 2, await StockScenario.MovementCountAsync(fx, v));
            Assert.Equal(drafts.Length * (round + 1), counter.Calls);
            Assert.Equal(counter.Calls, counter.Attempts); // no delegate ran twice: not a single deadlock victim or other transient retry
        }

        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (g) parallel replace / cancel / post with the same ETag ----------

    [Fact]
    public async Task Parallel_replace_cancel_and_post_with_the_same_etag_have_one_winner_and_the_rest_STALE_VERSION()
    {
        var manager = fx.Manager();
        for (var round = 0; round < 3; round++)
        {
            var v = await fx.NewVariantsAsync(2);
            var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
            Func<Task<Reply>> Replace(int i) => () => Send(manager,
                Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0], "WAREHOUSE", $"{i + 2}.000"), Line(v[1])), ifMatch: draft.ETag));
            Func<Task<Reply>> Cancel() => () => Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag));
            Func<Task<Reply>> Post() => () => Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()));

            var replies = await RunTogether([Replace(0), Cancel(), Post(), Replace(1), Post(), Cancel()]);

            Assert.Equal(1, replies.Count(r => r.Summary == "200"));
            Assert.Equal(5, replies.Count(r => r.Summary == "409 STALE_VERSION"));
            var status = await StockScenario.StatusAsync(manager, draft.Id);
            var winner = replies.Single(r => r.Summary == "200");
            Assert.Equal(winner.ETag, (await Send(manager, Request(HttpMethod.Get, Path(draft.Id)))).ETag);
            Assert.Equal(status == "POSTED" ? 1 : 0, await StockScenario.MovementCountAsync(fx, v));
        }

        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (j) replay after an API restart ----------

    [Fact]
    public async Task A_same_key_replay_after_an_api_restart_returns_the_stored_bytes_and_writes_nothing()
    {
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(fx.Manager(), Line(v[0]), Line(v[1], "SHELF_AREA", "4.000"));
        var key = NewKey();
        var token = fx.Token(AuthRoles.Manager);

        Reply first;
        await using (var before = new ApiFactory(fx, "Production"))
        {
            first = await Send(AuthHttp.BearerClient(before, token), Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        }

        Assert.Equal("200", first.Summary);
        await using var after = new ApiFactory(fx, "Production"); // a new host over the same database: nothing is kept in memory
        var client = AuthHttp.BearerClient(after, token);
        var replay = await Send(client, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));

        Assert.Equal("200", replay.Summary);
        Assert.Equal(first.Body, replay.Body);
        Assert.Equal(first.ETag, replay.ETag);
        Assert.Equal(first.ContentType, replay.ContentType);
        Assert.Equal(2, await StockScenario.MovementCountAsync(fx, v));
        // other document with the same key is still refused by the new host
        var other = await fx.CreateDraftAsync(client, Line((await fx.NewVariantsAsync(1))[0]));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(client, Request(HttpMethod.Post, Path(other.Id, "post"), ifMatch: other.ETag, key: key))).Summary);

        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- L2: the key is scoped per user ----------

    [Fact]
    public async Task The_same_idempotency_key_from_a_second_manager_is_an_independent_request()
    {
        var other = await fx.SignInMobileAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        var first = fx.Manager();
        var second = AuthHttp.BearerClient(fx.Factory, other.AccessToken);
        var v = await fx.NewVariantsAsync(2);
        var a = await fx.CreateDraftAsync(first, Line(v[0]));
        var b = await fx.CreateDraftAsync(second, Line(v[1]));
        var key = NewKey();

        // concurrently: neither waits for the other (different applock resource), both execute
        var replies = await RunTogether(
        [
            () => Send(first, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key)),
            () => Send(second, Request(HttpMethod.Post, Path(b.Id, "post"), ifMatch: b.ETag, key: key)),
        ]);

        Assert.All(replies, r => Assert.Equal("200", r.Summary));
        Assert.NotEqual(replies[0].Body, replies[1].Body);
        Assert.Equal(2, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(2, await StockScenario.MovementCountAsync(fx, v));

        // the second user never receives the first user's stored answer: the key is bound to the second user's own request (document b)
        // so reusing it for the first user's document is a conflict, not a replay of the first user's response
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(second, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key))).Summary);
        // each user still replays their own
        Assert.Equal(replies[0].Body, (await Send(first, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key))).Body);
        Assert.Equal(replies[1].Body, (await Send(second, Request(HttpMethod.Post, Path(b.Id, "post"), ifMatch: b.ETag, key: key))).Body);

        await StockScenario.AssertIntegrityAsync(fx);
    }
}
