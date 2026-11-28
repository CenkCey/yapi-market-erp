using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// Stock counts (ADR-024, ADR-048 D6/D7), PIPELINE checks only: everything that is decided before a handler touches the StockCounts tables (policy 403, per-line 403, 415,
/// CSRF, 400, 401, 405). The transactional cases of ADR-048 D10 (parallel approvals, sale between count and approve, negative difference against a reservation, duplicate open
/// count, self-approval, idempotent replay) need the StockCount mapping and migration of the persistence layer and are listed as pending in the hand-back.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockCountsApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Counts = "/api/v1/stock-counts";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "count-" + Guid.NewGuid();

    private static object Body(int variantId, string location, string counted = "3.000", string reason = "COUNT") =>
        new { lines = new[] { new { variantId, location, countedQuantity = counted, reason } } };

    // ---------- create: policy, then validation, then the per-line permission ----------

    [Theory]
    [InlineData(AuthRoles.Manager, true)]
    [InlineData(AuthRoles.Shelf, true)]
    [InlineData(AuthRoles.Warehouse, true)]
    [InlineData(AuthRoles.Sales, false)]
    [InlineData(AuthRoles.Purchasing, false)]
    public async Task Create_policy_needs_one_of_the_two_count_permissions(string role, bool passesPolicy)
    {
        var client = fx.ClientWithBearer(role);

        // An empty body passes the policy and is then 400 (never reaches the transaction); a role without a count permission is 403 first.
        var reply = await Send(client, Request(HttpMethod.Post, Counts, new { lines = Array.Empty<object>() }, key: NewKey()));

        Assert.Equal(passesPolicy ? "400 VALIDATION_FAILED" : "403 FORBIDDEN", reply.Summary);
    }

    [Theory]
    [InlineData(AuthRoles.Shelf, "WAREHOUSE")]
    [InlineData(AuthRoles.Warehouse, "SHELF_AREA")]
    public async Task Create_checks_the_location_of_every_line_against_the_callers_count_permission_403(string role, string location)
    {
        var v = await fx.NewVariantsAsync(1);

        var reply = await Send(fx.ClientWithBearer(role), Request(HttpMethod.Post, Counts, Body(v[0], location), key: NewKey()));

        Assert.Equal("403 FORBIDDEN", reply.Summary);
    }

    [Fact]
    public async Task Create_validation_comes_before_the_per_line_permission_and_names_every_key()
    {
        var v = await fx.NewVariantsAsync(1);
        var body = new
        {
            lines = new object[]
            {
                new { variantId = 99999999, location = "WAREHOUSE", countedQuantity = "1.000", reason = "COUNT" },
                new { variantId = v[0], location = "TRANSIT", countedQuantity = "1.5", reason = "BROKEN" },
                new { variantId = v[0], location = "SHELF_AREA", countedQuantity = "1.000", reason = "OTHER" },
            },
        };

        var reply = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Post, Counts, body, key: NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        var keys = JsonDocument.Parse(reply.Body).RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            ["lines[0].variantId", "lines[1].countedQuantity", "lines[1].location", "lines[1].reason", "lines[2].note"],
            keys);
    }

    [Fact]
    public async Task Create_rejects_unknown_members_of_the_body_and_of_a_line()
    {
        var v = await fx.NewVariantsAsync(1);
        var body = new
        {
            lines = new object[] { new { variantId = v[0], location = "SHELF_AREA", countedQuantity = "1.000", reason = "COUNT", extra = 1 } },
            other = true,
        };

        var reply = await Send(fx.Manager(), Request(HttpMethod.Post, Counts, body, key: NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        var keys = JsonDocument.Parse(reply.Body).RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["lines[0].extra", "other"], keys);
    }

    [Fact]
    public async Task Create_requires_the_idempotency_key_json_content_type_csrf_and_authentication()
    {
        var v = await fx.NewVariantsAsync(1);
        var manager = fx.Manager();

        var noKey = await Send(manager, Request(HttpMethod.Post, Counts, Body(v[0], "SHELF_AREA")));
        var plain = Request(HttpMethod.Post, Counts, key: NewKey());
        plain.Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain");
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        var noXsrf = await Send(web.Client, Request(HttpMethod.Post, Counts, Body(v[0], "SHELF_AREA"), key: NewKey()));
        var anonymous = await Send(fx.Anonymous(), Request(HttpMethod.Post, Counts, Body(v[0], "SHELF_AREA"), key: NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", noKey.Summary);
        Assert.True(JsonDocument.Parse(noKey.Body).RootElement.GetProperty("errors").TryGetProperty("Idempotency-Key", out _));
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, plain)).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", noXsrf.Summary);
        Assert.Equal("401 UNAUTHENTICATED", anonymous.Summary);
    }

    // ---------- approve, reject, cancel ----------

    [Theory]
    [InlineData("approve", AuthRoles.Shelf)]
    [InlineData("approve", AuthRoles.Warehouse)]
    [InlineData("approve", AuthRoles.Sales)]
    [InlineData("approve", AuthRoles.Purchasing)]
    [InlineData("reject", AuthRoles.Shelf)]
    [InlineData("reject", AuthRoles.Warehouse)]
    [InlineData("reject", AuthRoles.Sales)]
    [InlineData("reject", AuthRoles.Purchasing)]
    [InlineData("cancel", AuthRoles.Sales)]
    [InlineData("cancel", AuthRoles.Purchasing)]
    public async Task Decisions_need_Stock_Adjust_Approve_and_cancel_needs_a_count_permission(string action, string role)
    {
        var reply = await Send(fx.ClientWithBearer(role), Request(HttpMethod.Post, $"{Counts}/1/{action}", ifMatch: "\"x\"", key: NewKey()));

        Assert.Equal("403 FORBIDDEN", reply.Summary);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("cancel")]
    public async Task Decisions_validate_path_and_headers_before_any_lookup(string action)
    {
        var manager = fx.Manager();
        var key = action == "approve" ? NewKey() : null;

        var badId = await Send(manager, Request(HttpMethod.Post, $"{Counts}/0/{action}", ifMatch: "\"x\"", key: key ?? NewKey()));
        var badMatch = await Send(manager, Request(HttpMethod.Post, $"{Counts}/1/{action}", ifMatch: "W/\"x\"", key: key ?? NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", badId.Summary);
        Assert.True(JsonDocument.Parse(badId.Body).RootElement.GetProperty("errors").TryGetProperty("stockCountId", out _));
        Assert.Equal("400 VALIDATION_FAILED", badMatch.Summary);
        Assert.True(JsonDocument.Parse(badMatch.Body).RootElement.GetProperty("errors").TryGetProperty("If-Match", out _));
    }

    [Fact]
    public async Task Approve_requires_the_idempotency_key_and_csrf_on_the_cookie_channel()
    {
        var manager = fx.Manager();
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        var noKey = await Send(manager, Request(HttpMethod.Post, $"{Counts}/1/approve", ifMatch: "\"x\""));
        var noXsrf = await Send(web.Client, Request(HttpMethod.Post, $"{Counts}/1/approve", ifMatch: "\"x\"", key: NewKey()));

        Assert.Equal("400 VALIDATION_FAILED", noKey.Summary);
        Assert.True(JsonDocument.Parse(noKey.Body).RootElement.GetProperty("errors").TryGetProperty("Idempotency-Key", out _));
        Assert.Equal("403 CSRF_TOKEN_INVALID", noXsrf.Summary);
    }

    // ---------- reads and routing ----------

    [Fact]
    public async Task Reads_validate_the_path_id_and_the_list_query_before_touching_the_database()
    {
        var shelf = fx.ClientWithBearer(AuthRoles.Shelf);

        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Get, $"{Counts}/abc"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Get, $"{Counts}?status=submitted"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Get, $"{Counts}?sort=price"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Get, $"{Counts}?pageSize=101"))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, Counts))).Summary);
    }

    [Theory]
    [InlineData("ME")]
    [InlineData("")]
    [InlineData("all")]
    public async Task List_createdBy_accepts_only_the_literal_me(string value)
    {
        var reply = await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{Counts}?createdBy={value}"));

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.True(JsonDocument.Parse(reply.Body).RootElement.GetProperty("errors").TryGetProperty("createdBy", out _));
        Assert.Equal("200", (await Send(fx.ClientWithBearer(AuthRoles.Shelf), Request(HttpMethod.Get, $"{Counts}?createdBy=me"))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, $"{Counts}?createdBy=x"))).Summary);
    }

    [Theory]
    [InlineData("/api/v1/stock-counts/1/approve", "POST")]
    [InlineData("/api/v1/stock-counts/1/reject", "POST")]
    [InlineData("/api/v1/stock-counts/1/cancel", "POST")]
    [InlineData("/api/v1/stock-counts/1", "GET")]
    [InlineData("/api/v1/stock-counts", "GET, POST")]
    public async Task Wrong_method_is_405_with_the_allow_header(string path, string allow)
    {
        var response = await fx.Manager().SendAsync(new HttpRequestMessage(HttpMethod.Delete, path), Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(allow, string.Join(", ", response.Content.Headers.Allow));
    }
}
