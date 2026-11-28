using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Support;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.UserTestKit;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-057 P2 (contract 0.5.23): the company-side support API. Own fixture = own throwaway database.</summary>
[Trait("Category", "LocalDb")]
public class SupportApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Requests = "/api/v1/support-requests";
    private const string Actions = "/api/v1/support-actions";
    private readonly UserTestKit _k = new(fx);

    private static object NewBody(string? title = null) => new
    {
        category = "ERROR", title = title ?? "Kaydet çalışmıyor", body = "Satış ekranında hata var.", clientChannel = "web",
        appVersion = "0.5.23", route = "/satislar/yeni", lastTraceId = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
    };

    private sealed record Made(Guid Id, string ETag, JsonElement Body);

    private static async Task<Made> CreateAsync(Actor who, object? body = null)
    {
        var response = await SendAsync(who, HttpMethod.Post, Requests, body ?? NewBody());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await BodyAsync(response);
        var id = json.GetProperty("supportRequestId").GetGuid();
        Assert.Equal("/api/v1/support-requests/" + id.ToString("D"), response.Headers.Location!.OriginalString);
        return new Made(id, response.Headers.ETag!.Tag, json);
    }

    private static Task<HttpResponseMessage> Reply(Actor who, Guid id, string text = "Yanıt", string? lastTraceId = null) =>
        SendAsync(who, HttpMethod.Post, $"{Requests}/{id:D}/messages", lastTraceId is null ? new { body = text } : new { body = text, lastTraceId });

    private static Task<HttpResponseMessage> Close(Actor who, Guid id, string? tag) => SendAsync(who, HttpMethod.Post, $"{Requests}/{id:D}/close", null, tag);

    private static async Task<JsonElement> GetAsync(Actor who, Guid id)
    {
        var response = await SendAsync(who, HttpMethod.Get, $"{Requests}/{id:D}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await BodyAsync(response);
    }

    private async Task SetStatusAsync(Guid id, string status)
    {
        await using var db = fx.Db.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE support.SupportRequests SET Status = {status}, Version = Version + 1 WHERE Id = {id}", Ct);
    }

    private async Task<SupportRequestRow> RowAsync(Guid id)
    {
        await using var db = fx.Db.CreateContext();
        return await db.SupportRequests.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private static async Task AssertSchemaAsync(string schema, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.Empty(await SchemaCheck.ValidateAsync(schema, text));
    }

    private static bool HasPriorityPair(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Any(p => p.Name.Equals("fromPriority", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("toPriority", StringComparison.OrdinalIgnoreCase) || HasPriorityPair(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Any(HasPriorityPair),
        _ => false,
    };

    [Fact]
    public async Task A_request_with_a_PRIORITY_CHANGED_event_never_leaks_fromPriority_or_toPriority_to_the_company()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var made = await CreateAsync(manager);
        var row = await RowAsync(made.Id);
        await using (var db = fx.Db.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO support.SupportEvents (RequestId, EventType, FromPriority, ToPriority, ActorRealm, ActorUserId, ActorDisplayName, OccurredAt) VALUES ({made.Id}, 'PRIORITY_CHANGED', 'LOW', 'HIGH', 'COMPANY', {row.RequesterUserId}, 'n', SYSUTCDATETIME())", Ct);
        }

        var detail = await SendAsync(manager, HttpMethod.Get, $"{Requests}/{made.Id:D}");
        var actions = await SendAsync(manager, HttpMethod.Get, Actions + "?pageSize=100");
        foreach (var response in new[] { detail, actions })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("fromPriority", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("toPriority", text, StringComparison.OrdinalIgnoreCase);
            Assert.False(HasPriorityPair(JsonDocument.Parse(text).RootElement));
        }
    }

    // ---------- authorization ----------

    [Theory]
    [InlineData(AuthRoles.Manager)]
    [InlineData(AuthRoles.Purchasing)]
    [InlineData(AuthRoles.Warehouse)]
    [InlineData(AuthRoles.Shelf)]
    [InlineData(AuthRoles.Sales)]
    public async Task Every_role_submits_and_reads_its_own_requests_but_only_the_manager_sees_all_and_the_actions(string role)
    {
        var manager = role == AuthRoles.Manager;
        foreach (var actor in new[] { await _k.BearerAsync(role), await _k.CookieAsync(role) })
        {
            var made = await CreateAsync(actor);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(actor, HttpMethod.Get, Requests)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(actor, HttpMethod.Get, $"{Requests}/{made.Id:D}")).StatusCode);
            var all = await SendAsync(actor, HttpMethod.Get, Requests + "?scope=all");
            var actions = await SendAsync(actor, HttpMethod.Get, Actions);
            if (manager)
            {
                Assert.Equal(HttpStatusCode.OK, all.StatusCode);
                Assert.Equal(HttpStatusCode.OK, actions.StatusCode);
            }
            else
            {
                await ProblemAssert.ProblemAsync(all, HttpStatusCode.Forbidden, "FORBIDDEN");
                await ProblemAssert.ProblemAsync(actions, HttpStatusCode.Forbidden, "FORBIDDEN");
            }
        }
    }

    [Fact]
    public async Task Unauthenticated_calls_are_401_and_a_cookie_write_without_antiforgery_is_csrf_403_before_anything_else()
    {
        var id = Guid.NewGuid();
        var anonymous = fx.Anonymous();
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, Requests), (HttpMethod.Post, Requests), (HttpMethod.Get, $"{Requests}/{id:D}"), (HttpMethod.Post, $"{Requests}/{id:D}/messages"),
                     (HttpMethod.Post, $"{Requests}/{id:D}/close"), (HttpMethod.Get, Actions),
                 })
        {
            await ProblemAssert.ProblemAsync(await anonymous.SendAsync(Req(method, path), Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }

        var cookie = await _k.CookieAsync(AuthRoles.Manager);
        foreach (var (path, body) in new (string, object?)[] { (Requests, NewBody()), ($"{Requests}/{id:D}/messages", new { body = "x" }), ($"{Requests}/{id:D}/close", null) })
        {
            var response = await cookie.Client.SendAsync(Req(HttpMethod.Post, path, body, "\"AAAAAAAAB9E=\""), Ct); // no X-XSRF-TOKEN
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        }
    }

    // ---------- create ----------

    [Fact]
    public async Task Create_returns_201_with_etag_location_and_a_contract_shaped_body_without_any_user_id()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Manager, AuthRoles.Shelf]);
        var actor = await _k.BearerAsync(user);
        var response = await SendAsync(actor, HttpMethod.Post, Requests, NewBody());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.Empty(await SchemaCheck.ValidateAsync("SupportRequestDetail", text));
        Assert.DoesNotContain(user.Id.ToString("D"), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user.Id.ToString("N"), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user.UserName, text, StringComparison.OrdinalIgnoreCase);
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(response.Headers.ETag!.Tag, json.GetProperty("etag").GetString());
        Assert.Equal("OPEN", json.GetProperty("status").GetString());
        Assert.Equal("NORMAL", json.GetProperty("priority").GetString());
        Assert.True(json.GetProperty("isOwn").GetBoolean());
        Assert.Equal("Test Kullanıcı", json.GetProperty("requesterDisplayName").GetString());
        var messages = json.GetProperty("messages").EnumerateArray().ToList();
        Assert.Single(messages);
        Assert.Equal("COMPANY", messages[0].GetProperty("authorRealm").GetString());
        Assert.True(messages[0].GetProperty("isOwn").GetBoolean());
        var events = json.GetProperty("events").EnumerateArray().ToList();
        Assert.Single(events);
        Assert.Equal("CREATED", events[0].GetProperty("eventType").GetString());
        Assert.Equal(JsonValueKind.Null, events[0].GetProperty("fromStatus").ValueKind);
        Assert.Equal("OPEN", events[0].GetProperty("toStatus").GetString());
        Assert.DoesNotContain("Priority\"", text.Replace("\"priority\"", ""), StringComparison.OrdinalIgnoreCase); // ADR-057: fromPriority/toPriority are vendor-only

        var row = await RowAsync(json.GetProperty("supportRequestId").GetGuid());
        Assert.Equal(user.Id, row.RequesterUserId);
        Assert.Equal("Manager,Shelf", row.RequesterRoles);
        Assert.Equal(1, row.Version);
        Assert.Equal("/satislar/yeni", row.Route);
    }

    [Fact]
    public async Task Create_accepts_the_optional_members_being_absent_and_the_priority_given()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        var made = await CreateAsync(actor, new { category = "QUESTION", priority = "HIGH", title = " Soru ", body = " Nasıl yapılır?\nİki satır. ", clientChannel = "mobile" });
        Assert.Equal("HIGH", made.Body.GetProperty("priority").GetString());
        Assert.Equal("Soru", made.Body.GetProperty("title").GetString());
        Assert.Equal("Nasıl yapılır?\nİki satır.", made.Body.GetProperty("messages")[0].GetProperty("body").GetString());
        Assert.Equal(JsonValueKind.Null, made.Body.GetProperty("route").ValueKind);
        Assert.Equal(JsonValueKind.Null, made.Body.GetProperty("appVersion").ValueKind);
        Assert.Equal("mobile", made.Body.GetProperty("clientChannel").GetString());
    }

    [Theory]
    [InlineData("{\"category\":\"NOPE\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\"}", "category")]
    [InlineData("{\"category\":\"ERROR\",\"priority\":\"URGENT\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\"}", "priority")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"\",\"body\":\"b\",\"clientChannel\":\"web\"}", "title")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"a\\u202eb\",\"body\":\"b\",\"clientChannel\":\"web\"}", "title")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"a\\nb\",\"body\":\"b\",\"clientChannel\":\"web\"}", "title")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"   \",\"clientChannel\":\"web\"}", "body")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"a\\u0000b\",\"clientChannel\":\"web\"}", "body")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"a\\u200bb\",\"clientChannel\":\"web\"}", "body")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"desktop\"}", "clientChannel")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\"}", "clientChannel")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"route\":\"/a?b=1\"}", "route")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"route\":\"/a#x\"}", "route")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"route\":\"a/b\"}", "route")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"appVersion\":\"v1\"}", "appVersion")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"lastTraceId\":\"has space\"}", "lastTraceId")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"extra\":1}", "extra")]
    [InlineData("{\"category\":\"ERROR\",\"title\":null,\"body\":\"b\",\"clientChannel\":\"web\"}", "title")]
    [InlineData("{\"category\":\"ERROR\",\"title\":\"t\",\"body\":\"b\",\"clientChannel\":\"web\",\"appVersion\":null}", "appVersion")]
    public async Task Create_rejects_an_invalid_body_with_400_naming_the_member_and_writes_nothing(string json, string key)
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        var response = await actor.Client.SendAsync(RawJson(HttpMethod.Post, Requests, json), Ct);
        await ProblemAssert.ValidationAsync(response, key);
        await using var db = fx.Db.CreateContext();
        Assert.False(await db.SupportRequests.AnyAsync(r => r.RequesterUserId == actor.User.Id, Ct));
    }

    [Fact]
    public async Task Create_title_and_body_limits_are_inclusive_and_malformed_or_foreign_media_is_refused()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        await CreateAsync(actor, new { category = "OTHER", title = new string('t', 120), body = new string('b', 4000), clientChannel = "web" });
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, Requests, new { category = "OTHER", title = new string('t', 121), body = "b", clientChannel = "web" }), "title");
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, Requests, new { category = "OTHER", title = "t", body = new string('b', 4001), clientChannel = "web" }), "body");

        foreach (var broken in new[] { "{", "[]", "null", "", "{\"category\":\"OTHER\",\"category\":\"ERROR\"}" })
        {
            await ProblemAssert.ProblemAsync(await actor.Client.SendAsync(RawJson(HttpMethod.Post, Requests, broken), Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        }

        var text = new HttpRequestMessage(HttpMethod.Post, Requests) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain") };
        await ProblemAssert.ProblemAsync(await actor.Client.SendAsync(text, Ct), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
    }

    private static HttpRequestMessage RawJson(HttpMethod method, string path, string json) =>
        new(method, path) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    // ---------- ownership ----------

    [Fact]
    public async Task Another_users_request_is_404_for_read_reply_and_close_and_absent_from_the_list_while_the_manager_may_read_and_close_but_not_reply()
    {
        var owner = await _k.BearerAsync(AuthRoles.Shelf);
        var other = await _k.BearerAsync(AuthRoles.Warehouse);
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var made = await CreateAsync(owner);

        await ProblemAssert.ProblemAsync(await SendAsync(other, HttpMethod.Get, $"{Requests}/{made.Id:D}"), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ProblemAsync(await Reply(other, made.Id), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ProblemAsync(await Close(other, made.Id, made.ETag), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ProblemAsync(await Close(other, Guid.NewGuid(), null), HttpStatusCode.NotFound, "NOT_FOUND"); // 404 before 428

        var theirs = await BodyAsync(await SendAsync(other, HttpMethod.Get, Requests));
        Assert.Equal(0, theirs.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, (await RowAsync(made.Id)).Version);

        var seen = await GetAsync(manager, made.Id);
        Assert.False(seen.GetProperty("isOwn").GetBoolean());
        Assert.False(seen.GetProperty("messages")[0].GetProperty("isOwn").GetBoolean());
        var all = await BodyAsync(await SendAsync(manager, HttpMethod.Get, Requests + "?scope=all&pageSize=100"));
        Assert.Contains(all.GetProperty("items").EnumerateArray(), i => i.GetProperty("supportRequestId").GetGuid() == made.Id);
        var own = await BodyAsync(await SendAsync(manager, HttpMethod.Get, Requests));
        Assert.DoesNotContain(own.GetProperty("items").EnumerateArray(), i => i.GetProperty("supportRequestId").GetGuid() == made.Id);

        await ProblemAssert.ProblemAsync(await Reply(manager, made.Id), HttpStatusCode.Forbidden, "FORBIDDEN");
        var closed = await Close(manager, made.Id, made.ETag);
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Equal("CLOSED", (await BodyAsync(closed)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_bad_path_id_on_reply_answers_exactly_like_get_and_close()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        var get = await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Get, $"{Requests}/abc"), "supportRequestId");
        var reply = await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, $"{Requests}/abc/messages", new { body = "x" }), "supportRequestId");
        var close = await ProblemAssert.ValidationAsync(await Close(actor, Guid.Empty, null), "supportRequestId");
        Assert.Equal(get.GetProperty("detail").GetString(), reply.GetProperty("detail").GetString());
        Assert.Equal(get.GetProperty("detail").GetString(), close.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Path_ids_are_validated_and_an_unknown_id_is_404()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        foreach (var path in new[] { $"{Requests}/abc", $"{Requests}/{Guid.Empty:D}", $"{Requests}/{Guid.NewGuid():N}" })
        {
            await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Get, path), "supportRequestId");
        }

        await ProblemAssert.ProblemAsync(await SendAsync(actor, HttpMethod.Get, $"{Requests}/{Guid.NewGuid():D}"), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ValidationAsync(await Reply(actor, Guid.Empty), "supportRequestId");
    }

    // ---------- replies: state machine ----------

    [Theory]
    [InlineData("OPEN", "OPEN", false)]
    [InlineData("IN_PROGRESS", "IN_PROGRESS", false)]
    [InlineData("WAITING_ON_CUSTOMER", "IN_PROGRESS", true)]
    [InlineData("RESOLVED", "OPEN", true)]
    public async Task A_reply_follows_the_customer_state_machine_and_always_changes_the_etag(string from, string to, bool transition)
    {
        var actor = await _k.BearerAsync(AuthRoles.Shelf);
        var made = await CreateAsync(actor);
        await SetStatusAsync(made.Id, from);
        var before = await GetAsync(actor, made.Id);

        var response = await Reply(actor, made.Id, "Cevabım", lastTraceId: "trace-42");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Null(response.Headers.Location);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.Empty(await SchemaCheck.ValidateAsync("SupportRequestDetail", text));
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(to, json.GetProperty("status").GetString());
        Assert.NotEqual(before.GetProperty("etag").GetString(), response.Headers.ETag!.Tag);
        Assert.Equal(response.Headers.ETag.Tag, json.GetProperty("etag").GetString());
        Assert.Equal(2, json.GetProperty("messages").GetArrayLength());
        Assert.Equal("trace-42", json.GetProperty("lastTraceId").GetString());
        var statusEvents = json.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("eventType").GetString() == "STATUS_CHANGED").ToList();
        Assert.Equal(transition ? 1 : 0, statusEvents.Count);
        if (transition)
        {
            Assert.Equal(from, statusEvents[0].GetProperty("fromStatus").GetString());
            Assert.Equal(to, statusEvents[0].GetProperty("toStatus").GetString());
        }
    }

    [Fact]
    public async Task A_reply_on_a_closed_request_is_409_and_writes_nothing_and_a_bad_reply_is_400()
    {
        var actor = await _k.BearerAsync(AuthRoles.Shelf);
        var made = await CreateAsync(actor);
        Assert.Equal(HttpStatusCode.OK, (await Close(actor, made.Id, made.ETag)).StatusCode);
        await ProblemAssert.ProblemAsync(await Reply(actor, made.Id), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        Assert.Single((await GetAsync(actor, made.Id)).GetProperty("messages").EnumerateArray());

        var open = await CreateAsync(actor);
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, $"{Requests}/{open.Id:D}/messages", new { body = "" }), "body");
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, $"{Requests}/{open.Id:D}/messages", new { body = "x", lastTraceId = "a b" }), "lastTraceId");
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, $"{Requests}/{open.Id:D}/messages", new { body = "x", priority = "HIGH" }), "priority");
        Assert.Equal(1, (await RowAsync(open.Id)).Version);
    }

    // ---------- close ----------

    [Fact]
    public async Task Close_needs_if_match_checks_it_and_is_terminal()
    {
        var actor = await _k.BearerAsync(AuthRoles.Purchasing);
        var made = await CreateAsync(actor);
        await ProblemAssert.ProblemAsync(await Close(actor, made.Id, null), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        await ProblemAssert.ValidationAsync(await Close(actor, made.Id, "W/\"x\""), "If-Match");
        await ProblemAssert.ValidationAsync(await Close(actor, made.Id, "*"), "If-Match");

        Assert.Equal(HttpStatusCode.Created, (await Reply(actor, made.Id)).StatusCode); // the ETag moved
        await ProblemAssert.ProblemAsync(await Close(actor, made.Id, made.ETag), HttpStatusCode.Conflict, "STALE_VERSION");
        Assert.Equal("OPEN", (await RowAsync(made.Id)).Status);

        var current = (await GetAsync(actor, made.Id)).GetProperty("etag").GetString()!;
        var closed = await Close(actor, made.Id, current);
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        var text = await closed.Content.ReadAsStringAsync(Ct);
        Assert.Empty(await SchemaCheck.ValidateAsync("SupportRequestDetail", text));
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal("CLOSED", json.GetProperty("status").GetString());
        var last = json.GetProperty("events").EnumerateArray().Last();
        Assert.Equal("CLOSED", last.GetProperty("eventType").GetString());
        Assert.Equal("OPEN", last.GetProperty("fromStatus").GetString());
        Assert.Equal("CLOSED", last.GetProperty("toStatus").GetString());
        Assert.Equal("COMPANY", last.GetProperty("actorRealm").GetString());

        await ProblemAssert.ProblemAsync(await Close(actor, made.Id, closed.Headers.ETag!.Tag), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        await ProblemAssert.ProblemAsync(await Close(actor, made.Id, current), HttpStatusCode.Conflict, "STALE_VERSION"); // stale beats state
    }

    // ---------- rate limits ----------

    [Fact]
    public async Task The_eleventh_request_in_an_hour_is_429_with_retry_after_and_only_that_user_is_limited()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        for (var i = 0; i < 10; i++) await CreateAsync(actor);

        var refused = await SendAsync(actor, HttpMethod.Post, Requests, NewBody());
        await ProblemAssert.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        var seconds = int.Parse(refused.Headers.GetValues("Retry-After").Single());
        Assert.InRange(seconds, 1, 3600);
        await using (var db = fx.Db.CreateContext())
        {
            Assert.Equal(10, await db.SupportRequests.CountAsync(r => r.RequesterUserId == actor.User.Id, Ct));
        }

        await CreateAsync(await _k.BearerAsync(AuthRoles.Sales)); // another user is not affected

        // Rows older than the rolling hour no longer count.
        await using (var db = fx.Db.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE TOP (3) support.SupportRequests SET CreatedAt = DATEADD(hour, -2, CreatedAt) WHERE RequesterUserId = {actor.User.Id}", Ct);
        }

        for (var i = 0; i < 3; i++) await CreateAsync(actor);
        await ProblemAssert.ProblemAsync(await SendAsync(actor, HttpMethod.Post, Requests, NewBody()), HttpStatusCode.TooManyRequests, "RATE_LIMITED");
    }

    [Fact]
    public async Task The_sixty_first_message_in_an_hour_is_429_and_checks_run_after_404_and_the_state()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        var made = await CreateAsync(actor); // message 1
        await using (var db = fx.Db.CreateContext())
        {
            for (var i = 0; i < 58; i++)
            {
                db.SupportMessages.Add(new SupportMessageRow { RequestId = made.Id, AuthorRealm = "COMPANY", AuthorUserId = actor.User.Id, AuthorDisplayName = "x", Body = "b", CreatedAt = DateTimeOffset.UtcNow });
            }

            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(HttpStatusCode.Created, (await Reply(actor, made.Id)).StatusCode); // message 60
        var refused = await Reply(actor, made.Id);
        await ProblemAssert.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        Assert.InRange(int.Parse(refused.Headers.GetValues("Retry-After").Single()), 1, 3600);
        var version = (await RowAsync(made.Id)).Version;
        Assert.Equal(2, version); // the refused reply changed nothing
        await ProblemAssert.ProblemAsync(await Reply(actor, Guid.NewGuid()), HttpStatusCode.NotFound, "NOT_FOUND");

        await SetStatusAsync(made.Id, "CLOSED");
        await ProblemAssert.ProblemAsync(await Reply(actor, made.Id), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Parallel_creates_by_one_user_never_exceed_ten_per_hour()
    {
        var actor = await _k.BearerAsync(AuthRoles.Sales);
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => SendAsync(actor, HttpMethod.Post, Requests, NewBody())));
        Assert.Equal(10, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(6, results.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        await using var db = fx.Db.CreateContext();
        Assert.Equal(10, await db.SupportRequests.CountAsync(r => r.RequesterUserId == actor.User.Id, Ct));
        Assert.Equal(10, await db.SupportMessages.CountAsync(m => m.AuthorUserId == actor.User.Id, Ct));
        Assert.Equal(10, await db.SupportEvents.CountAsync(e => e.ActorUserId == actor.User.Id, Ct));
    }

    [Fact]
    public async Task Parallel_replies_are_all_stored_and_each_bumps_the_version_once()
    {
        var actor = await _k.BearerAsync(AuthRoles.Shelf);
        var made = await CreateAsync(actor);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Reply(actor, made.Id, "r" + i)));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var row = await RowAsync(made.Id);
        Assert.Equal(9, row.Version);
        var json = await GetAsync(actor, made.Id);
        Assert.Equal(9, json.GetProperty("messages").GetArrayLength());
        Assert.Equal(8, results.Select(r => r.Headers.ETag!.Tag).Distinct().Count()); // eight distinct tags
    }

    [Fact]
    public async Task Parallel_closes_with_the_same_tag_close_exactly_once()
    {
        var actor = await _k.BearerAsync(AuthRoles.Shelf);
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var made = await CreateAsync(actor);
        var results = await Task.WhenAll(Close(actor, made.Id, made.ETag), Close(manager, made.Id, made.ETag), Close(actor, made.Id, made.ETag), Close(manager, made.Id, made.ETag));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var loser in results.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            await ProblemAssert.ProblemAsync(loser, HttpStatusCode.Conflict, "STALE_VERSION");
        }

        await using var db = fx.Db.CreateContext();
        Assert.Equal(1, await db.SupportEvents.CountAsync(e => e.RequestId == made.Id && e.EventType == "CLOSED", Ct));
    }

    [Fact]
    public async Task A_parallel_reply_and_close_never_both_succeed_and_leave_a_coherent_request()
    {
        for (var round = 0; round < 6; round++)
        {
            var actor = await _k.BearerAsync(AuthRoles.Shelf);
            var made = await CreateAsync(actor);
            var reply = Reply(actor, made.Id);
            var close = Close(actor, made.Id, made.ETag);
            await Task.WhenAll(reply, close);
            var (r, c) = (await reply, await close);
            var row = await RowAsync(made.Id);
            if (c.StatusCode == HttpStatusCode.OK)
            {
                await ProblemAssert.ProblemAsync(r, HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
                Assert.Equal("CLOSED", row.Status);
            }
            else
            {
                Assert.Equal(HttpStatusCode.Created, r.StatusCode);
                await ProblemAssert.ProblemAsync(c, HttpStatusCode.Conflict, "STALE_VERSION");
                Assert.Equal("OPEN", row.Status);
            }

            Assert.Equal(2, row.Version);
        }
    }

    // ---------- platform data never leaks ----------

    [Fact]
    public async Task Vendor_messages_and_events_show_the_display_name_only_never_an_id()
    {
        var actor = await _k.BearerAsync(AuthRoles.Shelf);
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var made = await CreateAsync(actor);
        var agent = Guid.NewGuid();
        await using (var db = fx.Db.CreateContext())
        {
            db.Add(new PlatformUserRow { Id = agent, UserName = "secret.agent", NormalizedUserName = "SECRET.AGENT", DisplayName = "Destek Ekibi", PasswordHash = "h", SecurityStamp = "s", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
            db.SupportMessages.Add(new SupportMessageRow { RequestId = made.Id, AuthorRealm = "PLATFORM", AuthorPlatformUserId = agent, AuthorDisplayName = "Destek Ekibi", Body = "Merhaba", CreatedAt = DateTimeOffset.UtcNow });
            db.SupportEvents.Add(new SupportEventRow { RequestId = made.Id, EventType = "VIEWED", ActorRealm = "PLATFORM", ActorPlatformUserId = agent, ActorDisplayName = "Destek Ekibi", OccurredAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var detail = await SendAsync(actor, HttpMethod.Get, $"{Requests}/{made.Id:D}");
        var actions = await SendAsync(manager, HttpMethod.Get, Actions + "?pageSize=100");
        foreach (var response in new[] { detail, actions })
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain(agent.ToString("D"), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret.agent", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(actor.User.Id.ToString("D"), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("requesterUserId", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("platformUserId", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("VIEWED", await detail.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain("VIEWED", await actions.Content.ReadAsStringAsync(Ct));
        var messages = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal("PLATFORM", messages[1].GetProperty("authorRealm").GetString());
        Assert.Equal("Destek Ekibi", messages[1].GetProperty("authorDisplayName").GetString());
        Assert.False(messages[1].GetProperty("isOwn").GetBoolean());
    }

    // ---------- lists ----------

    [Fact]
    public async Task List_filters_by_status_pages_newest_activity_first_and_rejects_bad_parameters()
    {
        var actor = await _k.BearerAsync(AuthRoles.Warehouse);
        var a = await CreateAsync(actor);
        var b = await CreateAsync(actor);
        var c = await CreateAsync(actor);
        await SetStatusAsync(b.Id, "RESOLVED");
        Assert.Equal(HttpStatusCode.Created, (await Reply(actor, a.Id)).StatusCode); // a is now the newest activity

        var page = await SendAsync(actor, HttpMethod.Get, Requests + "?pageSize=2");
        await AssertSchemaAsync("SupportRequestPage", page);
        var json = await BodyAsync(page);
        Assert.Equal(3, json.GetProperty("totalCount").GetInt32());
        var ids = json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("supportRequestId").GetGuid()).ToList();
        Assert.Equal(a.Id, ids[0]);
        Assert.Equal(2, ids.Count);
        var second = await BodyAsync(await SendAsync(actor, HttpMethod.Get, Requests + "?pageSize=2&page=2"));
        Assert.Equal(c.Id == ids[1] ? b.Id : c.Id, second.GetProperty("items")[0].GetProperty("supportRequestId").GetGuid());

        var resolved = await BodyAsync(await SendAsync(actor, HttpMethod.Get, Requests + "?status=RESOLVED"));
        Assert.Equal(b.Id, Assert.Single(resolved.GetProperty("items").EnumerateArray()).GetProperty("supportRequestId").GetGuid());

        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Get, Requests + "?status=open"), "status");
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Get, Requests + "?scope=everyone"), "scope");
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Get, Requests + "?pageSize=101"), "pageSize");
    }

    [Fact]
    public async Task Support_actions_page_by_keyset_newest_first_without_gaps_or_duplicates()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var actor = await _k.BearerAsync(AuthRoles.Shelf);
        var made = new List<Made>();
        for (var i = 0; i < 3; i++) made.Add(await CreateAsync(actor));
        Assert.Equal(HttpStatusCode.OK, (await Close(actor, made[0].Id, made[0].ETag)).StatusCode);

        var seen = new List<long>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var response = await SendAsync(manager, HttpMethod.Get, Actions + "?pageSize=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            await AssertSchemaAsync("SupportActionPage", response);
            var json = await BodyAsync(response);
            seen.AddRange(json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("eventId").GetInt64()));
            cursor = json.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 100);

        Assert.True(pages >= 2);
        Assert.Equal(seen.OrderByDescending(x => x), seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        await using var db = fx.Db.CreateContext();
        Assert.Equal(await db.SupportEvents.CountAsync(e => e.EventType != "VIEWED", Ct), seen.Count);

        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Actions + "?cursor=garbage"), "cursor");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Actions + "?pageSize=0"), "pageSize");
    }
}
