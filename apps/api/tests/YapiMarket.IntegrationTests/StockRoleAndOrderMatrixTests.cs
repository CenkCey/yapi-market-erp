using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// S3-D (a), (b) and the ADR-045 M1 integration test: five roles x all eight stock operations, the order of the request pipeline
/// (401, CSRF, 403, 415, 400, 404, 428, replay, 409 family) and "no If-Match = 404/428 without the document lock". Own fixture = own
/// throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockRoleAndOrderMatrixTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    // ---------- (a) role matrix ----------

    public static TheoryData<string> Roles => new(AuthRoles.All);

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task Role_matrix_every_role_reads_everything_and_only_the_manager_writes(string role)
    {
        var v = await fx.NewVariantsAsync(4);
        var manager = fx.Manager();
        var toReplace = await fx.CreateDraftAsync(manager, Line(v[0]));
        var toPost = await fx.CreateDraftAsync(manager, Line(v[1]));
        var toCancel = await fx.CreateDraftAsync(manager, Line(v[2]));
        var client = fx.ClientWithBearer(role);
        var isManager = role == AuthRoles.Manager;

        // the four reads: Stock.Read is granted to every role
        foreach (var path in new[]
                 {
                     "/api/v1/stock/balances", "/api/v1/stock/movements", Documents, Path(toReplace.Id),
                 })
        {
            Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, path))).Summary);
        }

        // the four writes: OpeningBalance.Post is granted to the Manager only
        var replies = new[]
        {
            await Send(client, Request(HttpMethod.Post, Documents, Lines(Line(v[3])))),
            await Send(client, Request(HttpMethod.Put, Path(toReplace.Id, "lines"), Lines(Line(v[0], "SHELF_AREA", "2.000")), ifMatch: toReplace.ETag)),
            await Send(client, Request(HttpMethod.Post, Path(toPost.Id, "post"), ifMatch: toPost.ETag, key: "role-" + Guid.NewGuid())),
            await Send(client, Request(HttpMethod.Post, Path(toCancel.Id, "cancel"), ifMatch: toCancel.ETag)),
        };

        if (isManager)
        {
            Assert.Equal(["201", "200", "200", "200"], replies.Select(r => r.Summary));
            Assert.Equal(1, await StockScenario.MovementCountAsync(fx, [v[1]]));
        }
        else
        {
            Assert.All(replies, r => Assert.Equal("403 FORBIDDEN", r.Summary));
            Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
            Assert.Equal("DRAFT", await StockScenario.StatusAsync(manager, toPost.Id));
            Assert.Equal("DRAFT", await StockScenario.StatusAsync(manager, toCancel.Id));
            Assert.Equal(toReplace.Body, (await Send(manager, Request(HttpMethod.Get, Path(toReplace.Id)))).Body); // replace did nothing
        }

        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task A_role_unknown_to_the_permission_map_is_403_on_all_eight_operations_and_on_getVariantById()
    {
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(fx.Manager(), Line(v[0]));
        var client = fx.ClientWithBearer("Intern");

        var replies = new[]
        {
            await Send(client, Request(HttpMethod.Get, "/api/v1/stock/balances")),
            await Send(client, Request(HttpMethod.Get, "/api/v1/stock/movements")),
            await Send(client, Request(HttpMethod.Get, Documents)),
            await Send(client, Request(HttpMethod.Get, Path(draft.Id))),
            await Send(client, Request(HttpMethod.Post, Documents, Lines(Line(v[0])))),
            await Send(client, Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: draft.ETag)),
            await Send(client, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "k-" + Guid.NewGuid())),
            await Send(client, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag)),
            await Send(client, Request(HttpMethod.Get, $"/api/v1/variants/{v[0]}")),
        };

        Assert.All(replies, r => Assert.Equal("403 FORBIDDEN", r.Summary));
    }

    [Fact]
    public async Task GetVariantById_requires_both_catalog_read_and_stock_read()
    {
        // No role holds only one of the two, so the requirement is pinned on the endpoint metadata itself.
        var endpoint = fx.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Single(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "getVariantById");
        var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToArray();

        Assert.Contains(AuthPermissions.CatalogRead, policies);
        Assert.Contains(AuthPermissions.StockRead, policies);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task GetVariantById_has_the_stock_member_for_every_role(string role)
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE", "5.000"), Line(v[0], "SHELF_AREA", "3.000"));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "k-" + Guid.NewGuid()))).Summary);

        var reply = await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, $"/api/v1/variants/{v[0]}"));

        Assert.Equal("200", reply.Summary);
        var stock = JsonDocument.Parse(reply.Body).RootElement.GetProperty("stock");
        Assert.Equal("3.000", stock.GetProperty("shelf").GetProperty("onHand").GetString());
        Assert.Equal("5.000", stock.GetProperty("warehouse").GetProperty("onHand").GetString());
        Assert.Equal("0.000", stock.GetProperty("inTransit").GetProperty("onHand").GetString());
        Assert.Equal("0.000", stock.GetProperty("warehouse").GetProperty("reserved").GetString());
        Assert.Equal("8.000", stock.GetProperty("total").GetString());
        Assert.False(JsonDocument.Parse(reply.Body).RootElement.GetProperty("unit").GetProperty("allowsFractionalQuantity").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task ListVariants_items_carry_unit_allowsFractionalQuantity_and_no_stock(string role)
    {
        var reply = await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, "/api/v1/variants?pageSize=100"));

        Assert.Equal("200", reply.Summary);
        var items = JsonDocument.Parse(reply.Body).RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.NotEmpty(items);
        foreach (var item in items)
        {
            var unit = item.GetProperty("unit");
            var flag = unit.GetProperty("allowsFractionalQuantity");
            Assert.True(flag.ValueKind is JsonValueKind.True or JsonValueKind.False);
            if (unit.GetProperty("code").GetString() == "BAG")
            {
                Assert.False(flag.GetBoolean());
            }

            Assert.False(item.TryGetProperty("stock", out _)); // the list item gains no stock field (contract 0.5.0)
        }
    }

    // ---------- (b) order matrix ----------

    [Fact]
    public async Task Order_401_then_csrf_then_403_then_415_then_400_on_create_and_replace()
    {
        var v = await fx.NewVariantsAsync(1);
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        var wrongType = () => new StringContent("{ not json", Encoding.UTF8, "text/plain");

        // 401 beats everything else on the request
        var anonymous = fx.Anonymous();
        var badCreate = Request(HttpMethod.Post, Documents);
        badCreate.Content = wrongType();
        Assert.Equal("401 UNAUTHENTICATED", (await Send(anonymous, badCreate)).Summary);
        var badReplace = Request(HttpMethod.Put, $"{Documents}/abc/lines", ifMatch: "abc");
        badReplace.Content = wrongType();
        Assert.Equal("401 UNAUTHENTICATED", (await Send(anonymous, badReplace)).Summary);

        // cookie channel: CSRF beats permission, permission beats 415
        var shelf = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var noToken = Request(HttpMethod.Post, Documents);
        noToken.Content = wrongType();
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(shelf.Client, noToken)).Summary);
        var withToken = Request(HttpMethod.Post, Documents, xsrf: shelf.Xsrf);
        withToken.Content = wrongType();
        Assert.Equal("403 FORBIDDEN", (await Send(shelf.Client, withToken)).Summary);
        var managerWeb = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        var managerNoToken = Request(HttpMethod.Put, $"{Documents}/abc/lines", ifMatch: "abc");
        managerNoToken.Content = wrongType();
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(managerWeb.Client, managerNoToken)).Summary);

        // 415 beats 400 (malformed id, malformed If-Match, unparsable body) on create and replace
        var create415 = Request(HttpMethod.Post, Documents);
        create415.Content = wrongType();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, create415)).Summary);
        var replace415 = Request(HttpMethod.Put, $"{Documents}/abc/lines", ifMatch: "abc");
        replace415.Content = wrongType();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, replace415)).Summary);

        // with the right media type the header and path problems are reported together, each under its own key
        var replace400 = await Send(manager, Request(HttpMethod.Put, $"{Documents}/abc/lines", new { lines = Array.Empty<object>() }, ifMatch: "abc"));
        Assert.Equal("400 VALIDATION_FAILED", replace400.Summary);
        Assert.Equal(["If-Match", "openingBalanceId"], // the lines rule (1-1000) is the handler's, it never runs here
            JsonDocument.Parse(replace400.Body).RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order());

        // 400 (body) beats 404 and beats 409 STALE_VERSION on replace
        var bad = new { lines = new[] { Line(999_999_999) } };
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, Path(9_000_000_000_000, "lines"), bad))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, Path(draft.Id, "lines"), bad, ifMatch: "\"stale\""))).Summary);
        Assert.Equal(draft.Body, (await Send(manager, Request(HttpMethod.Get, Path(draft.Id)))).Body); // nothing changed
    }

    [Fact]
    public async Task Order_400_then_404_then_428_on_post_and_cancel_and_replace()
    {
        var v = await fx.NewVariantsAsync(1);
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        const long Unknown = 9_000_000_000_000;

        foreach (var (method, action, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Post, "post", null), (HttpMethod.Post, "cancel", null), (HttpMethod.Put, "lines", Lines(Line(v[0]))),
                 })
        {
            var key = action == "post" ? "k-" + Guid.NewGuid() : null;
            // malformed If-Match: 400 even for an unknown document
            Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(method, Path(Unknown, action), body, ifMatch: "abc", key: key))).Summary);
            // missing If-Match: 404 for an unknown document, 428 for a known one
            Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(method, Path(Unknown, action), body, key: key))).Summary);
            Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(method, Path(draft.Id, action), body, key: key))).Summary);
            // present If-Match on an unknown document: 404
            Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(method, Path(Unknown, action), body, ifMatch: draft.ETag, key: key))).Summary);
        }

        // post: a missing key is 400 and beats 404 and 428
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, Path(Unknown, "post")))).Summary);
        Assert.Equal("DRAFT", await StockScenario.StatusAsync(manager, draft.Id));
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
    }

    [Fact]
    public async Task Order_after_428_on_post_replay_then_key_reused_then_stale_then_state_then_opening_exists()
    {
        var v = await fx.NewVariantsAsync(3);
        var manager = fx.Manager();
        var a = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE"));
        var b = await fx.CreateDraftAsync(manager, Line(v[1], "WAREHOUSE"));
        var cancelledOverlap = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE"));
        var overlap = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE"), Line(v[2], "WAREHOUSE"));
        var key = "order-" + Guid.NewGuid();

        var first = await Send(manager, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key));
        Assert.Equal("200", first.Summary);

        // 428 beats the replay
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Post, Path(a.Id, "post"), key: key))).Summary);
        // the replay beats STALE_VERSION and INVALID_STATE_TRANSITION: the stale tag of the first call returns the stored answer
        var replay = await Send(manager, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key));
        Assert.Equal("200", replay.Summary);
        Assert.Equal(first.Body, replay.Body);
        Assert.Equal(first.ETag, replay.ETag);
        // KeyReused (another document, stale tag) beats STALE_VERSION
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(manager, Request(HttpMethod.Post, Path(b.Id, "post"), ifMatch: "\"stale\"", key: key))).Summary);
        // STALE_VERSION beats INVALID_STATE_TRANSITION
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: "k-" + Guid.NewGuid()))).Summary);
        // INVALID_STATE_TRANSITION beats OPENING_BALANCE_EXISTS (a cancelled document whose lines overlap a posted opening)
        var cancelled = await Send(manager, Request(HttpMethod.Post, Path(cancelledOverlap.Id, "cancel"), ifMatch: cancelledOverlap.ETag));
        Assert.Equal("200", cancelled.Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION",
            (await Send(manager, Request(HttpMethod.Post, Path(cancelledOverlap.Id, "post"), ifMatch: cancelled.ETag, key: "k-" + Guid.NewGuid()))).Summary);
        // a draft that overlaps: OPENING_BALANCE_EXISTS last, and nothing of it was written
        Assert.Equal("409 OPENING_BALANCE_EXISTS", (await Send(manager, Request(HttpMethod.Post, Path(overlap.Id, "post"), ifMatch: overlap.ETag, key: "k-" + Guid.NewGuid()))).Summary);
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, [v[2]]));
        Assert.Equal(1, await StockScenario.MovementCountAsync(fx, [v[0]]));

        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task Order_on_cancel_and_replace_after_428_is_stale_then_state()
    {
        var v = await fx.NewVariantsAsync(1);
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        var cancelled = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag));

        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: cancelled.ETag))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: draft.ETag))).Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(manager, Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: cancelled.ETag))).Summary);
    }

    // ---------- ADR-045 M1 ----------

    [Fact]
    public async Task Without_if_match_a_held_document_lock_gives_428_fast_and_an_unknown_id_404_fast_never_503()
    {
        var v = await fx.NewVariantsAsync(2);
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        var other = await fx.CreateDraftAsync(manager, Line(v[1]));
        var key = "m1-" + Guid.NewGuid();

        await using (await HeldLock.DocumentRowAsync(fx, draft.Id, Ct))
        {
            var replies = new[]
            {
                await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), key: key)),
                await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"))),
                await Send(manager, Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])))),
            };
            Assert.All(replies, r => Assert.Equal("428 PRECONDITION_REQUIRED", r.Summary));

            var unknown = new[]
            {
                await Send(manager, Request(HttpMethod.Post, Path(9_000_000_000_000, "post"), key: key)),
                await Send(manager, Request(HttpMethod.Post, Path(9_000_000_000_000, "cancel"))),
                await Send(manager, Request(HttpMethod.Put, Path(9_000_000_000_000, "lines"), Lines(Line(v[0])))),
            };
            Assert.All(unknown, r => Assert.Equal("404 NOT_FOUND", r.Summary));

            // another document is not blocked by the held row
            Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(other.Id, "cancel"), ifMatch: other.ETag))).Summary);

            // the lock queue is never entered: far below the 5 s lock timeout
            Assert.All(replies.Concat(unknown), r => Assert.True(r.Elapsed < TimeSpan.FromSeconds(2.5), $"{r.Summary} took {r.Elapsed}"));
        }

        Assert.Equal("DRAFT", await StockScenario.StatusAsync(manager, draft.Id));
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key))).Summary); // the lock is gone
        await StockScenario.AssertIntegrityAsync(fx);
    }
}
